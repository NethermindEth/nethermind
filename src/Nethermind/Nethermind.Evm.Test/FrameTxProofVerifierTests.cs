// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Security.Cryptography;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>The EIP-8141 protocol verifiers, which halt any message call, and <see cref="FrameTxProofVerifier"/>, the pool's
/// direct evaluation of the proof frames that target them.</summary>
public class FrameTxProofVerifierTests : VirtualMachineTestsBase
{
    private const ulong CallGasSlack = 10_000;
    private const ulong TxGasLimit = 1_000_000;

    private static readonly ValueHash256 Message = Keccak.Compute("message").ValueHash256;
    private static readonly byte[] LeanPublicKey = Patterned(Eip8141Constants.LeanSphincsPublicKeySize, 0x80);
    private static readonly byte[] LeanSignature = Patterned(Eip8141Constants.LeanSphincsSignatureSize, 0);
    private static readonly byte[] LeanMessage = [.. Message.Bytes, 0, 0, 0, 0];

    private readonly FakeLeanSphincsVerifier _leanVerifier = new();

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.AmsterdamBlockTimestamp;
    protected override ISpecProvider SpecProvider { get; } = new TestSpecProvider(Eip8141Prototype.Instance);

    public override void Setup()
    {
        base.Setup();
        _leanVerifier.Fault = null;
        Dictionary<AddressAsKey, CodeInfo> precompiles = new(new EthereumPrecompileProvider().GetPrecompiles())
        {
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsProtocolVerifier(_leanVerifier))
        };
        _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, SpecProvider, TestState, Machine,
            new CacheCodeInfoRepository(TestState, new FixedPrecompileProvider(precompiles.ToFrozenDictionary()), new StaticCodeCache(16)),
            LimboLogs.Instance);
    }

    [TestCaseSource(nameof(ValidInputs))]
    public void ProtocolVerifier_ValidProof_Succeeds(Address verifier, byte[] input) =>
        Assert.That(Verifier(verifier).Run(input, Spec).IsSuccess, Is.True);

    [TestCaseSource(nameof(InvalidInputs))]
    public void ProtocolVerifier_InvalidProof_Fails(Address verifier, byte[] input) =>
        Assert.That(Verifier(verifier).Run(input, Spec).IsSuccess, Is.False);

    /// <summary>EIP-8141 § Protocol Verifiers: claim-only, so no spec lists one as a precompile.</summary>
    [Test]
    public void ProtocolVerifier_ReportsItsCostAsBaseGasAndIsNoPrecompile(
        [Values(0x81a1, 0x81a2, 0x81a3)] int address)
    {
        Address verifier = Address.FromNumber((UInt256)address);
        IPrecompile protocolVerifier = FrameTxProofVerifier.GetProtocolVerifier(verifier)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Eip8141Constants.IsProtocolVerifier(verifier), Is.True);
            Assert.That(protocolVerifier.BaseGasCost(Spec), Is.EqualTo(VerifierGas(verifier)));
            Assert.That(protocolVerifier.DataGasCost(new byte[64], Spec), Is.Zero);
            Assert.That(Spec.IsPrecompile(verifier), Is.False);
        }
    }

    /// <summary>The registry holds exactly the spec's three verifiers, and the layers that cannot see it recognise the same
    /// addresses.</summary>
    [Test]
    public void ProtocolVerifiers_AreExactlyTheThreeSpecVerifiers()
    {
        Address[] expected = [Address.FromNumber(0x81a1), Address.FromNumber(0x81a2), Address.FromNumber(0x81a3)];
        List<Address> registered = [];
        foreach (KeyValuePair<AddressAsKey, IProtocolVerifier> verifier in FrameTxProofVerifier.ProtocolVerifiers) registered.Add(verifier.Key);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registered, Is.EquivalentTo(expected));
            Assert.That(Eip8141Constants.ProtocolVerifierAddresses.ToArray(), Is.EquivalentTo(expected));
            Assert.That(Array.TrueForAll(expected, static verifier => verifier.CouldBePrecompile()), Is.True,
                "IsProtocolVerifier short-circuits on the precompile shape");
        }
    }

    /// <summary>A leanSPHINCS verifier that cannot reach a verdict is a fault of the node, so it escapes rather than failing
    /// the claim.</summary>
    [Test]
    public void LeanSphincsVerifier_NativeBackendFault_Escapes()
    {
        _leanVerifier.Fault = new LeanBackendException("backend missing");

        Assert.That(() => Verifier(Eip8141Constants.LeanSphincsVerifierAddress).Run(LeanInput(), Spec), Throws.TypeOf<LeanBackendException>());
    }

    /// <summary>EIP-8141 § Protocol Verifiers: any message call to one halts, consuming the gas given to it, even with a
    /// valid proof as its input and whatever code its account holds.</summary>
    [Test]
    public void CallToProtocolVerifier_HaltsConsumingItsGas(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction call)
    {
        Address verifier = Eip8141Constants.Secp256k1VerifierAddress;
        byte[] input = Secp256k1Input();
        ulong callGas = Eip8141Constants.Secp256k1VerifierGasCost + CallGasSlack;

        (bool succeeded, _, ulong spent) = CallVerifier(verifier, input, callGas, call);
        DelegateToStop(verifier);
        (bool delegatedSucceeded, _, ulong delegatedSpent) = CallVerifier(verifier, input, callGas, call);
        (_, _, ulong spentWithMoreGas) = CallVerifier(verifier, input, callGas + CallGasSlack, call);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(succeeded, Is.False);
            Assert.That(delegatedSucceeded, Is.False);
            Assert.That(delegatedSpent, Is.EqualTo(spent), "a verifier's stored delegation costs no access gas");
            Assert.That(spentWithMoreGas - spent, Is.EqualTo(CallGasSlack), "every unit given is consumed");
        }
    }

    [Test]
    public void VerifyProtocolVerifierClaims_ProofsThatHold_ReturnTrue()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA),
            P256Proof(Message),
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 1),
            FrameTxTestFrames.SelfVerify());
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        bool holds = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, preempt: null, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.True, error);
            Assert.That(preempted, Is.False);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void VerifyProtocolVerifierClaims_SigHashChangedAfterSigning_ClaimDoesNotHold()
    {
        // Mutating a blob field after signing must invalidate the proof, proving the signature hash covers it.
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.SelfVerify());
        tx.BlobVersionedHashes = [BlobVersionedHash(0x01)];
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        tx.BlobVersionedHashes = [BlobVersionedHash(0x02)];

        AssertDoesNotHold(tx);
    }

    [TestCase(0UL, true, TestName = "VerifyProtocolVerifierClaims_LimitCoversWarmAccessAndPrecompile_Holds")]
    [TestCase(1UL, false, TestName = "VerifyProtocolVerifierClaims_LimitOneShort_DoesNotHold")]
    public void VerifyProtocolVerifierClaims_ChargesTheWarmAccessAndThePrecompile(ulong shortfall, bool holds)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 1, FrameTxTestFrames.Secp256k1ProofGas - shortfall),
            FrameTxTestFrames.SelfVerify());

        bool result = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, preempt: null, out _, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(holds));
            Assert.That(error, holds ? Is.Null : Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
        }
    }

    [TestCaseSource(nameof(InvalidCurveInputs))]
    public void VerifyProtocolVerifierClaims_InvalidProof_DoesNotHold(Address verifier, byte[] input)
    {
        TxFrame proof = new(FrameMode.Proof, FrameFlags.None, verifier, VerifierGas(verifier) + Eip8038Constants.WarmAccess, UInt256.Zero, input);
        AssertDoesNotHold(FrameTxTestFrames.FrameTx(TestItem.AddressA, proof, FrameTxTestFrames.SelfVerify()));
    }

    /// <summary>A protocol verifier gets the signature hash of that length for a <c>msg</c> of 32 or 40 zero bytes, and a zero
    /// <c>msg</c> of any other length as is.</summary>
    [Test]
    public void VerifyProtocolVerifierClaims_ZeroMsg_ResolvesOnlyAt32Or40Bytes([Values(32, 33, 39, 40, 41, 64)] int msgLength)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Proof(Eip8141Constants.P256VerifierAddress, TestItem.AddressA.Bytes, new byte[msgLength], [0xde, 0xad], TxGasLimit),
            FrameTxTestFrames.SelfVerify());
        byte[] expected = new byte[msgLength];
        if (msgLength is 32 or 40) FrameTxSigHash.Compute(tx, expected);
        MsgRecordingVerifier recording = new();

        bool holds = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, preempt: null, out _, out string? error, protocolVerifiers: _ => recording);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.True, error);
            Assert.That(recording.Msg, Is.EqualTo(expected));
        }
    }

    /// <summary>A contract verifier's claim depends on state, so only execution can evaluate it.</summary>
    [Test]
    public void VerifyProtocolVerifierClaims_ContractVerifier_IsLeftToExecution()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Proof(TestItem.AddressC, TestItem.AddressA.Bytes, Message.Bytes, [0xde, 0xad], 50_000),
            FrameTxTestFrames.SelfVerify());

        Assert.That(FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, preempt: null, out _, out string? error), Is.True, error);
    }

    [Test]
    public void VerifyProtocolVerifierClaims_Preempted_StopsBeforeTheSecondEvaluationWithoutAVerdict()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Proof(TestItem.AddressC, TestItem.AddressA.Bytes, Message.Bytes, [0xde, 0xad], 50_000),
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyA, 1),
            MismatchedSignerProof(),
            FrameTxTestFrames.SelfVerify());
        int polls = 0;

        bool holds = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, () => ++polls > 0, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.False);
            Assert.That(preempted, Is.True);
            Assert.That(error, Is.Null, "a preempted evaluation reached no verdict");
            Assert.That(polls, Is.EqualTo(1), "neither the contract verifier's frame nor the first evaluation is polled");
        }
    }

    [TestCase(1, true, TestName = "VerifyProtocolVerifierClaims_SingleProof_IsNeverPreempted")]
    [TestCase(3, false, TestName = "VerifyProtocolVerifierClaims_NotPreempted_PollsBeforeEachLaterEvaluation")]
    public void VerifyProtocolVerifierClaims_NotPreempted_PollsBeforeEachLaterEvaluation(int proofCount, bool requestPreemption)
    {
        TxFrame[] proofs = [FrameTxTestFrames.DigestProof(TestItem.PrivateKeyA, 1), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 2), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 3)];
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, [.. proofs[..proofCount], FrameTxTestFrames.SelfVerify()]);
        int polls = 0;

        bool holds = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, () =>
        {
            polls++;
            return requestPreemption;
        }, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.True, error);
            Assert.That(preempted, Is.False);
            Assert.That(polls, Is.EqualTo(proofCount - 1));
        }
    }

    private void AssertDoesNotHold(Transaction tx)
    {
        bool holds = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Spec, preempt: null, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.False);
            Assert.That(preempted, Is.False);
            Assert.That(error, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
        }
    }

    /// <summary>Calls <paramref name="verifier"/> by <paramref name="call"/> with <paramref name="input"/> and <paramref name="callGas"/>.</summary>
    /// <returns>Whether the call succeeded, the word it returned, and the gas the transaction spent.</returns>
    /// <remarks>The output lands past the input, so a failed call leaves no input bytes to be mistaken for it.</remarks>
    private (bool Succeeded, UInt256 Word, ulong GasSpent) CallVerifier(Address verifier, byte[] input, ulong callGas, Instruction call)
    {
        int outputOffset = (input.Length + 31) / 32 * 32;
        Prepare prepare = Prepare.EvmCode
            .StoreDataInMemory(0, input)
            .PushData(32)
            .PushData(outputOffset)
            .PushData(input.Length)
            .PushData(0);
        if (call is Instruction.CALL or Instruction.CALLCODE) prepare = prepare.PushData(0);
        byte[] code = prepare
            .PushData(verifier)
            .PushData((UInt256)callGas)
            .Op(call)
            .PushData(outputOffset + 32)
            .Op(Instruction.MSTORE)
            .PushData(64)
            .PushData(outputOffset)
            .Op(Instruction.RETURN)
            .Done;

        TestAllTracerWithOutput tracer = Execute(Activation, TxGasLimit, code);
        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success), tracer.Error);
        byte[] output = tracer.ReturnValue!;
        return (!new UInt256(output.AsSpan(32, 32), isBigEndian: true).IsZero, new UInt256(output.AsSpan(0, 32), isBigEndian: true), tracer.GasSpent);
    }

    private void DelegateToStop(Address account)
    {
        Address stop = TestItem.AddressE;
        TestState.CreateAccount(stop, UInt256.Zero);
        TestState.InsertCode(stop, Prepare.EvmCode.STOP().Done, Spec);
        TestState.CreateAccount(account, UInt256.Zero);
        byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. stop.Bytes];
        TestState.InsertCode(account, delegation, Spec);
    }

    private IPrecompile Verifier(Address verifier) =>
        verifier == Eip8141Constants.LeanSphincsVerifierAddress ? new LeanSphincsProtocolVerifier(_leanVerifier) : FrameTxProofVerifier.GetProtocolVerifier(verifier)!;

    private static ulong VerifierGas(Address verifier) =>
        verifier == Eip8141Constants.Secp256k1VerifierAddress ? Eip8141Constants.Secp256k1VerifierGasCost
        : verifier == Eip8141Constants.P256VerifierAddress ? Eip8141Constants.P256VerifierGasCost
        : Eip8141Constants.LeanSphincsVerifierGasCost;

    private static IEnumerable<TestCaseData> ValidInputs()
    {
        yield return new TestCaseData(Eip8141Constants.Secp256k1VerifierAddress, Secp256k1Input()).SetArgDisplayNames("SECP256K1_VERIFIER");
        yield return new TestCaseData(Eip8141Constants.P256VerifierAddress, P256Proof(Message).Data.ToArray()).SetArgDisplayNames("P256_VERIFIER");
        yield return new TestCaseData(Eip8141Constants.LeanSphincsVerifierAddress, LeanInput()).SetArgDisplayNames("LEANSPHINCS_VERIFIER");
    }

    private static IEnumerable<TestCaseData> InvalidInputs()
    {
        const int h = TxFrame.ClaimHeaderLength;
        Address secp = Eip8141Constants.Secp256k1VerifierAddress;
        byte[] valid = Secp256k1Input();
        yield return Invalid(secp, "short", valid[..^1]);
        yield return Invalid(secp, "long", [.. valid, 0]);
        yield return Invalid(secp, "high s", Mutate(valid, input =>
        {
            input[h + 64] ^= 1;
            (SecP256k1Curve.N - new UInt256(input.AsSpan(h + 97, 32), isBigEndian: true)).ToBigEndian(input.AsSpan(h + 97, 32));
        }));
        yield return Invalid(secp, "r zero", Mutate(valid, input => input.AsSpan(h + 65, 32).Clear()));
        yield return Invalid(secp, "v 2", Mutate(valid, input => input[h + 64] = 2));
        yield return Invalid(secp, "v 27", Mutate(valid, input => input[h + 64] += 27));
        yield return Invalid(secp, "wrong key", Mutate(valid, input => TestItem.AddressC.Bytes.CopyTo(input.AsSpan(h + 12, Address.Size))));
        yield return Invalid(secp, "wrong msg", Mutate(valid, input => input[h + 63] ^= 1));
        yield return Invalid(secp, "key length 33", FrameTxTestFrames.ProofData([0, .. new byte[12], .. TestItem.AddressB.Bytes], Message.Bytes, valid[TxFrame.MinClaimLength..]));
        yield return Invalid(secp, "msg length 40", FrameTxTestFrames.ProofData(TestItem.AddressB.Bytes, [.. Message.Bytes, .. new byte[8]], valid[TxFrame.MinClaimLength..]));

        Address p256 = Eip8141Constants.P256VerifierAddress;
        byte[] validP256 = P256Proof(Message).Data.ToArray();
        yield return Invalid(p256, "short", validP256[..^1]);
        yield return Invalid(p256, "long", [.. validP256, 0]);
        yield return Invalid(p256, "high s", Mutate(validP256, input =>
            (SecP256r1Curve.N - new UInt256(input.AsSpan(h + 96, 32), isBigEndian: true)).ToBigEndian(input.AsSpan(h + 96, 32))));
        yield return Invalid(p256, "r zero", Mutate(validP256, input => input.AsSpan(h + 64, 32).Clear()));
        yield return Invalid(p256, "wrong msg", Mutate(validP256, input => input[h + 63] ^= 1));
        yield return Invalid(p256, "key not keccak(qx || qy)", Mutate(validP256, input => input[h + 31] ^= 1));
        yield return Invalid(p256, "key with non-zero padding", Mutate(validP256, input => input[h] = 1));

        Address lean = Eip8141Constants.LeanSphincsVerifierAddress;
        byte[] validLean = LeanInput();
        const int leanMsg = h + Eip8141Constants.LeanSphincsPublicKeySize;
        yield return Invalid(lean, "short", validLean[..^1]);
        yield return Invalid(lean, "long", [.. validLean, 0]);
        yield return Invalid(lean, "wrong msg", Mutate(validLean, input => input[leanMsg + 31] ^= 1));
        yield return Invalid(lean, "wrong pk", Mutate(validLean, input => input[h] ^= 1));
        yield return Invalid(lean, "key length 32", FrameTxTestFrames.ProofData(Keccak.Compute(LeanPublicKey).Bytes, Message.Bytes, LeanSignature));
        yield return Invalid(lean, "wrong signature", Mutate(validLean, input => input[leanMsg + Hash256.Size] ^= 1));

        static TestCaseData Invalid(Address verifier, string name, byte[] input) =>
            new TestCaseData(verifier, input).SetArgDisplayNames(verifier == Eip8141Constants.Secp256k1VerifierAddress ? "SECP256K1_VERIFIER"
                : verifier == Eip8141Constants.P256VerifierAddress ? "P256_VERIFIER" : "LEANSPHINCS_VERIFIER", name);

        static byte[] Mutate(byte[] valid, Action<byte[]> mutate)
        {
            byte[] input = (byte[])valid.Clone();
            mutate(input);
            return input;
        }
    }

    /// <summary>The invalid inputs of the curve verifiers; the direct evaluation of a leanSPHINCS claim uses the native verifier.</summary>
    private static IEnumerable<TestCaseData> InvalidCurveInputs()
    {
        foreach (TestCaseData data in InvalidInputs())
        {
            if ((Address)data.Arguments[0]! != Eip8141Constants.LeanSphincsVerifierAddress) yield return data;
        }
    }

    private static byte[] Secp256k1Input() =>
        FrameTxTestFrames.ProofData(TestItem.AddressB.Bytes, Message.Bytes,
            FrameTxTestFrames.Secp256k1SignatureBytes(new Ecdsa().Sign(TestItem.PrivateKeyB, in Message)));

    private static byte[] LeanInput() =>
        FrameTxTestFrames.ProofData(LeanPublicKey, Message.Bytes, LeanSignature);

    private static byte[] Patterned(int length, byte first)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(first + i);
        return bytes;
    }

    /// <summary>A P-256 proof frame by a fresh key over <paramref name="msg"/>, its <c>s</c> normalized to the low half.</summary>
    private static TxFrame P256Proof(ValueHash256 msg)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters publicKey = key.ExportParameters(includePrivateParameters: false);
        byte[] proof = new byte[Eip8141Constants.P256ProofLength];
        key.SignHash(msg.Bytes).CopyTo(proof.AsSpan()); // IEEE P1363: r || s
        UInt256 s = new(proof.AsSpan(32, 32), isBigEndian: true);
        if (s > SecP256r1Curve.HalfN) (SecP256r1Curve.N - s).ToBigEndian(proof.AsSpan(32, 32));
        publicKey.Q.X.AsSpan().CopyTo(proof.AsSpan(96 - publicKey.Q.X!.Length));
        publicKey.Q.Y.AsSpan().CopyTo(proof.AsSpan(128 - publicKey.Q.Y!.Length));
        Address signer = new(Keccak.Compute(proof.AsSpan(64)).Bytes[12..]);
        return FrameTxTestFrames.Proof(Eip8141Constants.P256VerifierAddress, signer.Bytes, msg.Bytes, proof,
            Eip8038Constants.WarmAccess + Eip8141Constants.P256VerifierGasCost);
    }

    /// <summary>A canonical secp256k1 proof over the canonical signature hash that recovers to an address other than its key.</summary>
    /// <remarks><c>1^3 + 7</c> is a quadratic residue, so <c>r = 1</c> recovers rather than failing verification.</remarks>
    private static TxFrame MismatchedSignerProof()
    {
        byte[] raw = new byte[Eip8141Constants.Secp256k1ProofLength];
        raw[32] = 1; // r = 1
        raw[64] = 1; // s = 1
        return FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.AddressB.Bytes, default, raw, FrameTxTestFrames.Secp256k1ProofGas);
    }

    private static byte[] BlobVersionedHash(byte fill)
    {
        byte[] hash = new byte[Hash256.Size];
        hash.AsSpan().Fill(fill);
        return hash;
    }

    /// <summary>Accepts the one leanSPHINCS signature these tests sign with, or throws <see cref="Fault"/>.</summary>
    private sealed class FakeLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public Exception? Fault { get; set; }

        public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
            Fault is null
                ? publicKey.SequenceEqual(LeanPublicKey) && message.SequenceEqual(LeanMessage) && signature.SequenceEqual(LeanSignature)
                : throw Fault;
    }

    /// <summary>Accepts every claim and keeps the resolved <c>msg</c> it was last given.</summary>
    private sealed class MsgRecordingVerifier : IProtocolVerifier
    {
        public byte[]? Msg { get; private set; }

        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 0;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => Array.Empty<byte>();

        public bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> msg, ReadOnlySpan<byte> proof, in ValueHash256 proofDigest, IReleaseSpec spec)
        {
            Msg = msg.ToArray();
            return true;
        }
    }

    private sealed class FixedPrecompileProvider(FrozenDictionary<AddressAsKey, CodeInfo> precompiles) : IPrecompileProvider
    {
        public FrozenDictionary<AddressAsKey, CodeInfo> GetPrecompiles() => precompiles;
    }
}
