// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Tests for EIP-7851: the SETSELFDELEGATE opcode and the 0xef0101 ECDSA-disabled delegation indicator.
/// </summary>
/// <remarks><see cref="VirtualMachineTestsBase.Recipient"/> is the delegated account: each test installs its delegation
/// as the recipient's code, so the transaction runs <see cref="Wallet"/> in the recipient's context.</remarks>
public class Eip7851Tests : VirtualMachineTestsBase
{
    private const byte EcdsaEnabled = 0x00;
    private const byte EcdsaDisabled = 0x01;
    private static readonly Address Wallet = TestItem.AddressC;
    private static readonly Address NewDelegate = TestItem.AddressF;
    private static readonly Address Helper = TestItem.AddressE;
    private static readonly Address Enclosing = new("0x00000000000000000000000000000000000c0de1");
    private static readonly PrivateKey AuthorityKey = TestItem.PrivateKeyE;
    private bool _eip7851Enabled = true;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
    protected override ISpecProvider SpecProvider => new TestSpecProvider(new OverridableReleaseSpec(Bogota.Instance) { IsEip7851Enabled = _eip7851Enabled });

    // Disable access tracing so cold/warm account access is charged per EIP-2929.
    protected override TestAllTracerWithOutput CreateTracer() => new() { IsTracingAccess = false };

    // NUnit reuses the fixture instance, so a test that disables the EIP must not leak into the next one.
    public override void Setup()
    {
        _eip7851Enabled = true;
        base.Setup();
    }

    private static byte[] Delegation(byte form, Address target) => [0xef, 0x01, form, .. target.Bytes];

    private void Deploy(Address address, byte[] code)
    {
        if (!TestState.AccountExists(address)) TestState.CreateAccount(address, 1.Ether);
        TestState.InsertCode(address, code, Spec);
    }

    private void AssertCode(Address address, byte[] expected) =>
        Assert.That(TestState.GetCode(address).ToArray(), Is.EqualTo(expected), "code");

    private static UInt256 Word(TestAllTracerWithOutput result, int index) => new(result.ReturnValue.AsSpan(index * 32, 32), true);

    [Test]
    public void SetSelfDelegate_WritesEcdsaDisabledDelegationWhenTransactionEnds(
        [Values(EcdsaEnabled, EcdsaDisabled)] byte form,
        [Values] bool zeroDelegate)
    {
        byte[] delegation = Delegation(form, Wallet);
        // Returns SETSELFDELEGATE's result and the account's code hash read straight after it.
        Deploy(Wallet, Prepare.EvmCode
            .SETSELFDELEGATE(zeroDelegate ? Address.Zero : NewDelegate).MSTORE(0)
            .EXTCODEHASH(Recipient).MSTORE(32)
            .Return(64, 0).Done);

        TestAllTracerWithOutput result = Execute(delegation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0), Is.EqualTo(zeroDelegate ? UInt256.Zero : UInt256.One), "pushed result");
            Assert.That(result.ReturnValue.AsSpan(32, 32).ToArray(), Is.EqualTo(Keccak.Compute(delegation).BytesToArray()), "code observed before the transaction ends");
            AssertCode(Recipient, zeroDelegate ? delegation : Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    [Test]
    public void SetSelfDelegate_DelegateCalledFromDelegatedAccount_UpdatesThatAccount()
    {
        // The authority is the execution-context address, so a library the wallet DELEGATECALLs acts for the account.
        Deploy(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).STOP().Done);
        Deploy(Wallet, Prepare.EvmCode.DelegateCall(Helper, 50_000).STOP().Done);

        TestAllTracerWithOutput result = Execute(Delegation(EcdsaEnabled, Wallet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            AssertCode(Recipient, Delegation(EcdsaDisabled, NewDelegate));
            AssertCode(Helper, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).STOP().Done);
        }
    }

    public enum HaltScenario
    {
        /// <summary>Control: the delegated account itself, which succeeds.</summary>
        DelegatedAccount,
        /// <summary>A regular contract running the opcode in its own context.</summary>
        RegularContract,
        /// <summary>The delegated account reached through STATICCALL.</summary>
        StaticContext,
        /// <summary>Initcode, whose account has no code yet.</summary>
        AccountUnderConstruction,
    }

    // The outer contract returns whether its call succeeded (or the created address); a halt returns 0 and writes nothing.
    [TestCase(HaltScenario.DelegatedAccount, true)]
    [TestCase(HaltScenario.RegularContract, false)]
    [TestCase(HaltScenario.StaticContext, false)]
    [TestCase(HaltScenario.AccountUnderConstruction, false)]
    public void SetSelfDelegate_HaltsOutsideAWritableDelegation(HaltScenario scenario, bool succeeds)
    {
        byte[] walletCode = Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).STOP().Done;
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Deploy(Wallet, walletCode);
        Deploy(Helper, delegation);
        Prepare outer = scenario switch
        {
            HaltScenario.DelegatedAccount => Prepare.EvmCode.Call(Helper, 50_000),
            HaltScenario.RegularContract => Prepare.EvmCode.Call(Wallet, 50_000),
            HaltScenario.StaticContext => Prepare.EvmCode.StaticCall(Helper, 50_000),
            _ => Prepare.EvmCode.Create(walletCode, UInt256.Zero),
        };

        // CREATE forwards all but 1/64 of its gas, which the halt burns, and pays EIP-8037 state gas up front.
        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, outer.MSTORE(0).Return(32, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0).IsZero, Is.EqualTo(!succeeds), "call result");
            AssertCode(Helper, succeeds ? Delegation(EcdsaDisabled, NewDelegate) : delegation);
            AssertCode(Wallet, walletCode);
        }
    }

    public enum RevertScenario
    {
        /// <summary>The top-level frame reverts after recording.</summary>
        TopLevelReverts,
        /// <summary>The recording frame reverts; its caller succeeds.</summary>
        RecordingFrameReverts,
        /// <summary>The recording frame succeeds; an enclosing frame below the top level reverts.</summary>
        EnclosingFrameReverts,
    }

    [TestCase(RevertScenario.TopLevelReverts)]
    [TestCase(RevertScenario.RecordingFrameReverts)]
    [TestCase(RevertScenario.EnclosingFrameReverts)]
    public void SetSelfDelegate_RevertedFrame_DropsThePendingDelegation(RevertScenario scenario)
    {
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Prepare record = Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).POP();
        Address authority = Recipient;
        byte[] recipientCode = delegation;
        switch (scenario)
        {
            case RevertScenario.TopLevelReverts:
                Deploy(Wallet, record.REVERT(0, 0).Done);
                break;
            case RevertScenario.RecordingFrameReverts:
                authority = Helper;
                Deploy(Wallet, record.REVERT(0, 0).Done);
                Deploy(Helper, delegation);
                recipientCode = Prepare.EvmCode.Call(Helper, 50_000).POP().STOP().Done;
                break;
            case RevertScenario.EnclosingFrameReverts:
                authority = Helper;
                Deploy(Wallet, record.STOP().Done);
                Deploy(Helper, delegation);
                Deploy(Enclosing, Prepare.EvmCode.Call(Helper, 50_000).POP().REVERT(0, 0).Done);
                recipientCode = Prepare.EvmCode.Call(Enclosing, 80_000).POP().STOP().Done;
                break;
        }

        TestAllTracerWithOutput result = Execute(recipientCode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(scenario == RevertScenario.TopLevelReverts ? StatusCode.Failure : StatusCode.Success), result.Error);
            AssertCode(authority, delegation);
        }
    }

    [Test]
    public void SetSelfDelegate_CalledTwice_LastRecordedDelegateWins()
    {
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(Helper).POP().SETSELFDELEGATE(NewDelegate).POP().STOP().Done);

        TestAllTracerWithOutput result = Execute(Delegation(EcdsaEnabled, Wallet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            AssertCode(Recipient, Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    [Test]
    public void SetSelfDelegate_ReentrantCallInSameTransaction_FollowsThePreviousDelegate()
    {
        const byte previousDelegateMarker = 0xaa;
        Deploy(NewDelegate, Prepare.EvmCode.PushData(0xbb).MSTORE(0).Return(32, 0).Done);
        // With calldata (the re-entrant call) it returns the marker; without, it records then calls itself with one byte.
        byte[] body = Prepare.EvmCode
            .SETSELFDELEGATE(NewDelegate).POP()
            .CallWithInput(Recipient, 50_000, [1]).POP()
            .ReturnInnerCallResult().Done;
        const int headLength = 4; // CALLDATASIZE, PUSH1 dest, JUMPI
        byte[] head = Prepare.EvmCode.CALLDATASIZE().PushData((byte)(headLength + body.Length)).Op(Instruction.JUMPI).Done;
        Assert.That(head.Length, Is.EqualTo(headLength));
        Deploy(Wallet, [.. head, .. body, (byte)Instruction.JUMPDEST, .. Prepare.EvmCode.PushData(previousDelegateMarker).MSTORE(0).Return(32, 0).Done]);

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000UL, Delegation(EcdsaEnabled, Wallet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0), Is.EqualTo((UInt256)previousDelegateMarker), "re-entrant call ran the previous delegate");
            AssertCode(Recipient, Delegation(EcdsaDisabled, NewDelegate));
        }
    }

    [Test]
    public void SetSelfDelegate_ChargesSetSelfDelegateGas()
    {
        // GAS; PUSH20 delegate; SETSELFDELEGATE; POP; GAS; then return the difference between the two GAS readings.
        Deploy(Wallet, Prepare.EvmCode.GAS().SETSELFDELEGATE(NewDelegate).POP().GAS().SWAPx(1).SUB().MSTORE(0).Return(32, 0).Done);

        TestAllTracerWithOutput result = Execute(Delegation(EcdsaEnabled, Wallet));

        const ulong measurementOverhead = GasCostOf.VeryLow + GasCostOf.Base + GasCostOf.Base;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(Word(result, 0), Is.EqualTo((UInt256)(9_500 + measurementOverhead)));
        }
    }

    [Test]
    public void EcdsaDisabledDelegation_IsFollowedOnlyUnderEip7851([Values] bool enabled)
    {
        _eip7851Enabled = enabled;
        Deploy(Wallet, Prepare.EvmCode.PushData(0xaa).MSTORE(0).Return(32, 0).Done);

        TestAllTracerWithOutput result = Execute(Delegation(EcdsaDisabled, Wallet));

        // Without EIP-7851 the account holds ordinary code whose first byte, 0xEF, is undefined.
        Assert.That(result.StatusCode, Is.EqualTo(enabled ? StatusCode.Success : StatusCode.Failure), result.Error);
        if (enabled) Assert.That(Word(result, 0), Is.EqualTo((UInt256)0xaa));
    }

    [TestCase(EcdsaEnabled, true, true)]
    [TestCase(EcdsaDisabled, true, true)]
    [TestCase(EcdsaEnabled, false, false)]
    [TestCase(EcdsaDisabled, false, false)]
    public void TryGetDelegatedAddress_AcceptsEcdsaDisabledFormOnlyUnderEip7851(byte form, bool enabled, bool accepted)
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Bogota.Instance) { IsEip7851Enabled = enabled };

        bool parsed = ICodeInfoRepository.TryGetDelegatedAddress(Delegation(form, Wallet), spec, out Address? delegated);

        Assert.That(parsed ? delegated : null, Is.EqualTo(form == EcdsaEnabled || accepted ? Wallet : null));
    }

    [Test]
    public void Opcode_WhenDisabled_Fails()
    {
        _eip7851Enabled = false;
        byte[] delegation = Delegation(EcdsaEnabled, Wallet);
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).STOP().Done);

        TestAllTracerWithOutput result = Execute(delegation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            AssertCode(Recipient, delegation);
        }
    }

    // An EIP-7851 authority may not sign an EIP-7702 authorization; without EIP-7851 its code is regular code, which
    // EIP-7702 refuses as well.
    [Test]
    public void Authorization_FromEcdsaDisabledAuthority_IsSkipped([Values(EcdsaEnabled, EcdsaDisabled)] byte form, [Values] bool enabled)
    {
        _eip7851Enabled = enabled;
        byte[] delegation = Delegation(form, Wallet);
        Deploy(AuthorityKey.Address, delegation);
        AuthorizationTuple authorization = new EthereumEcdsa(SpecProvider.ChainId).Sign(AuthorityKey, SpecProvider.ChainId, NewDelegate, TestState.GetNonce(AuthorityKey.Address));
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .To(TestItem.AddressB)
            .WithAuthorizationCode([authorization])
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .WithGasLimit(200_000)
            .WithNonce(TestState.GetNonce(Sender))
            .SignedAndResolved(new EthereumEcdsa(SpecProvider.ChainId), TestItem.PrivateKeyA)
            .TestObject;

        TestAllTracerWithOutput result = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            AssertCode(AuthorityKey.Address, form == EcdsaEnabled ? Delegation(EcdsaEnabled, NewDelegate) : delegation);
        }
    }

    // EIP-7851 invalidates an ECDSA-authenticated transaction from an ECDSA-disabled sender; without it, EIP-3607 already
    // refuses the sender, whose code is then regular code.
    [Test]
    public void Transaction_FromEcdsaDisabledSender_IsInvalid([Values(EcdsaEnabled, EcdsaDisabled)] byte form, [Values] bool enabled)
    {
        _eip7851Enabled = enabled;
        Deploy(AuthorityKey.Address, Delegation(form, Wallet));
        TestState.AddToBalance(AuthorityKey.Address, 1.Ether, Spec);
        (Block block, _) = PrepareTx(Activation, 100_000);
        Transaction tx = Build.A.Transaction
            .To(TestItem.AddressB)
            .WithGasLimit(100_000)
            .WithNonce(TestState.GetNonce(AuthorityKey.Address))
            .SignedAndResolved(new EthereumEcdsa(SpecProvider.ChainId), AuthorityKey)
            .TestObject;

        TransactionResult result = _processor.Execute(tx, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(result.Error, Is.EqualTo(form == EcdsaEnabled ? TransactionResult.ErrorType.None : TransactionResult.ErrorType.SenderHasDeployedCode));
    }

    [Test]
    public void BlockAccessList_RecordsTheWrittenDelegation([Values] bool parallel)
    {
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).STOP().Done);
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Delegation(EcdsaEnabled, Wallet));

        BlockAccessListAtIndex accessList = ExecuteRecordingBlockAccessList(block, tx, parallel);

        Assert.That(accessList.GetAccountChanges(Recipient)?.CodeChange, Is.EqualTo(new CodeChange(accessList.Index, Delegation(EcdsaDisabled, NewDelegate))));
    }

    [Test]
    public void PrestateTracer_FollowsEcdsaDisabledDelegationAndReportsTheWrittenOne([Values] bool diffMode)
    {
        Deploy(Wallet, Prepare.EvmCode.SETSELFDELEGATE(NewDelegate).STOP().Done);
        (Block block, Transaction tx) = PrepareTx(Activation, 1_000_000, Delegation(EcdsaDisabled, Wallet));
        IReleaseSpec spec = SpecProvider.GetSpec(block.Header);
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = NativePrestateTracer.PrestateTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>(diffMode ? """{"diffMode":true}""" : "{}")
        };
        GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(options, block, tx, TestState, spec);

        _processor.Execute(tx, new BlockExecutionContext(block.Header, spec), tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        if (diffMode)
        {
            Dictionary<AddressAsKey, NativePrestateTracerAccount> post = ((NativePrestateTracerDiffMode)trace.CustomTracerResult!.Value).post;
            Assert.That(post[Recipient].Code.ToArray(), Is.EqualTo(Delegation(EcdsaDisabled, NewDelegate)), "written delegation in post state");
            return;
        }

        Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)trace.CustomTracerResult!.Value;
        Assert.That(prestate.ContainsKey(Wallet), Is.True, "delegate of the ECDSA-disabled account in prestate");
    }
}
