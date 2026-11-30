// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.TxPool.Test;

public class FrameTxPayerResolverTests
{
    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Sponsor = TestItem.AddressB;

    // expectedOutcome is boxed FrameTxPayerOutcome; the enum is internal so it cannot appear in this public signature.
    [TestCaseSource(nameof(OutcomeCases))]
    public void Resolve_OutcomeMatrix(Func<TestReadOnlyStateProvider, Transaction> build, object expectedOutcome, Address? expectedPayer)
    {
        TestReadOnlyStateProvider state = new();
        Transaction tx = build(state);

        FrameTxPayerResolution resolution = Resolve(tx, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolution.Outcome, Is.EqualTo(expectedOutcome));
            Assert.That(resolution.Payer, Is.EqualTo(expectedPayer));
        }
    }

    private static FrameTxPayerResolution Resolve(Transaction tx, TestReadOnlyStateProvider state)
    {
        // As every production caller does: a missing sender is normalised to the empty account, never left
        // as the zeroed out-value, whose IsNull the resolver would then answer on.
        if (!state.TryGetAccount(tx.SenderAddress!, out AccountStruct senderAccount)) senderAccount = AccountStruct.TotallyEmpty;
        return FrameTxPayerResolver.Resolve(tx, senderAccount);
    }

    private static IEnumerable<TestCaseData> OutcomeCases()
    {
        yield return Case("SelfVerify_DefaultCodeSender_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.Resolved, Sender);

        // The sponsor's pay frame runs code unverified at admission, so a third party is never named natively.
        yield return Case("OnlyVerifyPay_DefaultCodeSponsor_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                DefaultCodeAccount(state, Sponsor);
                return FrameTx([SenderProof(), Secp256k1Proof(Sponsor), OnlyVerify(PrefixFrameGas), Pay(Sponsor, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // A following pay frame can name a sponsor if the sender's balance drops below max cost, so the
        // sender is not resolved natively — defer to simulation.
        yield return Case("SelfVerifyThenPay_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                DefaultCodeAccount(state, Sponsor);
                return FrameTx([SenderProof(), Secp256k1Proof(Sponsor), DefaultSelfVerify(0, PrefixFrameGas), Pay(Sponsor, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // A never-seen sender reads as default (empty) code, but approving payment also creates the
        // account, a state charge the frame's budget may not cover.
        yield return Case("SelfVerify_NonExistentSender_RequiresSimulation",
            _ => FrameTx([SenderProof(), DefaultSelfVerify(0, PrefixFrameGas)]),
            FrameTxPayerOutcome.RequiresSimulation, null);

        // Budgeting the creation charge covers the worst case, so the shortcut needs no lookup to know it.
        yield return Case("SelfVerify_NonExistentSenderBudgetingItsCreation_PayerIsSender",
            _ => FrameTx([SenderProof(), SelfVerifyWithStateGas((ulong)GasCostOf.NewAccountState)]),
            FrameTxPayerOutcome.Resolved, Sender);

        // The default code halts before it runs unless the frame can pay its target's warm access, so a
        // budget under that charge is not the provable success the shortcut stands on.
        yield return Case("SelfVerify_FrameBelowItsEntryCharge_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DefaultSelfVerify(0, Eip8038Constants.WarmAccess - 1)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        yield return Case("SelfVerify_FrameCoveringItsEntryCharge_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DefaultSelfVerify(0, Eip8038Constants.WarmAccess)]);
            }, FrameTxPayerOutcome.Resolved, Sender);

        // EIP-8250: a fresh key's slot is a state charge, and a frame budgeting none of it cannot afford
        // the set it declares.
        yield return Case("SelfVerify_NonceKeysWithoutStateGas_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                Transaction tx = FrameTx([SenderProof(), DefaultSelfVerify(0, PrefixFrameGas)]);
                tx.NonceKeys = [UInt256.One];
                return tx;
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // Pricing every key as a first use is the worst case, so a frame budgeting it needs no chain state.
        yield return Case("SelfVerify_NonceKeysBudgetingEveryKeyAsFirstUse_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                Transaction tx = FrameTx([SenderProof(), SelfVerifyWithStateGas(2 * (ulong)GasCostOf.SSetState)]);
                tx.NonceKeys = [UInt256.One, (UInt256)2];
                return tx;
            }, FrameTxPayerOutcome.Resolved, Sender);

        yield return Case("SelfVerify_NonceKeysOneSlotShortOfTheWorstCase_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                Transaction tx = FrameTx([SenderProof(), SelfVerifyWithStateGas(2 * (ulong)GasCostOf.SSetState - 1)]);
                tx.NonceKeys = [UInt256.One, (UInt256)2];
                return tx;
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // The empty set selects the account nonce and writes no NONCE_MANAGER slot, so it owes no state gas.
        yield return Case("SelfVerify_AccountNonceKeySet_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                Transaction tx = FrameTx([SenderProof(), DefaultSelfVerify(0, PrefixFrameGas)]);
                tx.NonceKeys = [];
                return tx;
            }, FrameTxPayerOutcome.Resolved, Sender);

        yield return Case("OnlyVerifyWithoutPay_NoPayer",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), OnlyVerify(PrefixFrameGas)]);
            }, FrameTxPayerOutcome.NoPayer, null);

        // NoPayer is code-independent: even a deployed sender cannot approve payment on a prefix with no
        // following pay frame.
        yield return Case("OnlyVerifyWithoutPay_DeployedCodeSender_NoPayer",
            state =>
            {
                DeployedCodeAccount(state, Sender);
                return FrameTx([SenderProof(), OnlyVerify(PrefixFrameGas)]);
            }, FrameTxPayerOutcome.NoPayer, null);

        // A leading deploy frame is skipped like the expiry frame, but it also falsifies the default-code
        // inference behind it: by the time the VERIFY frame runs, the deploy frame has installed code at
        // tx.sender, so the frame dispatches that contract rather than the default code.
        yield return Case("DeployThenSelfVerify_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DeployFrame(), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // At most one deploy frame is skipped, so the second one is the frame that must name the payer and
        // does not: the same layout RecognizedPrefixLength rejects, keeping resolution and pricing aligned.
        yield return Case("TwoDeploysThenSelfVerify_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DeployFrame(), DeployFrame(), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        yield return Case("DeployFrameOnly_NoPayer",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DeployFrame()]);
            }, FrameTxPayerOutcome.NoPayer, null);

        yield return Case("SelfVerify_DeployedCodeSender_RequiresSimulation",
            state =>
            {
                DeployedCodeAccount(state, Sender);
                return FrameTx([SenderProof(), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        yield return Case("OnlyVerifyPay_DeployedCodePaymaster_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                DeployedCodeAccount(state, Sponsor);
                return FrameTx([SenderProof(), Secp256k1Proof(Sponsor), OnlyVerify(PrefixFrameGas), Pay(Sponsor, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // The default code reverts unless its data names the sender's secp256k1 proof frame over the signature
        // hash. A claim shape it does not approve is not proof of invalidity, so each is deferred, not dropped.
        foreach ((string name, TxFrame[] frames) in DefaultCodeClaimMismatches())
        {
            yield return Case($"SelfVerify_{name}_RequiresSimulation",
                state =>
                {
                    DefaultCodeAccount(state, Sender);
                    return FrameTx(frames);
                }, FrameTxPayerOutcome.RequiresSimulation, null);
        }

        // Precompile-verified proof frames are evaluated, gas included, before resolution, so any number may lead.
        yield return Case("SelfVerify_DataNamingALaterProofFrame_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([P256Proof(), Secp256k1Proof(Sponsor), SenderProof(), DefaultSelfVerify(2, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.Resolved, Sender);

        // A contract verifier runs code ahead of the self relay, so its success is not provable from the frame list.
        yield return Case("ContractVerifiedProofThenSelfVerify_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([ContractProof(Sponsor), SenderProof(), DefaultSelfVerify(1, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        yield return Case("SenderVerifiedProofThenSelfVerify_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([ContractProof(verifier: null), SenderProof(), DefaultSelfVerify(1, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        yield return Case("ProofFramesOnly_NoPayer",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), Secp256k1Proof(Sponsor)]);
            }, FrameTxPayerOutcome.NoPayer, null);

        // A leading expiry_verify frame is skipped for shape matching; the self relay still resolves.
        yield return Case("ExpiryThenSelfVerify_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), ExpiryAt(9999), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.Resolved, Sender);

        yield return Case("ExpiryAfterSeveralProofFramesThenSelfVerify_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([Secp256k1Proof(Sponsor), SenderProof(), ExpiryAt(9999), DefaultSelfVerify(1, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.Resolved, Sender);

        // A skipped expiry frame still has to run ahead of the self relay, and its predeploy target owes a cold
        // account access plus the verifier's own draw before it can succeed.
        yield return Case("ExpiryAtItsExactCostThenSelfVerify_PayerIsSender",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), ExpiryAt(9999, Eip8141Constants.ExpiryFrameExecutionGas), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.Resolved, Sender);

        yield return Case("ExpiryOneGasBelowItsCostThenSelfVerify_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), ExpiryAt(9999, Eip8141Constants.ExpiryFrameExecutionGas - 1), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        // The only shape where both prefix skips apply; the deploy frame still forces simulation.
        yield return Case("ExpiryThenDeployThenSelfVerify_RequiresSimulation",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), ExpiryAt(9999), DeployFrame(), DefaultSelfVerify(0, PrefixFrameGas)]);
            }, FrameTxPayerOutcome.RequiresSimulation, null);

        yield return Case("ExpiryFrameOnly_NoPayer",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([ExpiryAt(9999)]);
            }, FrameTxPayerOutcome.NoPayer, null);

        yield return Case("ProofThenExpiryFrameOnly_NoPayer",
            state =>
            {
                DefaultCodeAccount(state, Sender);
                return FrameTx([SenderProof(), ExpiryAt(9999)]);
            }, FrameTxPayerOutcome.NoPayer, null);
    }

    private static IEnumerable<(string Name, TxFrame[] Frames)> DefaultCodeClaimMismatches()
    {
        yield return ("WithoutProofFrames", [DefaultSelfVerify(0, PrefixFrameGas)]);
        yield return ("EmptyVerifyData", [SenderProof(), SelfVerify(PrefixFrameGas)]);
        yield return ("TwoByteVerifyData", [SenderProof(), SelfVerifyWithData([0, 0])]);
        yield return ("DataNamingANonProofFrame", [SenderProof(), DefaultSelfVerify(1, PrefixFrameGas)]);
        yield return ("DataNamingAnotherKey", [Secp256k1Proof(Sponsor), DefaultSelfVerify(0, PrefixFrameGas)]);
        yield return ("DataNamingAnExplicitMsg", [Proof(Eip8141Constants.Secp256k1VerifierAddress, Sender.Bytes, ExplicitMsg,
            new byte[Eip8141Constants.Secp256k1ProofLength], Secp256k1ProofGas), DefaultSelfVerify(0, PrefixFrameGas)]);
        yield return ("DataNamingAP256ProofFrame", [P256Proof(), DefaultSelfVerify(0, PrefixFrameGas)]);
        yield return ("DataNamingAContractVerifiedProofFrame", [ContractProof(Sponsor), DefaultSelfVerify(0, PrefixFrameGas)]);
    }

    [Test]
    public void Resolve_Sponsored_DoesNotNamePayerFromUnverifiedSignature()
    {
        // A forged pay frame must not resolve to an arbitrary victim: its code is unverified at admission, so a
        // third-party payer is never named natively.
        TestReadOnlyStateProvider state = new();
        state.CreateAccount(Sender, wei: 0, nonce: 1);
        state.CreateAccount(Sponsor, wei: Eth(3), nonce: 0);
        Transaction tx = FrameTx([SenderProof(), Secp256k1Proof(Sponsor), OnlyVerify(PrefixFrameGas), Pay(Sponsor, PrefixFrameGas)]);

        FrameTxPayerResolution resolution = Resolve(tx, state);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolution.Outcome, Is.EqualTo(FrameTxPayerOutcome.RequiresSimulation));
            Assert.That(resolution.Payer, Is.Null);
        }
    }

    [Test]
    public void Resolve_DeployPrefix_AgreesWithValidationPricing()
    {
        // Admission pricing and payer resolution must recognise the same prefix, or they drift: both take the
        // deploy frame as part of it, pricing by charging for it and resolution by deferring to simulation.
        TestReadOnlyStateProvider state = new();
        DefaultCodeAccount(state, Sender);
        TxFrame proof = SenderProof();
        TxFrame deploy = DeployFrame();
        TxFrame selfVerify = DefaultSelfVerify(0, PrefixFrameGas);
        TxFrame trailing = new(FrameMode.Default, flags: FrameFlags.None, target: null, gasLimit: 5_000_000, UInt256.Zero, default);
        Transaction tx = FrameTx([proof, deploy, selfVerify, trailing]);

        FrameTxPayerResolution resolution = Resolve(tx, state);
        ulong verifyGas = FrameTxValidation.ValidationWorkGas(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolution.Outcome, Is.EqualTo(FrameTxPayerOutcome.RequiresSimulation));
            Assert.That(resolution.Payer, Is.Null);
            // Recognized-prefix pricing stops at the self_verify frame, excluding the trailing frame's gas.
            Assert.That(verifyGas, Is.EqualTo(proof.GasLimit + deploy.GasLimit + selfVerify.GasLimit));
        }
    }

    private static TestCaseData Case(string name, Func<TestReadOnlyStateProvider, Transaction> build, FrameTxPayerOutcome outcome, Address? payer) =>
        new TestCaseData(build, outcome, payer).SetName($"Resolve_{name}");

    private static UInt256 Eth(int amount) => (UInt256)amount * Unit.Ether;

    private static void DefaultCodeAccount(TestReadOnlyStateProvider state, Address address) =>
        state.CreateAccount(address, wei: Eth(1), nonce: 0);

    private static void DeployedCodeAccount(TestReadOnlyStateProvider state, Address address) =>
        state.InsertCode([0x60, 0x00], address);

    private static Transaction FrameTx(TxFrame[] frames) => FrameTxTestFrames.FrameTx(Sender, frames);

    private static readonly byte[] ExplicitMsg = [.. new byte[31], 1];

    private static TxFrame SenderProof() => Secp256k1Proof(Sender);

    private static TxFrame P256Proof() =>
        Proof(Eip8141Constants.P256VerifierAddress, Sender.Bytes, default, new byte[Eip8141Constants.P256ProofLength], PrefixFrameGas);

    /// <remarks>A null <paramref name="verifier"/> resolves to the sender, whose code then verifies the claim.</remarks>
    private static TxFrame ContractProof(Address? verifier) =>
        new(FrameMode.Proof, FrameFlags.None, verifier, PrefixFrameGas, UInt256.Zero, ProofData(Sender.Bytes, default, new byte[Eip8141Constants.Secp256k1ProofLength]));

    private static TxFrame SelfVerifyWithData(byte[] data) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, PrefixFrameGas, UInt256.Zero, data);

    private static TxFrame Frame(FrameMode mode) => new(mode, flags: FrameFlags.None, target: null, gasLimit: 50_000, UInt256.Zero, default);

    private static TxFrame SelfVerifyWithStateGas(ulong stateGasLimit) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, PrefixFrameGas, stateGasLimit, UInt256.Zero, new byte[] { 0 });

    private static TxFrame DeployFrame() => Frame(FrameMode.Default);
}
