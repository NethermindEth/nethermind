// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nevm.Test;

[Parallelizable(ParallelScope.All)]
public class NevmEngineTests
{
    private static readonly Address Sender = At("a11ce");
    private static readonly Address Contract = At("c0de");
    private static readonly Address Beneficiary = At("beef");
    private static readonly UInt256 Ether = UInt256.Parse("1000000000000000000");

    private static Address At(string suffix) => new("0x" + suffix.PadLeft(Address.Size * 2, '0'));

    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    private static NevmEngine Engine(InMemoryDb db, IReleaseSpec? spec = null) =>
        NevmEngine.Create(new NevmOptions { Spec = spec ?? Osaka.Instance }, db);

    private static InMemoryDb DbWith(byte[] code) => new InMemoryDb().WithAccount(Sender, 1_000 * Ether).WithCode(Contract, code);

    private static TxBuilder CallTo(Address to, byte[]? data = null) => new TxBuilder().WithSender(Sender).WithTo(to).WithData(data ?? []);

    private static IEnumerable<TestCaseData> SpikeWorkloads()
    {
        // PUSH3 500000; JUMPDEST; PUSH1 1; SWAP1; SUB; DUP1; PUSH1 4; JUMPI; STOP
        yield return new TestCaseData(Hex("6207A1205B600190038060045700"), Contract, Array.Empty<byte>(), 13_021_003UL, Array.Empty<byte>())
            .SetName("compute-loop");
        // PUSH3 200000; JUMPDEST; DUP1; PUSH1 0; MSTORE; PUSH1 32; PUSH1 0; KECCAK256; POP; PUSH1 1; SWAP1; SUB; DUP1; PUSH1 4; JUMPI; STOP
        yield return new TestCaseData(Hex("62030D405B80600052602060002050600190038060045700"), Contract, Array.Empty<byte>(), 15_821_006UL, Array.Empty<byte>())
            .SetName("keccak-loop");
        yield return new TestCaseData(null, At("06"), new byte[128], 22_280UL, new byte[64])
            .SetName("bn254-add");
    }

    [TestCaseSource(nameof(SpikeWorkloads))]
    public void Spike_workloads_use_exact_gas(byte[]? code, Address to, byte[] data, ulong expectedGas, byte[] expectedOutput)
    {
        InMemoryDb db = code is null ? new InMemoryDb().WithAccount(Sender, 1_000 * Ether) : DbWith(code);
        NevmEngine engine = Engine(db);
        engine.Block = new NevmBlock { Number = 1, Timestamp = 12, GasLimit = 60_000_000 };

        ExecutionResult result = engine.Call(CallTo(to, data).WithGasLimit(16_000_000).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(result.GasUsed, Is.EqualTo(expectedGas));
            Assert.That(result.Output, Is.EqualTo(expectedOutput));
        }
    }

    [Test]
    public void Transact_transfers_value_and_pays_fees()
    {
        Address recipient = At("b0b");
        Address coinbase = At("c01b");
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, 10 * Ether);
        NevmEngine engine = Engine(db);
        engine.Block = new NevmBlock { BaseFee = 1, Coinbase = coinbase };

        ExecutionResult result = engine.Transact(CallTo(recipient).WithValue(Ether).WithGasPrice(2).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(result.GasUsed, Is.EqualTo(21_000UL));
            Assert.That(db.GetAccount(recipient)?.Balance, Is.EqualTo(Ether));
            Assert.That(db.GetAccount(Sender)?.Balance, Is.EqualTo(9 * Ether - 42_000));
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.EqualTo(1UL));
            // The base fee is burnt; the coinbase gets the priority fee of 1 wei per gas.
            Assert.That(db.GetAccount(coinbase)?.Balance, Is.EqualTo((UInt256)21_000));
        }
    }

    [Test]
    public void Transact_rejects_a_wrong_nonce_without_touching_state()
    {
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Ether);
        NevmEngine engine = Engine(db);

        ExecutionResult result = engine.Transact(CallTo(At("b0b")).WithValue(1).WithNonce(5).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Invalid));
            Assert.That(result.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(result.GasUsed, Is.Zero);
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.Zero);
            Assert.That(db.GetAccount(At("b0b")), Is.Null);
        }
    }

    [Test]
    public void Creation_deploys_at_the_sender_nonce_address()
    {
        byte[] runtime = Hex("600160005260206000f3");
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Ether, nonce: 3);
        NevmEngine engine = Engine(db);

        ExecutionResult result = engine.Transact(new TxBuilder().WithSender(Sender).WithNonce(3).WithData(Prepare.EvmCode.ForInitOf(runtime).Done).Build());

        Address expected = ContractAddress.From(Sender, 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(result.CreatedAddress, Is.EqualTo(expected));
            Assert.That(result.Output, Is.EqualTo(runtime));
            Assert.That(db.GetCode(expected).ToArray(), Is.EqualTo(runtime));
        }
    }

    [Test]
    public void Create2_deploys_at_the_salted_address()
    {
        byte[] runtime = Hex("600160005260206000f3");
        byte[] initCode = Prepare.EvmCode.ForInitOf(runtime).Done;
        byte[] salt = Keccak.Compute("salt").BytesToArray();
        // CREATE2, then return the new address.
        byte[] factory = Prepare.EvmCode.Create2(initCode, salt, 0).PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done;
        InMemoryDb db = DbWith(factory);
        NevmEngine engine = Engine(db);

        ExecutionResult result = engine.Transact(CallTo(Contract).Build());

        Address expected = ContractAddress.From(Contract, salt, initCode);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(new Address(result.Output.AsSpan(12, Address.Size)), Is.EqualTo(expected));
            Assert.That(result.CreatedAddress, Is.Null, "a call transaction creates no contract itself");
            Assert.That(db.GetCode(expected).ToArray(), Is.EqualTo(runtime));
        }
    }

    [Test]
    public void Revert_returns_its_data_and_discards_state()
    {
        // PUSH1 1; PUSH1 0; SSTORE; PUSH4 deadbeef; PUSH1 0; MSTORE; PUSH1 4; PUSH1 28; REVERT
        InMemoryDb db = DbWith(Hex("6001600055" + "63deadbeef600052" + "6004601cfd"));
        NevmEngine engine = Engine(db);

        ExecutionResult result = engine.Transact(CallTo(Contract).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Revert));
            Assert.That(result.Output, Is.EqualTo(Hex("deadbeef")));
            Assert.That(result.Error, Is.Not.Null);
            Assert.That(db.GetStorage(Contract, 0), Is.EqualTo(UInt256.Zero));
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.EqualTo(1UL));
        }
    }

    [Test]
    public void Out_of_gas_halts_and_consumes_the_gas_limit()
    {
        // JUMPDEST; PUSH1 0; JUMP
        NevmEngine engine = Engine(DbWith(Hex("5b600056")));

        ExecutionResult result = engine.Call(CallTo(Contract).WithGasLimit(100_000).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Halt));
            Assert.That(result.GasUsed, Is.EqualTo(100_000UL));
            Assert.That(result.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(result.Output, Is.Empty);
        }
    }

    [Test]
    public void Log_is_reported()
    {
        Hash256 topic = Keccak.Compute("topic");
        // PUSH4 deadbeef; PUSH1 0; MSTORE; PUSH32 topic; PUSH1 4; PUSH1 28; LOG1; STOP
        NevmEngine engine = Engine(DbWith(Hex("63deadbeef600052" + "7f" + Convert.ToHexString(topic.Bytes) + "6004601ca100")));

        ExecutionResult result = engine.Call(CallTo(Contract).Build());

        Assert.That(result.Logs, Has.Length.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Logs[0].Address, Is.EqualTo(Contract));
            Assert.That(result.Logs[0].Topics, Is.EqualTo(new[] { topic }));
            Assert.That(result.Logs[0].Data, Is.EqualTo(Hex("deadbeef")));
        }
    }

    // PUSH1 0; SLOAD; POP, twice: a cold then a warm SLOAD.
    [TestCase("600054506000545000", false, 21_000UL + 3 + 2_100 + 2 + 3 + 100 + 2)]
    // Slot 0 is warmed by the access list, which costs 2,400 for the address and 1,900 for the key.
    [TestCase("600054506000545000", true, 21_000UL + 2_400 + 1_900 + 3 + 100 + 2 + 3 + 100 + 2)]
    // PUSH20 b0b; BALANCE; POP, twice: a cold then a warm account access.
    [TestCase("73000000000000000000000000000000000000b0b03150" + "73000000000000000000000000000000000000b0b0315000", false, 21_000UL + 3 + 2_600 + 2 + 3 + 100 + 2)]
    public void Access_costs_follow_warm_and_cold_state(string code, bool withAccessList, ulong expectedGas)
    {
        NevmEngine engine = Engine(DbWith(Hex(code)));
        TxBuilder tx = CallTo(Contract);
        if (withAccessList)
            tx.WithAccessList(new AccessList.Builder().AddAddress(Contract).AddStorage(0).Build());

        ExecutionResult result = engine.Call(tx.Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(result.GasUsed, Is.EqualTo(expectedGas));
        }
    }

    [Test]
    public void Transient_storage_starts_empty_in_every_transaction()
    {
        // PUSH0; TLOAD; PUSH0; MSTORE; PUSH1 1; PUSH0; TSTORE; PUSH1 32; PUSH0; RETURN
        InMemoryDb db = DbWith(Hex("5f5c5f5260015f5d60205ff3"));
        NevmEngine engine = Engine(db);

        ExecutionResult first = engine.Call(CallTo(Contract).Build());
        ExecutionResult second = engine.Call(CallTo(Contract).Build());
        ExecutionResult third = engine.Transact(CallTo(Contract).Build());
        ExecutionResult fourth = engine.Transact(CallTo(Contract).WithNonce(1).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Output, Is.EqualTo(new byte[32]));
            Assert.That(second.Output, Is.EqualTo(new byte[32]));
            Assert.That(third.Output, Is.EqualTo(new byte[32]));
            Assert.That(fourth.Output, Is.EqualTo(new byte[32]));
        }
    }

    [Test]
    public void Selfdestruct_of_an_existing_contract_only_moves_its_balance_after_Cancun()
    {
        // PUSH20 beneficiary; SELFDESTRUCT
        InMemoryDb db = DbWith(Prepare.EvmCode.PushData(Beneficiary).Op(Instruction.SELFDESTRUCT).Done).WithAccount(Contract, 5);
        byte[] code = db.GetCode(Contract).ToArray();
        NevmEngine engine = Engine(db, Cancun.Instance);

        ExecutionResult result = engine.Transact(CallTo(Contract).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(db.GetAccount(Beneficiary)?.Balance, Is.EqualTo((UInt256)5));
            Assert.That(db.GetAccount(Contract)?.Balance, Is.EqualTo(UInt256.Zero));
            Assert.That(db.GetCode(Contract).ToArray(), Is.EqualTo(code));
        }
    }

    [Test]
    public void Selfdestruct_in_the_creating_transaction_removes_the_contract()
    {
        byte[] initCode = Prepare.EvmCode.PushData(Beneficiary).Op(Instruction.SELFDESTRUCT).Done;
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Ether);
        NevmEngine engine = Engine(db, Cancun.Instance);

        ExecutionResult result = engine.Transact(new TxBuilder().WithSender(Sender).WithData(initCode).WithValue(7).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(db.GetAccount(Beneficiary)?.Balance, Is.EqualTo((UInt256)7));
            Assert.That(db.GetAccount(ContractAddress.From(Sender, 0)), Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> PrecompileCalls()
    {
        yield return new TestCaseData(At("01"),
            Hex("38d18acb67d25c8bb9942764b62f18e17054f66a817bd4295423adf9ed98873e000000000000000000000000000000000000000000000000000000000000001b38d18acb67d25c8bb9942764b62f18e17054f66a817bd4295423adf9ed98873e789d1dd423d25f0772d2748d60f7e4b81bb14d086eba8e8e8efb6dcff8a4ae02"),
            Hex("000000000000000000000000ceaccac640adf55b2028469bd36ba501f28b699d")).SetName("ecrecover");
        yield return new TestCaseData(At("02"), Array.Empty<byte>(),
            Hex("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")).SetName("sha256");
        yield return new TestCaseData(At("03"), Array.Empty<byte>(),
            Hex("0000000000000000000000009c1185a5c5e9fc54612808977ee8f548b2258d31")).SetName("ripemd160");
        yield return new TestCaseData(At("04"), Hex("0102"), Hex("0102")).SetName("identity");
        // 2 ** 10 % 1000
        yield return new TestCaseData(At("05"),
            Hex("0000000000000000000000000000000000000000000000000000000000000001" +
                "0000000000000000000000000000000000000000000000000000000000000001" +
                "0000000000000000000000000000000000000000000000000000000000000002" + "020a03e8"),
            Hex("0018")).SetName("modexp");
        // The empty pairing product is one.
        yield return new TestCaseData(At("08"), Array.Empty<byte>(),
            Hex("0000000000000000000000000000000000000000000000000000000000000001")).SetName("bn254-pairing");
        yield return new TestCaseData(At("09"),
            Hex("0000000c48c9bdf267e6096a3ba7ca8485ae67bb2bf894fe72f36e3cf1361d5f3af54fa5d182e6ad7f520e511f6c3e2b8c68059b6bbd41fbabd9831f79217e1319cde05b61626300000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000300000000000000000000000000000001"),
            Hex("ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d17d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923")).SetName("blake2f");
        yield return new TestCaseData(At("0a"), PointEvaluationOfTheZeroPolynomial(), PointEvaluationSuccess).SetName("kzg-point-evaluation");
        yield return new TestCaseData(At("0b"),
            Hex("0000000000000000000000000000000017f1d3a73197d7942695638c4fa9ac0fc3688c4f9774b905a14e3a3f171bac586c55e83ff97a1aeffb3af00adb22c6bb0000000000000000000000000000000008b3f481e3aaa0f1a09e30ed741d8ae4fcf5e095d5d00af600db18cb2c04b3edd03cc744a2888ae40caa232946c5e7e100000000000000000000000000000000112b98340eee2777cc3c14163dea3ec97977ac3dc5c70da32e6e87578f44912e902ccef9efe28d4a78b8999dfbca942600000000000000000000000000000000186b28d92356c4dfec4b5201ad099dbdede3781f8998ddf929b4cd7756192185ca7b8f4ef7088f813270ac3d48868a21"),
            Hex("000000000000000000000000000000000a40300ce2dec9888b60690e9a41d3004fda4886854573974fab73b046d3147ba5b7a5bde85279ffede1b45b3918d82d0000000000000000000000000000000006d3d887e9f53b9ec4eb6cedf5607226754b07c01ace7834f57f3e7315faefb739e59018e22c492006190fba4a870025")).SetName("bls12-g1add");
        yield return new TestCaseData(At("0100"),
            Hex("bb5a52f42f9c9261ed4361f59422a1e30036e7c32b270c8807a419feca6050232ba3a8be6b94d5ec80a6d9d1190a436effe50d85a1eee859b8cc6af9bd5c2e184cd60b855d442f5b3c7b11eb6c4e0ae7525fe710fab9aa7c77a67f79e6fadd762927b10512bae3eddcfe467828128bad2903269919f7086069c8c4df6c732838c7787964eaac00e5921fb1498a60f4606766b3d9685001558d1a974e7341513e"),
            Hex("0000000000000000000000000000000000000000000000000000000000000001")).SetName("p256verify");
    }

    /// <summary>Proves that the zero polynomial, committed to as the point at infinity, is zero at zero.</summary>
    private static byte[] PointEvaluationOfTheZeroPolynomial()
    {
        byte[] infinity = new byte[48];
        infinity[0] = 0xc0;
        byte[] versionedHash = SHA256.HashData(infinity);
        versionedHash[0] = 0x01;
        return [.. versionedHash, .. new byte[32], .. new byte[32], .. infinity, .. infinity];
    }

    /// <summary>The field elements per blob and the BLS modulus, which a successful point evaluation returns.</summary>
    private static readonly byte[] PointEvaluationSuccess = Hex(
        "0000000000000000000000000000000000000000000000000000000000001000" +
        "73eda753299d7d483339d80809a1d80553bda402fffe5bfeffffffff00000001");

    // Before Cancun, so only the extra precompile makes the engine load the KZG setup. Run alone, nothing else has
    // loaded it in the process.
    [Test]
    public void Point_evaluation_added_as_an_extra_precompile_loads_the_KZG_setup()
    {
        NevmOptions options = new()
        {
            Spec = Shanghai.Instance,
            ExtraPrecompiles = new Dictionary<Address, IPrecompile> { [At("0a")] = KzgPointEvaluationPrecompile.Instance },
        };
        NevmEngine engine = NevmEngine.Create(options, new InMemoryDb());

        ExecutionResult result = engine.Call(CallTo(At("0a"), PointEvaluationOfTheZeroPolynomial()).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(result.Output, Is.EqualTo(PointEvaluationSuccess));
        }
    }

    [TestCaseSource(nameof(PrecompileCalls))]
    public void Precompiles_of_every_family_run(Address precompile, byte[] input, byte[] expectedOutput)
    {
        NevmEngine engine = Engine(new InMemoryDb());

        ExecutionResult result = engine.Call(CallTo(precompile, input).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(result.Output, Is.EqualTo(expectedOutput));
        }
    }

    [Test]
    public void Extra_precompile_is_callable_from_contracts()
    {
        Address reverser = At("0123");
        // STATICCALL the reverser with 0x0102, then return its output.
        byte[] code = Prepare.EvmCode.StoreDataInMemory(0, "0102")
            .PushData(2).PushData(32).PushData(2).PushData(0).PushData(reverser).PushData(100_000).Op(Instruction.STATICCALL)
            .Op(Instruction.POP).Return(2, 32).Done;
        NevmOptions options = new() { Spec = Osaka.Instance, ExtraPrecompiles = new Dictionary<Address, IPrecompile> { [reverser] = new ReversePrecompile() } };
        NevmEngine engine = NevmEngine.Create(options, DbWith(code));

        ExecutionResult direct = engine.Call(CallTo(reverser, Hex("010203")).Build());
        ExecutionResult nested = engine.Call(CallTo(Contract).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(direct.Output, Is.EqualTo(Hex("030201")));
            Assert.That(nested.Output, Is.EqualTo(Hex("0201")));
        }
    }

    [Test]
    public void Extra_precompile_outside_the_precompile_range_is_rejected()
    {
        // Precompile addresses have their first 16 bytes zero; this one has a non-zero fourth byte.
        NevmOptions options = new() { ExtraPrecompiles = new Dictionary<Address, IPrecompile> { [At("01" + new string('0', 32))] = new ReversePrecompile() } };

        Assert.Throws<ArgumentException>(() => NevmEngine.Create(options, new InMemoryDb()));
    }

    // Block 300 sees the hashes of blocks 44 to 299.
    [TestCase(299UL, true)]
    [TestCase(44UL, true)]
    [TestCase(43UL, false)]
    [TestCase(300UL, false)]
    public void Blockhash_reads_the_callback_within_256_blocks(ulong number, bool expectHash)
    {
        // PUSH2 number; BLOCKHASH; PUSH0; MSTORE; PUSH1 32; PUSH0; RETURN
        byte[] code = Hex("61" + number.ToString("x4") + "405f5260205ff3");
        NevmOptions options = new() { Spec = Osaka.Instance, BlockhashCallback = n => Keccak.Compute(n.ToString()) };
        NevmEngine engine = NevmEngine.Create(options, DbWith(code));
        engine.Block = new NevmBlock { Number = 300 };

        ExecutionResult result = engine.Call(CallTo(Contract).Build());

        Assert.That(result.Output, Is.EqualTo(expectHash ? Keccak.Compute(number.ToString()).BytesToArray() : new byte[32]));
    }

    [Test]
    public void Slotnum_returns_the_block_slot_number()
    {
        // SLOTNUM; PUSH0; MSTORE; PUSH1 32; PUSH0; RETURN
        NevmEngine engine = Engine(DbWith(Hex("4b5f5260205ff3")), Amsterdam.Instance);
        engine.Block = new NevmBlock { SlotNumber = 0x1234 };

        ExecutionResult result = engine.Call(CallTo(Contract).Build());

        Assert.That(new UInt256(result.Output, isBigEndian: true), Is.EqualTo((UInt256)0x1234));
    }

    // With call data: SSTORE(0, 42); without: return SLOAD(0).
    // CALLDATASIZE; ISZERO; PUSH1 11; JUMPI; PUSH1 42; PUSH1 0; SSTORE; STOP;
    // JUMPDEST; PUSH1 0; SLOAD; PUSH1 0; MSTORE; PUSH1 32; PUSH1 0; RETURN
    private static readonly byte[] StoreOrLoad = Hex("3615600b57602a600055005b60005460005260206000f3");

    [Test]
    public void Call_leaves_the_state_unchanged()
    {
        InMemoryDb db = DbWith(StoreOrLoad);
        NevmEngine engine = Engine(db);

        ExecutionResult store = engine.Call(CallTo(Contract, [1]).Build());
        ExecutionResult load = engine.Call(CallTo(Contract).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Status, Is.EqualTo(ExecutionStatus.Success), store.Error);
            Assert.That(load.Output, Is.EqualTo(new byte[32]));
            Assert.That(db.GetStorage(Contract, 0), Is.EqualTo(UInt256.Zero));
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.Zero);
        }
    }

    [Test]
    public void Transact_persists_storage_for_later_transactions()
    {
        InMemoryDb db = DbWith(StoreOrLoad);
        NevmEngine engine = Engine(db);

        ExecutionResult store = engine.Transact(CallTo(Contract, [1]).Build());
        ExecutionResult load = engine.Call(CallTo(Contract).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Status, Is.EqualTo(ExecutionStatus.Success), store.Error);
            Assert.That(db.GetStorage(Contract, 0), Is.EqualTo((UInt256)42));
            Assert.That(load.Output[^1], Is.EqualTo(42));
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.EqualTo(1UL));
        }
    }

    [Test]
    public void Preset_storage_is_read_and_clearing_it_is_refunded()
    {
        InMemoryDb db = DbWith(StoreOrLoad).WithStorage(Contract, 0, 7);
        // PUSH1 0; PUSH1 0; SSTORE
        db.WithCode(At("c1ea"), Hex("6000600055")).WithStorage(At("c1ea"), 0, 7);
        NevmEngine engine = Engine(db);

        ExecutionResult load = engine.Call(CallTo(Contract).Build());
        ExecutionResult clear = engine.Transact(CallTo(At("c1ea")).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(load.Output[^1], Is.EqualTo(7));
            Assert.That(clear.Status, Is.EqualTo(ExecutionStatus.Success), clear.Error);
            Assert.That(clear.GasRefunded, Is.EqualTo(4_800UL));
            Assert.That(clear.GasUsed, Is.EqualTo(21_000UL + 3 + 3 + 5_000 - 4_800));
            Assert.That(db.GetStorage(At("c1ea"), 0), Is.EqualTo(UInt256.Zero));
            Assert.That(db.GetAccount(At("c1ea"))?.HasStorage, Is.False);
        }
    }

    [Test]
    public void Code_runs_as_given_to_WithCode_though_the_caller_changes_its_array()
    {
        // PUSH1 0x2a; PUSH0; MSTORE; PUSH1 32; PUSH0; RETURN
        byte[] code = Hex("602a5f5260205ff3");
        byte[] original = (byte[])code.Clone();
        InMemoryDb db = DbWith(code);
        code[1] = 0x07;

        ExecutionResult result = Engine(db).Call(CallTo(Contract).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Output[^1], Is.EqualTo(0x2a));
            Assert.That(db.GetCode(Contract).ToArray(), Is.EqualTo(original));
        }
    }

    private sealed class ReversePrecompile : IPrecompile
    {
        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 10;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
        {
            byte[] output = inputData.ToArray();
            Array.Reverse(output);
            return output;
        }
    }
}
