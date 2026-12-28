// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using FastEnumUtility;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

internal sealed class JavaScriptTracerScript : IDisposable
{
    // Names match the JavaScript tracer API.
    [Flags]
    internal enum Function : byte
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

    // The serializer writes host objects and arrays with nested calls, so a host result nests far less than a script result.
    private const int MaxHostResultDepth = 256;

    private static HostResultOptionsCopy? _hostResultOptions;

    private readonly Engine _engine;
    private readonly object _tracer;
    private readonly Dictionary<Function, ScriptObject> _callbacks = [];

    internal Function Functions { get; }

    public JavaScriptTracerScript(Engine engine, string source, bool captureErrors)
    {
        _engine = engine;
        Engine.CurrentEngine = engine;
        engine.PrepareNullThrowCapture();
        _tracer = engine.CreateTracer(source);
        try
        {
            Functions = Capture(Function.result, required: true) | Capture(Function.fault, required: true) |
                Capture(Function.step) | Capture(Function.enter) | Capture(Function.exit);
            if (Functions.HasFlag(Function.enter) != Functions.HasFlag(Function.exit))
            {
                const string message = "trace object must expose either both or none of enter() and exit()";
                if (captureErrors) throw new ArgumentException(message);
                throw new InvalidDataException(message);
            }
            Functions |= Capture(Function.postStep) | Capture(Function.setup);
        }
        catch
        {
            Dispose();
            throw;
        }

        Function Capture(Function function, bool required = false)
        {
            string name = FastEnum.GetName(function) ?? function.ToString();
            if (_tracer is ScriptObject script && script.GetProperty(name) is ScriptObject callback
                && callback is IJavaScriptObject { Kind: JavaScriptObjectKind.Function })
            {
                _callbacks.Add(function, callback);
                return function;
            }
            if (required)
            {
                if (captureErrors) throw new ArgumentException($"trace object must expose a function {name}()");
                throw new InvalidDataException($"trace object must expose a function {name}()");
            }
            return Function.none;
        }
    }

    public object? Invoke(Function function, object? first, object? second, bool hasSecond, out bool observedNullThrow)
    {
        Engine.CurrentEngine = _engine;
        _engine.ThrowIfInterrupted();
        return _engine.InvokeCapturingNull(_tracer, _callbacks[function], first, second, hasSecond, out observedNullThrow);
    }

    /// <summary>Renders a script result to UTF-8 JSON within the result budget.</summary>
    /// <remarks>
    /// Script objects use JavaScript JSON semantics with the depth bound from <see cref="EthereumJsonSerializer.JsonOptions"/>;
    /// host values, primitives included, use their host representation, as Geth marshals primitive values directly,
    /// with the lower <see cref="MaxHostResultDepth"/> bound.
    /// </remarks>
    public byte[] Render(object? value, out bool observedNullThrow, TraceDataBudget? budget = null, int limit = int.MaxValue,
        CancellationToken external = default, GethTraceDeadline? deadline = null)
    {
        observedNullThrow = false;
        // Rendering runs script getters; none starts after an interrupt was requested.
        _engine.ThrowIfInterrupted();
        if (value is double number && !double.IsFinite(number))
        {
            string text = double.IsNaN(number) ? "NaN" : number > 0 ? "+Inf" : "-Inf";
            throw new JavaScriptTraceFailure(new InvalidDataException($"json: unsupported value: {text}"));
        }

        NumberConversion previousConversion = ForcedNumberConversion.Value;
        ForcedNumberConversion.Value = NumberConversion.Raw;
        using ResultBuffer buffer = new(_engine, budget, limit, external, deadline);
        try
        {
            JsonSerializerOptions options = EthereumJsonSerializer.JsonOptions;
            if (value is null)
            {
                buffer.Write("{}"u8);
            }
            else if (value is IJavaScriptObject)
            {
                _engine.StringifyResult(value, options.MaxDepth, buffer, out observedNullThrow);
            }
            else
            {
                JsonSerializerOptions hostOptions = GetHostResultOptions();
                using Utf8JsonWriter writer = new(buffer, new JsonWriterOptions
                {
                    Encoder = hostOptions.Encoder,
                    Indented = hostOptions.WriteIndented,
                    MaxDepth = MaxHostResultDepth
                });
                try
                {
                    TypeInfoJsonSerializer.Serialize(writer, value, hostOptions);
                    writer.Flush();
                }
                catch (JsonException exception) when (exception is not JavaScriptResultDepthException && writer.CurrentDepth >= MaxHostResultDepth)
                {
                    writer.Reset();
                    throw new JavaScriptResultDepthException(MaxHostResultDepth);
                }
                catch
                {
                    writer.Reset();
                    throw;
                }
            }
            return buffer.ToArray();
        }
        catch (JavaScriptResultDepthException exception)
        {
            buffer.Refund();
            _engine.ThrowIfInterrupted();
            throw new JavaScriptTraceFailure(exception);
        }
        catch
        {
            buffer.Refund();
            throw;
        }
        finally
        {
            ForcedNumberConversion.Value = previousConversion;
        }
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

    private sealed record HostResultOptionsCopy(JsonSerializerOptions Source, JsonSerializerOptions Options);

    private sealed class ResultBuffer(Engine engine, TraceDataBudget? budget, int limit, CancellationToken external, GethTraceDeadline? deadline) : IBufferWriter<byte>, IDisposable
    {
        // Escaped UTF-16 strings can reserve up to six bytes per input code unit.
        private const int MaxStringReservation = 6;
        private const int WriterReserve = 4096;
        private const int MaxPooledCapacity = 64 * 1024;
        private byte[] _buffer = [];
        private bool _pooled;
        private int _written;

        public void Advance(int count)
        {
            CheckCancellation();
            if (count > limit - _written) throw new TraceDataLimitExceededException(limit);
            if (budget is not null && !budget.TryAdd(count))
                throw budget.CreateLimitException();
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            CheckCancellation();
            long remaining = Math.Min(limit - _written, budget?.Remaining ?? Array.MaxLength);
            long capacityLimit = Math.Min(Array.MaxLength,
                _written + Math.Min(remaining, Array.MaxLength) * MaxStringReservation + WriterReserve);
            long requiredCapacity = (long)_written + Math.Max(1, sizeHint);
            if (requiredCapacity > capacityLimit)
                throw budget?.CreateLimitException() ?? new TraceDataLimitExceededException(limit);

            if (requiredCapacity > _buffer.Length)
            {
                int capacity = (int)Math.Min(capacityLimit, Math.Max(requiredCapacity, 2L * _buffer.Length));
                bool pooled = capacity <= MaxPooledCapacity;
                byte[] buffer = pooled ? ArrayPool<byte>.Shared.Rent(capacity) : GC.AllocateUninitializedArray<byte>(capacity);
                _buffer.AsSpan(0, _written).CopyTo(buffer);
                if (_pooled) ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = buffer;
                _pooled = pooled;
            }

            return _buffer.AsMemory(_written, (int)Math.Min(_buffer.Length, capacityLimit) - _written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public byte[] ToArray()
        {
            CheckCancellation();
            return !_pooled && _written == _buffer.Length ? _buffer : _buffer.AsSpan(0, _written).ToArray();
        }

        public void Refund() => budget?.Release(_written);

        public void Dispose()
        {
            if (_pooled) ArrayPool<byte>.Shared.Return(_buffer);
            _pooled = false;
        }

        private void CheckCancellation()
        {
            external.ThrowIfCancellationRequested();
            if (deadline?.Expired == true) throw new GethTraceDeadlineException();
            engine.ThrowIfInterrupted();
        }
    }

    public void Dispose()
    {
        foreach (ScriptObject callback in _callbacks.Values) callback.Dispose();
        _callbacks.Clear();
        (_tracer as IDisposable)?.Dispose();
    }
}
