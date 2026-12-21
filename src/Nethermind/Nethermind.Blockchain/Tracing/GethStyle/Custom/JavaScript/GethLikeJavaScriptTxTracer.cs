// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using FastEnumUtility;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

public sealed class GethLikeJavaScriptTxTracer : GethLikeTxTracer, ITraceOperationStart, ITraceOperationGasCost, ITraceRevertFault
{
    /// <summary>
    /// The Geth-style error texts that <c>exit</c> reports, by the exception name a failed substate reports as its error.
    /// </summary>
    private static readonly FrozenDictionary<string, string> ErrorDescriptionsBySubstateError = FastEnum.GetValues<EvmExceptionType>()
        .Where(static type => type.GetEvmExceptionDescription() is not null)
        .ToFrozenDictionary(static type => type.FastToString(), static type => type.GetEvmExceptionDescription()!);

    // The serializer writes host objects and arrays with nested calls, so a host result nests far less than a script result.
    private const int MaxHostResultDepth = 256;

    private static HostResultOptionsCopy? _hostResultOptions;

    private readonly dynamic _tracer;
    private readonly Log _log = new();
    private readonly Engine _engine;
    private readonly Db _db;
    private readonly CallFrame _frame = new();
    private readonly FrameResult _result = new();
    private readonly GethTraceDeadline? _deadline;
    private readonly bool _ownsDeadline;
    private readonly CancellationToken _external;
    private readonly CancellationTokenRegistration _ctsRegistration;
    private bool _disposed;
    private readonly bool _captureErrors;
    private readonly bool _enforceExecutionDeadline;
    private readonly Dictionary<TracerFunctions, ScriptObject> _callbacks = [];
    private string? _traceError;
    private bool _failedBeforeExecution;
    private bool _pendingStep;
    private bool _pendingPostStep;
    private bool _pendingSelfDestruct;
    private bool _rootReverted;
    private string? _codeDepositError;
    private byte[]? _creationOutput;
    private bool _isCreate;
    private TraceStack _operationStack;
    private Stack<ulong>? _frameGas;
    private Stack<(Log.Contract Contract, bool IsCreate)>? _contracts;
    private int _depth = -1;

    // Context is updated only of first ReportAction call.
    private readonly Context _ctx;
    private readonly TracerFunctions _functions;

    internal bool IsFrameTransaction { get; init; }

    /// <summary>Creates a JavaScript tracer using the supplied execution context and engine.</summary>
    /// <remarks>SELFDESTRUCT refunds are credited at transaction finalization, avoiding a second credit at the opcode boundary.</remarks>
    public GethLikeJavaScriptTxTracer(
        Engine engine,
        Db db,
        Context ctx,
        GethTraceOptions options) : base(options, destroyRefund: 0)
    {
        IsTracingRefunds = true;
        IsTracingActions = true;
        IsTracingMemory = true;
        IsTracingStack = true;
        // The script sees storage through db and has no return data on log, so the per-operation hooks would only
        // build values for empty callbacks.
        IsTracingOpLevelStorage = false;
        IsTracingReturnData = false;

        _engine = engine;
        _db = db;
        _ctx = ctx;
        _captureErrors = options.CaptureJavaScriptErrors;
        _enforceExecutionDeadline = options.EnforceExecutionDeadline;
        _external = options.DeadlineScope?.External ?? options.ExecutionCancellationToken;
        if (_captureErrors)
        {
            _log.stack.InputErrorEngine = engine;
            _log.memory.InputErrorEngine = engine;
        }

        try
        {
            _external.ThrowIfCancellationRequested();
            _ownsDeadline = options.DeadlineScope is null;
            _deadline = _ownsDeadline ? new(_external, options.DeadlineClock) : options.DeadlineScope!.Current;
            _ctsRegistration = (_deadline?.Token ?? _external).Register(static e => ((Engine)e!).Interrupt(), engine);
            Engine.CurrentEngine = _engine;
            engine.PrepareNullThrowCapture();
            try
            {
                _tracer = engine.CreateTracer(options.Tracer ?? throw new ArgumentException("No tracer is selected."));
                _functions = CaptureFunctions((object)_tracer);
            }
            catch (Exception exception) when (_captureErrors && exception is ArgumentException or InvalidDataException)
            {
                throw new JavaScriptTraceFailure(exception);
            }
            if (_functions.HasFlag(TracerFunctions.setup))
            {
                Invoke(TracerFunctions.setup, options.TracerConfig?.GetRawText() ?? "{}");
            }

            TimeSpan timeout;
            try
            {
                timeout = options.ResolveTimeout() ?? GethTraceDeadline.DefaultTimeout;
            }
            catch (TraceDurationFormatException exception) when (_captureErrors)
            {
                throw new JavaScriptTraceFailure(exception);
            }
            if (_ownsDeadline && !options.DeferTimeoutValidation) _deadline!.Start(timeout);
        }
        catch (Exception exception)
        {
            _ctsRegistration.Dispose();
            if (_ownsDeadline) _deadline?.Dispose();
            DisposeCallbacks();
            if (_external.IsCancellationRequested && JavaScriptTraceFailure.IsInterruption(exception))
                throw new OperationCanceledException(_external);
            throw;
        }
    }

    public override GethLikeTxTrace BuildResult()
    {
        CheckDeadline();
        GethLikeTxTrace result = base.BuildResult();

        result.TxHash = _ctx.TxHash;
        if (!_captureErrors)
        {
            try
            {
                result.CustomTracerResult = new GethLikeCustomTrace { Value = MaterializeResult(Invoke(TracerFunctions.result)) };
            }
            catch (Exception exception) when (_external.IsCancellationRequested && JavaScriptTraceFailure.IsInterruption(exception))
            {
                throw new OperationCanceledException(_external);
            }
            finally
            {
                Dispose();
            }
            return result;
        }
        try
        {
            object? value = Invoke(TracerFunctions.result);
            if (_traceError is null)
                result.CustomTracerResult = new GethLikeCustomTrace { Value = MaterializeResult(value) };
            CheckDeadline();
        }
        catch (Exception exception) when (_external.IsCancellationRequested && JavaScriptTraceFailure.IsInterruption(exception))
        {
            throw new OperationCanceledException(_external);
        }
        catch (Exception exception) when (IsOwnDeadlineInterruption(exception))
        {
            _external.ThrowIfCancellationRequested();
            throw new GethTraceDeadlineException();
        }
        catch (Exception exception) when (JavaScriptTraceFailure.IsRecoverable(exception))
        {
            CheckDeadline();
            _traceError = exception.Message;
        }
        finally
        {
            Dispose();
        }
        result.TraceError = _traceError;

        return result;
    }

    private static JsonSerializerOptions GetHostResultOptions()
    {
        JsonSerializerOptions source = EthereumJsonSerializer.JsonOptions;
        HostResultOptionsCopy? copy = Volatile.Read(ref _hostResultOptions);
        if (copy is null || !ReferenceEquals(copy.Source, source))
        {
            copy = new HostResultOptionsCopy(source, new JsonSerializerOptions(source) { MaxDepth = MaxHostResultDepth });
            Volatile.Write(ref _hostResultOptions, copy);
        }

        return copy.Options;
    }

    private static ReadOnlyMemory<byte> SerializeHostResult(object scriptResult)
    {
        JsonSerializerOptions options = GetHostResultOptions();
        ArrayBufferWriter<byte> buffer = new();
        using Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Encoder = options.Encoder, MaxDepth = MaxHostResultDepth });
        try
        {
            TypeInfoJsonSerializer.Serialize(writer, scriptResult, options);
        }
        catch (JsonException exception) when (exception is not JavaScriptResultDepthException && writer.CurrentDepth >= MaxHostResultDepth)
        {
            throw new JavaScriptResultDepthException(MaxHostResultDepth);
        }

        writer.Flush();
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// Renders the script result to UTF-8 JSON while its engine is alive, so the engine can go right after and
    /// the trace keeps nothing in the V8 heap. The bytes are written to the response verbatim.
    /// </summary>
    /// <remarks>
    /// Script objects use JavaScript JSON semantics with the depth bound from <see cref="EthereumJsonSerializer.JsonOptions"/>;
    /// host values, primitives included, use their host representation with the lower <see cref="MaxHostResultDepth"/> bound.
    /// ClearScript also exports root Number/String boxes as primitives, losing their custom coercion hooks and treating
    /// nonfinite Number boxes as primitive errors.
    /// The request's serializer is not reachable here, so
    /// its depth limit is applied when the bytes are written, see <see cref="RenderedJsonConverter"/>.
    /// A result nested too deep to render, or cyclic, fails the trace like an error the script throws.
    /// </remarks>
    private RenderedJson MaterializeResult(object? scriptResult)
    {
        // Rendering runs script getters; none starts after an interrupt was requested.
        _engine.ThrowIfInterrupted();
        NumberConversion previousConversion = ForcedNumberConversion.Value;
        ForcedNumberConversion.Value = NumberConversion.Raw;
        bool observedNullThrow = false;
        try
        {
            // Geth marshals primitive Goja values directly; only objects use JavaScript stringify semantics.
            if (scriptResult is null) return new RenderedJson("{}"u8.ToArray());
            if (scriptResult is double number && !double.IsFinite(number))
            {
                string value = double.IsNaN(number) ? "NaN" : number > 0 ? "+Inf" : "-Inf";
                InvalidDataException failure = new($"json: unsupported value: {value}");
                if (_captureErrors) throw new JavaScriptTraceFailure(failure);
                throw failure;
            }
            ReadOnlyMemory<byte> json = scriptResult is IJavaScriptObject
                ? Encoding.UTF8.GetBytes(_engine.StringifyResult(scriptResult, EthereumJsonSerializer.JsonOptions.MaxDepth, out observedNullThrow))
                : SerializeHostResult(scriptResult);
            if (_captureErrors)
            {
                _engine.ThrowIfInputFailed();
                CheckDeadline();
            }
            return new RenderedJson(json);
        }
        catch (JavaScriptResultDepthException exception)
        {
            _engine.ThrowIfInterrupted();
            throw new JavaScriptTraceFailure(exception);
        }
        catch (Exception exception) when (IsOwnDeadlineInterruption(exception))
        {
            _external.ThrowIfCancellationRequested();
            throw new GethTraceDeadlineException();
        }
        catch (Exception exception) when (!_captureErrors && JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow))
        {
            CheckDeadline();
            _engine.ThrowIfInterrupted();
            throw new InvalidDataException(exception.Message, exception);
        }
        catch (Exception exception) when (_captureErrors
            && (_engine.TryGetInputError(exception, out string? inputError, observedNullThrow)
                || JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow)))
        {
            CheckDeadline();
            _engine.ThrowIfInterrupted();
            throw new JavaScriptTraceFailure(exception, inputError ?? exception.Message);
        }
        finally
        {
            ForcedNumberConversion.Value = previousConversion;
        }
    }

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        _depth++;

        base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);

        bool isAnyCreate = callType.IsAnyCreate();
        if (_depth == 0)
        {
            _ctx.type = isAnyCreate ? "CREATE" : "CALL";
            _ctx.From = from;
            _ctx.To = to;
            _ctx.Input = input;
            _ctx.Value = value;
        }
        else
        {
            // Always track the parent frame contract so it can be restored on frame exit,
            // even when the tracer defines no enter/exit callbacks.
            _contracts ??= new Stack<(Log.Contract, bool)>();
            _contracts.Push((_log.contract, _isCreate));

            if (_functions.HasFlag(TracerFunctions.enter))
            {
                _frame.From = from;
                _frame.To = to;
                _frame.Input = input;
                _frame.Value = callType == ExecutionType.STATICCALL ? null : value;
                _frame.Gas = gas;
                _frame.Type = callType.FastToString();
                Invoke(TracerFunctions.enter);
                _frameGas ??= new Stack<ulong>();
                _frameGas.Push(gas);
            }
        }

        _isCreate = isAnyCreate;
        _log.contract = callType switch
        {
            ExecutionType.DELEGATECALL => new Log.Contract(_log.contract.Caller, from, value, input),
            // CALLCODE runs the callee's code in the caller's account.
            ExecutionType.CALLCODE => new Log.Contract(from, from, value, input),
            _ => new Log.Contract(from, to, value, isAnyCreate ? null : input)
        };
    }

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        CheckDeadline();
        _creationOutput = null;
        _log.refund = CurrentRefund;
        _log.pc = pc;
        _log.op = Log.Opcode.Of(opcode);
        _log.gas = gas;
        _log.depth = env.GetGethTraceDepth();
        _log.error = null;
        _log.gasCost = null;
        _failedBeforeExecution = false;
        _pendingPostStep = false;
        _pendingStep = opcode is Instruction.KECCAK256 or Instruction.RETURNDATACOPY or Instruction.RETURN or Instruction.REVERT
            or Instruction.MLOAD or Instruction.MSTORE or Instruction.MSTORE8 or Instruction.CALLDATACOPY or Instruction.CODECOPY
            or Instruction.BALANCE or Instruction.EXTCODESIZE or Instruction.EXTCODEHASH or Instruction.SLOAD or Instruction.SSTORE or Instruction.STATICCALL or Instruction.CALL or Instruction.CALLCODE or Instruction.DELEGATECALL
            or Instruction.EXP or Instruction.EXTCODECOPY or Instruction.MCOPY or Instruction.CREATE or Instruction.CREATE2
            or Instruction.LOG0 or Instruction.LOG1 or Instruction.LOG2 or Instruction.LOG3 or Instruction.LOG4 or Instruction.SELFDESTRUCT
            or Instruction.BLOCKHASH;
    }

    /// <inheritdoc/>
    public void ReportOperationStart(ulong gasCost, int stackHead, int stackInputs, int stackGrowth)
    {
        _log.gasCost = gasCost;
        if (stackHead < stackInputs)
            _log.error = $"stack underflow ({stackHead} <=> {stackInputs})";
        else if (stackGrowth > 0 && stackHead >= EvmStack.MaxStackSize - stackGrowth)
            _log.error = $"stack limit reached {stackHead} ({EvmStack.MaxStackSize - 1 - stackGrowth})";
        else if (_log.gas < gasCost)
            _log.error = "out of gas";
        _failedBeforeExecution = _log.error is not null;
    }

    /// <inheritdoc/>
    public void ReportOperationGasCost(ulong gasCost) => _log.gasCost = gasCost;

    /// <inheritdoc/>
    public void ReportOperationReady(ulong gasCost, string? error)
    {
        if (!_pendingStep)
            return;

        _log.gasCost = gasCost;
        _log.error = error ?? (_log.gas < gasCost ? "out of gas" : null);
        _failedBeforeExecution = _log.error is not null;
        if (!_failedBeforeExecution && _log.op?.Value == Instruction.RETURN && _isCreate
            && (_depth == 0 || _functions.HasFlag(TracerFunctions.exit)))
        {
            UInt256 length = _operationStack.PeekUInt256(1);
            UInt256 offset = _operationStack.PeekUInt256(0);
            if (length.IsZero)
                _creationOutput = [];
            else if (length.IsUint64 && length.u0 <= int.MaxValue && offset.IsUint64 && offset.u0 <= (ulong)int.MaxValue - length.u0)
            {
                // RETURN may grow or reuse pooled memory before its failed code deposit is reported.
                _creationOutput = _log.memory.MemoryTrace.CopyPaddedSlice((int)offset.u0, (int)length.u0);
            }
        }
        InvokeStep();
    }

    public override void ReportOperationRemainingGas(ulong gas)
    {
        // A step still pending failed before it could run; postStep follows the step that reports the error.
        if (_pendingStep)
        {
            _pendingPostStep = true;
            return;
        }

        _log.gasCost ??= _log.gas - gas;
        InvokePostStep();
    }

    public override void ReportOperationError(EvmExceptionType error)
    {
        base.ReportOperationError(error);
        // A transaction that runs no opcode, such as a top-level precompile call, faults no step; Geth reports it through ctx.error only.
        if (_log.op is null)
            return;
        if (error is EvmExceptionType.NotEnoughBalance or EvmExceptionType.CallDepthExceeded && _log.op?.Value is
            Instruction.CALL or Instruction.CALLCODE or Instruction.DELEGATECALL or Instruction.STATICCALL)
            return;
        if (_failedBeforeExecution)
            return;
        if (error == EvmExceptionType.BadInstruction)
        {
            _log.gasCost = 0;
            _log.error = $"invalid opcode: {_log.op?.toString()}";
        }
        else
        {
            _log.error = error.GetEvmExceptionDescription();
        }
        if (_pendingStep)
        {
            if (error != EvmExceptionType.BadInstruction)
            {
                InvokeStep();
                _failedBeforeExecution = true;
                return;
            }

            // Geth raises an invalid opcode while executing it, after a step that carries no error.
            string? executionError = _log.error;
            _log.error = null;
            InvokeStep();
            _log.error = executionError;
        }
        if (error == EvmExceptionType.AccessViolation && _log.op?.Value == Instruction.RETURNDATACOPY)
        {
            UInt256 sourceOffset = _operationStack.PeekUInt256(1);
            if (sourceOffset.IsUint64)
            {
                // Geth reuses the popped source-offset slot for the end offset before its bounds check.
                UInt256.AddOverflow(sourceOffset, _operationStack.PeekUInt256(2), out UInt256 endOffset);
                byte[] faultStack = _operationStack.ToRawBytes();
                endOffset.ToBigEndian(faultStack.AsSpan((_operationStack.Count - 2) * EvmStack.WordSize, EvmStack.WordSize));
                _log.stack.Items = new TraceStack(faultStack);
            }
        }
        Invoke(TracerFunctions.fault);
    }

    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        base.ReportActionEnd(gas, deploymentAddress, deployedCode);

        _ctx.To ??= deploymentAddress;
        InvokeExit(gas, deployedCode);
    }

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        base.ReportActionEnd(gas, output);
        InvokeExit(gas, output);
    }

    public override void ReportActionRevert(ulong gasLeft, ReadOnlyMemory<byte> output)
    {
        base.ReportActionRevert(gasLeft, output);
        if (_depth == 0 && !IsFrameTransaction) _rootReverted = true;
        InvokeExit(gasLeft, output, EvmExceptionType.Revert.GetEvmExceptionDescription());
    }

    /// <inheritdoc/>
    public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to,
        ReadOnlyMemory<byte> input, ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
        base.ReportActionError(error);
        InvokeExit(gasLeft, ReadOnlyMemory<byte>.Empty, error.GetEvmExceptionDescription());
    }

    public override void ReportActionError(EvmExceptionType evmExceptionType)
    {
        base.ReportActionError(evmExceptionType);
        string? error = _codeDepositError ?? evmExceptionType.GetEvmExceptionDescription();
        // A precompile can fail without running an opcode; its parent's last step is not its error.
        if (_log.depth == _depth + 1) error = _codeDepositError ?? _log.error ?? error;
        // The root's error stays for ctx.error, which MarkAsFailed sets.
        if (_depth > 0)
            _codeDepositError = null;
        InvokeExit(0, ReadOnlyMemory<byte>.Empty, error, ownedOutput: _creationOutput);
    }

    /// <inheritdoc/>
    public override void ReportCodeDepositError(string error) => _codeDepositError = error;

    /// <inheritdoc/>
    /// <remarks>
    /// Geth reports SELFDESTRUCT to <c>enter</c> and <c>exit</c> as a frame of its own. The frame is reported when the
    /// halted frame ends, since the opcode can still run out of gas after this call, and Geth reports no frame then.
    /// </remarks>
    public override void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        base.ReportSelfDestruct(address, balance, refundAddress);
        if (!_functions.HasFlag(TracerFunctions.enter))
            return;

        _frame.Type = nameof(Instruction.SELFDESTRUCT);
        _frame.From = address;
        _frame.To = refundAddress;
        _frame.Input = ReadOnlyMemory<byte>.Empty;
        _frame.Value = balance;
        _frame.Gas = 0;
        _pendingSelfDestruct = true;
    }

    private void InvokeSelfDestructFrame()
    {
        Invoke(TracerFunctions.enter);
        _result.GasUsed = 0;
        _result.Output = [];
        _result.Error = null;
        Invoke(TracerFunctions.exit);
    }

    private void InvokeExit(ulong gas, ReadOnlyMemory<byte> output, string? error = null, byte[]? ownedOutput = null)
    {
        if (_pendingSelfDestruct)
        {
            _pendingSelfDestruct = false;
            if (error is null)
                InvokeSelfDestructFrame();
        }

        if (_contracts?.TryPop(out (Log.Contract Contract, bool IsCreate) parent) == true)
        {
            _log.contract = parent.Contract;
            _isCreate = parent.IsCreate;
        }

        if (_functions.HasFlag(TracerFunctions.exit) && _frameGas?.Count > 0)
        {
            _result.GasUsed = _frameGas.Pop() - gas;
            _result.Output = ownedOutput ?? output.ToArray();
            _result.Error = error;
            Invoke(TracerFunctions.exit);
        }

        if (_depth > 0) _creationOutput = null;
        _depth--;
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        base.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
        _ctx.gasUsed = gasSpent.SpentGas;
        _ctx.Output = _creationOutput ?? output.AsSpan().ToArray();
        _creationOutput = null;
        // A failed code deposit and the halting step carry Geth's detailed text; a precompile call has neither.
        _ctx.error = _rootReverted ? EvmExceptionType.Revert.GetEvmExceptionDescription()
            : output.Length == 0 && error is not null && ErrorDescriptionsBySubstateError.TryGetValue(error, out string? description) ? _codeDepositError ?? _log.error ?? description : error;
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        base.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        _ctx.gasUsed = gasSpent.SpentGas;
        _ctx.Output = output.AsSpan().ToArray();
    }

    public override void SetOperationMemory(TraceMemory memoryTrace)
    {
        base.SetOperationMemory(memoryTrace);
        _log.memory.MemoryTrace = memoryTrace;
    }

    public override void SetOperationStack(TraceStack stack)
    {
        base.SetOperationStack(stack);
        _operationStack = stack;
        _log.stack.Items = stack;
        _log.stack.Salt = _log.op?.Value is Instruction.CREATE2 or Instruction.TCREATE && stack.Count > Log.Stack.SaltIndex
            ? stack.PeekUInt256(Log.Stack.SaltIndex)
            : null;

        if (!_pendingStep || _failedBeforeExecution)
            InvokeStep();
    }

    private void InvokeStep()
    {
        _pendingStep = false;
        if (_functions.HasFlag(TracerFunctions.step))
        {
            Invoke(TracerFunctions.step);
        }

        if (_pendingPostStep)
        {
            _pendingPostStep = false;
            InvokePostStep();
        }
    }

    private void InvokePostStep()
    {
        if (_functions.HasFlag(TracerFunctions.postStep))
        {
            Invoke(TracerFunctions.postStep);
        }
    }

    /// <inheritdoc/>
    public override void ReportStorageRefund(long refund) => _log.refund = CurrentRefund + refund;

    public override void ReportRefund(long refund)
    {
        base.ReportRefund(refund);
        _log.refund = CurrentRefund;
    }

    private TracerFunctions CaptureFunctions(object tracer)
    {
        TracerFunctions functions = Capture(TracerFunctions.result, required: true) | Capture(TracerFunctions.fault, required: true);
        functions |= Capture(TracerFunctions.step) | Capture(TracerFunctions.enter) | Capture(TracerFunctions.exit);
        if (functions.HasFlag(TracerFunctions.enter) != functions.HasFlag(TracerFunctions.exit))
        {
            const string message = "trace object must expose either both or none of enter() and exit()";
            if (_captureErrors) throw new ArgumentException(message);
            throw new InvalidDataException(message);
        }

        return functions | Capture(TracerFunctions.postStep) | Capture(TracerFunctions.setup);

        TracerFunctions Capture(TracerFunctions function, bool required = false)
        {
            string name = FastEnum.GetName(function) ?? function.ToString();
            if (tracer is ScriptObject script && script.GetProperty(name) is ScriptObject callback
                && callback is IJavaScriptObject { Kind: JavaScriptObjectKind.Function })
            {
                _callbacks.Add(function, callback);
                return function;
            }
            if (required)
            {
                if (_captureErrors) throw new ArgumentException($"trace object must expose a function {name}()");
                throw new InvalidDataException($"trace object must expose a function {name}()");
            }
            return TracerFunctions.none;
        }
    }

    private void DisposeCallbacks()
    {
        foreach (ScriptObject callback in _callbacks.Values) callback.Dispose();
        _callbacks.Clear();
    }

    public override void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            base.Dispose();
            _ctsRegistration.Dispose();
            if (_ownsDeadline) _deadline?.Dispose();
        }
        finally
        {
            try
            {
                DisposeCallbacks();
                ((object)_tracer as IDisposable)?.Dispose();
            }
            finally
            {
                _engine.Dispose();
            }
        }
    }

    private void CheckDeadline()
    {
        _external.ThrowIfCancellationRequested();
        bool recordedErrorWins = !_enforceExecutionDeadline && _traceError is not null;
        if (!recordedErrorWins && _deadline?.Expired == true) throw new GethTraceDeadlineException();
    }

    private bool IsOwnDeadlineInterruption(Exception exception) =>
        _deadline?.Expired == true && JavaScriptTraceFailure.IsInterruption(exception);

    private object? Invoke(TracerFunctions function, string? config = null)
    {
        CheckDeadline();
        // A failed JS hook must not abort canonical execution or corrupt later transactions' prestate.
        if (_traceError is not null) return null;
        Engine.CurrentEngine = _engine;
        bool observedNullThrow = false;
        try
        {
            // No hook starts after an interrupt was requested; the catches below give each source its own answer.
            _engine.ThrowIfInterrupted();
            (object? First, object? Second, bool HasSecond) arguments = function switch
            {
                TracerFunctions.setup => (config, null, false),
                TracerFunctions.result => (_ctx, _db, true),
                TracerFunctions.enter => (_frame, null, false),
                TracerFunctions.exit => (_result, null, false),
                TracerFunctions.step or TracerFunctions.postStep or TracerFunctions.fault => (_log, _db, true),
                _ => throw new ArgumentOutOfRangeException(nameof(function))
            };
            object? value = _engine.InvokeCapturingNull((object)_tracer, _callbacks[function], arguments.First, arguments.Second, arguments.HasSecond, out observedNullThrow);
            if (_captureErrors)
            {
                _engine.ThrowIfInputFailed();
                CheckDeadline();
            }
            return value;
        }
        catch (Exception exception) when (_external.IsCancellationRequested && JavaScriptTraceFailure.IsInterruption(exception))
        {
            throw new OperationCanceledException(_external);
        }
        catch (Exception exception) when (IsOwnDeadlineInterruption(exception))
        {
            _external.ThrowIfCancellationRequested();
            throw new GethTraceDeadlineException();
        }
        catch (Exception exception) when (!_captureErrors && JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow))
        {
            string message = function == TracerFunctions.setup ? exception.Message
                : $"{exception.Message} in server-side tracer function '{function}'";
            throw new InvalidDataException(message, exception);
        }
        catch (Exception exception) when (_captureErrors
            && (_engine.TryGetInputError(exception, out string? inputError, observedNullThrow)
                || JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow)))
        {
            CheckDeadline();
            _engine.ThrowIfInterrupted();
            if (function == TracerFunctions.setup)
                throw new JavaScriptTraceFailure(exception, inputError ?? exception.Message);
            _traceError = inputError ?? exception.Message;
            return null;
        }
    }

    // ReSharper disable InconsistentNaming
    [Flags]
    private enum TracerFunctions : byte
    {
        none = 0,
        fault = 1,
        result = 2,
        enter = 4,
        exit = 8,
        step = 16,
        postStep = 32,
        setup = 64
    }

    private sealed record HostResultOptionsCopy(JsonSerializerOptions Source, JsonSerializerOptions Options);
}
