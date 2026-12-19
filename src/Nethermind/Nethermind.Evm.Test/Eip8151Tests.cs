// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State.OverridableEnv;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// EIP-8151: ecRecover returns the recovered address only when its raw code is empty or an EIP-7702 delegation
/// designator, or the account vouches for the exact input in its transient storage, and otherwise returns empty output
/// as for a failed recovery. A recovered address is charged an account access plus a warm code read, whatever its code.
/// </summary>
/// <remarks>
/// Runs through a <see cref="PrecompileCachedCodeInfoRepository"/>, as block processing does. Each measurement stores
/// gas before, result, gas after, return data size and output word in consecutive storage slots.
/// </remarks>
public partial class Eip8151Tests : VirtualMachineTestsBase
{
    /// <remarks>Covers the EIP-8037 state gas of every measurement slot the transaction creates.</remarks>
    private const ulong TxGasLimit = 4_000_000;
    private const long PrecompileGasLimit = 100_000;
    private const int OutputOffset = 128;
    private const int SlotsPerMeasurement = 5;
    private const ulong EcRecoverBaseCost = 2800;
    private const ulong PreEip8151EcRecoverBaseCost = 3000;
    private const ulong ColdAccountAccess = Eip8038Constants.ColdAccountAccess;
    /// <remarks>EIP-8151 charges a <c>WARM_ACCESS</c> for reading the recovered account's code.</remarks>
    private const ulong CodeRead = GasCostOf.WarmStateRead;
    private const ulong ColdRecoveryCost = EcRecoverBaseCost + ColdAccountAccess + CodeRead;

    private static readonly PrivateKey SignerKey = TestItem.PrivateKeyC;
    private static readonly Address Signer = SignerKey.Address;
    private static readonly Address Helper = TestItem.AddressE;
    private static readonly Address MovedPrecompileTarget = TestItem.AddressF;
    private static readonly byte[] ValidInput = CreateInput(SignerKey);
    private static readonly byte[] UnrecoverableInput = CreateUnrecoverableInput();
    /// <remarks>The signer's own signature with <c>v = 29</c>, which fails before any key is recovered.</remarks>
    private static readonly byte[] InvalidVInput = CreateInputWithV(SignerKey, 29);
    private static readonly PrivateKey PermittedSignerKey = TestItem.PrivateKeys[9];
    private static readonly byte[] Sentinel = Bytes.FromHexString("0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
    /// <remarks>Left in the output word by empty output.</remarks>
    private static readonly UInt256 SentinelWord = new(Sentinel, isBigEndian: true);
    private static readonly byte[] ContractCode = Prepare.EvmCode.PushData(0).Op(Instruction.STOP).Done;

    private OverridableReleaseSpec _spec = null!;
    private ISpecProvider _specProvider = null!;
    private TracedAccessWorldState _tracedState = null!;
    private IContainer _container = null!;
    private ILifetimeScope? _processingScope;

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.BogotaBlockTimestamp;
    protected override ISpecProvider SpecProvider => _specProvider;

    [SetUp]
    public override void Setup()
    {
        // Opcode tables are cached per spec instance, so a test that flips a repricing flag needs its own.
        _spec = new OverridableReleaseSpec(Eip7805Prototype.Instance);
        _specProvider = new TestSpecProvider(_spec);
        base.Setup();
        _spec.IsEip8151Enabled = true;
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton(SpecProvider)
            // Counts the recoveries that reach the precompile rather than its result cache.
            .AddDecorator<IPrecompileProvider>(static (_, inner) => new MeteredPrecompileProvider(inner))
            .Build();
        CreateProcessor(parallel: false);
    }

    [TearDown]
    public override void TearDown()
    {
        _processingScope?.Dispose();
        _container.Dispose();
        base.TearDown();
    }

    private static IEnumerable<TestCaseData> RecoveredAccountCases()
    {
        (string name, byte[]? code, bool permitted)[] accounts =
        [
            ("absent account", null, true),
            ("account without code", [], true),
            ("EIP-7702 delegation", Bytes.FromHexString("0xef0100" + new string('4', 40)), true),
            ("contract", ContractCode, false),
            ("22-byte delegation prefix", Bytes.FromHexString("0xef0100" + new string('4', 38)), false),
            ("24-byte delegation prefix", Bytes.FromHexString("0xef0100" + new string('4', 42)), false),
            ("23-byte code with another version", Bytes.FromHexString("0xef0101" + new string('4', 40)), false),
        ];

        foreach (bool eip8151Enabled in (bool[])[true, false])
        {
            foreach (Instruction callOpcode in (Instruction[])[Instruction.CALL, Instruction.STATICCALL, Instruction.DELEGATECALL, Instruction.CALLCODE])
            {
                foreach ((string name, byte[]? code, bool permitted) in accounts)
                {
                    yield return new TestCaseData(eip8151Enabled, callOpcode, code, permitted || !eip8151Enabled)
                        .SetName($"{nameof(Recovered_address_is_returned_only_for_empty_or_delegation_code)}({(eip8151Enabled ? "EIP-8151" : "pre-EIP-8151")}, {callOpcode}, {name})");
                }
            }
        }
    }

    [TestCaseSource(nameof(RecoveredAccountCases))]
    public void Recovered_address_is_returned_only_for_empty_or_delegation_code(bool eip8151Enabled, Instruction callOpcode, byte[]? signerCode, bool returnsAddress)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        DeploySigner(signerCode);

        Run(MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, PrecompileGasLimit, ValidInput).Done);

        Measurement call = Read(0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Result, Is.EqualTo(UInt256.One), "success");
            Assert.That(call.Output, Is.EqualTo(returnsAddress ? AsWord(Signer) : SentinelWord), "output");
            Assert.That(call.ReturnDataSize, Is.EqualTo(returnsAddress ? (UInt256)32 : UInt256.Zero), "return data size");
            // A withheld address pays the same as a returned one, code read included.
            Assert.That(PrecompileCost(call, callOpcode), Is.EqualTo(eip8151Enabled ? ColdRecoveryCost : PreEip8151EcRecoverBaseCost), "gas");
        }
    }

    [Test]
    public void Vouch_prefix_is_the_hash_of_its_label() =>
        Assert.That(Eip8151Constants.VouchPrefix.ToArray(), Is.EqualTo(Keccak.Compute("EIP-8151 vouch"u8).BytesToArray()));

    [TestCase(true, true, 128, false, TestName = "Vouch for the exact input returns the address")]
    [TestCase(true, false, 128, false, TestName = "Vouch for another input returns empty output")]
    [TestCase(false, false, 128, false, TestName = "Missing vouch returns empty output")]
    [TestCase(true, true, 97, false, TestName = "Vouch for a short input is hashed zero-padded to 128 bytes")]
    [TestCase(true, true, 160, false, TestName = "Vouch for the first 128 bytes covers a longer input")]
    [TestCase(true, true, 128, true, TestName = "Vouch in another account's transient storage returns empty output")]
    public void Rejected_account_is_returned_only_when_it_vouches_for_the_exact_input(bool vouches, bool sameInput, int inputLength, bool vouchedByOtherAccount)
    {
        byte[] input = CreateInputOfLength(inputLength);
        byte[] vouchedInput = CreatePaddedInput(input);
        Address recovered = RecoveredAddress(vouchedInput);
        if (!sameInput) vouchedInput[^1] ^= 1;
        Prepare vouchCode = Prepare.EvmCode.PushData(UInt256.One << 255).PushData(VouchSlot(vouchedInput)).Op(Instruction.TSTORE).Op(Instruction.STOP);
        TestState.CreateAccountIfNotExists(recovered, 1.Ether);
        TestState.InsertCode(recovered, vouches && !vouchedByOtherAccount ? vouchCode.Done : ContractCode, _spec);
        TestState.CreateAccount(Helper, UInt256.Zero);
        TestState.InsertCode(Helper, vouchCode.Done, _spec);
        Prepare code = Prepare.EvmCode.Call(recovered, 100_000).Op(Instruction.POP);
        if (vouchedByOtherAccount) code = code.Call(Helper, 100_000).Op(Instruction.POP);

        AccessTxTracer tracer = new();
        Run(MeasureEcRecover(code, 0, Instruction.CALL, PrecompileGasLimit, input).Done, tracer);

        Measurement call = Read(0);
        AccountChangesAtIndex account = _tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(recovered)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Output, Is.EqualTo(vouches && sameInput && !vouchedByOtherAccount ? AsWord(recovered) : SentinelWord), "output");
            Assert.That(PrecompileCost(call, Instruction.CALL), Is.EqualTo(EcRecoverBaseCost + GasCostOf.WarmStateRead + CodeRead), "gas");
            Assert.That(tracer.AccessList!.Where(entry => entry.Address == recovered).Sum(static entry => entry.StorageKeys.Count), Is.Zero, "access list storage keys");
            Assert.That(account.StorageReads, Is.Empty, "EIP-7928 storage reads");
            Assert.That(account.StorageChangeCount, Is.Zero, "EIP-7928 storage changes");
        }
    }

    [Test]
    public void Vouch_is_checked_again_when_it_is_cleared_between_identical_recoveries()
    {
        byte[] vouchSlot = VouchSlot(ValidInput);
        Prepare toggleVouch = Prepare.EvmCode.PushData(vouchSlot).Op(Instruction.TLOAD).Op(Instruction.ISZERO).PushData(vouchSlot).Op(Instruction.TSTORE).Op(Instruction.STOP);
        TestState.CreateAccountIfNotExists(Signer, 1.Ether);
        TestState.InsertCode(Signer, toggleVouch.Done, _spec);
        Prepare code = Prepare.EvmCode.Call(Signer, 100_000).Op(Instruction.POP);
        code = MeasureEcRecover(code, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput);
        code = code.Call(Signer, 100_000).Op(Instruction.POP);
        code = MeasureEcRecover(code, 1, Instruction.STATICCALL, PrecompileGasLimit, ValidInput);

        Run(code.Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(0).Output, Is.EqualTo(AsWord(Signer)), "vouched output");
            Assert.That(Read(1).Output, Is.EqualTo(SentinelWord), "cleared output");
            Assert.That(Read(1).ReturnDataSize, Is.EqualTo(UInt256.Zero), "cleared return data size");
        }
    }

    private static byte[] CreateInputOfLength(int length)
    {
        byte[] input = new byte[length];
        ValidInput.AsSpan(0, Math.Min(length, ValidInput.Length)).CopyTo(input);
        if (length > ValidInput.Length) input.AsSpan(ValidInput.Length).Fill(0xAA);
        return input;
    }

    private static byte[] CreatePaddedInput(byte[] input)
    {
        byte[] padded = new byte[ValidInput.Length];
        input.AsSpan(0, Math.Min(input.Length, padded.Length)).CopyTo(padded);
        return padded;
    }

    private static Address RecoveredAddress(byte[] paddedInput) =>
        new Ecdsa().RecoverPublicKey(new Signature(paddedInput.AsSpan(64), paddedInput[63] - 27), new ValueHash256(paddedInput.AsSpan(0, 32)))!.Address;

    private static byte[] VouchSlot(byte[] input) =>
        Keccak.Compute(Bytes.Concat(Eip8151Constants.VouchPrefix.ToArray(), input)).BytesToArray();

    [Test]
    public void Failed_recovery_reads_no_account_and_charges_the_base_cost_only(
        [Values] bool eip8151Enabled,
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode,
        [Values] bool malformedV,
        [Values] bool enoughGas)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        long gasLimit = (long)(eip8151Enabled ? EcRecoverBaseCost : PreEip8151EcRecoverBaseCost) - (enoughGas ? 0 : 1);

        Run(MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, gasLimit, malformedV ? InvalidVInput : UnrecoverableInput).Done);

        Measurement call = Read(0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Result, Is.EqualTo(enoughGas ? UInt256.One : UInt256.Zero), "success");
            Assert.That(call.ReturnDataSize, Is.EqualTo(UInt256.Zero), "return data size");
            Assert.That(call.Output, Is.EqualTo(SentinelWord), "output");
            Assert.That(PrecompileCost(call, callOpcode), Is.EqualTo((ulong)gasLimit), "gas");
            Assert.That(_tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(Signer), Is.Null, "EIP-7928 entry");
        }
    }

    [Test]
    public void Recovery_warms_the_recovered_address_for_the_rest_of_the_transaction(
        [Values] bool eip8151Enabled,
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode,
        [Values] bool eip8038Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        _spec.IsEip8038Enabled = eip8038Enabled;
        ulong coldAccountAccess = eip8038Enabled ? Eip8038Constants.ColdAccountAccess : GasCostOf.ColdAccountAccess;
        Prepare code = MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, PrecompileGasLimit, ValidInput);
        code = MeasureEcRecover(code, 1, callOpcode, PrecompileGasLimit, ValidInput);

        Run(MeasureBalance(code, 2, Signer).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(0).Output, Is.EqualTo(AsWord(Signer)), "first output");
            Assert.That(Read(1).Output, Is.EqualTo(AsWord(Signer)), "second output");
            Assert.That(PrecompileCost(Read(0), callOpcode), Is.EqualTo(eip8151Enabled ? EcRecoverBaseCost + coldAccountAccess + CodeRead : PreEip8151EcRecoverBaseCost), "first recovery gas");
            Assert.That(PrecompileCost(Read(1), callOpcode), Is.EqualTo(eip8151Enabled ? EcRecoverBaseCost + GasCostOf.WarmStateRead + CodeRead : PreEip8151EcRecoverBaseCost), "second recovery gas");
            Assert.That(BalanceCost(Read(2)), Is.EqualTo(eip8151Enabled ? GasCostOf.WarmStateRead : coldAccountAccess), "later BALANCE gas");
        }
    }

    [Test]
    public void Recovery_of_a_warm_address_needs_a_warm_access_and_a_code_read(
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode,
        [Values] bool enoughGas)
    {
        Prepare code = MeasureBalance(Prepare.EvmCode, 0, Signer);
        code = MeasureEcRecover(code, 1, callOpcode, (long)(EcRecoverBaseCost + GasCostOf.WarmStateRead + CodeRead) - (enoughGas ? 0 : 1), ValidInput);

        Run(MeasureBalance(code, 2, Signer).Done);

        Measurement call = Read(1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Result, Is.EqualTo(enoughGas ? UInt256.One : UInt256.Zero), "success");
            Assert.That(call.Output, Is.EqualTo(enoughGas ? AsWord(Signer) : SentinelWord), "output");
            Assert.That(BalanceCost(Read(2)), Is.EqualTo(GasCostOf.WarmStateRead), "a recovery out of gas leaves an already warm address warm");
        }
    }

    [TestCase(true, ColdAccountAccess, TestName = "Warming_follows_the_recovering_frame(reverted frame leaves the address cold)")]
    [TestCase(false, GasCostOf.WarmStateRead, TestName = "Warming_follows_the_recovering_frame(committed frame leaves the address warm)")]
    public void Warming_follows_the_recovering_frame(bool revert, ulong expectedBalanceCost)
    {
        Prepare helperCode = Prepare.EvmCode
            .StoreDataInMemory(0, ValidInput)
            .PushData(32)
            .PushData(OutputOffset)
            .PushData(ValidInput.Length)
            .PushData(0)
            .PushData(PrecompiledAddresses.ECRecover)
            .PushData(PrecompileGasLimit)
            .Op(Instruction.STATICCALL)
            .Op(Instruction.POP);
        helperCode = revert ? helperCode.PushData(0).PushData(0).Op(Instruction.REVERT) : helperCode.Op(Instruction.STOP);
        TestState.CreateAccount(Helper, UInt256.Zero);
        TestState.InsertCode(Helper, helperCode.Done, _spec);

        Run(MeasureBalance(Prepare.EvmCode.Call(Helper, 200_000).Op(Instruction.POP), 0, Signer).Done);

        Assert.That(BalanceCost(Read(0)), Is.EqualTo(expectedBalanceCost));
    }

    [Test]
    public void Access_and_code_read_are_charged_before_the_recovered_account_is_read(
        [Values] bool eip8151Enabled,
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode,
        // Exact, short of the code read, short of the account access.
        [Values(0, 1, (int)CodeRead + 1)] int shortfall)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        long gasLimit = (long)ColdRecoveryCost - shortfall;

        Run(MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, gasLimit, ValidInput).Done);

        Measurement call = Read(0);
        bool enoughGas = shortfall == 0;
        bool charged = eip8151Enabled && enoughGas;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Result, Is.EqualTo(enoughGas || !eip8151Enabled ? UInt256.One : UInt256.Zero), "success");
            Assert.That(PrecompileCost(call, callOpcode), Is.EqualTo(eip8151Enabled ? (ulong)gasLimit : PreEip8151EcRecoverBaseCost), "gas");
            Assert.That(_tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(Signer), charged ? Is.Not.Null : Is.Null, "EIP-7928 entry");
        }
    }

    [Test]
    public void Running_out_of_gas_for_the_access_cost_leaves_the_address_cold(
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode,
        // Short of the code read, after the access warmed the address, or short of the access itself.
        [Values(1, (int)CodeRead + 1)] int shortfall)
    {
        Prepare code = MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, (long)ColdRecoveryCost - shortfall, ValidInput);

        Run(MeasureBalance(code, 1, Signer).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(0).Result, Is.EqualTo(UInt256.Zero), "success");
            Assert.That(BalanceCost(Read(1)), Is.EqualTo(ColdAccountAccess), "later BALANCE gas");
        }
    }

    /// <remarks>
    /// The frame that calls the precompile goes on, so only the precompile path can report it. A mempool run recorded on
    /// another coinbase must not be reused when the recovered account is the block's warm coinbase.
    /// </remarks>
    [Test]
    public void Running_out_of_gas_for_the_access_cost_is_reported_as_out_of_gas([Values(0, 1)] int shortfall)
    {
        VirtualMachine<EthereumGasPolicy> machine = (VirtualMachine<EthereumGasPolicy>)_processingScope!.Resolve<IVirtualMachine>();
        machine.BlockContextReads = BlockContextReads.None;

        Run(MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, (long)ColdRecoveryCost - shortfall, ValidInput).Done);

        Assert.That(machine.BlockContextReads, Is.EqualTo(shortfall == 0 ? BlockContextReads.None : BlockContextReads.OutOfGas));
    }

    [Test]
    public void Recovered_address_is_recorded_in_the_block_access_list([Values] bool eip8151Enabled, [Values] bool parallel)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        CreateProcessor(parallel);

        Run(MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);

        Assert.That(_tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(Signer), eip8151Enabled ? Is.Not.Null : Is.Null);
    }

    [Test]
    public void Cached_recovery_does_not_return_an_address_whose_account_gained_code([Values] bool eip8151Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        byte[] code = MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done;
        Run(code);
        Assert.That(Read(0).Output, Is.EqualTo(AsWord(Signer)), "output before the account gains code");

        DeploySigner(ContractCode);
        long recoveriesBefore = EcRecoverRuns();
        Run(code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(EcRecoverRuns(), Is.EqualTo(recoveriesBefore), "second recovery is served from the precompile result cache");
            Assert.That(Read(0).Output, Is.EqualTo(eip8151Enabled ? SentinelWord : AsWord(Signer)), "output after the account gains code");
        }
    }

    [Test]
    public void Withheld_address_clears_the_return_data_of_an_earlier_recovery([Values] bool eip8151Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        DeploySigner(ContractCode);
        Prepare code = MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, CreateInput(PermittedSignerKey));

        Run(MeasureEcRecover(code, 1, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);

        Measurement permitted = Read(0);
        Measurement withheld = Read(1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(permitted.Output, Is.EqualTo(AsWord(PermittedSignerKey.Address)), "permitted output");
            Assert.That(permitted.ReturnDataSize, Is.EqualTo((UInt256)32), "permitted return data size");
            Assert.That(withheld.Result, Is.EqualTo(UInt256.One), "withheld success");
            Assert.That(withheld.ReturnDataSize, Is.EqualTo(eip8151Enabled ? UInt256.Zero : (UInt256)32), "withheld return data size");
        }
    }

    [Test]
    public void Delegated_signer_leaves_the_delegation_target_cold()
    {
        TestState.CreateAccount(Helper, UInt256.Zero);
        TestState.InsertCode(Helper, ContractCode, _spec);
        DeploySigner([.. Eip7702Constants.DelegationHeader, .. Helper.Bytes]);
        Prepare code = MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput);

        Run(MeasureBalance(code, 1, Helper).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(0).Output, Is.EqualTo(AsWord(Signer)), "output");
            Assert.That(PrecompileCost(Read(0), Instruction.STATICCALL), Is.EqualTo(ColdRecoveryCost), "gas");
            Assert.That(BalanceCost(Read(1)), Is.EqualTo(ColdAccountAccess), "delegation target BALANCE gas");
        }
    }

    [Test]
    public void Transaction_to_ecrecover_applies_the_restriction([Values] bool eip8151Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        DeploySigner(ContractCode);
        Transaction tx = Build.A.Transaction
            .To(PrecompiledAddresses.ECRecover)
            .WithData(ValidInput)
            .WithGasLimit(TxGasLimit)
            .WithNonce(TestState.GetNonce(Sender))
            .SignedAndResolved(new EthereumEcdsa(SpecProvider.ChainId), SenderKey)
            .TestObject;

        TestAllTracerWithOutput tracer = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success), "status");
            Assert.That(tracer.ReturnValue, Is.EqualTo(eip8151Enabled ? Array.Empty<byte>() : AsWord(Signer).ToBigEndian()), "output");
        }
    }

    [Test]
    public void Ecrecover_moved_by_a_state_override_keeps_the_restriction(
        [Values] bool eip8151Enabled,
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        CreateProcessor(parallel: false, (PrecompiledAddresses.ECRecover, MovedPrecompileTarget));
        DeploySigner(ContractCode);

        Run(MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, PrecompileGasLimit, ValidInput, MovedPrecompileTarget).Done);

        Measurement call = Read(0);
        ulong coldTargetAccess = ColdAccountAccess - GasCostOf.WarmStateRead;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Result, Is.EqualTo(UInt256.One), "success");
            Assert.That(call.Output, Is.EqualTo(eip8151Enabled ? SentinelWord : AsWord(Signer)), "output");
            Assert.That(PrecompileCost(call, callOpcode), Is.EqualTo(coldTargetAccess + (eip8151Enabled ? ColdRecoveryCost : PreEip8151EcRecoverBaseCost)), "gas");
        }
    }

    [Test]
    public void Precompile_moved_to_the_ecrecover_address_is_not_restricted(
        [Values] bool eip8151Enabled,
        [Values(Instruction.CALL, Instruction.STATICCALL)] Instruction callOpcode)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        CreateProcessor(parallel: false, (Sha256Precompile.Address, PrecompiledAddresses.ECRecover));

        Run(MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, PrecompileGasLimit, ValidInput).Done);

        Measurement call = Read(0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Output, Is.EqualTo(new UInt256(SHA256.HashData(ValidInput), isBigEndian: true)), "output");
            Assert.That(PrecompileCost(call, callOpcode), Is.EqualTo(Sha256Precompile.Instance.BaseGasCost(_spec) + Sha256Precompile.Instance.DataGasCost(ValidInput, _spec)), "gas");
        }
    }

    [Test]
    public void Ecrecover_leaves_the_inline_static_call_path_only_under_eip8151([Values] bool eip8151Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        CreateProcessor(parallel: false, probeInlinePath: true);
        InlinePathProbe probe = (InlinePathProbe)_processingScope!.Resolve<IVirtualMachine>();

        Run(MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);

        Assert.That(probe.Decisions, Is.EqualTo(new[] { !eip8151Enabled }));
    }

    [Test]
    public void Prestate_tracer_includes_the_recovered_account(
        [Values] bool eip8151Enabled,
        [Values(Instruction.CALL, Instruction.STATICCALL, Instruction.DELEGATECALL)] Instruction callOpcode)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        DeploySigner(ContractCode);
        (Block Block, Transaction Tx) prepared = PrepareTx(Activation, TxGasLimit,
            MeasureEcRecover(Prepare.EvmCode, 0, callOpcode, PrecompileGasLimit, ValidInput).Done);
        GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
            GethTraceOptions.Default with { Tracer = NativePrestateTracer.PrestateTracer }, prepared.Block, prepared.Tx, TestState, _spec);

        Run(prepared, tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)trace.CustomTracerResult!.Value;
        Assert.That(prestate.TryGetValue(Signer, out NativePrestateTracerAccount? signer), Is.EqualTo(eip8151Enabled), "recovered account in prestate");
        if (eip8151Enabled) Assert.That(signer!.Code.ToArray(), Is.EqualTo(ContractCode), "recovered account code");
    }

    // The VM reports the read, so the tracer follows ecRecover wherever an override moved it, not the address 0x01.
    [TestCase(true, TestName = "Prestate_tracer_follows_a_moved_ecrecover(ecRecover moved away from 0x01)")]
    [TestCase(false, TestName = "Prestate_tracer_follows_a_moved_ecrecover(SHA-256 moved onto 0x01)")]
    public void Prestate_tracer_follows_a_moved_ecrecover(bool ecRecoverMoved)
    {
        CreateProcessor(parallel: false, ecRecoverMoved
            ? (PrecompiledAddresses.ECRecover, MovedPrecompileTarget)
            : (Sha256Precompile.Address, PrecompiledAddresses.ECRecover));
        DeploySigner(ContractCode);
        (Block Block, Transaction Tx) prepared = PrepareTx(Activation, TxGasLimit,
            MeasureEcRecover(Prepare.EvmCode, 0, Instruction.CALL, PrecompileGasLimit, ValidInput, ecRecoverMoved ? MovedPrecompileTarget : null).Done);
        GethLikeNativeTxTracer tracer = GethLikeNativeTracerFactory.CreateTracer(
            GethTraceOptions.Default with { Tracer = NativePrestateTracer.PrestateTracer }, prepared.Block, prepared.Tx, TestState, _spec);

        Run(prepared, tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        Dictionary<AddressAsKey, NativePrestateTracerAccount> prestate = (Dictionary<AddressAsKey, NativePrestateTracerAccount>)trace.CustomTracerResult!.Value;
        Assert.That(prestate.ContainsKey(Signer), Is.EqualTo(ecRecoverMoved), "recovered account in prestate");
    }

    [Test]
    public void Access_list_tracer_includes_the_recovered_address([Values] bool eip8151Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        AccessTxTracer tracer = new();

        Run(MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done, tracer);

        Assert.That(tracer.AccessList!.Select(static entry => entry.Address), eip8151Enabled ? Does.Contain(Signer) : Does.Not.Contain(Signer));
    }

    [Test]
    public void Call_tracer_reports_the_restricted_output_and_access_cost([Values] bool eip8151Enabled)
    {
        _spec.IsEip8151Enabled = eip8151Enabled;
        DeploySigner(ContractCode);
        (Block Block, Transaction Tx) prepared = PrepareTx(Activation, TxGasLimit,
            MeasureEcRecover(Prepare.EvmCode, 0, Instruction.STATICCALL, PrecompileGasLimit, ValidInput).Done);
        using NativeCallTracer tracer = new(prepared.Tx, _spec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });

        Run(prepared, tracer);

        using GethLikeTxTrace trace = tracer.BuildResult();
        NativeCallTracerCallFrame call = ((NativeCallTracerCallFrame)trace.CustomTracerResult!.Value).Calls.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.To, Is.EqualTo(PrecompiledAddresses.ECRecover), "to");
            Assert.That(call.Output.ToArray(), Is.EqualTo(eip8151Enabled ? Array.Empty<byte>() : AsWord(Signer).ToBigEndian()), "output");
            Assert.That(call.GasUsed, Is.EqualTo(eip8151Enabled ? ColdRecoveryCost : PreEip8151EcRecoverBaseCost), "gas used");
        }
    }

    /// <summary>Resolves the processor as main block processing does, recording the BAL over the state the test seeds.</summary>
    private void CreateProcessor(bool parallel, (Address From, Address To)? movedPrecompile = null, bool probeInlinePath = false)
    {
        _processingScope?.Dispose();
        _processingScope = _container.BeginLifetimeScope(builder =>
        {
            builder
                .AddSingleton(TestState)
                .AddDecorator<IWorldState>((_, inner) => new TracedAccessWorldState(inner, parallel))
                // Brings the precompile result cache in front of the code repository.
                .AddModule(_container.Resolve<IMainProcessingModule[]>());
            if (movedPrecompile is not null)
            {
                // As the eth_call / eth_simulateV1 envs wire state overrides.
                builder
                    .AddScoped<CodeOverrideStore>()
                    .AddDecorator<ICodeInfoRepository, OverridableCodeInfoRepository>();
            }

            if (probeInlinePath) builder.AddScoped<IVirtualMachine, InlinePathProbe>();
        });

        _tracedState = (TracedAccessWorldState)_processingScope.Resolve<IWorldState>();
        _tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        if (movedPrecompile is var (from, to))
        {
            ((OverridableCodeInfoRepository)_processingScope.Resolve<ICodeInfoRepository>()).MovePrecompile(_spec, from, to);
        }

        _processor = _processingScope.Resolve<ITransactionProcessor>();
    }

    private long EcRecoverRuns()
    {
        ((MeteredPrecompileProvider)_container.Resolve<IPrecompileProvider>()).PublishMetrics();
        return Precompiles.Metrics.PrecompileRuns[VirtualMachineStatics.EcRecoverPrecompileName];
    }

    private void DeploySigner(byte[]? code)
    {
        if (code is null) return;

        TestState.CreateAccountIfNotExists(Signer, 1.Ether);
        if (code.Length > 0) TestState.InsertCode(Signer, code, _spec);
    }

    private void Run(byte[] code, ITxTracer? tracer = null) => Run(PrepareTx(Activation, TxGasLimit, code), tracer);

    private void Run((Block Block, Transaction Tx) prepared, ITxTracer? tracer)
    {
        (Block block, Transaction tx) = prepared;
        TransactionResult result = _processor.Execute(tx, new BlockExecutionContext(block.Header, _spec), tracer ?? NullTxTracer.Instance);
        Assert.That(result.TransactionExecuted, Is.True, "transaction executed");
    }

    private static Prepare MeasureEcRecover(Prepare code, int index, Instruction callOpcode, long gasLimit, byte[] input, Address? target = null)
    {
        code.StoreDataInMemory(0, input)
            .StoreDataInMemory(OutputOffset, Sentinel)
            .Op(Instruction.GAS)
            .PushData(32)
            .PushData(OutputOffset)
            .PushData(input.Length)
            .PushData(0);
        if (HasValueArgument(callOpcode)) code.PushData(0);
        code.PushData(target ?? PrecompiledAddresses.ECRecover)
            .PushData(gasLimit)
            .Op(callOpcode)
            .Op(Instruction.GAS);

        int slot = StoreMeasurement(code, index);
        return code
            .Op(Instruction.RETURNDATASIZE).PushData(slot + 3).Op(Instruction.SSTORE)
            .PushData(OutputOffset).Op(Instruction.MLOAD).PushData(slot + 4).Op(Instruction.SSTORE);
    }

    private static Prepare MeasureBalance(Prepare code, int index, Address address)
    {
        code.Op(Instruction.GAS).PushData(address).Op(Instruction.BALANCE).Op(Instruction.GAS);
        StoreMeasurement(code, index);
        return code;
    }

    /// <summary>Stores the <c>[gas before, result, gas after]</c> stack left by a measured operation.</summary>
    private static int StoreMeasurement(Prepare code, int index)
    {
        int slot = index * SlotsPerMeasurement;
        code.PushData(slot + 2).Op(Instruction.SSTORE)
            .PushData(slot + 1).Op(Instruction.SSTORE)
            .PushData(slot).Op(Instruction.SSTORE);
        return slot;
    }

    private Measurement Read(int index)
    {
        int slot = index * SlotsPerMeasurement;
        return new Measurement(
            (ulong)(ReadSlot(slot) - ReadSlot(slot + 2)) - GasCostOf.Base,
            ReadSlot(slot + 1),
            ReadSlot(slot + 3),
            ReadSlot(slot + 4));
    }

    private UInt256 ReadSlot(int slot)
    {
        TestState.Get(new StorageCell(Recipient, (UInt256)slot), out UInt256 value);
        return value;
    }

    private static bool HasValueArgument(Instruction callOpcode) => callOpcode is Instruction.CALL or Instruction.CALLCODE;

    /// <remarks>Removes the argument pushes and the warm precompile access that the CALL itself costs.</remarks>
    private static ulong PrecompileCost(Measurement call, Instruction callOpcode) =>
        call.Cost - GasCostOf.WarmStateRead - GasCostOf.VeryLow * (HasValueArgument(callOpcode) ? 7UL : 6UL);

    private static ulong BalanceCost(Measurement balance) => balance.Cost - GasCostOf.VeryLow;

    private static UInt256 AsWord(Address address) => new(address.Bytes, isBigEndian: true);

    internal static byte[] CreateInput(PrivateKey key)
    {
        ValueHash256 message = ValueKeccak.Compute("EIP-8151"u8);
        Signature signature = new Ecdsa().Sign(key, in message);
        byte[] input = new byte[128];
        message.Bytes.CopyTo(input);
        input[63] = (byte)signature.V;
        signature.Bytes.CopyTo(input.AsSpan(64));
        return input;
    }

    private static byte[] CreateInputWithV(PrivateKey key, byte v)
    {
        byte[] input = CreateInput(key);
        input[63] = v;
        return input;
    }

    /// <remarks>A well-formed <c>v</c> with <c>r = s = 0</c>, which recovers no public key.</remarks>
    internal static byte[] CreateUnrecoverableInput()
    {
        byte[] input = new byte[128];
        input[63] = 27;
        return input;
    }

    private readonly record struct Measurement(ulong Cost, UInt256 Result, UInt256 ReturnDataSize, UInt256 Output);

    /// <summary>Records whether each STATICCALL to a precompile may take the inline path.</summary>
    private sealed class InlinePathProbe(IBlockhashProvider blockHashProvider, ISpecProvider specProvider, ILogManager logManager)
        : VirtualMachine<EthereumGasPolicy>(blockHashProvider, specProvider, logManager), IVirtualMachine
    {
        public List<bool> Decisions { get; } = [];

        protected internal override bool CanExecutePrecompileCallDirectly(IPrecompile precompile, Address codeSource)
        {
            bool direct = base.CanExecutePrecompileCallDirectly(precompile, codeSource);
            Decisions.Add(direct);
            return direct;
        }
    }
}
