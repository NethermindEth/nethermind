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
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>The EIP-8141 verifier precompiles, called from the EVM, and <see cref="FrameTxProofVerifier"/>, the pool's
/// direct evaluation of the proof frames that target them.</summary>
public class FrameTxProofVerifierTests : VirtualMachineTestsBase
{
    private const ulong CallGasSlack = 10_000;
    private const ulong TxGasLimit = 1_000_000;

    private static readonly ValueHash256 Message = Keccak.Compute("message").ValueHash256;
    private static readonly ValueHash256 LeanKey = Keccak.Compute("lean key").ValueHash256;
    private static readonly byte[] LeanSignature = LeanSignatureBytes();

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
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsVerifierPrecompile(_leanVerifier))
        };
        _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, SpecProvider, TestState, Machine,
            new CacheCodeInfoRepository(TestState, new FixedPrecompileProvider(precompiles.ToFrozenDictionary()), new StaticCodeCache(16)),
            LimboLogs.Instance);
    }

    [TestCaseSource(nameof(ValidInputs))]
    public void VerifierPrecompile_ValidProof_ReturnsTheWordOneOnExactlyItsGas(Address verifier, byte[] input)
    {
        (bool succeeded, UInt256 word, _) = CallVerifier(verifier, input, PrecompileGas(verifier));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(succeeded, Is.True);
            Assert.That(word, Is.EqualTo(UInt256.One));
        }
    }

    [TestCaseSource(nameof(ValidInputs))]
    public void VerifierPrecompile_ValidProofGivenLessThanItsGas_Fails(Address verifier, byte[] input)
    {
        (bool succeeded, _, _) = CallVerifier(verifier, input, PrecompileGas(verifier) - 1);

        Assert.That(succeeded, Is.False);
    }

    /// <summary>A failed verification consumes all the gas it was given, so the success path, given the same gas over an
    /// input of the same length, consumes the precompile's cost and nothing more.</summary>
    [TestCaseSource(nameof(ValidInputs))]
    public void VerifierPrecompile_ValidProof_ConsumesExactlyItsGas(Address verifier, byte[] input)
    {
        ulong callGas = PrecompileGas(verifier) + CallGasSlack;
        byte[] wrongMsg = (byte[])input.Clone();
        wrongMsg[63] ^= 1;

        (bool succeeded, _, ulong spent) = CallVerifier(verifier, input, callGas);
        (bool failed, _, ulong failedSpent) = CallVerifier(verifier, wrongMsg, callGas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(succeeded, Is.True);
            Assert.That(failed, Is.False);
            Assert.That(failedSpent - spent, Is.EqualTo(callGas - PrecompileGas(verifier)));
        }
    }

    [TestCaseSource(nameof(InvalidInputs))]
    public void VerifierPrecompile_InvalidProof_FailsConsumingAllGas(Address verifier, byte[] input)
    {
        ulong callGas = PrecompileGas(verifier) + CallGasSlack;

        (bool succeeded, _, ulong spent) = CallVerifier(verifier, input, callGas);
        (_, _, ulong spentWithMoreGas) = CallVerifier(verifier, input, callGas + CallGasSlack);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(succeeded, Is.False);
            Assert.That(spentWithMoreGas - spent, Is.EqualTo(CallGasSlack), "every unit given is consumed");
        }
    }

    [Test]
    public void VerifierPrecompile_ReportsItsCostAsBaseGasAndNoDataGas(
        [Values(0x81a1, 0x81a2, 0x81a3)] int address)
    {
        Address verifier = Address.FromNumber((UInt256)address);
        IPrecompile precompile = FrameTxProofVerifier.GetVerifierPrecompile(verifier)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Eip8141Constants.IsVerifierPrecompile(verifier), Is.True);
            Assert.That(precompile.BaseGasCost(Spec), Is.EqualTo(PrecompileGas(verifier)));
            Assert.That(precompile.DataGasCost(new byte[64], Spec), Is.Zero);
            Assert.That(Spec.IsPrecompile(verifier), Is.True, "active with EIP-8141");
            Assert.That(Amsterdam.Instance.IsPrecompile(verifier), Is.False, "inactive without EIP-8141");
        }
    }

    /// <summary>A leanSPHINCS verifier that cannot reach a verdict is a fault of the node, so it escapes the call rather
    /// than failing it.</summary>
    [Test]
    public void LeanSphincsVerifier_NativeBackendFault_EscapesTheCall()
    {
        _leanVerifier.Fault = new NativeLeanBackendException("backend missing");

        Assert.That(() => CallVerifier(Eip8141Constants.LeanSphincsVerifierAddress, LeanInput(), PrecompileGas(Eip8141Constants.LeanSphincsVerifierAddress)),
            Throws.TypeOf<NativeLeanBackendException>());
    }

    [Test]
    public void VerifyPrecompileClaims_ProofsThatHold_ReturnTrue()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA),
            P256Proof(Message),
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 1),
            FrameTxTestFrames.SelfVerify());
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        bool holds = FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, preempt: null, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.True, error);
            Assert.That(preempted, Is.False);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void VerifyPrecompileClaims_SigHashChangedAfterSigning_ClaimDoesNotHold()
    {
        // Mutating a blob field after signing must invalidate the proof, proving the signature hash covers it.
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.SelfVerify());
        tx.BlobVersionedHashes = [BlobVersionedHash(0x01)];
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        tx.BlobVersionedHashes = [BlobVersionedHash(0x02)];

        AssertDoesNotHold(tx);
    }

    [TestCase(0UL, true, TestName = "VerifyPrecompileClaims_LimitCoversWarmAccessAndPrecompile_Holds")]
    [TestCase(1UL, false, TestName = "VerifyPrecompileClaims_LimitOneShort_DoesNotHold")]
    public void VerifyPrecompileClaims_ChargesTheWarmAccessAndThePrecompile(ulong shortfall, bool holds)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 1, FrameTxTestFrames.Secp256k1ProofGas - shortfall),
            FrameTxTestFrames.SelfVerify());

        bool result = FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, preempt: null, out _, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(holds));
            Assert.That(error, holds ? Is.Null : Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
        }
    }

    [TestCaseSource(nameof(InvalidCurveInputs))]
    public void VerifyPrecompileClaims_InvalidProof_DoesNotHold(Address verifier, byte[] input)
    {
        TxFrame proof = new(FrameMode.Proof, FrameFlags.None, verifier, PrecompileGas(verifier) + Eip8038Constants.WarmAccess, UInt256.Zero, input);
        AssertDoesNotHold(FrameTxTestFrames.FrameTx(TestItem.AddressA, proof, FrameTxTestFrames.SelfVerify()));
    }

    /// <summary>A contract verifier's claim depends on state, so only execution can evaluate it.</summary>
    [Test]
    public void VerifyPrecompileClaims_ContractVerifier_IsLeftToExecution()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Proof(TestItem.AddressC, TestItem.AddressA.Bytes, Message.Bytes, [0xde, 0xad], 50_000),
            FrameTxTestFrames.SelfVerify());

        Assert.That(FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, preempt: null, out _, out string? error), Is.True, error);
    }

    [Test]
    public void VerifyPrecompileClaims_VerifierInactiveAtTheSpec_IsLeftToExecution()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, MismatchedSignerProof(), FrameTxTestFrames.SelfVerify());

        Assert.That(FrameTxProofVerifier.VerifyPrecompileClaims(tx, Amsterdam.Instance, preempt: null, out _, out string? error), Is.True, error);
    }

    [Test]
    public void VerifyPrecompileClaims_Preempted_StopsBeforeTheSecondEvaluationWithoutAVerdict()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            FrameTxTestFrames.Proof(TestItem.AddressC, TestItem.AddressA.Bytes, Message.Bytes, [0xde, 0xad], 50_000),
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyA, 1),
            MismatchedSignerProof(),
            FrameTxTestFrames.SelfVerify());
        int polls = 0;

        bool holds = FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, () => ++polls > 0, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.False);
            Assert.That(preempted, Is.True);
            Assert.That(error, Is.Null, "a preempted evaluation reached no verdict");
            Assert.That(polls, Is.EqualTo(1), "neither the contract verifier's frame nor the first evaluation is polled");
        }
    }

    [TestCase(1, true, TestName = "VerifyPrecompileClaims_SingleProof_IsNeverPreempted")]
    [TestCase(3, false, TestName = "VerifyPrecompileClaims_NotPreempted_PollsBeforeEachLaterEvaluation")]
    public void VerifyPrecompileClaims_NotPreempted_PollsBeforeEachLaterEvaluation(int proofCount, bool requestPreemption)
    {
        TxFrame[] proofs = [FrameTxTestFrames.DigestProof(TestItem.PrivateKeyA, 1), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 2), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 3)];
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, [.. proofs[..proofCount], FrameTxTestFrames.SelfVerify()]);
        int polls = 0;

        bool holds = FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, () =>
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
        bool holds = FrameTxProofVerifier.VerifyPrecompileClaims(tx, Spec, preempt: null, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(holds, Is.False);
            Assert.That(preempted, Is.False);
            Assert.That(error, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
        }
    }

    /// <summary>STATICCALLs <paramref name="verifier"/> with <paramref name="input"/> and <paramref name="callGas"/>.</summary>
    /// <returns>Whether the call succeeded, the word it returned, and the gas the transaction spent.</returns>
    /// <remarks>The output lands past the input, so a failed call leaves no input bytes to be mistaken for it, and every
    /// call of one input length expands memory alike.</remarks>
    private (bool Succeeded, UInt256 Word, ulong GasSpent) CallVerifier(Address verifier, byte[] input, ulong callGas)
    {
        int outputOffset = (input.Length + 31) / 32 * 32;
        byte[] code = Prepare.EvmCode
            .StoreDataInMemory(0, input)
            .PushData(32)
            .PushData(outputOffset)
            .PushData(input.Length)
            .PushData(0)
            .PushData(verifier)
            .PushData((UInt256)callGas)
            .Op(Instruction.STATICCALL)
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

    private static ulong PrecompileGas(Address verifier) =>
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
        Address secp = Eip8141Constants.Secp256k1VerifierAddress;
        byte[] valid = Secp256k1Input();
        yield return Invalid(secp, "short", valid[..^1]);
        yield return Invalid(secp, "long", [.. valid, 0]);
        yield return Invalid(secp, "high s", Mutate(valid, input =>
        {
            input[64] ^= 1;
            (SecP256k1Curve.N - new UInt256(input.AsSpan(97, 32), isBigEndian: true)).ToBigEndian(input.AsSpan(97, 32));
        }));
        yield return Invalid(secp, "r zero", Mutate(valid, input => input.AsSpan(65, 32).Clear()));
        yield return Invalid(secp, "v 2", Mutate(valid, input => input[64] = 2));
        yield return Invalid(secp, "v 27", Mutate(valid, input => input[64] += 27));
        yield return Invalid(secp, "wrong key", Mutate(valid, input => TestItem.AddressC.Bytes.CopyTo(input.AsSpan(12, Address.Size))));
        yield return Invalid(secp, "wrong msg", Mutate(valid, input => input[63] ^= 1));

        Address p256 = Eip8141Constants.P256VerifierAddress;
        byte[] validP256 = P256Proof(Message).Data.ToArray();
        yield return Invalid(p256, "short", validP256[..^1]);
        yield return Invalid(p256, "long", [.. validP256, 0]);
        yield return Invalid(p256, "high s", Mutate(validP256, input =>
            (SecP256r1Curve.N - new UInt256(input.AsSpan(96, 32), isBigEndian: true)).ToBigEndian(input.AsSpan(96, 32))));
        yield return Invalid(p256, "r zero", Mutate(validP256, input => input.AsSpan(64, 32).Clear()));
        yield return Invalid(p256, "wrong msg", Mutate(validP256, input => input[63] ^= 1));
        yield return Invalid(p256, "key not keccak(qx || qy)", Mutate(validP256, input => input[31] ^= 1));
        yield return Invalid(p256, "key with non-zero padding", Mutate(validP256, input => input[0] = 1));

        Address lean = Eip8141Constants.LeanSphincsVerifierAddress;
        byte[] validLean = LeanInput();
        yield return Invalid(lean, "short", validLean[..^1]);
        yield return Invalid(lean, "long", [.. validLean, 0]);
        yield return Invalid(lean, "wrong msg", Mutate(validLean, input => input[63] ^= 1));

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

    private static byte[] LeanInput() => FrameTxTestFrames.ProofData(LeanKey.Bytes, Message.Bytes, LeanSignature);

    private static byte[] LeanSignatureBytes()
    {
        byte[] signature = new byte[Eip8141Constants.LeanSphincsSignatureSize];
        for (int i = 0; i < signature.Length; i++) signature[i] = (byte)i;
        return signature;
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

        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
            Fault is null
                ? publicKey == LeanKey && message == Message && signature.SequenceEqual(LeanSignature)
                : throw Fault;
    }

    private sealed class FixedPrecompileProvider(FrozenDictionary<AddressAsKey, CodeInfo> precompiles) : IPrecompileProvider
    {
        public FrozenDictionary<AddressAsKey, CodeInfo> GetPrecompiles() => precompiles;
    }
}
