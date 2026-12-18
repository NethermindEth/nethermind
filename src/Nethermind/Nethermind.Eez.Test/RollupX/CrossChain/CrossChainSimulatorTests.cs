// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

public class CrossChainSimulatorTests
{
    private const ulong RollupId = 1;
    private static readonly ISpecProvider Specs = new TestSpecProvider(Prague.Instance);
    private static readonly IReleaseSpec Spec = Prague.Instance;
    private static readonly Address L1Manager = Address.FromNumber(0x1111);
    private static readonly Address L2Manager = Address.FromNumber(0x2222);
    private static readonly Address L1Target = Address.FromNumber(0xa1);
    private static readonly Address L2Target = Address.FromNumber(0xa2);
    private static readonly Address L2Caller = Address.FromNumber(0xc2);
    private static readonly Address L1Caller = Address.FromNumber(0xc1);
    private static readonly Address L2ProxyOfL1Target = Address.FromNumber(0xb2);
    private static readonly Address L1ProxyOfL2Target = Address.FromNumber(0xb1);

    /// <summary>A manager whose proxy for any address is the address itself.</summary>
    private static readonly byte[] IdentityManager = Bytes.FromHexString("6004356000526020" + "6000f3");

    /// <summary>Stores the caller in slot 1 and returns 42.</summary>
    private static readonly byte[] RecordCaller = Bytes.FromHexString("33600155" + "602a60005260206000f3");

    [Test]
    public void Outbound_RecordsTheL1CallAndItsResult()
    {
        (CrossChainSimulator simulator, IWorldState l1, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: false));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        SimulationOutcome.Composed composed = Composed(outcome);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Shape(composed.Messages), Is.EqualTo(new[] { "Initiate:1", "Call:0", "Return:True", "Finish" }));
            StreamMessage.Call call = (StreamMessage.Call)composed.Messages[1];
            Assert.That((call.From, call.To, call.Gas), Is.EqualTo((L2Caller, L1Target, 0UL)), "the caller on L2 and the original target on L1");
            Assert.That(((StreamMessage.Return)composed.Messages[2]).ReturnData.ToArray(), Is.EqualTo(Word(42)));
            Assert.That(((StreamMessage.Initiate)composed.Messages[0]).TxData.ToArray(),
                Is.EqualTo(TxDecoder.Instance.Encode(UserTransaction(L2Caller), RlpBehaviors.SkipTypedWrapping)));
            Assert.That(composed.Succeeded, Is.True);
            Assert.That(Slot(l1, L1Target, 1), Is.EqualTo(new UInt256(L2Caller.Bytes, isBigEndian: true)), "the L1 call runs from the caller's proxy");
        }
    }

    [Test]
    public void Inbound_RecordsTheL2CallFromTheL1Caller()
    {
        (CrossChainSimulator simulator, _, IWorldState l2) = Chains(l1Caller: Caller(L1ProxyOfL2Target, revert: false));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L1Caller), CrossChainDirection.Inbound, CancellationToken.None);

        SimulationOutcome.Composed composed = Composed(outcome);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Shape(composed.Messages), Is.EqualTo(new[] { "Initiate:0", "Call:1", "Return:True", "Finish" }));
            Assert.That(Slot(l2, L2Target, 1), Is.EqualTo(new UInt256(L1Caller.Bytes, isBigEndian: true)));
        }
    }

    [Test]
    public void RevertedFrame_UndoesTheOtherChainAndBracketsItsCalls()
    {
        (CrossChainSimulator simulator, IWorldState l1, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: true));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        SimulationOutcome.Composed composed = Composed(outcome);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Shape(composed.Messages), Is.EqualTo(new[] { "Initiate:1", "Snapshot", "Call:0", "Return:True", "Revert", "Finish" }));
            Assert.That(composed.Succeeded, Is.False);
            Assert.That(Slot(l1, L1Target, 1), Is.EqualTo(UInt256.Zero), "the reverted frame's L1 call is undone");
        }
    }

    [Test]
    public void NoCrossChainCall_IsPoison_AndLeavesNoTrace()
    {
        (CrossChainSimulator simulator, _, IWorldState l2) = Chains(l2Caller: RecordCaller);

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(new SimulationOutcome.Rejected(SimulationFault.Poison, "the transaction makes no cross-chain call")));
            Assert.That(l2.GetNonce(TestItem.AddressA), Is.Zero);
            Assert.That(Slot(l2, L2Caller, 1), Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void CallbackIntoTheCallingChain_IsPoison()
    {
        (CrossChainSimulator simulator, _, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: false), l1Target: Caller(L1ProxyOfL2Target, revert: false));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        Assert.That(outcome, Is.EqualTo(new SimulationOutcome.Rejected(SimulationFault.Poison,
            "the cross-chain call calls back into L2, which the sequencer does not compose yet")));
    }

    [Test]
    public void ProxyOfAnotherRollup_IsPoison()
    {
        (CrossChainSimulator simulator, _, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: false), l2ProxyRollup: 7);

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        Assert.That(outcome, Is.EqualTo(new SimulationOutcome.Rejected(SimulationFault.Poison,
            "the transaction calls a proxy of rollup 7, which this sequencer does not compose")));
    }

    [Test]
    public void NonceGap_IsBlocked()
    {
        (CrossChainSimulator simulator, _, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: false));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller, nonce: 3), CrossChainDirection.Outbound, CancellationToken.None);

        Assert.That(outcome, Is.TypeOf<SimulationOutcome.Rejected>().With.Property(nameof(SimulationOutcome.Rejected.Fault)).EqualTo(SimulationFault.Blocked));
    }

    [Test]
    public void GasLeftInTheBlockTooLow_IsBlocked()
    {
        IWorldState l1 = Seeded(L1Manager, L1ProxyOfL2Target, L2Target, RollupId, (L1Target, RecordCaller));
        IWorldState l2 = Seeded(L2Manager, L2ProxyOfL1Target, L1Target, EezConstants.L1RollupId, (L2Caller, Caller(L2ProxyOfL1Target, revert: false)));
        BlockHeader full = Build.A.BlockHeader.WithNumber(2).WithGasLimit(100_000).WithBaseFee(1).WithBeneficiary(TestItem.AddressC).TestObject;
        CrossChainSimulator simulator = new(Chain("L1", EezConstants.L1RollupId, l1, L1Manager),
            new SimulatedChain("L2", RollupId, l2, full, L2Manager, Specs, new TestBlockhashProvider(Specs), LimboLogs.Instance));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        Assert.That(outcome, Is.TypeOf<SimulationOutcome.Rejected>().With.Property(nameof(SimulationOutcome.Rejected.Fault)).EqualTo(SimulationFault.Blocked),
            "a transaction that does not fit the gas left in the slot's block may fit another; it is not poison");
    }

    [Test]
    public void FailedL1Read_IsTransient_AndLeavesNoTrace()
    {
        IWorldState l2 = Seeded(L2Manager, L2ProxyOfL1Target, L1Target, EezConstants.L1RollupId, (L2Caller, Caller(L2ProxyOfL1Target, revert: false)));
        BlockHeader l1Parent = Build.A.BlockHeader.WithNumber(1).WithStateRoot(Keccak.EmptyTreeHash).TestObject;
        using L1Simulation remote = new(new L1SimulationState(new FailingReader()), l1Parent, Block(), Specs, new TestBlockhashProvider(Specs), LimboLogs.Instance);
        CrossChainSimulator simulator = new(Chain("L1", EezConstants.L1RollupId, remote.State, L1Manager), Chain("L2", RollupId, l2, L2Manager));

        SimulationOutcome outcome = simulator.Simulate(UserTransaction(L2Caller), CrossChainDirection.Outbound, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(new SimulationOutcome.Rejected(SimulationFault.Transient, "eth_getProof on L1 failed: connection refused")));
            Assert.That(l2.GetNonce(TestItem.AddressA), Is.Zero);
        }
    }

    [Test]
    public async Task OffRpcThreads_RunsOnADedicatedThread()
    {
        bool pooled = await CrossChainSimulator.OffRpcThreads(static () => Thread.CurrentThread.IsThreadPoolThread, CancellationToken.None);

        Assert.That(pooled, Is.False, "blocking L1 reads must not hold thread-pool threads that serve RPC");
    }

    [Test]
    public void Composer_ComposesOutboundBeforeInbound_AndSortsOutTheRest()
    {
        (CrossChainSimulator simulator, _, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: false), l1Caller: Caller(L1ProxyOfL2Target, revert: false));
        HeldPool pool = new(new HeldPoolLimits(16, 8, 1 << 20));
        HeldTransaction inbound = Held(UserTransaction(L1Caller, key: TestItem.PrivateKeyB), CrossChainDirection.Inbound);
        HeldTransaction blocked = Held(UserTransaction(L2Caller, key: TestItem.PrivateKeyE), CrossChainDirection.Outbound);
        HeldTransaction poison = Held(UserTransaction(L2Target, key: TestItem.PrivateKeyD), CrossChainDirection.Outbound);
        HeldTransaction poisonNext = Held(UserTransaction(L2Caller, nonce: 1, key: TestItem.PrivateKeyD), CrossChainDirection.Outbound);
        HeldTransaction outbound = Held(UserTransaction(L2Caller), CrossChainDirection.Outbound);
        foreach (HeldTransaction held in new[] { inbound, blocked, poison, poisonNext, outbound })
            Assert.That(pool.Admit(held, 0).Accepted, Is.True);
        NativeLiveSource source = new(Specs.ChainId, Keccak.Compute("L1 parent").ValueHash256);
        EezSettlementContext context = new(RollupId, Specs.ChainId, Address.Zero, default, 1);
        EezChainRules rules = EezChainRules.NativeRollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressF);

        ComposedSync? composed = new CrossChainComposer(pool, 16, LimboLogs.Instance).Compose(simulator, source, context, rules, CancellationToken.None);

        Assert.That(composed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(composed!.Sources, Is.EqualTo(new[] { outbound, inbound }), "every outbound group comes before every inbound one");
            Assert.That(Shape(composed.Messages), Is.EqualTo(new[] { "Initiate:1", "Call:0", "Return:True", "Finish", "Initiate:0", "Call:1", "Return:True", "Finish" }));
            Assert.That(composed.Suffix, Has.Length.EqualTo(3), "load and user transaction for the outbound group, one delivery for the inbound one");
            Assert.That(composed.Suffix[1], Is.EqualTo(outbound.Raw));
            Assert.That(composed.Inbound, Is.EqualTo(new[] { inbound.Raw }));
            Assert.That(pool.Candidates(), Is.EqualTo(new[] { blocked with { ExcludedSlots = 1 } }), "the blocked transaction waits, charged a slot; the poisoned chain leaves");
            Assert.That(pool.ClaimedCount, Is.EqualTo(2), "the composed sources stay claimed until their settlement");
        }
    }

    [Test]
    public void Composer_Throws_ReturnsEveryClaimToTheQueue()
    {
        (CrossChainSimulator simulator, _, _) = Chains(l2Caller: Caller(L2ProxyOfL1Target, revert: false));
        HeldPool pool = new(new HeldPoolLimits(16, 8, 1 << 20));
        HeldTransaction outbound = Held(UserTransaction(L2Caller), CrossChainDirection.Outbound);
        Assert.That(pool.Admit(outbound, 0).Accepted, Is.True);
        EezChainRules rules = EezChainRules.NativeRollupX(new RollupXSchedule(1, 5, new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0), TestItem.AddressF);

        Assert.Throws<OperationCanceledException>(() => new CrossChainComposer(pool, 16, LimboLogs.Instance).Compose(simulator,
            new NativeLiveSource(Specs.ChainId, Keccak.Compute("L1 parent").ValueHash256), new EezSettlementContext(RollupId, Specs.ChainId, Address.Zero, default, 1),
            rules, new CancellationToken(canceled: true)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Candidates(), Is.EqualTo(new[] { outbound }));
            Assert.That(pool.ClaimedCount, Is.Zero, "a claim left behind would reserve its nonce forever");
        }
    }

    private static HeldTransaction Held(Transaction transaction, CrossChainDirection direction)
    {
        byte[] raw = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        return new HeldTransaction(raw, Keccak.Compute(raw), transaction.SenderAddress!, transaction.Nonce, direction, transaction.MaxFeePerGas, transaction.MaxPriorityFeePerGas);
    }

    private static SimulationOutcome.Composed Composed(SimulationOutcome outcome)
    {
        Assert.That(outcome, Is.TypeOf<SimulationOutcome.Composed>(), outcome.ToString());
        return (SimulationOutcome.Composed)outcome;
    }

    private static string[] Shape(StreamMessage[] messages) => messages.Select(static message => message switch
    {
        StreamMessage.Initiate initiate => $"Initiate:{initiate.ChainId}",
        StreamMessage.Call call => $"Call:{call.ToChain}",
        StreamMessage.StaticCall call => $"StaticCall:{call.ToChain}",
        StreamMessage.Return result => $"Return:{result.Success}",
        _ => message.GetType().Name,
    }).ToArray();

    private static (CrossChainSimulator, IWorldState L1, IWorldState L2) Chains(byte[]? l2Caller = null, byte[]? l1Caller = null, byte[]? l1Target = null,
        ulong l2ProxyRollup = EezConstants.L1RollupId)
    {
        IWorldState l1 = Seeded(L1Manager, L1ProxyOfL2Target, L2Target, RollupId, (L1Target, l1Target ?? RecordCaller), (L1Caller, l1Caller ?? RecordCaller));
        IWorldState l2 = Seeded(L2Manager, L2ProxyOfL1Target, L1Target, l2ProxyRollup, (L2Target, RecordCaller), (L2Caller, l2Caller ?? RecordCaller));
        return (new CrossChainSimulator(Chain("L1", EezConstants.L1RollupId, l1, L1Manager), Chain("L2", RollupId, l2, L2Manager)), l1, l2);
    }

    private static SimulatedChain Chain(string name, ulong rollupId, IWorldState state, Address manager) =>
        new(name, rollupId, state, Block(), manager, Specs, new TestBlockhashProvider(Specs), LimboLogs.Instance);

    private static IWorldState Seeded(Address manager, Address proxy, Address original, ulong rollupId, params (Address Address, byte[] Code)[] contracts)
    {
        IWorldState state = TestWorldStateFactory.CreateForTest();
        state.BeginScope(IWorldState.PreGenesis);
        foreach (Address funded in new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressD })
            state.CreateAccount(funded, (UInt256)1_000_000_000_000_000_000UL);
        state.CreateAccount(manager, 0);
        state.InsertCode(manager, IdentityManager, Spec);
        byte[] packed = new byte[32];
        packed[31] = 1;
        original.Bytes.CopyTo(packed.AsSpan(11));
        BinaryPrimitives.WriteUInt64BigEndian(packed.AsSpan(3), rollupId);
        byte[] key = new byte[64];
        proxy.Bytes.CopyTo(key.AsSpan(12));
        state.Set(new StorageCell(manager, new UInt256(Keccak.Compute(key).Bytes, isBigEndian: true)), new UInt256(packed, isBigEndian: true));
        foreach ((Address address, byte[] code) in contracts)
        {
            state.CreateAccount(address, 0);
            state.InsertCode(address, code, Spec);
        }
        state.Commit(Spec);
        return state;
    }

    /// <summary>Calls <paramref name="proxy"/> with no data and returns its output, or reverts after the call.</summary>
    private static byte[] Caller(Address proxy, bool revert) => Bytes.FromHexString(
        "60206000600060006000" + "73" + Convert.ToHexString(proxy.Bytes) + "5af150" + "60206000" + (revert ? "fd" : "f3"));

    private static BlockHeader Block() => Build.A.BlockHeader.WithNumber(2).WithGasLimit(30_000_000).WithBaseFee(1).WithBeneficiary(TestItem.AddressC).TestObject;

    private static Transaction UserTransaction(Address to, ulong nonce = 0, PrivateKey? key = null) =>
        Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(Specs.ChainId).WithNonce(nonce).WithTo(to).WithGasLimit(500_000)
            .WithMaxFeePerGas(10).WithMaxPriorityFeePerGas(1).SignedAndResolved(new EthereumEcdsa(Specs.ChainId), key ?? TestItem.PrivateKeyA).TestObject;

    private static byte[] Word(ulong value) => new UInt256(value).ToBigEndian();

    private static UInt256 Slot(IWorldState state, Address address, ulong index)
    {
        state.Get(new StorageCell(address, index), out UInt256 value);
        return value;
    }

    private sealed class FailingReader : IL1StateReader
    {
        public Hash256 StateRoot => Keccak.EmptyTreeHash;
        public Account? Account(Address address) => throw new L1SimulationException("eth_getProof on L1 failed: connection refused");
        public UInt256 Storage(Address address, in UInt256 index) => throw new L1SimulationException("eth_getStorageAt on L1 failed: connection refused");
        public byte[] Code(Address address) => throw new L1SimulationException("eth_getCode on L1 failed: connection refused");
    }
}
