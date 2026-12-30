// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Serialization.Json;
#pragma warning disable CS0162 // Unreachable code detected

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

// ClearScript can return this instance as the target of a host helper delegate.
[NoDefaultScriptAccess]
public partial class Engine : IDisposable
{
    private const bool IsDebugging = false;

    internal const int DefaultMaxCollectionLength = 1 << 20;
    internal const int DefaultMaxJsonParseLength = 1 << 25;

    /// <summary>
    /// How often an external interrupt is sent again: V8 drops an interrupt that arrives while no script runs, so a
    /// script entered just after it would otherwise run on.
    /// </summary>
    private static readonly TimeSpan InterruptRedeliveryPeriod = TimeSpan.FromMilliseconds(10);
    private V8ScriptEngine V8Engine { get; }

    private readonly Func<Address, bool> _isPrecompile;
    private readonly TracerRuntime _runtime;
    private readonly bool _ownsRuntime;

    private ScriptObject? _nullThrowInvoker;
    private ScriptObject? _resultStringifier;
    private NullThrowObserver? _availableNullThrowObserver;
    private ScriptObject _bigInteger;
    private ScriptObject _createUint8Array;
    private ScriptObject _toUint8Array;
    private int _disposed;
    private int _externalInterruptRequested;
    private readonly Lock _interruptGate = new();
    private Timer? _interruptRedelivery;
    private JavaScriptInputException? _inputError;

    [ThreadStatic] private static Engine? _currentEngine;

    public static Engine? CurrentEngine
    {
        get => _currentEngine;
        set => _currentEngine = value;
    }

    /// <summary>
    /// Creates an engine in a runtime of its own, released together with the engine.
    /// </summary>
    public Engine(IReleaseSpec spec) : this(spec.IsPrecompile, new TracerRuntime(), ownsRuntime: true, DefaultMaxCollectionLength, DefaultMaxJsonParseLength)
    {
    }

    /// <summary>
    /// Creates an engine in its block tracer's runtime, which outlives the engine and is released by its owner.
    /// </summary>
    /// <param name="spec">The release spec of the traced block.</param>
    /// <param name="runtime">The runtime that holds the engine.</param>
    /// <param name="maxCollectionLength">The most elements a guarded built-in may handle in one call.</param>
    /// <param name="maxJsonParseLength">The most characters <c>JSON.parse</c> accepts.</param>
    internal Engine(IReleaseSpec spec, TracerRuntime runtime,
        int maxCollectionLength = DefaultMaxCollectionLength, int maxJsonParseLength = DefaultMaxJsonParseLength)
        : this(spec.IsPrecompile, runtime, ownsRuntime: false, maxCollectionLength, maxJsonParseLength)
    {
    }

    internal Engine(Func<Address, bool> isPrecompile, TracerRuntime runtime,
        int maxCollectionLength = DefaultMaxCollectionLength, int maxJsonParseLength = DefaultMaxJsonParseLength)
        : this(isPrecompile, runtime, ownsRuntime: false, maxCollectionLength, maxJsonParseLength)
    {
    }

    private Engine(Func<Address, bool> isPrecompile, TracerRuntime runtime, bool ownsRuntime, int maxCollectionLength, int maxJsonParseLength)
    {
        _isPrecompile = isPrecompile;
        _runtime = runtime;
        _ownsRuntime = ownsRuntime;

        V8ScriptEngine? scriptEngine = null;
        try
        {
            scriptEngine = runtime.CreateScriptEngine(IsDebugging
                ? V8ScriptEngineFlags.AwaitDebuggerAndPauseOnStart | V8ScriptEngineFlags.EnableDebugging
                : V8ScriptEngineFlags.None);
            // An interrupt that lands in script a host helper re-entered must end the whole script, not surface as an
            // error the tracer can catch and loop on.
            scriptEngine.EnableRuntimeInterruptPropagation = true;
            V8Engine = scriptEngine;
            Initialize(maxCollectionLength, maxJsonParseLength);
        }
        catch
        {
            // Creating the script engine and initializing it both run script, which fails while a heap-limit
            // violation is pending in the runtime. Release what was created so nothing leaks.
            DisposeScriptEngine(scriptEngine);
            throw;
        }

        Interlocked.CompareExchange(ref _currentEngine, this, null);
    }

    /// <summary>
    /// Registers the host functions and evaluates the built-in scripts into the script engine.
    /// </summary>
    [MemberNotNull(nameof(_bigInteger), nameof(_createUint8Array), nameof(_toUint8Array))]
    private void Initialize(int maxCollectionLength, int maxJsonParseLength)
    {
        Func<object, ITypedArray<byte>> toWord = ToWord;
        Func<object?, string> toHex = ToHex;
        Func<object, ITypedArray<byte>> toAddress = ToAddress;
        Func<object, bool> isPrecompiled = IsPrecompiled;
        Func<object, long, long, ITypedArray<byte>> slice = Slice;
        Func<object, ulong, ITypedArray<byte>> toContract = ToContract;
        Func<object, string, object, ITypedArray<byte>> toContract2 = ToContract2;

        V8Engine.AddHostObject(nameof(toWord), toWord);
        V8Engine.AddHostObject(nameof(toHex), toHex);
        V8Engine.AddHostObject(nameof(toAddress), toAddress);
        V8Engine.AddHostObject(nameof(isPrecompiled), isPrecompiled);
        V8Engine.AddHostObject(nameof(slice), slice);
        V8Engine.AddHostObject(nameof(toContract), toContract);
        V8Engine.AddHostObject(nameof(toContract2), toContract2);

        V8Engine.Execute("delete globalThis.WebAssembly;");
        _bigInteger = (ScriptObject)V8Engine.Evaluate(_runtime.BigInteger);
        _createUint8Array = (ScriptObject)V8Engine.Evaluate(_runtime.CreateUint8Array);
        _toUint8Array = (ScriptObject)V8Engine.Evaluate(_runtime.ToUint8Array);
        using ScriptObject install = (ScriptObject)V8Engine.Evaluate(_runtime.CollectionLimits);
        install.Invoke(false, maxCollectionLength, maxJsonParseLength);
        // The stringifier captures built-ins such as Object.keys, so it must see the guarded ones.
        _resultStringifier = (ScriptObject)V8Engine.Evaluate(_runtime.StringifyResult);
    }

    /// <summary>
    /// Converts input to 32 byte word
    /// </summary>
    private ITypedArray<byte> ToWord(object bytes) => bytes.ToWord().ToTypedScriptArray();

    /// <summary>
    /// Converts input to hex string
    /// </summary>
    private string ToHex(object? bytes) => bytes is null ? "0x" : bytes.ToBytes().ToHexString(withZeroX: true);

    /// <summary>
    /// Converts input to 20 byte Address byte representation
    /// </summary>
    private ITypedArray<byte> ToAddress(object address) => address.ToAddress().Bytes.ToTypedScriptArray();

    /// <summary>
    /// Checks if contract at given address is a precompile
    /// </summary>
    private bool IsPrecompiled(object address) => _isPrecompile(address.ToAddress());

    /// <summary>
    /// Returns a slice of input
    /// </summary>
    private ITypedArray<byte> Slice(object input, long start, long end)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] bytes = input.ToBytes();

        return start < 0 || end < start || end > bytes.Length
            ? throw new ArgumentOutOfRangeException(nameof(start), $"tracer accessed out of bound memory: available {bytes.Length}, offset {start}, size {end - start}")
            : bytes.Slice((int)start, (int)(end - start)).ToTypedScriptArray();
    }

    /// <summary>
    /// Creates a contract address from sender and nonce (used for CREATE instruction)
    /// </summary>
    private ITypedArray<byte> ToContract(object from, ulong nonce) => ContractAddress.From(from.ToAddress(), nonce).Bytes.ToTypedScriptArray();

    /// <summary>
    /// Creates a contract address from sender, salt and initcode (used for CREATE2 instruction)
    /// </summary>
    private ITypedArray<byte> ToContract2(object from, string salt, object initcode) =>
        ContractAddress.From(from.ToAddress(), Bytes.FromHexString(salt, EvmStack.WordSize), initcode.ToBytes()).Bytes.ToTypedScriptArray();

    /// <summary>
    /// Stops the running script, and any script the engine runs later. Called from a timer thread, so the engine
    /// may be disposed between the check and the call.
    /// </summary>
    /// <remarks>
    /// V8 ignores an interrupt that arrives while no script runs, so the interrupt is sent again every
    /// <see cref="InterruptRedeliveryPeriod"/> until the engine is disposed. V8 interrupts the whole runtime, so until an
    /// interrupted engine is disposed any other engine on the same <c>TracerRuntime</c> would be stopped too; callers keep
    /// one live engine per runtime at a time.
    /// </remarks>
    public void Interrupt()
    {
        if (Interlocked.Exchange(ref _externalInterruptRequested, 1) == 0)
        {
            lock (_interruptGate)
            {
                if (Volatile.Read(ref _disposed) == 0)
                    _interruptRedelivery = new Timer(static engine => ((Engine)engine!).DeliverInterrupt(), this,
                        InterruptRedeliveryPeriod, InterruptRedeliveryPeriod);
            }
        }

        DeliverInterrupt();
    }

    private void DeliverInterrupt()
    {
        // The gate keeps a delivery from overlapping disposal, which stops the redelivery under the same gate.
        lock (_interruptGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                V8Engine.Interrupt();
            }
            catch (ObjectDisposedException)
            {
                // The timeout fired after the tracing thread released the engine: there is no script left to stop,
                // and the timer thread has no caller to report to.
            }
        }
    }

    /// <summary>
    /// Releases the engine. Must run on the thread that created it: <see cref="CurrentEngine"/> is thread-local,
    /// and disposing elsewhere would leave the creating thread pointing at a disposed engine until its block
    /// trace ends.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.CompareExchange(ref _currentEngine, null, this);
        lock (_interruptGate)
        {
            _interruptRedelivery?.Dispose();
            _interruptRedelivery = null;
        }

        DisposeScriptEngine(V8Engine);
    }

    private void DisposeScriptEngine(V8ScriptEngine? scriptEngine)
    {
        try
        {
            try
            {
                _resultStringifier?.Dispose();
                _nullThrowInvoker?.Dispose();
                _toUint8Array?.Dispose();
                _createUint8Array?.Dispose();
                _bigInteger?.Dispose();
            }
            finally
            {
                scriptEngine?.Dispose();
            }
        }
        finally
        {
            if (_ownsRuntime)
            {
                _runtime.Dispose();
            }
        }
    }

    /// <summary>
    /// Creates a JavaScript V8Engine typed byte array
    /// </summary>
    public ITypedArray<byte> CreateUint8Array(ReadOnlySpan<byte> buffer)
    {
        ITypedArray<byte> array = (ITypedArray<byte>)_createUint8Array.Invoke(false, buffer.Length);
        if (buffer.Length > 0)
        {
            array.WriteBytes(buffer, 0, (ulong)buffer.Length, 0);
        }

        return array;
    }

    /// <summary>
    /// Converts the elements of a script array to bytes the way assigning them to a <c>Uint8Array</c> does.
    /// </summary>
    /// <remarks>
    /// As goja's <c>toUint8</c> in Geth, each element goes through JavaScript numeric coercion (so <c>'0x10'</c> and
    /// objects with <c>valueOf</c> count), is truncated and wraps into a byte, and NaN and infinities become 0.
    /// </remarks>
    internal byte[] ToBytes(ScriptObject values)
    {
        using ITypedArray<byte> array = (ITypedArray<byte>)_toUint8Array.Invoke(false, values);
        return array.Length == 0 ? [] : array.ToArray();
    }

    /// <summary>
    /// Creates a JavaScript BigInteger object
    /// </summary>
    public IJavaScriptObject CreateBigInteger(BigInteger value) => (IJavaScriptObject)_bigInteger.Invoke(false, value);

    /// <summary>
    /// Creates a JavaScript tracer object from JavaScript code or name
    /// </summary>
    public dynamic CreateTracer(string tracer)
    {
        try
        {
            return V8Engine.Evaluate(_runtime.GetTracerScript(tracer));
        }
        catch (ScriptEngineException ex) when (IdentifierRegex().IsMatch(tracer.Trim())
            && ex.Message == $"ReferenceError: {tracer.Trim()} is not defined")
        {
            // Pack adds a leading '(', so the selector starts in column 2.
            int line = 1, column = 2;
            foreach (char character in tracer.AsSpan(0, tracer.Length - tracer.TrimStart().Length))
            {
                if (character == '\n')
                {
                    line++;
                    column = 1;
                }
                else column++;
            }
            throw new InvalidDataException($"{ex.Message} at <eval>:{line}:{column}(0)", ex);
        }
        catch (ScriptEngineException ex) when (JavaScriptTraceFailure.IsRecoverable(ex))
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    [GeneratedRegex(@"\A[A-Za-z_$][A-Za-z0-9_$]*\z")]
    private static partial Regex IdentifierRegex();

    /// <summary>Writes <paramref name="value"/> as JavaScript JSON to <paramref name="output"/> in bounded chunks.</summary>
    /// <remarks>
    /// The text is streamed while it is built, so a writer that caps its size stops rendering at the cap instead of
    /// after the whole text exists. A failure of the writer is rethrown as is.
    /// </remarks>
    internal void StringifyResult(object value, int maxDepth, IBufferWriter<byte> output, out bool observedNullThrow)
    {
        observedNullThrow = false;
        ThrowIfInterrupted();
        bool exceededDepth = false;
        Exception? sinkFailure = null;
        // The helper passes each chunk of text, or null when the depth limit is exceeded.
        Action<string?> sink = chunk =>
        {
            if (chunk is null)
            {
                exceededDepth = true;
                return;
            }
            try
            {
                Encoding.UTF8.GetBytes(chunk.AsSpan(), output);
            }
            catch (Exception exception)
            {
                sinkFailure = exception;
                throw;
            }
        };
        try
        {
            InvokeCapturingNull(Undefined.Value, _resultStringifier!, value, maxDepth, true, out observedNullThrow, sink, true);
        }
        catch (Exception) when (sinkFailure is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
        catch (ScriptEngineException exception) when (exceededDepth && JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow))
        {
            throw new JavaScriptResultDepthException(maxDepth);
        }
    }

    // Capture the intrinsic before user code runs; strict frames hide the per-call marker from caller introspection.
    internal void PrepareNullThrowCapture() => _nullThrowInvoker ??= (ScriptObject)V8Engine.Evaluate("""
        (function () {
            'use strict';
            const apply = Reflect.apply;
            return function (receiver, callback, markNull, first, second, hasSecond, third, hasThird) {
                try {
                    return apply(callback, receiver, hasThird ? [first, second, third] : hasSecond ? [first, second] : [first]);
                } catch (error) {
                    if (error === null) markNull();
                    throw error;
                }
            };
        })()
        """);

    internal object? InvokeCapturingNull(object receiver, ScriptObject callback, object? first, object? second, bool hasSecond,
        out bool observedNullThrow, object? third = null, bool hasThird = false)
    {
        observedNullThrow = false;
        NullThrowObserver observer = Interlocked.Exchange(ref _availableNullThrowObserver, null) ?? new();
        try
        {
            return _nullThrowInvoker!.Invoke(false, receiver, callback, observer.MarkNull, first, second, hasSecond, third, hasThird);
        }
        catch
        {
            // Publish before rethrow: the caller's exception filter runs before this frame's finally blocks.
            observedNullThrow = observer.CaughtNull;
            throw;
        }
        finally
        {
            observer.CaughtNull = false;
            Interlocked.CompareExchange(ref _availableNullThrowObserver, observer, null);
        }
    }

    /// <remarks>
    /// Callers must return without accessing the invalid input; V8 may deliver the interruption at a later safepoint.
    /// </remarks>
    internal JavaScriptInputException AbortInput(string message)
    {
        _inputError ??= new JavaScriptInputException(message);
        V8Engine.Interrupt();
        return _inputError;
    }

    internal void ThrowIfInputFailed()
    {
        ThrowIfInterrupted();
        if (_inputError is { } error) throw error;
    }

    internal void ThrowIfInterrupted()
    {
        if (Volatile.Read(ref _externalInterruptRequested) != 0)
            throw new ScriptInterruptedException("Script execution interrupted");
    }

    internal bool TryGetInputError(Exception exception, out string? message, bool observedNullThrow = false)
    {
        message = null;
        // V8 uses the same interruption exception for input aborts and external requests; external requests take precedence.
        if (_inputError is null || Volatile.Read(ref _externalInterruptRequested) != 0
            || (!JavaScriptTraceFailure.IsInputFailure(exception, _inputError)
                && !JavaScriptTraceFailure.IsRecoverable(exception, observedNullThrow))) return false;
        message = _inputError.Message;
        return true;
    }

    private sealed class NullThrowObserver
    {
        public bool CaughtNull;
        public Action MarkNull { get; }

        public NullThrowObserver() => MarkNull = () => CaughtNull = true;
    }
}
