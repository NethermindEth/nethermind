// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Nethermind.Eez.Test;

public partial class EezStatelessExecutorTests
{
    private const string Block13 = UpstreamVectors.Rollup0Stateless + "stateless-block-13";
    private const string Checkpoint2175 = UpstreamVectors.Rollup0Stateless + "stateless-checkpoint-2175";
    private const string Window630 = UpstreamVectors.Rollup0Stateless + "nonzero-outbound-630";
    private const string Window84 = StatelessFixtures.Window84;

    [Test]
    public void Execute_RecordedBlock_ReproducesItsHashAndPostStateRoot()
    {
        EezStatelessBlockResult result = Executor(Block13).Execute([Block13Input()], [])[0];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Hash, Is.EqualTo(new Hash256("0x16b64a78e9b3e0d533cafe81f9121735f6a2c8122c69b0bb5994ee75fe7bface")),
            "the re-executed block hashes to the recorded block hash");
        Assert.That(result.PostStateRoot, Is.EqualTo(new Hash256("0xf09d8f7da5bc5036f8dd9536c953e2212390a46fb3e553ece2b7d419131537b1")),
            "the post-state root derived from the witness matches the recording");
    }

    [TestCase(new[] { 0, 1, 2 }, TestName = "EveryTransaction")]
    [TestCase(new[] { 0, 2 }, TestName = "SparseSelection")]
    public void Execute_SettlingBlockCheckpoints_MatchTheRecordedPrefixRoots(int[] indices)
    {
        JsonElement oracle = StatelessFixtures.ReadJson(Checkpoint2175, "checkpoint-oracle-2175.json");
        Hash256[] expectedRoots = oracle.GetProperty("transaction_state_roots").EnumerateArray().Select(static root => new Hash256(root.GetString()!)).ToArray();
        Hash256 blockHash = OracleHash(oracle, "block_hash");
        EezStatelessBlockResult result = CheckpointExecutor().Execute([CheckpointInput()], indices)[0];
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Hash, Is.EqualTo(blockHash), "precondition: the settling block re-executes to its recorded hash");
        Assert.That(result.Checkpoints.Select(static c => c.TransactionIndex), Is.EqualTo(indices), "one checkpoint per selected transaction");
        Assert.That(result.Checkpoints.Select(static c => c.StateRoot), Is.EqualTo(indices.Select(i => expectedRoots[i])),
            "each prefix root equals the state root the composer recorded for that transaction");
        Assert.That(result.Checkpoints[^1].BlockHash, Is.EqualTo(blockHash), "the candidate ending with the last transaction is the block itself");
        Assert.That(result.Checkpoints[..^1].Select(static c => c.BlockHash), Has.None.EqualTo(blockHash).And.Unique,
            "every shorter prefix commits to a distinct candidate block");
    }

    [Test]
    public void Execute_RecordedWindow_ChainsToTheRecordedFinalRoot()
    {
        EezStatelessBlockResult[] results = Executor(Window630).Execute(WindowBlocks(Window630, Enumerable.Range(626, 5)), []);
        JsonElement oracle = StatelessFixtures.ReadJson(Window630, "oracle.json");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(results[^1].Hash, Is.EqualTo(OracleHash(oracle, "settling_block_hash")), "the settling block re-executes to its recorded hash");
        Assert.That(results[^1].PostStateRoot, Is.EqualTo(OracleHash(oracle, "final_state_root")), "the window ends in the recorded final state root");
    }

    [Test]
    public void Execute_WindowOnEezGenesis_ReproducesTheWindowBoundaries()
    {
        EezStatelessBlockResult[] results = Executor(Window84).Execute(WindowBlocks(Window84, Enumerable.Range(79, 6)), []);
        JsonElement oracle = StatelessFixtures.ReadJson(Window84, "oracle.json");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(results[0].Block.ParentHash, Is.EqualTo(OracleHash(oracle, "window_pre_block_hash")), "the window starts on the recorded parent");
        Assert.That(results[^1].Hash, Is.EqualTo(OracleHash(oracle, "window_post_block_hash")),
            "codeless request predeploys produce no requests, so every block re-executes to its recorded hash");
    }

    [TestCase("gap", "every block must build on the previous one", TestName = "Execute_WindowWithAGap_IsRejected")]
    [TestCase("state-root", "a header whose state root the witness does not reproduce is invalid", TestName = "Execute_BlockWithTamperedStateRoot_IsRejected")]
    [TestCase("witness", "a witness that cannot open the parent state root rejects the block", TestName = "Execute_WitnessMissingTheParentState_IsRejected")]
    public void Execute_InvalidInput_IsRejected(string change, string because)
    {
        EezStatelessBlock block = Block13Input();
        EezStatelessBlock[] window = change switch
        {
            "gap" => WindowBlocks(Window84, [79, 81]),
            "state-root" => [block with { Rlp = TamperStateRoot(block.Rlp) }],
            _ => [block with { Witness = StripState(block) }],
        };
        Assert.That(() => Executor(change == "gap" ? Window84 : Block13).Execute(window, []), Fails(EezStatelessFailure.Rejected), because);
    }

    [TestCase(new[] { 1, 0 }, TestName = "Unordered")]
    [TestCase(new[] { 3 }, TestName = "OutOfRange")]
    public void Execute_ImpossibleCheckpoints_AreAnInternalInvariant(int[] indices)
    {
        EezStatelessExecutor executor = CheckpointExecutor();
        EezStatelessBlock input = CheckpointInput();
        Assert.That(() => executor.Execute([input], indices), Fails(EezStatelessFailure.InternalInvariant),
            "the checkpoint plan is derived by the caller, so an impossible one is a caller bug, not an invalid block");
    }

    [TestCase(true, TestName = "CallsBeaconRoots")]
    [TestCase(false, TestName = "SkipsBeaconRoots")]
    public void CreateEnvironment_BindsTheChainBeaconRootsAndEmptyRequestsHandlers(bool callsBeaconRoots)
    {
        EezChainRules rules = callsBeaconRoots ? EezChainRules.Rollup0 : EezChainRules.Rollup0.WithoutConsensusLayerCalls();
        StatelessBlockProcessingEnv env = Executor(Block13, rules).CreateEnvironment(Block13Input().Witness);
        ITransactionProcessor processor = Substitute.For<ITransactionProcessor>();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(InvokeHook(env, "CreateBeaconBlockRootHandler", processor),
            callsBeaconRoots ? Is.TypeOf<BeaconBlockRootHandler>() : Is.SameAs(NoBeaconRootsCall.Instance));
        Assert.That(InvokeHook(env, "CreateExecutionRequestsProcessor", processor), Is.SameAs(EezEmptyExecutionRequestsProcessor.Instance));
    }

    [Test]
    public void CreateEnvironment_ReusesTheTransactionValidator()
    {
        RecordingProfile profile = new();
        EezStatelessBlock block = Block13Input();
        EezStatelessExecutor executor = Executor(Block13, profile.ReadGenesis(default, default));
        _ = executor.CreateEnvironment(block.Witness).BlockValidator;
        _ = executor.CreateEnvironment(block.Witness).BlockValidator;
        Assert.That(profile.TxValidators, Has.Count.EqualTo(2).And.All.SameAs(profile.TxValidators[0]));
    }

    private static object? InvokeHook(StatelessBlockProcessingEnv env, string name, ITransactionProcessor processor) =>
        typeof(StatelessBlockProcessingEnv).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(env, [processor]);

    private static IResolveConstraint Fails(EezStatelessFailure failure) =>
        Throws.TypeOf<EezStatelessException>().With.Property(nameof(EezStatelessException.Failure)).EqualTo(failure);

    private static Hash256 OracleHash(JsonElement oracle, string name) => new(oracle.GetProperty(name).GetString()!);

    private static EezStatelessBlock Block13Input() => StatelessFixtures.ReadBlock(Block13, "block-13.rlp", "witness-13.json");

    private static EezStatelessBlock CheckpointInput() =>
        StatelessFixtures.ReadBlock(Checkpoint2175, "checkpoint-block-2175.rlp.hex", "checkpoint-witness-2175.json");

    private static EezStatelessBlock[] WindowBlocks(string fixture, IEnumerable<int> numbers) =>
        numbers.Select(n => StatelessFixtures.ReadBlock(fixture, $"block-{n}.rlp.hex", $"witness-{n}.json")).ToArray();

    private static EezStatelessExecutor CheckpointExecutor() =>
        new(StatelessFixtures.ReadSpecProvider(Checkpoint2175, "checkpoint-chain-config.json"), EezChainRules.Rollup0, LimboLogs.Instance);

    private static EezStatelessExecutor Executor(string fixture, EezChainRules? rules = null) =>
        new(StatelessFixtures.ReadSpecProvider(fixture, "chain-config.json"), rules ?? EezChainRules.Rollup0, LimboLogs.Instance);

    private static byte[] TamperStateRoot(byte[] rlp)
    {
        Block block = Rlp.Decode<Block>(rlp)!;
        block.Header.StateRoot = Keccak.Compute("tampered");
        return Rlp.Encode(block);
    }

    private static Witness StripState(EezStatelessBlock block) => new()
    {
        State = new ArrayPoolList<byte[]>(0),
        Codes = block.Witness.Codes,
        Keys = block.Witness.Keys,
        Headers = block.Witness.Headers,
    };

    private sealed class RecordingProfile : EezExecutionProfile
    {
        public List<ITxValidator> TxValidators { get; } = [];

        public override string Id => "recording";

        protected internal override EezChainRules ReadGenesis(in JsonElement genesis, in JsonElement config) =>
            CreateRules(EezConstants.Eezl2Address, null, EezConstants.SystemTxType, [], null, callsConsensusContracts: true,
                usesPositionGas: false, finalizesProtocolBalances: false, checkDisabledConsensusFields: false);

        protected internal override Func<ITxValidator, IHeaderValidator, IUnclesValidator, IBlockValidator> BindBlockValidator(
            ISpecProvider specs, EezChainRules rules, ILogManager logs) =>
            (tx, _, _) =>
            {
                TxValidators.Add(tx);
                return Always.Valid;
            };
    }

    [Test]
    public void Project_ClosedPrefix_MatchesIndependentCleanupWithoutChangingContinuingState([Values] bool funded, [Values] bool metadata)
    {
        EezChainRules rules = ProjectionRules();
        NativeCheckpointProjection projection = new(rules.ProtocolBalanceAccounts, LimboLogs.Instance);
        using Witness witness = EmptyProjectionWitness();
        EezStatelessExecutor executor = new(new TestSpecProvider(Osaka.Instance), rules, LimboLogs.Instance);
        StatelessBlockProcessingEnv env = executor.CreateEnvironment(witness, new EezTransactionProcessorFactory(rules), null, null, projection);
        IWorldState state = env.WorldState;
        Assert.That(state, Is.InstanceOf<StatelessExecutingWorldState>(), "the provider extension must retain mandatory witness bytecode validation");
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        SeedProjectionState(state, funded, metadata);
        Hash256 raw = CommitProjectionState(state);
        Hash256 closed = projection.Project(state, Osaka.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(closed, Is.EqualTo(IndependentlyClosedRoot(rules, funded, metadata)));
            Assert.That(state.StateRoot, Is.EqualTo(raw), "projecting a closed prefix must preserve the continuing draft root");
            Assert.That((state.GetBalance(Address.SystemUser), state.GetBalance(rules.Eezl2Address), state.GetBalance(rules.FeeCollector!), state.GetNonce(rules.Eezl2Address)),
                Is.EqualTo(((UInt256)(funded ? 7 : 0), (UInt256)(funded ? 5 : 0), (UInt256)23, 2UL)));
        }
        if (funded)
        {
            state.SubtractFromBalance(rules.Eezl2Address, 5, Osaka.Instance);
            state.AddToBalance(TestItem.AddressA, 5, Osaka.Instance);
            Hash256 continued = CommitProjectionState(state);
            _ = projection.Project(state, Osaka.Instance);
            Assert.That((state.StateRoot, state.GetBalance(TestItem.AddressA), state.GetBalance(Address.SystemUser)), Is.EqualTo((continued, (UInt256)24, (UInt256)7)),
                "funds present before the checkpoint remain spendable afterward");
        }
    }

    private static Hash256 IndependentlyClosedRoot(EezChainRules rules, bool funded, bool metadata)
    {
        using Witness witness = EmptyProjectionWitness();
        EezStatelessExecutor executor = new(new TestSpecProvider(Osaka.Instance), rules, LimboLogs.Instance);
        IWorldState state = executor.CreateEnvironment(witness).WorldState;
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        SeedProjectionState(state, funded, metadata);
        _ = CommitProjectionState(state);
        if (funded)
        {
            state.SubtractFromBalance(Address.SystemUser, 7, Osaka.Instance);
            state.SubtractFromBalance(rules.Eezl2Address, 5, Osaka.Instance);
        }
        return CommitProjectionState(state);
    }

    private static void SeedProjectionState(IWorldState state, bool funded, bool metadata)
    {
        state.CreateAccount(Address.SystemUser, funded ? (UInt256)7 : UInt256.Zero, metadata ? 3UL : 0UL);
        if (metadata)
        {
            state.InsertCode(Address.SystemUser, new byte[] { 0x00 }, Osaka.Instance);
            state.Set(new StorageCell(Address.SystemUser, UInt256.One), 13);
        }
        Address manager = EezConstants.RollupXEezl2Address;
        state.CreateAccount(manager, funded ? (UInt256)5 : UInt256.Zero, 2);
        state.InsertCode(manager, new byte[] { 0x00 }, Osaka.Instance);
        state.Set(new StorageCell(manager, UInt256.One), 17);
        state.CreateAccount(TestItem.AddressA, 19);
        state.CreateAccount(TestItem.AddressD, 23);
    }

    private static Hash256 CommitProjectionState(IWorldState state)
    {
        state.Commit(Osaka.Instance, commitRoots: true);
        state.RecalculateStateRoot();
        return state.StateRoot;
    }

    private static EezChainRules ProjectionRules() => EezChainRules.NativeRollupX(
        new RollupXSchedule(2, 6, new RollupXL1Reference(1, 99, TestItem.KeccakA, 108, TestItem.KeccakB), 120),
        TestItem.AddressD, 2);

    private static Witness EmptyProjectionWitness() =>
        new() { Codes = new ArrayPoolList<byte[]>(0), State = new ArrayPoolList<byte[]>(0), Keys = new ArrayPoolList<byte[]>(0), Headers = new ArrayPoolList<byte[]>(0) };
}
