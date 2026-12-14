// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.FourByte;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Noop;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Preimage;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.StateGas;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

[NonParallelizable]
public class GethLikeNativeTracerFactoryTests
{
    private readonly Block _block = Build.A.Block.TestObject;
    private readonly Transaction _tx = Build.A.Transaction.TestObject;
    private readonly string _disposeTrackingTracerName = $"{nameof(GethLikeNativeTracerFactoryTests)}-{Guid.NewGuid():N}";
    private DisposeTrackingTracer _createdTracer = null!;

    [OneTimeSetUp]
    public void RegisterDisposeTrackingTracer() => GethLikeNativeTracerFactory.RegisterTracer(
        _disposeTrackingTracerName, (options, _, _, _) => _createdTracer = new DisposeTrackingTracer(options));

    [TestCase("bad", true)]
    [TestCase("5s", false)]
    public void CreateTracer_DisposesOnlyWhenTimeoutValidationFails(string timeout, bool invalid)
    {
        GethTraceOptions options = new() { Tracer = _disposeTrackingTracerName, ParsedTimeout = CustomTimeDurationConverter.Parse(timeout) };
        _createdTracer = null!;

        if (invalid)
        {
            Assert.Throws<TraceDurationFormatException>(() => GethLikeNativeTracerFactory.CreateTracer(
                options, _block, _tx, null!, Substitute.For<IReleaseSpec>()));
            Assert.That(_createdTracer, Is.Not.Null, "tracer construction must precede timeout validation");
        }
        else
        {
            using GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
                options, _block, _tx, null!, Substitute.For<IReleaseSpec>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer, Is.SameAs(_createdTracer));
                Assert.That(_createdTracer.DisposeCalls, Is.Zero);
            }
        }

        Assert.That(_createdTracer.DisposeCalls, Is.EqualTo(1));
    }

    [TestCase("callTracer", """{"onlyTopCall":"abc"}""", "json: cannot unmarshal string into Go struct field callTracerConfig.onlyTopCall of type bool")]
    [TestCase("callTracer", """{"OnlyTopCall":"abc"}""", "json: cannot unmarshal string into Go struct field callTracerConfig.onlyTopCall of type bool")]
    [TestCase("prestateTracer", """{"diffMode":false,"DIFFMODE":0}""", "json: cannot unmarshal number into Go struct field PrestateTracerConfig.diffMode of type bool")]
    [TestCase("callTracer", """{"withLog":1}""", "json: cannot unmarshal number into Go struct field callTracerConfig.withLog of type bool")]
    [TestCase("prestateTracer", """{"diffMode":{}}""", "json: cannot unmarshal object into Go struct field PrestateTracerConfig.diffMode of type bool")]
    [TestCase("prestateTracer", """{"disableStorage":[]}""", "json: cannot unmarshal array into Go struct field PrestateTracerConfig.disableStorage of type bool")]
    [TestCase("callTracer", "\"x\"", "json: cannot unmarshal string into Go value of type native.callTracerConfig")]
    [TestCase("prestateTracer", "[]", "json: cannot unmarshal array into Go value of type native.PrestateTracerConfig")]
    [TestCase("prestateTracer", "1", "json: cannot unmarshal number into Go value of type native.PrestateTracerConfig")]
    public void ValidateTracerConfig_ReportsGoUnmarshalError(string tracer, string config, string message)
    {
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(config);
        GethTraceOptions options = new() { Tracer = tracer, TracerConfig = document.RootElement };

        Assert.That(() => GethLikeNativeTracerFactory.ValidateTracerConfig(options),
            Throws.TypeOf<NativeTracerConfigException>().With.Message.EqualTo(message));
    }

    private sealed class DisposeTrackingTracer(GethTraceOptions options) : GethLikeNativeTxTracer(options)
    {
        public int DisposeCalls { get; private set; }
        public override void Dispose() => DisposeCalls++;
    }

    [TestCase(Native4ByteTracer.FourByteTracer, typeof(Native4ByteTracer))]
    [TestCase(NativeNoopTracer.NoopTracer, typeof(NativeNoopTracer))]
    [TestCase(NativeKeccakPreimageTracer.KeccakPreimageTracer, typeof(NativeKeccakPreimageTracer))]
    [TestCase(NativeStateGasTracer.StateGasTracer, typeof(NativeStateGasTracer))]
    public void CreateTracer_NativeTracerExists(string tracerName, Type expectedTracer)
    {
        GethTraceOptions options = new() { Tracer = tracerName };

        GethLikeNativeTxTracer nativeTracer = GethLikeNativeTracerFactory.CreateTracer(options, _block, _tx, null!, Substitute.For<IReleaseSpec>());

        Assert.That(nativeTracer, Is.InstanceOf(expectedTracer));
    }

    [Test]
    public void Preimage_tracer_filters_only_keccak_and_preserves_transaction_hash()
    {
        using NativeKeccakPreimageTracer tracer = new(_tx, new GethTraceOptions());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IInstructionTracingFilter)tracer).InstructionMask, Is.EqualTo(UInt256.One << (int)Instruction.KECCAK256));
            Assert.That(tracer.BuildResult().TxHash, Is.EqualTo(_tx.Hash));
        }
    }

    [Test]
    public void CreateTracer_NoopTracer_TracesNothingButTheReceipt()
    {
        GethTraceOptions options = new() { Tracer = NativeNoopTracer.NoopTracer };

        GethLikeNativeTxTracer nativeTracer = GethLikeNativeTracerFactory.CreateTracer(options, _block, _tx, null!, Substitute.For<IReleaseSpec>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nativeTracer.IsTracingInstructions, Is.False);
            Assert.That(nativeTracer.IsTracingActions, Is.False);
            Assert.That(nativeTracer.IsTracingStack, Is.False);
            Assert.That(nativeTracer.IsTracingMemory, Is.False);
            Assert.That(nativeTracer.IsTracingOpLevelStorage, Is.False);
            Assert.That(nativeTracer.IsTracingReceipt, Is.True);
        }
    }

    [Test]
    public void CreateTracer_NativeTracerDoesNotExist()
    {
        GethTraceOptions options = new() { Tracer = "nonExistentTracer" };

        Assert.Throws<ArgumentException>(() => GethLikeNativeTracerFactory.CreateTracer(options, _block, _tx, null!, Substitute.For<IReleaseSpec>()));
    }

    [Test]
    public void IsNativeTracer_TracerNameExists()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer(Native4ByteTracer.FourByteTracer);

        Assert.That(isNativeTracer, Is.True);
    }

    [Test]
    public void IsNativeTracer_TracerNameDoesNotExist()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer("nonExistentTracer");

        Assert.That(isNativeTracer, Is.False);
    }

    [Test]
    public void CreateTracer_TracerNameIsEmpty()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer(string.Empty);

        Assert.That(isNativeTracer, Is.False);
    }

    [Test]
    public void CreateTracer_TracerNameIsNull()
    {
        bool isNativeTracer = GethLikeNativeTracerFactory.IsNativeTracer(null);

        Assert.That(isNativeTracer, Is.False);
    }
}
