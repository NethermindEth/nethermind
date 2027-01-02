// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ClearScript;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Message = Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript.JavaScriptTracerWorkerChannel.Message;
using Function = Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript.JavaScriptTracerScript.Function;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

internal sealed class JavaScriptTracerWorker : IDisposable
{
    internal const string Command = "--internal-javascript-tracer";
    internal const byte ProtocolVersion = 3;
    private const int MaxScriptBytes = 32 * 1024 * 1024;
    private const int LimitsBytes = 2 * sizeof(int);
    private const int MaxTraceReadBytes = 16 * 1024 * 1024;
    private const int MaxCompileMessageCharacters = 1024;
    private const int MaxCompileResponseBytes = 1 + MaxCompileMessageCharacters * 3;
    private const int MaxContractDepth = 2048;
    internal const int MaxWorkers = 4;
    internal static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim Slots = new(MaxWorkers, MaxWorkers);

    /// <summary>The worker process; null for a worker served over streams in this process.</summary>
    private readonly Process? _process;
    private readonly Stream _fromWorker;
    private readonly Stream _toWorker;
    private readonly JavaScriptTracerWorkerChannel _channel;
    private readonly JavaScriptTracerStateChannel _stateChannel;
    private readonly Task _stderrDrain;
    private readonly MemoryStream _payloadStream = new();
    private readonly BinaryWriter _payloadWriter;
    private IDisposable? _memoryLimit;
    private int _disposed;
    private int _nextContractId;
    private bool _broken;
    private bool _transactionOpen;

    private JavaScriptTracerWorker(Process process)
        : this(process, process.StandardOutput.BaseStream, process.StandardInput.BaseStream) =>
        _stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);

    private JavaScriptTracerWorker(Process? process, Stream fromWorker, Stream toWorker)
    {
        _process = process;
        _fromWorker = fromWorker;
        _toWorker = toWorker;
        _channel = new(fromWorker, toWorker);
        _stateChannel = new(fromWorker, toWorker);
        _stderrDrain = Task.CompletedTask;
        _payloadWriter = new(_payloadStream);
    }

    internal bool CanReuse => Volatile.Read(ref _disposed) == 0 && !_broken && _process?.HasExited != true;

    /// <summary>Connects to a worker that runs <see cref="Run"/> over the other ends of the streams in this process.</summary>
    /// <remarks>The worker has no process or memory limit of its own and takes no worker slot. Disposal closes the streams.</remarks>
    internal static JavaScriptTracerWorker Connect(Stream fromWorker, Stream toWorker)
    {
        JavaScriptTracerWorker worker = new(process: null, fromWorker, toWorker);
        try
        {
            byte[] version = worker._channel.Read(JavaScriptTracerWorkerChannel.Message.Ready, maxLength: 1);
            if (version is not [ProtocolVersion]) throw new InvalidDataException("Unsupported JavaScript tracer worker protocol.");
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    internal static bool IsRunnerProcess { get; } =
        string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "nethermind", StringComparison.OrdinalIgnoreCase);

    internal static JavaScriptTracerWorker Start(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            throw new NotSupportedException("JavaScript tracing requires an operating system memory limit for its worker, which is available only on Linux and Windows.");
        if (!Slots.Wait(0, cancellationToken)) throw new ConcurrencyLimitReachedException("The JavaScript tracer worker limit was reached.");

        JavaScriptTracerWorker worker;
        JavaScriptTracerWorkerLimit.LinuxCgroup? cgroup = null;
        try
        {
            cgroup = JavaScriptTracerWorkerLimit.PrepareLinuxCgroup();
            Process process = Process.Start(CreateStartInfo()) ?? throw new InvalidOperationException("The JavaScript tracer worker did not start.");
            try
            {
                worker = new(process);
                worker._memoryLimit = cgroup;
            }
            catch
            {
                using (process)
                {
                    Terminate(process);
                    process.WaitForExit();
                    DisposeStreams(process);
                }
                throw;
            }
        }
        catch
        {
            try
            {
                cgroup?.Dispose();
            }
            finally
            {
                Slots.Release();
            }
            throw;
        }

        using CancellationTokenSource deadline = new(StartupTimeout);
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            using CancellationTokenRegistration registration = worker.StopOnCancellation(startup.Token);
            if (cgroup is not null) cgroup.Assign(worker._process!.Id);
            else if (OperatingSystem.IsWindows()) worker._memoryLimit = JavaScriptTracerWorkerLimit.AttachWindowsJob(worker._process!);
            byte[] version = worker._channel.Read(JavaScriptTracerWorkerChannel.Message.Ready, maxLength: 1);
            if (version is not [ProtocolVersion]) throw new InvalidDataException("Unsupported JavaScript tracer worker protocol.");
            startup.Token.ThrowIfCancellationRequested();
            return worker;
        }
        catch
        {
            worker.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("The JavaScript tracer worker did not start in time.");
            throw;
        }
    }

    private static ProcessStartInfo CreateStartInfo()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The Nethermind process path is unavailable.");
        Assembly entry = Assembly.GetEntryAssembly() ?? throw new InvalidOperationException("The Nethermind entry assembly is unavailable.");
        if (!string.Equals(entry.GetName().Name, "nethermind", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The JavaScript tracer worker requires the Nethermind executable.");
        }

        ProcessStartInfo info = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            info.ArgumentList.Add(entry.Location);
        }
        info.ArgumentList.Add(Command);
        info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        info.Environment["DOTNET_gcServer"] = "0";
        info.Environment["DOTNET_GCHeapHardLimit"] = "0x10000000";
        return info;
    }

    internal static int Run(Stream input, Stream output, int parentProcessId = 0)
    {
        try
        {
            if (OperatingSystem.IsLinux() && parentProcessId != 0) JavaScriptTracerWorkerLimit.WatchLinuxParent(parentProcessId);
            return RunProtocol(input, output);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static int RunProtocol(Stream input, Stream output)
    {
        JavaScriptTracerWorkerChannel channel = new(input, output);
        channel.Write(JavaScriptTracerWorkerChannel.Message.Ready, [ProtocolVersion]);
        int maxCollectionLength = Engine.DefaultMaxCollectionLength;
        int maxJsonParseLength = Engine.DefaultMaxJsonParseLength;
        JavaScriptTracerWorkerChannel.Message first = channel.ReadHeader(out int firstLength);
        if (first == JavaScriptTracerWorkerChannel.Message.Limits)
        {
            byte[] limits = channel.ReadPayload(firstLength, LimitsBytes);
            if (limits.Length != LimitsBytes) throw new InvalidDataException("Invalid JavaScript tracer limits.");
            maxCollectionLength = BinaryPrimitives.ReadInt32LittleEndian(limits);
            maxJsonParseLength = BinaryPrimitives.ReadInt32LittleEndian(limits.AsSpan(sizeof(int)));
            first = channel.ReadHeader(out firstLength);
        }
        if (first != JavaScriptTracerWorkerChannel.Message.Compile) throw new InvalidDataException("Unexpected JavaScript tracer worker message.");
        string source = Encoding.UTF8.GetString(channel.ReadPayload(firstLength, MaxScriptBytes));
        TracerRuntime? runtime;
        try
        {
            // A worker process has its own heap and memory limit, so its runtime takes the full budget.
            runtime = TracerRuntime.CreateValidated(source, runtimeCount: 1);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
        {
            // Script compile failures surface as InvalidDataException; unknown tracers as ArgumentException.
            string detail = exception is InvalidDataException
                ? $"Tracer code could not be compiled: {exception.Message}"
                : exception.Message;
            ReadOnlySpan<char> message = detail.AsSpan(0, Math.Min(detail.Length, MaxCompileMessageCharacters));
            Span<byte> response = new byte[MaxCompileResponseBytes];
            response[0] = 1;
            int length = Encoding.UTF8.GetBytes(message, response[1..]);
            channel.Write(JavaScriptTracerWorkerChannel.Message.CompileResult, response[..(1 + length)]);
            return 0;
        }

        using TracerRuntime validatedRuntime = runtime ?? new TracerRuntime();
        channel.Write(JavaScriptTracerWorkerChannel.Message.CompileResult, [0]);
        JavaScriptTracerStateChannel state = new(input, output,
            () => channel.Write(JavaScriptTracerWorkerChannel.Message.ReadState, []));
        while (true)
        {
            JavaScriptTracerWorkerChannel.Message command = channel.ReadHeader(out int length);
            if (command == JavaScriptTracerWorkerChannel.Message.Shutdown)
            {
                channel.ReadPayload(length, maxLength: 0);
                return 0;
            }
            if (command != JavaScriptTracerWorkerChannel.Message.BeginTransaction)
                throw new InvalidDataException("Expected a JavaScript tracer transaction.");

            byte[] configuration = channel.ReadPayload(length, maxLength: 1);
            if (configuration is not ([0] or [1]))
                throw new InvalidDataException("Invalid JavaScript tracer transaction settings.");

            bool captureErrors = configuration[0] == 1;
            using Engine engine = new(state.IsPrecompile, validatedRuntime, maxCollectionLength, maxJsonParseLength);
            JavaScriptTracerScript script;
            try
            {
                script = new(engine, source, captureErrors);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
            {
                WriteTransactionError(channel, exception.Message, exception is ArgumentException ? (byte)1 : (byte)0);
                continue;
            }
            catch (ScriptEngineException exception)
            {
                bool recoverable = JavaScriptTraceFailure.IsRecoverable(exception);
                WriteTransactionError(channel, exception.Message, recoverable ? (byte)2 : (byte)3);
                if (!recoverable) return 1;
                continue;
            }

            using (script)
            {
                channel.Write(JavaScriptTracerWorkerChannel.Message.BeginTransactionResult, [(byte)script.Functions]);
                if (!ProcessTransaction(channel, engine, script, new Db(state), captureErrors))
                    return 1;
            }
        }
    }

    private static void WriteTransactionError(JavaScriptTracerWorkerChannel channel, string detail, byte kind)
    {
        ReadOnlySpan<char> message = detail.AsSpan(0, Math.Min(detail.Length, MaxCompileMessageCharacters));
        Span<byte> response = new byte[MaxCompileResponseBytes];
        response[0] = kind;
        int length = Encoding.UTF8.GetBytes(message, response[1..]);
        channel.Write(Message.BeginTransactionError, response[..(1 + length)]);
    }

    private static bool ProcessTransaction(JavaScriptTracerWorkerChannel channel, Engine engine, JavaScriptTracerScript script, Db state, bool captureErrors)
    {
        Log log = new();
        bool traceViewAvailable = false;
        log.stack.ReadWord = index => traceViewAvailable
            ? ReadTraceData(channel, Message.ReadStackWord, Message.StackWord, index, EvmStack.WordSize)
            : throw new InvalidOperationException("The JavaScript tracer stack is only available during opcode callbacks.");
        log.stack.InputErrorEngine = captureErrors ? engine : null;
        log.memory.ReadBytes = (start, count) => traceViewAvailable
            ? ReadTraceData(channel, Message.ReadMemory, Message.Memory, start, count)
            : throw new InvalidOperationException("The JavaScript tracer memory is only available during opcode callbacks.");
        log.memory.InputErrorEngine = captureErrors ? engine : null;
        CallFrame callFrame = new();
        FrameResult frameResult = new();
        List<(int Id, Log.Contract? Contract)> contracts = [];
        while (true)
        {
            JavaScriptTracerWorkerChannel.Message command = channel.ReadHeader(out int length);
            if (command == JavaScriptTracerWorkerChannel.Message.EndTransaction)
            {
                channel.ReadPayload(length, maxLength: 0);
                return true;
            }
            byte[] payload = channel.ReadPayload(length, JavaScriptTracerWorkerContext.MaxFrameBytes);
            Function function = GetFunction(command);
            traceViewAvailable = function is Function.step or Function.postStep or Function.fault or Function.enter;
            if (function == Function.result) ResetFrameViews(log);
            object argument;
            int resultLimit = JavaScriptTracerWorkerContext.MaxFrameBytes;
            switch (function)
            {
                case Function.result:
                    argument = JavaScriptTracerWorkerContext.Decode(payload, out resultLimit, out _);
                    break;
                case Function.setup:
                    argument = Encoding.UTF8.GetString(payload);
                    break;
                case Function.enter:
                    JavaScriptTracerWorkerContext.Decode(payload, callFrame);
                    argument = callFrame;
                    break;
                case Function.exit:
                    JavaScriptTracerWorkerContext.Decode(payload, frameResult, log, contracts, MaxContractDepth);
                    argument = frameResult;
                    break;
                default:
                    JavaScriptTracerWorkerContext.ReadLog(payload, log, contracts, MaxContractDepth);
                    argument = log;
                    break;
            }
            bool observedNullThrow = false;
            try
            {
                bool hasState = argument is Context or Log;
                object? result = script.Invoke(function, argument, hasState ? state : null, hasState, out observedNullThrow);
                if (captureErrors) engine.ThrowIfInputFailed();
                byte[] rendered = function == Function.result ? script.Render(result, out observedNullThrow, limit: resultLimit) : [];
                // Rendering runs script getters, which can read out of bounds as well.
                if (captureErrors) engine.ThrowIfInputFailed();
                channel.Write(Message.Result, rendered);
            }
            catch (TraceDataLimitExceededException) when (function == Function.result)
            {
                channel.Write(Message.ResultBudgetExceeded, []);
            }
            catch (Exception exception)
            {
                bool recoverable = engine.TryGetInputError(exception, out string? inputError, observedNullThrow) ||
                    JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow);
                string detail = inputError ?? exception.Message;
                ReadOnlySpan<char> message = detail.AsSpan(0, Math.Min(detail.Length, MaxCompileMessageCharacters));
                byte[] response = new byte[MaxCompileResponseBytes - 1];
                int bytes = Encoding.UTF8.GetBytes(message, response);
                channel.Write(recoverable ? Message.InvokeError : Message.FatalError, response.AsSpan(0, bytes));
                if (!recoverable) return false;
            }

            if (function == Function.exit) ResetFrameViews(log);
        }
    }

    private static void ResetFrameViews(Log log)
    {
        log.stack.RemoteCount = 0;
        log.memory.RemoteSize = 0;
    }

    private static Function GetFunction(Message command) => command switch
    {
        Message.InvokeResult => Function.result,
        Message.InvokeSetup => Function.setup,
        Message.InvokeEnter => Function.enter,
        Message.InvokeExit => Function.exit,
        Message.InvokeStep => Function.step,
        Message.InvokePostStep => Function.postStep,
        Message.InvokeFault => Function.fault,
        _ => throw new InvalidDataException("Unexpected JavaScript tracer callback.")
    };

    private static byte[] ReadTraceData(JavaScriptTracerWorkerChannel channel, Message request, Message response, int start, int count)
    {
        if ((uint)count > MaxTraceReadBytes) throw new InvalidOperationException("The JavaScript tracer memory read exceeds the worker limit.");
        Span<byte> fields = stackalloc byte[2 * sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(fields, start);
        BinaryPrimitives.WriteInt32LittleEndian(fields[sizeof(int)..], count);
        channel.Write(request, fields);
        Message reply = channel.ReadHeader(out int length);
        if (reply == Message.InvokeError)
            throw new InvalidOperationException(Encoding.UTF8.GetString(channel.ReadPayload(length, MaxCompileResponseBytes)));
        if (reply != response || length != count)
            throw new InvalidDataException("Invalid JavaScript tracer read response.");
        return channel.ReadPayload(length, count);
    }

    internal byte[] InvokeResult(Context context, IJavaScriptTracerState state, Func<Address, bool> isPrecompile,
        TraceDataBudget? resultBudget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((long)context.Input.Length + (context.Output?.Length ?? 0) >= JavaScriptTracerWorkerContext.MaxFrameBytes)
            throw new ArgumentException("The JavaScript tracer context exceeds the worker limit.", nameof(context));

        long remaining = resultBudget?.Remaining ?? long.MaxValue;
        bool requestLimit = remaining <= JavaScriptTracerWorkerContext.MaxFrameBytes;
        int limit = (int)Math.Min(remaining, JavaScriptTracerWorkerContext.MaxFrameBytes);
        StartPayload();
        JavaScriptTracerWorkerContext.Write(_payloadWriter, context, limit, requestLimit);
        try
        {
            return RunCommand(Message.InvokeResult, Payload, state, isPrecompile, JavaScriptTracerWorkerContext.MaxFrameBytes, cancellationToken,
                resultBudget: resultBudget, resultLimit: requestLimit ? resultBudget!.Limit : JavaScriptTracerWorkerContext.MaxFrameBytes,
                limitBudget: requestLimit ? resultBudget : null);
        }
        finally
        {
            TrimPayload();
        }
    }

    /// <summary>The callback payload written to <see cref="_payloadWriter"/> since <see cref="StartPayload"/>.</summary>
    private ReadOnlySpan<byte> Payload => _payloadStream.GetBuffer().AsSpan(0, (int)_payloadStream.Position);

    /// <summary>Starts a callback payload in the reused buffer; the worker serves one callback at a time.</summary>
    private void StartPayload() => _payloadStream.Position = 0;

    /// <summary>Drops a buffer grown for a large payload, such as a long call input.</summary>
    private void TrimPayload()
    {
        if (_payloadStream.Capacity > 4096)
        {
            _payloadStream.SetLength(0);
            _payloadStream.Capacity = 4096;
        }
    }

    internal void InvokeHook(Function function, Log log, CallFrame frame, FrameResult result, string? config, IJavaScriptTracerState state,
        Func<Address, bool> isPrecompile, CancellationToken cancellationToken, int exitDepth = 0)
    {
        switch (function)
        {
            case Function.setup:
                RunCommand(Message.InvokeSetup, Encoding.UTF8.GetBytes(config!), state, isPrecompile, 0, cancellationToken);
                return;
            case Function.enter:
                StartPayload();
                JavaScriptTracerWorkerContext.Write(_payloadWriter, frame);
                RunCommand(Message.InvokeEnter, Payload, state, isPrecompile, 0, cancellationToken, log);
                TrimPayload();
                return;
            case Function.exit:
                Log.Contract? contract = _nextContractId == 0 ? null : log.CurrentContract;
                bool writeExitContract = contract is { WorkerId: 0 };
                if (writeExitContract) contract!.WorkerId = ++_nextContractId;
                StartPayload();
                JavaScriptTracerWorkerContext.Write(_payloadWriter, result, exitDepth, contract, writeExitContract);
                RunCommand(Message.InvokeExit, Payload, state, isPrecompile, 0, cancellationToken);
                TrimPayload();
                return;
        }

        Message command = function switch
        {
            Function.step => Message.InvokeStep,
            Function.postStep => Message.InvokePostStep,
            Function.fault => Message.InvokeFault,
            _ => throw new ArgumentOutOfRangeException(nameof(function))
        };
        bool writeContract = log.CurrentContract is { WorkerId: 0 };
        if (writeContract) log.CurrentContract.WorkerId = ++_nextContractId;
        StartPayload();
        JavaScriptTracerWorkerContext.WriteLog(_payloadWriter, log, writeContract);
        RunCommand(command, Payload, state, isPrecompile, 0, cancellationToken, log);
        TrimPayload();
    }

    private byte[] ReadResult(int length, int maxResultBytes, TraceDataBudget? resultBudget)
    {
        if (resultBudget is null) return _channel.ReadPayload(length, maxResultBytes);

        try
        {
            return _channel.ReadPayload(length, maxResultBytes, resultBudget);
        }
        catch (TraceDataLimitExceededException)
        {
            _broken = true;
            throw;
        }
    }

    private byte[] RunCommand(Message command, ReadOnlySpan<byte> payload, IJavaScriptTracerState state, Func<Address, bool> isPrecompile,
        int maxResultBytes, CancellationToken cancellationToken, Log? log = null, TraceDataBudget? resultBudget = null, long resultLimit = 0,
        TraceDataBudget? limitBudget = null)
    {
        if (payload.Length > JavaScriptTracerWorkerContext.MaxFrameBytes)
            throw new JavaScriptTraceFailure(new InvalidDataException("The JavaScript tracer callback exceeds the worker limit."));
        using CancellationTokenRegistration registration = StopOnCancellation(cancellationToken);
        try
        {
            _channel.Write(command, payload);
            while (true)
            {
                JavaScriptTracerWorkerChannel.Message reply = _channel.ReadHeader(out int length);
                switch (reply)
                {
                    case Message.Result:
                        return ReadResult(length, maxResultBytes, resultBudget);
                    case Message.ResultBudgetExceeded when length == 0 && resultLimit > 0:
                        throw limitBudget?.CreateLimitException() ?? new TraceDataLimitExceededException(resultLimit);
                    case Message.InvokeError:
                        throw new JavaScriptTraceFailure(new InvalidDataException(Encoding.UTF8.GetString(_channel.ReadPayload(length, MaxCompileResponseBytes - 1))));
                    case Message.FatalError:
                        _broken = true;
                        throw new InvalidOperationException(Encoding.UTF8.GetString(_channel.ReadPayload(length, MaxCompileResponseBytes - 1)));
                    case Message.ReadState when length == 0:
                        _stateChannel.ServeRead(state, isPrecompile);
                        break;
                    case Message.ReadStackWord or Message.ReadMemory when log is not null:
                        ServeTraceRead(reply, length, log);
                        break;
                    default:
                        throw new InvalidDataException("Invalid JavaScript tracer callback response.");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            _broken = true;
            cancellationToken.ThrowIfCancellationRequested();
            throw new JavaScriptTraceFailure(exception, "The JavaScript tracer worker stopped or exceeded its response limit.");
        }
    }

    private void ServeTraceRead(Message request, int length, Log log)
    {
        byte[] fields = _channel.ReadPayload(length, 2 * sizeof(int));
        if (fields.Length != 2 * sizeof(int)) throw new InvalidDataException("Invalid JavaScript tracer read request.");
        int start = BinaryPrimitives.ReadInt32LittleEndian(fields);
        int count = BinaryPrimitives.ReadInt32LittleEndian(fields.AsSpan(sizeof(int)));
        if (request == Message.ReadStackWord)
        {
            if ((uint)start >= (uint)log.stack.Items.Count || count != EvmStack.WordSize)
                throw new InvalidDataException("Invalid JavaScript tracer stack request.");
            if (start == Log.Stack.SaltIndex && log.stack.Salt is UInt256 salt)
            {
                Span<byte> word = stackalloc byte[EvmStack.WordSize];
                salt.ToBigEndian(word);
                _channel.Write(Message.StackWord, word);
                return;
            }
            _channel.Write(Message.StackWord, log.stack.Items[^(start + 1)].Span);
            return;
        }

        ulong size = log.memory.MemoryTrace.Size;
        long end = (long)start + count;
        if (start < 0 || (uint)count > MaxTraceReadBytes || end > int.MaxValue || (ulong)end > size + MemorySizes.MiB)
        {
            _channel.Write(Message.InvokeError, "The JavaScript tracer memory read exceeds the worker limit."u8);
            return;
        }
        _channel.Write(Message.Memory, log.memory.MemoryTrace.Slice(start, count, limit: false));
    }

    internal JavaScriptTracerScript.Function BeginTransaction(IJavaScriptTracerState state, Func<Address, bool> isPrecompile,
        bool captureErrors, CancellationToken cancellationToken)
    {
        _nextContractId = 0;
        cancellationToken.ThrowIfCancellationRequested();
        byte[] error;
        using CancellationTokenRegistration registration = StopOnCancellation(cancellationToken);
        try
        {
            _channel.Write(JavaScriptTracerWorkerChannel.Message.BeginTransaction, [captureErrors ? (byte)1 : (byte)0]);
            while (true)
            {
                JavaScriptTracerWorkerChannel.Message reply = _channel.ReadHeader(out int length);
                if (reply == JavaScriptTracerWorkerChannel.Message.BeginTransactionResult &&
                    _channel.ReadPayload(length, maxLength: 1) is [byte functions])
                {
                    _transactionOpen = true;
                    return (JavaScriptTracerScript.Function)functions;
                }

                if (reply == Message.BeginTransactionError)
                {
                    error = _channel.ReadPayload(length, MaxCompileResponseBytes);
                    if (error is not [<= 3, ..]) throw new InvalidDataException("Invalid JavaScript tracer transaction error.");
                    break;
                }

                if (reply != JavaScriptTracerWorkerChannel.Message.ReadState || length != 0)
                    throw new InvalidDataException("Invalid JavaScript tracer transaction response.");

                _stateChannel.ServeRead(state, isPrecompile);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            _broken = true;
            cancellationToken.ThrowIfCancellationRequested();
            throw new JavaScriptTraceFailure(exception, "The JavaScript tracer worker could not start the transaction.");
        }

        string message = Encoding.UTF8.GetString(error.AsSpan(1));
        if (error[0] == 3) _broken = true;
        throw error[0] switch
        {
            0 => new InvalidDataException(message),
            1 => new ArgumentException(message),
            2 => new JavaScriptTraceFailure(new InvalidDataException(message)),
            _ => new InvalidOperationException(message)
        };
    }

    internal void EndTransaction()
    {
        if (!_transactionOpen) return;
        _transactionOpen = false;
        if (!CanReuse) return;
        try
        {
            _channel.Write(Message.EndTransaction, []);
        }
        catch (IOException)
        {
            _broken = true;
        }
    }

    internal void Compile(string source, int maxCollectionLength, int maxJsonParseLength, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(source) > MaxScriptBytes) throw new ArgumentException("The JavaScript tracer source exceeds the worker limit.", nameof(source));
        Span<byte> limits = stackalloc byte[LimitsBytes];
        BinaryPrimitives.WriteInt32LittleEndian(limits, maxCollectionLength);
        BinaryPrimitives.WriteInt32LittleEndian(limits[sizeof(int)..], maxJsonParseLength);

        using CancellationTokenRegistration registration = StopOnCancellation(cancellationToken);
        try
        {
            _channel.Write(JavaScriptTracerWorkerChannel.Message.Limits, limits);
            _channel.Write(JavaScriptTracerWorkerChannel.Message.Compile, Encoding.UTF8.GetBytes(source));
            byte[] response = _channel.Read(JavaScriptTracerWorkerChannel.Message.CompileResult, MaxCompileResponseBytes);
            if (response is [0]) return;
            if (response is [1, ..]) throw new ArgumentException(Encoding.UTF8.GetString(response.AsSpan(1)), nameof(source));
            throw new InvalidDataException("Invalid JavaScript tracer compile response.");
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>Stops the worker when <paramref name="cancellationToken"/> is cancelled, until the registration is disposed.</summary>
    /// <remarks>Throws because <see cref="Stop"/> only logs a failure, so a later read could block on a live worker.</remarks>
    /// <exception cref="OperationCanceledException">The token is already cancelled.</exception>
    private CancellationTokenRegistration StopOnCancellation(CancellationToken cancellationToken)
    {
        CancellationTokenRegistration registration = cancellationToken.Register(static state => ((JavaScriptTracerWorker)state!).Stop(), this);
        if (cancellationToken.IsCancellationRequested)
        {
            registration.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }
        return registration;
    }

    /// <summary>Ends a pending exchange: kills the worker process, or closes the streams of a worker in this process.</summary>
    private void Stop()
    {
        // A killed process can still report that it has not exited.
        _broken = true;
        try
        {
            if (_process is { } process)
            {
                Terminate(process);
            }
            else
            {
                DisposeStream(_toWorker);
                DisposeStream(_fromWorker);
            }
        }
        catch (Exception exception)
        {
            // A cancellation can run this on a timer thread, where an unhandled exception ends the node.
            ILogger logger = Static.LogManager.GetClassLogger<JavaScriptTracerWorker>();
            if (logger.IsWarn) logger.Warn($"Failed to stop the JavaScript tracer worker: {exception}");
        }
    }

    private static void Terminate(Process process)
    {
        try
        {
            // Killing the process tree lists /proc, which fails when file descriptors run out. The worker starts no processes.
            if (!process.HasExited) process.Kill();
        }
        catch (Exception exception) when ((exception is InvalidOperationException or Win32Exception) && process.HasExited)
        {
            LogTeardown("The JavaScript tracer worker exited before it was killed", exception);
        }
    }

    private static void DisposeStreams(Process process)
    {
        DisposeStream(process.StandardInput);
        DisposeStream(process.StandardOutput);
        DisposeStream(process.StandardError);
    }

    private static void DisposeStream(IDisposable stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (IOException exception)
        {
            LogTeardown("Failed to close a JavaScript tracer worker stream", exception);
        }
    }

    internal static void LogTeardown(string message, Exception exception)
    {
        ILogger logger = Static.LogManager.GetClassLogger<JavaScriptTracerWorker>();
        if (logger.IsTrace) logger.Trace($"{message}: {exception.Message}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_process is not { } process)
        {
            Stop();
            _payloadWriter.Dispose();
            return;
        }

        try
        {
            Terminate(process);
            process.WaitForExit();
            _stderrDrain.GetAwaiter().GetResult();
        }
        finally
        {
            DisposeStreams(process);
            process.Dispose();
            _payloadWriter.Dispose();
            try
            {
                _memoryLimit?.Dispose();
            }
            finally
            {
                Slots.Release();
            }
        }
    }
}
