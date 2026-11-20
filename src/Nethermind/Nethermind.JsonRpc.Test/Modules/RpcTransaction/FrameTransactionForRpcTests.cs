// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Converters;
using Nethermind.JsonRpc.Data;
using Nethermind.Serialization.Json;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.JsonRpc.Test.Modules.RpcTransaction;

[TestFixture]
public class FrameTransactionForRpcTests
{
    private static Transaction BuildMinimalFrameTx() => new()
    {
        Type = TxType.FrameTx,
        ChainId = 3151908,
        Nonce = 0,
        SenderAddress = TestItem.AddressA,
        GasLimit = 1_000_000,
        GasPrice = 1,
        MaxFee = 1_000,
        DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(1_000, 1_000_000),
        Frames =
        [
            SelfVerify(PrefixFrameGas),
        ],
        FrameSignatures = [],
    };

    private static readonly EthereumJsonSerializer Serializer = new();

    [Test]
    public void FromTransaction_InBlock_ReportsGasAsIntrinsicPlusFrameLimits()
    {
        Transaction tx = BuildMinimalFrameTx();
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames!);
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, Eip8141Prototype.Instance, out ulong intrinsicGas, out _, out _), Is.True);
        TransactionForRpcContext context = new(tx.ChainId!.Value, TestItem.KeccakA, 1, 0, 1, 1, Eip8141Prototype.Instance);

        using JsonDocument json = JsonDocument.Parse(Serializer.Serialize(TransactionForRpc.FromTransaction(tx, context)));

        Assert.That(json.RootElement.GetProperty("gas").GetString(), Is.EqualTo($"0x{intrinsicGas + tx.GasLimit:x}"));
    }

    [Test]
    public void FromTransaction_Pending_ReportsTheGasOfTheNextBlock()
    {
        const ulong SecondsPerSlot = 12;
        Transaction tx = BuildMinimalFrameTx();
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames!);
        BlockHeader head = Build.A.BlockHeader.WithNumber(0).WithTimestamp(0).TestObject;
        CustomSpecProvider specProvider = new(((ForkActivation)0, Prague.Instance), (new ForkActivation(0, SecondsPerSlot), Eip8141Prototype.Instance));
        TransactionForRpcContext pending = TransactionForRpcContext.ForPending(specProvider, head, SecondsPerSlot);
        TransactionForRpcContext included = new(tx.ChainId!.Value, TestItem.KeccakA, head.Number + 1, 0, head.Timestamp + SecondsPerSlot, 1, specProvider.GetSpec(head.Number + 1, head.Timestamp + SecondsPerSlot));

        using JsonDocument pendingJson = JsonDocument.Parse(Serializer.Serialize(TransactionForRpc.FromTransaction(tx, pending)));
        using JsonDocument includedJson = JsonDocument.Parse(Serializer.Serialize(TransactionForRpc.FromTransaction(tx, included)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.Spec, Is.SameAs(Eip8141Prototype.Instance));
            Assert.That(pendingJson.RootElement.GetProperty("gas").GetString(), Is.EqualTo(includedJson.RootElement.GetProperty("gas").GetString()));
            Assert.That(pendingJson.RootElement.GetProperty("gas").GetString(), Is.Not.EqualTo($"0x{tx.GasLimit:x}"));
        }
    }

    [Test]
    public void FromTransaction_InBlock_WhenFloorBinds_ReportsGasAsMaxGas()
    {
        byte[] calldata = new byte[8 * 1024];
        Array.Fill(calldata, (byte)0xff);
        Transaction tx = BuildMinimalFrameTx();
        tx.Frames =
        [
            SelfVerify(PrefixFrameGas),
            new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressB, 21_000, 50_000, UInt256.Zero, calldata),
        ];
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
        bool priced = FrameTxValidation.TryCalculateGasBudget(tx, Eip8141Prototype.Instance, out ulong intrinsicGas, out _, out ulong maxGas);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(priced, Is.True);
            Assert.That(maxGas, Is.GreaterThan(intrinsicGas + tx.GasLimit));
        }
        TransactionForRpcContext context = new(tx.ChainId!.Value, TestItem.KeccakA, 1, 0, 1, 1, Eip8141Prototype.Instance);

        using JsonDocument json = JsonDocument.Parse(Serializer.Serialize(TransactionForRpc.FromTransaction(tx, context)));

        Assert.That(json.RootElement.GetProperty("gas").GetString(), Is.EqualTo($"0x{maxGas:x}"));
    }

    [Test]
    public void ToCallTransaction_NonFrameCreationWithoutData_UsesCallDefaults(
        [Values(TxType.Legacy, TxType.AccessList, TxType.EIP1559, TxType.SetCode)] TxType type)
    {
        Transaction tx = new() { Type = type };
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);
        if (rpc is EIP1559TransactionForRpc feeMarket) feeMarket.GasPrice = null;

        Result<Transaction> result = rpc.ToCallTransaction(Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo(type == TxType.SetCode ? Nethermind.Core.Messages.TxErrorMessages.NotAllowedCreateTransaction : null));
            Assert.That(rpc.ToValidatedTransaction().Error, Is.EqualTo(RpcTransactionErrors.ContractCreationWithoutData));
        }
    }

    [Test]
    public void ToTransaction_WithoutOuterRecipient_UsesFrameTargets()
    {
        FrameTransactionForRpc rpc = new()
        {
            From = TestItem.AddressA,
            Frames = [new FrameForRpc { Target = TestItem.AddressB, ExecutionGas = 50_000 }],
        };

        Result<Transaction> result = rpc.ToTransaction(validateUserInput: true);

        Assert.That(result.IsError, Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data!.To, Is.Null);
            Assert.That(result.Data!.Frames![0].Target, Is.EqualTo(TestItem.AddressB));
        }
    }

    [Test]
    public void FrameSignature_DeserializesDefaultSigner(
        [Values((byte)0, (byte)1, (byte)2)] byte scheme,
        [Values(null, "null", "\"0x\"")] string? signer)
    {
        string signerField = signer is null ? "" : $"\"signer\":{signer},";
        int signatureLength = scheme == TxFrameSignature.SchemeP256 ? 128 : 65;
        string json = $"{{{signerField}\"scheme\":{scheme},\"signature\":\"0x{new string('1', signatureLength * 2)}\"}}";

        FrameSignatureForRpc rpc = Serializer.Deserialize<FrameSignatureForRpc>(json)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.ToSignature().Signer, Is.Null);
            Assert.That(rpc.Signature.Length, Is.EqualTo(signatureLength));
        }
    }

    [Test]
    public void FrameSignature_DeserializesExplicitSigner()
    {
        string json = $"{{\"scheme\":1,\"signer\":\"{TestItem.AddressA}\"}}";
        FrameSignatureForRpc rpc = Serializer.Deserialize<FrameSignatureForRpc>(json)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.Signer, Is.EqualTo(TestItem.AddressA));
            Assert.That(rpc.Signature.IsEmpty, Is.True);
        }
    }

    [TestCase("0x12", typeof(SafePublicMessageFormatException))]
    [TestCase("0xzz", typeof(SafePublicMessageFormatException))]
    public void FrameSignature_RejectsMalformedSigner(string signer, Type expectedException)
    {
        string json = $"{{\"scheme\":1,\"signer\":\"{signer}\"}}";

        Assert.That(() => Serializer.Deserialize<FrameSignatureForRpc>(json), Throws.TypeOf(expectedException));
    }

    [Test]
    public void FrameSignature_Signer_FollowsStrictHexFormat([Values] bool strictHexFormat)
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Insert(0, new AddressConverter(strictHexFormat));
        Address? ReadSigner(string signer) =>
            JsonSerializer.Deserialize<FrameSignatureForRpc>($$"""{"scheme":1,"signer":"{{signer}}"}""", options)!.Signer;
        string unprefixed = TestItem.AddressA.ToString(withZeroX: false, withEip55Checksum: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSigner("0x"), Is.Null);
            if (strictHexFormat)
                Assert.That(() => ReadSigner(unprefixed), Throws.InstanceOf<FormatException>());
            else
                Assert.That(ReadSigner(unprefixed), Is.EqualTo(TestItem.AddressA));
        }
    }

    [Test]
    public void Frame_RejectsEmptyTarget() =>
        Assert.That(() => Serializer.Deserialize<FrameForRpc>("""{"target":"0x"}"""), Throws.TypeOf<SafePublicMessageFormatException>());

    private static JsonDocument SerializeToJson(TransactionForRpc rpc) => JsonDocument.Parse(Serializer.Serialize(rpc));

    [Test]
    public void FromTransaction_FrameTx_ReturnedAsFrameTransactionForRpc()
    {
        Transaction tx = BuildMinimalFrameTx();

        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);

        Assert.That(rpc, Is.InstanceOf<FrameTransactionForRpc>());
        Assert.That(rpc.Type, Is.EqualTo(TxType.FrameTx));
    }

    [Test]
    public void FrameTransactionForRpc_SerializesType_As_0x06()
    {
        Transaction tx = BuildMinimalFrameTx();
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);

        using JsonDocument doc = SerializeToJson(rpc);

        Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("0x6"));
    }

    [Test]
    public void FrameTransactionForRpc_SerializesFrames()
    {
        Transaction tx = BuildMinimalFrameTx();
        tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, TestItem.AddressB, 50_000, (UInt256)1, default)];
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);

        using JsonDocument doc = SerializeToJson(rpc);
        JsonElement frames = doc.RootElement.GetProperty("frames");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.GetArrayLength(), Is.EqualTo(1));
            Assert.That(frames[0].GetProperty("mode").GetString(), Is.EqualTo("0x1"));
            Assert.That(frames[0].GetProperty("flags").GetString(), Is.EqualTo("0x3"));
            Assert.That(frames[0].GetProperty("target").GetString(), Is.EqualTo(TestItem.AddressB.ToString()));
            Assert.That(frames[0].GetProperty("executionGas").GetString(), Does.Match("^0x[0-9a-f]+$"));
            Assert.That(frames[0].GetProperty("stateGas").GetString(), Does.Match("^0x[0-9a-f]+$"));
        }
    }

    [Test]
    public void FrameTransactionForRpc_SerializesSignatures()
    {
        Transaction tx = BuildMinimalFrameTx();
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signer: null, msg: default, new byte[65])];
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);

        using JsonDocument doc = SerializeToJson(rpc);
        JsonElement signatures = doc.RootElement.GetProperty("signatures");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signatures.GetArrayLength(), Is.EqualTo(1));
            Assert.That(signatures[0].GetProperty("scheme").GetString(), Is.EqualTo("0x1"));
        }
    }

    [Test]
    public void FrameTransactionForRpc_ToTransaction_RoundTripsType()
    {
        Transaction original = BuildMinimalFrameTx();
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(original);

        Transaction roundTripped = ((FrameTransactionForRpc)rpc).ToTransaction().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped.Type, Is.EqualTo(TxType.FrameTx));
            Assert.That(roundTripped.Frames, Is.Not.Null);
            Assert.That(roundTripped.FrameSignatures, Is.Not.Null);
        }
    }

    // The signed payload carries max_fee in place of per-gas caps, so neither maxFeePerGas nor maxFeePerBlobGas is reported.
    [Test]
    public void FrameTransactionForRpc_ReportsTheFeeFields([Values] bool blobs)
    {
        Transaction tx = BuildMinimalFrameTx();
        if (blobs) tx.BlobVersionedHashes = [new byte[32]];

        using JsonDocument doc = SerializeToJson(TransactionForRpc.FromTransaction(tx));
        JsonElement root = doc.RootElement;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("maxFee").GetString(), Is.EqualTo("0x3e8"));
            Assert.That(root.GetProperty("maxPriorityFeePerGas").GetString(), Is.EqualTo("0x1"));
            Assert.That(root.GetProperty("maxFeePerGas").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(root.TryGetProperty("maxFeePerBlobGas", out _), Is.False);
            Assert.That(root.GetProperty("blobVersionedHashes").GetArrayLength(), Is.EqualTo(blobs ? 1 : 0));
        }
    }

    [Test]
    public void FrameTransactionForRpc_ToTransaction_RoundTripsTheFeeFields([Values] bool blobs)
    {
        Transaction original = BuildMinimalFrameTx();
        if (blobs) original.BlobVersionedHashes = [new byte[32]];

        Transaction roundTripped = ((FrameTransactionForRpc)TransactionForRpc.FromTransaction(original)).ToTransaction().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped.MaxFee, Is.EqualTo((UInt256)1_000));
            Assert.That(roundTripped.MaxFeePerBlobGas, Is.Null);
            Assert.That(roundTripped.MaxPriorityFeePerGas, Is.EqualTo((UInt256)1));
            Assert.That(roundTripped.DecodedMaxFeePerGas, Is.EqualTo(FrameTxValidation.ImpliedMaxFeePerGas(1_000, roundTripped.GasLimit)));
            Assert.That(roundTripped.BlobVersionedHashes, Has.Length.EqualTo(blobs ? 1 : 0));
        }
    }

    private static readonly OverridableReleaseSpec FramesSpec = new(Bogota.Instance) { IsEip8141Enabled = true };

    // A call priced per gas buys what that price would. Without a fork to price max_gas by, the frame gas sum stands in.
    [Test]
    public void FrameTransactionForRpc_ToTransaction_ConvertsAPerGasCall([Values] bool withSpec, [Values] bool blobs, [Values] bool asGasPrice)
    {
        FrameTransactionForRpc rpc = (FrameTransactionForRpc)TransactionForRpc.FromTransaction(BuildMinimalFrameTx());
        rpc.MaxFee = null;
        if (asGasPrice) (rpc.MaxFeePerGas, rpc.MaxPriorityFeePerGas, rpc.GasPrice) = (null, null, 3);
        else (rpc.MaxFeePerGas, rpc.GasPrice) = (3, null);
        if (blobs)
        {
            rpc.MaxFeePerBlobGas = 5;
            rpc.BlobVersionedHashes = [new byte[32]];
        }

        Transaction tx = rpc.ToTransaction(spec: withSpec ? FramesSpec : null).Data!;

        // Priced over max_gas, which includes intrinsic gas, as the processor checks it.
#pragma warning disable NUnit2045 // Gas calculation must succeed and its output remains in scope for subsequent checks.
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, FramesSpec, out _, out _, out ulong maxGas, estimateSignatureBytes: true), Is.True);
#pragma warning restore NUnit2045
        Assert.That(maxGas, Is.GreaterThan(tx.GasLimit));
        UInt256 expected = (UInt256)(3 * (withSpec ? maxGas : tx.GasLimit)) + (blobs ? (UInt256)(5 * Eip4844Constants.GasPerBlob) : UInt256.Zero);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.MaxFee, Is.EqualTo(expected));
            Assert.That(tx.MaxFeePerBlobGas, Is.Null);
        }
    }

    [Test]
    public void FrameTransactionForRpc_ToTransaction_RejectsMaxFeeWithPerGasCaps([Values] bool perBlob)
    {
        FrameTransactionForRpc rpc = (FrameTransactionForRpc)TransactionForRpc.FromTransaction(BuildMinimalFrameTx());
        if (perBlob) rpc.MaxFeePerBlobGas = 1;
        else rpc.MaxFeePerGas = 1;

        Result<Transaction> result = rpc.ToTransaction(validateUserInput: true);

        Assert.That(result.Error, Is.EqualTo(RpcTransactionErrors.MaxFeeWithPerGasFees));
    }

    [Test]
    public void FrameTransactionForRpc_FillDefaults_WithMaxFee_FillsOnlyThePriorityFee()
    {
        FrameTransactionForRpc rpc = new() { MaxFee = 1_000 };

        Result result = rpc.FillDefaults(new TxFillContext { GasPrice = 9, MaxPriorityFeePerGas = 2, BaseFee = 7, BlobBaseFee = 1, Spec = FramesSpec });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ResultType, Is.EqualTo(ResultType.Success), result.Error);
            Assert.That(rpc.MaxFee, Is.EqualTo((UInt256)1_000));
            Assert.That(rpc.MaxPriorityFeePerGas, Is.EqualTo((UInt256)2));
            Assert.That(rpc.MaxFeePerGas, Is.Null);
            Assert.That(rpc.MaxFeePerBlobGas, Is.Null);
        }
    }

    [Test]
    public void FrameTransactionForRpc_MaxFeeAlone_SetsTheBaseFee()
    {
        FrameTransactionForRpc rpc = new() { MaxFee = 1 };

        Assert.That(rpc.ShouldSetBaseFee(), Is.True);
    }

    /// <remarks>
    /// A JSON <c>null</c> element in any of the EIP-8141 lists deserializes to a null the mapping used to
    /// dereference, so <c>eth_call</c> answered these requests with a <see cref="NullReferenceException"/>.
    /// </remarks>
    [TestCase("""{"type":"0x6","to":"0x0000000000000000000000000000000000000002","frames":[null]}""", "frames", TestName = "ToTransaction_NullFrame_IsRejected")]
    [TestCase("""{"type":"0x6","to":"0x0000000000000000000000000000000000000002","signatures":[null]}""", "signatures", TestName = "ToTransaction_NullSignature_IsRejected")]
    public void FrameTransactionForRpc_ToTransaction_RejectsANullListEntry(string json, string field)
    {
        TransactionForRpc rpc = new EthereumJsonSerializer().Deserialize<TransactionForRpc>(json)!;

        Result<Transaction> result = rpc.ToTransaction(validateUserInput: true, gasCap: GasCap);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsError, Is.True);
            Assert.That(result.Error, Is.EqualTo(RpcTransactionErrors.NullEntryIn(field)));
        }
    }

    private const ulong GasCap = 100_000;

    /// <summary>The RPC gas cap bounds a frame transaction by its frame gas limits.</summary>
    /// <remarks>
    /// The base mapping caps <see cref="Transaction.GasLimit"/>, which carries the request's <c>gas</c> field;
    /// the frame path never reads it and prices the transaction from the frames instead, so before this an
    /// <c>eth_call</c> could ask a node for arbitrarily more gas than its cap by putting it in a frame.
    /// </remarks>
    [TestCase(GasCap, false, TestName = "ToTransaction_FrameGasAtTheCap_IsAccepted")]
    [TestCase(GasCap + 1, true, TestName = "ToTransaction_FrameGasAboveTheCap_IsRejected")]
    [TestCase(ulong.MaxValue, true, TestName = "ToTransaction_FrameGasOverflowingTheSum_IsRejected")]
    public void FrameTransactionForRpc_ToTransaction_CapsTheFrameGasLimits(ulong frameGas, bool expectedError)
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Frames =
            [
                new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = frameGas },
                new FrameForRpc { Mode = (byte)FrameMode.Sender, Target = TestItem.AddressC },
            ],
        };

        Result<Transaction> result = rpc.ToTransaction(validateUserInput: true, gasCap: GasCap);

        Assert.That(result.IsError, Is.EqualTo(expectedError), result.Error);
    }

    [TestCase(false, TestName = "ToTransaction_SignaturesOmittedBeforeProofMode_YieldsTheEmptyList")]
    [TestCase(true, TestName = "ToTransaction_SignaturesOmittedWithProofMode_YieldsNoList")]
    public void FrameTransactionForRpc_ToTransaction_OmittedSignaturesFollowTheFork(bool proofMode)
    {
        IReleaseSpec spec = proofMode ? Eip8141ProofPrototype.Instance : Eip8141Prototype.Instance;
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Frames =
            [
                new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = 30_000 },
                new FrameForRpc { Mode = (byte)FrameMode.Sender, Target = TestItem.AddressC, ExecutionGas = 40_000 },
            ],
        };

        Transaction tx = rpc.ToTransaction(validateUserInput: true, gasCap: GasCap, spec: spec).Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.FrameSignatures, proofMode ? Is.Null : Is.Empty);
            Assert.That(FrameTxValidation.IsWellFormed(tx, spec.IsEip7906Enabled, spec.IsEip8141ProofModeEnabled, out string? error), Is.True, error);
        }
    }

    /// <remarks>
    /// <c>FrameTxDecoder</c> gives a decoded frame tx the sum of its frame gas limits, since the type has no
    /// <c>gas_limit</c> field of its own. An RPC-built one has to agree, or the consumers that read
    /// <see cref="Transaction.GasLimit"/> before execution see a different transaction depending on its origin.
    /// </remarks>
    [Test]
    public void FrameTransactionForRpc_ToTransaction_ReportsTheFrameGasSumAsTheGasLimit()
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Gas = 12,
            Frames =
            [
                new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = 30_000 },
                new FrameForRpc { Mode = (byte)FrameMode.Sender, Target = TestItem.AddressC, ExecutionGas = 40_000 },
            ],
        };

        Transaction tx = rpc.ToTransaction(validateUserInput: true, gasCap: GasCap).Data!;

        Assert.That(tx.GasLimit, Is.EqualTo(70_000));
    }

    // A frame whose own two limits overflow saturates rather than wrapping, matching FrameTxDecoder,
    // so the same frame list reports the same GasLimit however the transaction was built.
    [Test]
    public void FrameTransactionForRpc_ToTransaction_SaturatesAFrameWhoseOwnLimitsOverflow()
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Frames =
            [
                new FrameForRpc { Mode = (byte)FrameMode.Verify, ExecutionGas = ulong.MaxValue, StateGas = 1 },
            ],
        };

        Transaction tx = rpc.ToTransaction(validateUserInput: true).Data!;

        Assert.That(tx.GasLimit, Is.EqualTo(ulong.MaxValue));
    }

    [Test]
    public void FrameTransactionForRpc_ToTransaction_LeavesTheFrameGasUncappedWithoutAGasCap()
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Frames = [new FrameForRpc { Mode = (byte)FrameMode.Verify, ExecutionGas = ulong.MaxValue }],
        };

        Assert.That(rpc.ToTransaction(validateUserInput: true).IsError, Is.False);
    }

    private const int Secp256k1EntriesAtTheCap = (int)(GasCap / Eip8141Constants.Secp256k1VerificationGasCost);

    /// <summary><paramref name="count"/> verifying SECP256K1 entries, each costing a full recovery.</summary>
    /// <remarks>An explicit non-zero digest and a named signer, so every entry is structurally acceptable.</remarks>
    private static FrameSignatureForRpc[] Secp256k1Signatures(int count)
    {
        FrameSignatureForRpc[] signatures = new FrameSignatureForRpc[count];
        for (int i = 0; i < count; i++)
        {
            signatures[i] = new FrameSignatureForRpc
            {
                Scheme = TxFrameSignature.SchemeSecp256k1,
                Signer = TestItem.AddressA,
                Msg = TestItem.KeccakA.BytesToArray(),
                Signature = new byte[TxFrameSignature.Secp256k1SignatureLength],
            };
        }

        return signatures;
    }

    /// <summary>The RPC gas cap also bounds the signature verification a frame transaction asks for.</summary>
    /// <remarks>
    /// The processor runs <c>validate_signature</c> over every entry before it derives any gas budget, so
    /// capping the frame limits alone leaves the elliptic-curve work unpriced: a request can keep its frames
    /// tiny and repeat a verifying SECP256K1 entry to buy arbitrarily many recoveries off one call.
    /// </remarks>
    [TestCase(Secp256k1EntriesAtTheCap, false, TestName = "ToTransaction_SignatureWorkAtTheCap_IsAccepted")]
    [TestCase(Secp256k1EntriesAtTheCap + 1, true, TestName = "ToTransaction_SignatureWorkAboveTheCap_IsRejected")]
    public void FrameTransactionForRpc_ToTransaction_CountsSignatureVerificationAgainstTheCap(int entries, bool expectedError)
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            // Deliberately free of frame gas, so only the signature list can breach the cap.
            Frames = [new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment }],
            Signatures = Secp256k1Signatures(entries),
        };

        Result<Transaction> result = rpc.ToTransaction(validateUserInput: true, gasCap: GasCap);

        Assert.That(result.IsError, Is.EqualTo(expectedError), result.Error);
    }

    /// <remarks>
    /// The rejection reports the two terms apart, because the common one is a frame transaction carrying no
    /// signatures at all: a single combined figure blames a verification cost that contributed nothing to it.
    /// </remarks>
    [TestCase(0, 0UL, TestName = "ToTransaction_AboveTheCapWithoutSignatures_ReportsAZeroVerificationTerm")]
    [TestCase(2, 2 * Eip8141Constants.Secp256k1VerificationGasCost, TestName = "ToTransaction_AboveTheCapWithSignatures_ReportsBothTerms")]
    public void FrameTransactionForRpc_ToTransaction_ReportsTheFrameAndSignatureTermsApart(int entries, ulong expectedSignatureGas)
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Frames = [new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = GasCap + 1 }],
            Signatures = Secp256k1Signatures(entries),
        };

        Result<Transaction> result = rpc.ToTransaction(validateUserInput: true, gasCap: GasCap);

        Assert.That(result.Error, Is.EqualTo(
            $"frame gas limits ({GasCap + 1}) and signature verification ({expectedSignatureGas}) exceed the gas cap ({GasCap})"));
    }

    /// <summary>Signature work is charged on top of the frame limits, so neither alone hides the other.</summary>
    /// <remarks>The saturating case also pins that the combined reservation does not wrap to a value under the cap.</remarks>
    [TestCase(GasCap, TestName = "ToTransaction_SignatureWorkOnTopOfFrameGasAtTheCap_IsRejected")]
    [TestCase(ulong.MaxValue, TestName = "ToTransaction_SignatureWorkSaturatingTheReservation_IsRejected")]
    public void FrameTransactionForRpc_ToTransaction_AddsSignatureWorkToTheFrameGas(ulong frameGas)
    {
        FrameTransactionForRpc rpc = new()
        {
            To = TestItem.AddressB,
            Frames = [new FrameForRpc { Mode = (byte)FrameMode.Verify, ExecutionGas = frameGas }],
            Signatures = Secp256k1Signatures(1),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.ToTransaction(validateUserInput: true, gasCap: GasCap).IsError, Is.True);
            // GasLimit still reports the frame sum alone, matching FrameTxDecoder.
            Assert.That(rpc.ToTransaction(validateUserInput: true).Data!.GasLimit, Is.EqualTo(frameGas));
        }
    }

    private static Transaction BuildKeyedFrameTx(UInt256[]? nonceKeys, ulong nonceSeq = 3)
    {
        Transaction tx = BuildMinimalFrameTx();
        tx.NonceKeys = nonceKeys;
        tx.Nonce = nonceSeq;
        return tx;
    }

    private static IEnumerable<TestCaseData> NonceKeySets()
    {
        yield return new TestCaseData(new UInt256[] { 1, 7 }, new[] { "0x1", "0x7" }).SetArgDisplayNames("MultiKey");
        // [0] is the account-nonce domain, a different payload from the absent list.
        yield return new TestCaseData(new UInt256[] { 0 }, new[] { "0x0" }).SetArgDisplayNames("LegacyDomainSingleton");
    }

    [TestCaseSource(nameof(NonceKeySets))]
    public void FrameTransactionForRpc_SerializesNonceKeys(UInt256[] nonceKeys, string[] expected)
    {
        Transaction tx = BuildKeyedFrameTx(nonceKeys);
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);

        using JsonDocument doc = SerializeToJson(rpc);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.TryGetProperty("nonceKeys", out JsonElement keys), Is.True);
            Assert.That(keys.EnumerateArray().Select(static k => k.GetString()), Is.EqualTo(expected));
            Assert.That(doc.RootElement.GetProperty("nonce").GetString(), Is.EqualTo("0x3"));
        }
    }

    [Test]
    public void FrameTransactionForRpc_OmitsNonceKeys_ForEnvelopeNonce()
    {
        Transaction tx = BuildKeyedFrameTx(nonceKeys: null);
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);

        using JsonDocument doc = SerializeToJson(rpc);

        Assert.That(doc.RootElement.TryGetProperty("nonceKeys", out _), Is.False);
    }

    [TestCaseSource(nameof(NonceKeySets))]
    public void FrameTransactionForRpc_ToTransaction_RoundTripsNonceKeys(UInt256[] nonceKeys, string[] _)
    {
        Transaction original = BuildKeyedFrameTx(nonceKeys);
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(original);

        Transaction roundTripped = ((FrameTransactionForRpc)rpc).ToTransaction().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped.NonceKeys, Is.EqualTo(nonceKeys));
            Assert.That(roundTripped.Nonce, Is.EqualTo(original.Nonce));
        }
    }

    [Test]
    public void FrameTransactionForRpc_ToTransaction_KeepsAbsentNonceKeys()
    {
        Transaction original = BuildKeyedFrameTx(nonceKeys: null);
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(original);

        Transaction roundTripped = ((FrameTransactionForRpc)rpc).ToTransaction().Data!;

        Assert.That(roundTripped.NonceKeys, Is.Null);
    }

    [Test]
    public void FrameTransactionForRpc_DeserializesNonceKeys_FromCallParams()
    {
        const string json = """
            {
                "from": "0x0000000000000000000000000000000000000001",
                "nonce": "0x3",
                "nonceKeys": ["0x1", "0x7"],
                "frames": [{"mode": 0, "flags": 3, "executionGas": "0x186a0", "value": "0x0", "data": "0x"}]
            }
            """;

        TransactionForRpc rpc = Serializer.Deserialize<TransactionForRpc>(json)!;

        Assert.That(rpc, Is.InstanceOf<FrameTransactionForRpc>());
        Transaction tx = rpc.ToTransaction().Data!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.NonceKeys, Is.EqualTo(new UInt256[] { 1, 7 }));
            Assert.That(tx.Nonce, Is.EqualTo(3UL));
        }
    }

    private static readonly LogEntry FrameLog = new(TestItem.AddressC, [1, 2, 3], [TestItem.KeccakA]);

    private static TxReceipt BuildFrameTxReceipt() => new()
    {
        TxType = TxType.FrameTx,
        Payer = TestItem.AddressA,
        Sender = TestItem.AddressB,
        BlockHash = Keccak.Zero,
        Logs = [FrameLog],
        FrameReceipts =
        [
            new TxFrameReceipt(TxFrameReceipt.StatusSuccess, executionGasUsed: 21_000, stateGasUsed: 97_920, logs: [FrameLog]),
            new TxFrameReceipt(TxFrameReceipt.StatusFailure, executionGasUsed: 5_000, stateGasUsed: 0, logs: []),
        ],
    };

    private static ReceiptForRpc ToRpc(TxReceipt receipt) =>
        new(Keccak.Zero, receipt, blockTimestamp: 0, new TxGasInfo(UInt256.One));

    [Test]
    public void ReceiptForRpc_FrameTx_ExposesPayerAndFrameReceipts()
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptForRpc.Payer, Is.EqualTo(TestItem.AddressA));
            Assert.That(receiptForRpc.FrameReceipts, Has.Length.EqualTo(2));
            Assert.That(receiptForRpc.FrameReceipts![0].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(receiptForRpc.FrameReceipts[0].ExecutionGasUsed, Is.EqualTo(21_000));
            Assert.That(receiptForRpc.FrameReceipts[0].StateGasUsed, Is.EqualTo(97_920));
        }
    }

    [TestCase(false, TestName = "A frame receipt survives the in-memory round trip")]
    [TestCase(true, TestName = "A frame receipt survives the JSON round trip")]
    public void ReceiptForRpc_FrameTx_RoundTripsPayerAndFrameReceipts(bool throughJson)
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        if (throughJson)
        {
            EthereumJsonSerializer serializer = new();
            receiptForRpc = serializer.Deserialize<ReceiptForRpc>(serializer.Serialize(receiptForRpc))!;
        }

        TxReceipt roundTripped = receiptForRpc.ToReceipt();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped.Payer, Is.EqualTo(TestItem.AddressA));
            Assert.That(roundTripped.FrameReceipts, Has.Length.EqualTo(2));
            Assert.That(roundTripped.FrameReceipts![0].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(roundTripped.FrameReceipts[0].ExecutionGasUsed, Is.EqualTo(21_000UL));
            Assert.That(roundTripped.FrameReceipts[0].StateGasUsed, Is.EqualTo(97_920UL));
            Assert.That(roundTripped.FrameReceipts[0].Logs, Has.Length.EqualTo(1));
            Assert.That(roundTripped.FrameReceipts[0].Logs[0].Address, Is.EqualTo(TestItem.AddressC));
            Assert.That(roundTripped.FrameReceipts[0].Logs[0].Data, Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(roundTripped.FrameReceipts[0].Logs[0].Topics, Is.EqualTo(new[] { TestItem.KeccakA }));
            Assert.That(roundTripped.FrameReceipts[1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(roundTripped.FrameReceipts[1].ExecutionGasUsed, Is.EqualTo(5_000UL));
            Assert.That(roundTripped.FrameReceipts[1].StateGasUsed, Is.EqualTo(0UL));
        }
    }

    /// <summary>A frame receipt serializes to the execution-apis <c>FrameReceipt</c> schema: quantities, the
    /// summed <c>gasUsed</c>, and full <c>Log</c> objects identical to the receipt's own, block-global indexes included.</summary>
    [Test]
    public void ReceiptForRpc_FrameTx_SerializesFrameReceiptsPerSchema()
    {
        TxReceipt receipt = BuildFrameTxReceipt();
        receipt.TxHash = TestItem.KeccakB;
        receipt.Index = 2;
        receipt.BlockNumber = 7;
        receipt.Logs = [FrameLog, FrameLog];
        receipt.FrameReceipts = [.. receipt.FrameReceipts!, new TxFrameReceipt(TxFrameReceipt.StatusSkipped, 0, 0, []), new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 1_000, 0, [FrameLog])];

        ReceiptForRpc receiptForRpc = new(TestItem.KeccakB, receipt, blockTimestamp: 0x10, new TxGasInfo(UInt256.One), logIndexStart: 5);
        using JsonDocument doc = JsonDocument.Parse(Serializer.Serialize(receiptForRpc));
        JsonElement logs = doc.RootElement.GetProperty("logs");
        JsonElement frames = doc.RootElement.GetProperty("frameReceipts");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.EnumerateArray().Select(static f => f.GetProperty("status").GetString()), Is.EqualTo(new[] { "0x1", "0x0", "0x2", "0x1" }));
            Assert.That(frames[0].GetProperty("gasUsed").GetString(), Is.EqualTo("0x1d088"));
            Assert.That(frames[3].GetProperty("gasUsed").GetString(), Is.EqualTo("0x3e8"));
            Assert.That(frames[3].GetProperty("logs")[0].GetProperty("logIndex").GetString(), Is.EqualTo("0x6"));
            Assert.That(JsonElement.DeepEquals(frames[0].GetProperty("logs")[0], logs[0]), Is.True);
            Assert.That(JsonElement.DeepEquals(frames[3].GetProperty("logs")[0], logs[1]), Is.True);
        }
    }

    /// <summary>The wire-facing converter, not just the DTO, must carry the frame fields both ways.</summary>
    /// <remarks><see cref="TxReceiptConverter"/> is the registered converter for <see cref="TxReceipt"/>.</remarks>
    [Test]
    public void TxReceiptConverter_FrameTx_RoundTripsPayerAndFrameReceipts()
    {
        TxReceipt receipt = BuildFrameTxReceipt();
        receipt.TxHash = Keccak.Zero;
        receipt.BlockGasUsed = 118_920;
        receipt.ExecutionGasUsed = 21_000;
        receipt.StorageGasUsed = 97_920;
        EthereumJsonSerializer serializer = new(new JsonConverter[] { new TxReceiptConverter() });

        TxReceipt? roundTripped = serializer.Deserialize<TxReceipt>(serializer.Serialize(receipt));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped!.Payer, Is.EqualTo(TestItem.AddressA));
            Assert.That(roundTripped.BlockGasUsed, Is.EqualTo(118_920UL));
            Assert.That(roundTripped.ExecutionGasUsed, Is.EqualTo(21_000UL));
            Assert.That(roundTripped.StorageGasUsed, Is.EqualTo(97_920UL));
            Assert.That(roundTripped.FrameReceipts, Has.Length.EqualTo(2));
            Assert.That(roundTripped.FrameReceipts![0].ExecutionGasUsed, Is.EqualTo(21_000UL));
            Assert.That(roundTripped.FrameReceipts[0].StateGasUsed, Is.EqualTo(97_920UL));
            Assert.That(roundTripped.FrameReceipts[0].Logs, Has.Length.EqualTo(1));
            Assert.That(roundTripped.FrameReceipts[1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(roundTripped.Logs, Has.Length.EqualTo(1));
        }
    }

    /// <summary>Frame receipts win over top-level fields that contradict them.</summary>
    /// <remarks>
    /// debug_insertReceipts binds arbitrary payloads, and <see cref="TxReceipt.FrameReceipts"/> requires
    /// <see cref="TxReceipt.Logs"/> to hold the frame log union, or the bloom disagrees with the frames.
    /// </remarks>
    [TestCase(true, TestName = "Frame receipts override contradicting top-level fields")]
    [TestCase(false, TestName = "Without frame receipts the top-level fields stand")]
    public void ReceiptForRpc_FrameTx_DerivesLogsAndStatusFromTheFrames(bool hasFrameReceipts)
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        receiptForRpc.Logs = [];
        receiptForRpc.Status = TxFrameReceipt.StatusSuccess;
        receiptForRpc.LogsBloom = new Bloom();
        if (!hasFrameReceipts)
        {
            receiptForRpc.FrameReceipts = null;
        }

        TxReceipt receipt = receiptForRpc.ToReceipt();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.Logs, Has.Length.EqualTo(hasFrameReceipts ? 1 : 0));
            Assert.That(receipt.StatusCode,
                Is.EqualTo(hasFrameReceipts ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            // Bloom and Logs are a matched pair: deriving one from the frames and keeping the caller's
            // other half would only move the contradiction. The wire receipt carries no bloom at all.
            Assert.That(receipt.Bloom, Is.EqualTo(hasFrameReceipts ? new Bloom([FrameLog]) : new Bloom()));
        }
    }

    private static IEnumerable<TestCaseData> MalformedFrameReceiptsCases()
    {
        yield return new TestCaseData("[null]").SetName("A null frame receipt entry is rejected");
        yield return new TestCaseData(
                $"[{string.Join(',', Enumerable.Repeat("{}", Eip8141Constants.MaxFrames + 1))}]")
            .SetName("More frame receipts than MAX_FRAMES are rejected");
    }

    /// <summary>A shape EIP-8141 cannot produce is a caller error, not a node error.</summary>
    /// <remarks>
    /// debug_insertReceipts binds these entries straight from JSON, and JsonRpcService answers a
    /// <see cref="JsonException"/> with invalid params where an unhandled one becomes an internal error.
    /// </remarks>
    [TestCaseSource(nameof(MalformedFrameReceiptsCases))]
    public void ReceiptForRpc_FrameTx_RejectsMalformedFrameReceipts(string frameReceiptsJson)
    {
        EthereumJsonSerializer serializer = new();
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        receiptForRpc.FrameReceipts = serializer.Deserialize<FrameReceiptForRpc[]>(frameReceiptsJson);

        Assert.That(() => receiptForRpc.ToReceipt(), Throws.InstanceOf<JsonException>());
    }

    /// <summary>The stored receipt decoder holds the wire decoder's status bound, so an undefined status has to be
    /// refused here too rather than stored as a receipt no read path, local or remote, accepts.</summary>
    [TestCase(TxFrameReceipt.StatusFailure, false)]
    [TestCase(TxFrameReceipt.StatusSuccess, false)]
    [TestCase(TxFrameReceipt.StatusSkipped, false)]
    [TestCase((byte)3, true)]
    [TestCase(byte.MaxValue, true)]
    public void ReceiptForRpc_FrameTx_RejectsAFrameStatusOutsideThePayloadValues(byte status, bool rejected)
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        receiptForRpc.FrameReceipts = [new FrameReceiptForRpc { Status = status }];

        if (rejected)
        {
            Assert.That(() => receiptForRpc.ToReceipt(), Throws.InstanceOf<JsonException>());
        }
        else
        {
            Assert.That(receiptForRpc.ToReceipt().FrameReceipts![0].Status, Is.EqualTo(status));
        }
    }

    /// <summary>The same hazard on the top-level logs, which every receipt type carries.</summary>
    [Test]
    public void ReceiptForRpc_RejectsANullLogEntry()
    {
        ReceiptForRpc receiptForRpc = new EthereumJsonSerializer().Deserialize<ReceiptForRpc>("""{"logs":[null]}""")!;

        Assert.That(() => receiptForRpc.ToReceipt(), Throws.InstanceOf<JsonException>());
    }

    /// <summary>And on the frame logs, which ConcatLogs then carries into the receipt's own log set: the element
    /// annotation does not bind the deserializer, so <c>"logs": [null]</c> reaches the binder here too.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public void ReceiptForRpc_FrameTx_RejectsANullFrameLogEntry(bool withNullEntry)
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        receiptForRpc.FrameReceipts =
        [
            new FrameReceiptForRpc
            {
                Status = TxFrameReceipt.StatusSuccess,
                Logs = withNullEntry ? [null!] : [new LogEntryForRpc { Address = TestItem.AddressA, Data = [1], Topics = [] }],
            }
        ];

        if (withNullEntry)
        {
            Assert.That(() => receiptForRpc.ToReceipt(), Throws.InstanceOf<JsonException>());
        }
        else
        {
            Assert.That(receiptForRpc.ToReceipt().FrameReceipts![0].Logs, Has.Length.EqualTo(1));
        }
    }

    private const int MaxAggregateLogs = 270_000;

    /// <summary>The frame log union is admitted right up to the wire receipt decoder's log ceiling.</summary>
    [Test]
    public void ReceiptForRpc_FrameTx_AdmitsFrameLogsUpToTheWireCeiling()
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        receiptForRpc.FrameReceipts =
        [
            new FrameReceiptForRpc { Status = TxFrameReceipt.StatusSuccess, Logs = RepeatFrameLog(MaxAggregateLogs - 1) },
            new FrameReceiptForRpc { Status = TxFrameReceipt.StatusSuccess, Logs = RepeatFrameLog(1) },
        ];

        TxReceipt receipt = receiptForRpc.ToReceipt();

        Assert.That(receipt.Logs, Has.Length.EqualTo(MaxAggregateLogs));
    }

    /// <summary>A frame log union above that ceiling is a caller error, rejected before the receipt store.</summary>
    [Test]
    public void ReceiptForRpc_FrameTx_RejectsFrameLogsAboveTheWireCeiling()
    {
        ReceiptForRpc receiptForRpc = ToRpc(BuildFrameTxReceipt());
        receiptForRpc.FrameReceipts =
        [
            new FrameReceiptForRpc { Status = TxFrameReceipt.StatusSuccess, Logs = RepeatFrameLog(MaxAggregateLogs) },
            new FrameReceiptForRpc { Status = TxFrameReceipt.StatusSuccess, Logs = RepeatFrameLog(1) },
        ];

        Assert.That(() => receiptForRpc.ToReceipt(), Throws.InstanceOf<JsonException>());
    }

    private static LogEntryForRpc[] RepeatFrameLog(int count)
    {
        LogEntryForRpc frameLog = new() { Address = FrameLog.Address, Data = FrameLog.Data, Topics = FrameLog.Topics };
        LogEntryForRpc[] logs = new LogEntryForRpc[count];
        for (int i = 0; i < count; i++)
        {
            logs[i] = frameLog;
        }

        return logs;
    }

    /// <summary>The frames wire form, captured from the serializer and pinned verbatim.</summary>
    /// <remarks>Every scalar, <c>mode</c> and <c>flags</c> included, is a hex quantity as the execution-apis
    /// <c>Frame</c> schema requires. Pinning the string rather than round-tripping catches a change that moved
    /// both ends together.</remarks>
    private const string PinnedFramesJson =
        """[{"mode":"0x3","flags":"0x0","executionGas":"0x0","stateGas":"0x0","value":"0x0","data":"0x01"},{"mode":"0x1","flags":"0x3","executionGas":"0xc350","stateGas":"0x3e8","value":"0x0","data":"0x"},{"mode":"0x2","flags":"0x4","target":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","executionGas":"0x5208","stateGas":"0x0","value":"0x7","data":"0xdead"},{"mode":"0x4","flags":"0x0","target":"0x76e68a8696537e4141926f3e528733af9e237d69","executionGas":"0x3e8","stateGas":"0x7d0","value":"0x0","data":"0x"}]""";

    /// <summary>The frames <see cref="PinnedFramesJson"/> was captured from: every mode, an approval scope, the
    /// atomic-batch bit, an omitted target and a present one, both gas limits, a value and calldata.</summary>
    private static TxFrame[] PinnedFrames() =>
    [
        new TxFrame(FrameMode.Proof, FrameFlags.None, target: null, 0, 0, UInt256.Zero, new byte[] { 0x01 }),
        new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, 50_000, 1_000, UInt256.Zero, default),
        new TxFrame(FrameMode.Sender, FrameFlags.AtomicBatch, TestItem.AddressB, 21_000, 0, (UInt256)7, new byte[] { 0xde, 0xad }),
        new TxFrame(FrameMode.Assert, FrameFlags.None, TestItem.AddressC, 1_000, 2_000, UInt256.Zero, default),
    ];

    [Test]
    public void FrameForRpc_SerializedForm_IsUnchanged() =>
        Assert.That(Serializer.Serialize(FrameForRpc.FromFrames(PinnedFrames())), Is.EqualTo(PinnedFramesJson));

    /// <remarks><c>eth_sendTransaction</c> callers and t8n fixture input may still send <c>mode</c> and
    /// <c>flags</c> as JSON numbers, so that form reads the same frames.</remarks>
    [TestCase(PinnedFramesJson)]
    [TestCase("""[{"mode":3,"flags":0,"executionGas":"0x0","stateGas":"0x0","value":"0x0","data":"0x01"},{"mode":1,"flags":3,"executionGas":"0xc350","stateGas":"0x3e8","value":"0x0","data":"0x"},{"mode":2,"flags":4,"target":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","executionGas":"0x5208","stateGas":"0x0","value":"0x7","data":"0xdead"},{"mode":4,"flags":0,"target":"0x76e68a8696537e4141926f3e528733af9e237d69","executionGas":"0x3e8","stateGas":"0x7d0","value":"0x0","data":"0x"}]""")]
    public void FrameForRpc_DeserializedFromThePinnedForm_YieldsTheSameFrames(string framesJson)
    {
        FrameForRpc[]? parsed = Serializer.Deserialize<FrameForRpc[]>(framesJson);

        Assert.That(FrameForRpc.TryToFrames(parsed, out TxFrame[]? frames), Is.True);

        TxFrame[] expected = PinnedFrames();
        Assert.That(frames, Has.Length.EqualTo(expected.Length));
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(frames![i].Mode, Is.EqualTo(expected[i].Mode));
                Assert.That(frames[i].Flags, Is.EqualTo(expected[i].Flags));
                Assert.That(frames[i].Target, Is.EqualTo(expected[i].Target));
                Assert.That(frames[i].ExecutionGasLimit, Is.EqualTo(expected[i].ExecutionGasLimit));
                Assert.That(frames[i].StateGasLimit, Is.EqualTo(expected[i].StateGasLimit));
                Assert.That(frames[i].Value, Is.EqualTo(expected[i].Value));
                Assert.That(frames[i].Data, Is.SequenceEqualTo(expected[i].Data));
            }
        }
    }
}
