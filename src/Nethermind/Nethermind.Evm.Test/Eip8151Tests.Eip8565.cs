// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.State;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// EIP-8565: the <c>VOUCH</c> instruction writes the executing account's vouch storage, which lasts the whole
/// transaction and reverts with its frame, and ecRecover then reads it when the EIP-8151 code check rejects the account.
/// </summary>
public partial class Eip8151Tests
{
    /// <remarks>Signed by the key of <see cref="VirtualMachineTestsBase.Recipient"/>, whose code is the code under test,
    /// so that code vouches for itself.</remarks>
    private static readonly byte[] RecipientInput = CreateInput(RecipientKey);

    [TestCase(128, true, false, TestName = "VOUCH for the exact input returns the address")]
    [TestCase(128, false, false, TestName = "VOUCH for another input returns empty output")]
    [TestCase(97, true, false, TestName = "VOUCH key of the zero-padded words covers a short input")]
    [TestCase(160, true, false, TestName = "VOUCH key of the first 128 bytes covers a longer input")]
    [TestCase(128, true, true, TestName = "VOUCH by another account returns empty output")]
    [TestCase(128, true, false, true, TestName = "VOUCH with only the top bit of the value set returns the address")]
    public void Vouch_opcode_returns_a_rejected_account_only_for_the_vouched_input(int inputLength, bool sameInput, bool vouchedByOtherAccount,
        bool topBitValue = false)
    {
        _spec.IsEip8565Enabled = true;
        byte[] input = CreateInputOfLength(inputLength);
        Address recovered = RecoveredAddress(CreatePaddedInput(input));
        byte[] key = VouchKey(input);
        if (!sameInput) key[^1] ^= 1;
        byte[] vouchCode = Vouch(Prepare.EvmCode, key, topBitValue ? UInt256.One << 255 : UInt256.One).Op(Instruction.STOP).Done;
        TestState.CreateAccountIfNotExists(recovered, 1.Ether);
        TestState.InsertCode(recovered, vouchedByOtherAccount ? ContractCode : vouchCode, _spec);
        TestState.CreateAccount(Helper, UInt256.Zero);
        TestState.InsertCode(Helper, vouchCode, _spec);
        Prepare code = Prepare.EvmCode.Call(recovered, 100_000).Op(Instruction.POP);
        if (vouchedByOtherAccount) code = code.Call(Helper, 100_000).Op(Instruction.POP);

        AccessTxTracer tracer = new();
        Run(MeasureEcRecover(code, 0, Instruction.CALL, PrecompileGasLimit, input).Done, tracer);

        Measurement call = Read(0);
        AccountChangesAtIndex account = _tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(recovered)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Output, Is.EqualTo(sameInput && !vouchedByOtherAccount ? AsWord(recovered) : SentinelWord), "output");
            Assert.That(PrecompileCost(call, Instruction.CALL), Is.EqualTo(EcRecoverBaseCost + GasCostOf.WarmStateRead + CodeRead), "gas");
            Assert.That(tracer.AccessList!.Where(entry => entry.Address == recovered).Sum(static entry => entry.StorageKeys.Count), Is.Zero, "access list storage keys");
            Assert.That(account.StorageReads, Is.Empty, "EIP-7928 storage reads");
            Assert.That(account.StorageChangeCount, Is.Zero, "EIP-7928 storage changes");
        }
    }

    [Test]
    public void Vouch_opcode_with_a_zero_value_clears_the_vouch()
    {
        _spec.IsEip8565Enabled = true;
        byte[] key = VouchKey(RecipientInput);
        Prepare code = MeasureEcRecover(Vouch(Prepare.EvmCode, key, UInt256.One), 0, Instruction.STATICCALL, PrecompileGasLimit, RecipientInput);
        code = MeasureEcRecover(Vouch(code, key, UInt256.Zero), 1, Instruction.STATICCALL, PrecompileGasLimit, RecipientInput);

        Run(code.Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(0).Output, Is.EqualTo(AsWord(Recipient)), "vouched output");
            Assert.That(Read(1).Output, Is.EqualTo(SentinelWord), "cleared output");
        }
    }

    /// <remarks>
    /// <see cref="Helper"/>'s code vouches for <see cref="VirtualMachineTestsBase.Recipient"/>'s signature. Through
    /// <c>DELEGATECALL</c> or <c>CALLCODE</c> it runs as the recipient, so it writes the recipient's vouch storage.
    /// </remarks>
    [TestCase(Instruction.CALL, false)]
    [TestCase(Instruction.STATICCALL, false)]
    [TestCase(Instruction.DELEGATECALL, true)]
    [TestCase(Instruction.CALLCODE, true)]
    public void Vouch_opcode_writes_the_vouch_storage_of_the_executing_account(Instruction callOpcode, bool vouchesForCaller)
    {
        _spec.IsEip8565Enabled = true;
        TestState.CreateAccount(Helper, UInt256.Zero);
        TestState.InsertCode(Helper, Vouch(Prepare.EvmCode, VouchKey(RecipientInput), UInt256.One).Op(Instruction.STOP).Done, _spec);
        Prepare code = callOpcode switch
        {
            Instruction.CALL => Prepare.EvmCode.Call(Helper, 100_000),
            Instruction.STATICCALL => Prepare.EvmCode.StaticCall(Helper, 100_000),
            Instruction.DELEGATECALL => Prepare.EvmCode.DelegateCall(Helper, 100_000),
            _ => Prepare.EvmCode.CallCode(Helper, 100_000),
        };

        Run(MeasureEcRecover(code.Op(Instruction.POP), 0, Instruction.STATICCALL, PrecompileGasLimit, RecipientInput).Done);

        Assert.That(Read(0).Output, Is.EqualTo(vouchesForCaller ? AsWord(Recipient) : SentinelWord));
    }

    [Test]
    public void Vouch_opcode_halts_in_a_static_call([Values] bool staticCall)
    {
        _spec.IsEip8565Enabled = true;
        DeploySigner(Vouch(Prepare.EvmCode, VouchKey(ValidInput), UInt256.One).Op(Instruction.STOP).Done);
        Prepare code = (staticCall ? Prepare.EvmCode.StaticCall(Signer, 100_000) : Prepare.EvmCode.Call(Signer, 100_000)).Op(Instruction.POP);

        Run(MeasureEcRecover(code, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);

        Assert.That(Read(0).Output, Is.EqualTo(staticCall ? SentinelWord : AsWord(Signer)));
    }

    [Test]
    public void Vouch_opcode_vouches_only_once_its_gas_is_paid([Values] bool enoughGas)
    {
        _spec.IsEip8565Enabled = true;
        DeploySigner(Vouch(Prepare.EvmCode, VouchKey(ValidInput), UInt256.One).Op(Instruction.STOP).Done);
        // The signer's two pushes, then VOUCH.
        long gasLimit = (long)(2 * GasCostOf.VeryLow + Eip8565Constants.VouchGasCost) - (enoughGas ? 0 : 1);
        Prepare code = Prepare.EvmCode.Call(Signer, gasLimit).Op(Instruction.POP);

        Run(MeasureEcRecover(code, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);

        Assert.That(Read(0).Output, Is.EqualTo(enoughGas ? AsWord(Signer) : SentinelWord));
    }

    /// <remarks>The scope is code the recipient runs through <c>DELEGATECALL</c>, which writes the recipient's vouch storage.</remarks>
    [TestCase(false, 1, false, true, TestName = "Vouch_opcode_write_is_undone_with_the_scope_that_made_it(committed vouch stays)")]
    [TestCase(false, 1, true, false, TestName = "Vouch_opcode_write_is_undone_with_the_scope_that_made_it(reverted vouch goes)")]
    [TestCase(true, 1, true, true, TestName = "Vouch_opcode_write_is_undone_with_the_scope_that_made_it(reverted repeat keeps the earlier vouch)")]
    [TestCase(true, 0, true, true, TestName = "Vouch_opcode_write_is_undone_with_the_scope_that_made_it(reverted clear keeps the earlier vouch)")]
    [TestCase(true, 0, false, false, TestName = "Vouch_opcode_write_is_undone_with_the_scope_that_made_it(committed clear removes it)")]
    public void Vouch_opcode_write_is_undone_with_the_scope_that_made_it(bool vouchedBefore, int scopeValue, bool scopeReverts, bool vouched)
    {
        _spec.IsEip8565Enabled = true;
        byte[] key = VouchKey(RecipientInput);
        Prepare helperCode = Vouch(Prepare.EvmCode, key, (UInt256)scopeValue);
        helperCode = scopeReverts ? helperCode.PushData(0).PushData(0).Op(Instruction.REVERT) : helperCode.Op(Instruction.STOP);
        TestState.CreateAccount(Helper, UInt256.Zero);
        TestState.InsertCode(Helper, helperCode.Done, _spec);
        Prepare code = vouchedBefore ? Vouch(Prepare.EvmCode, key, UInt256.One) : Prepare.EvmCode;
        code = code.DelegateCall(Helper, 100_000).Op(Instruction.POP);

        Run(MeasureEcRecover(code, 0, Instruction.STATICCALL, PrecompileGasLimit, RecipientInput).Done);

        Assert.That(Read(0).Output, Is.EqualTo(vouched ? AsWord(Recipient) : SentinelWord));
    }

    /// <remarks>EIPs#12983 removed the transient-storage vouch from EIP-8151, so a <c>TSTORE</c> under its slot,
    /// <c>keccak256(keccak256("EIP-8151 vouch") ++ input)</c>, vouches for nothing, with or without EIP-8565. Before
    /// EIP-8565, <c>VOUCH</c> is undefined.</remarks>
    [Test]
    public void Only_the_vouch_opcode_vouches([Values] bool eip8565Enabled, [Values] bool vouchThroughOpcode)
    {
        _spec.IsEip8565Enabled = eip8565Enabled;
        Prepare signerCode = vouchThroughOpcode
            ? Vouch(Prepare.EvmCode, VouchKey(ValidInput), UInt256.One)
            : Prepare.EvmCode.PushData(UInt256.One).PushData(RemovedTransientVouchSlot(ValidInput)).Op(Instruction.TSTORE);
        DeploySigner(signerCode.Op(Instruction.STOP).Done);
        Prepare code = Prepare.EvmCode.Call(Signer, 100_000).Op(Instruction.POP);

        Run(MeasureEcRecover(code, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);

        Assert.That(Read(0).Output, Is.EqualTo(vouchThroughOpcode && eip8565Enabled ? AsWord(Signer) : SentinelWord));
    }

    private static byte[] RemovedTransientVouchSlot(byte[] input) =>
        Keccak.Compute(Bytes.Concat(Keccak.Compute("EIP-8151 vouch"u8).BytesToArray(), input)).BytesToArray();

    /// <summary>The EIP-8565 key of an ecRecover input: the hash of its first 128 bytes, zero-padded.</summary>
    internal static byte[] VouchKey(byte[] input) => Keccak.Compute(CreatePaddedInput(input)).BytesToArray();

    private static Prepare Vouch(Prepare code, byte[] key, UInt256 value) =>
        code.PushData(value).PushData(key).Op(Instruction.VOUCH);
}
