// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Test.Mocks;
using Nethermind.Xdc;
using Nethermind.Xdc.RLP;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using NSubstitute;

namespace Nethermind.Network.Benchmarks;

/// <summary>
/// One round of XDC votes as a follower receives them: every masternode votes once, and every vote arrives once from
/// each peer that relays it, decoded into a new object each time.
/// </summary>
[MemoryDiagnoser]
public class XdcVoteReceiveBenchmarks
{
    /// <summary>The XDC mainnet masternode count.</summary>
    private const int Masternodes = 108;

    private const ulong Round = 1_000;
    private const ulong GapNumber = 450;

    // A block the node does not have yet, at the head height, so every vote is buffered in the pool.
    private readonly BlockRoundInfo _block = new(TestItem.KeccakA, Round, 0);
    private Signature[] _signatures = null!;
    private IBlockTree _blockTree = null!;
    private ISnapshotManager _snapshotManager = null!;
    private ISyncPeerPool _syncPeerPool = null!;
    private IForensicsProcessor _forensicsProcessor = null!;
    private IEpochSwitchManager _epochSwitchManager = null!;
    private IQuorumCertificateManager _quorumCertificateManager = null!;
    private ISpecProvider _specProvider = null!;
    private ISigner _signer = null!;
    private VotesManager _votesManager = null!;

    /// <summary>Copies of each vote that reach the node: one per relaying peer.</summary>
    [Params(1, 10, 30)]
    public int CopiesPerVote { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        EthereumEcdsa ecdsa = new(0);
        VoteDecoder decoder = new();
        using PrivateKeyGenerator generator = new();
        PrivateKey[] keys = generator.Generate(Masternodes).ToArray();
        Address[] masternodes = new Address[Masternodes];
        _signatures = new Signature[Masternodes];
        for (int i = 0; i < Masternodes; i++)
        {
            _signatures[i] = ecdsa.Sign(keys[i], decoder.ComputeValueHash(new Vote(_block, GapNumber), RlpBehaviors.ForSealing));
            masternodes[i] = keys[i].Address;
        }

        // The services each vote reaches are real or plain stubs: substitutes record every call, which would grow
        // without bound over the run and cost more than the work measured. The rest is never called here.
        _blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
        _snapshotManager = new FixedSnapshotManager(new Snapshot(0, Hash256.Zero, masternodes));
        _syncPeerPool = new TestSyncPeerPool();
        _forensicsProcessor = new NoForensics();
        _epochSwitchManager = Substitute.For<IEpochSwitchManager>();
        _quorumCertificateManager = Substitute.For<IQuorumCertificateManager>();
        _specProvider = Substitute.For<ISpecProvider>();
        _signer = Substitute.For<ISigner>();
    }

    // Every round starts with a new manager, so no vote of the round is known yet. Building it is not measured: the
    // node builds one for its lifetime.
    [IterationSetup]
    public void CreateManager()
    {
        XdcConsensusContext context = new();
        context.SetNewRound(Round);
        _votesManager = new VotesManager(context, _syncPeerPool, _blockTree, _epochSwitchManager, _snapshotManager,
            _quorumCertificateManager, _specProvider, _signer, _forensicsProcessor, new MemDb(), NullLogManager.Instance);
    }

    [IterationCleanup]
    public void DisposeManager() => _votesManager.Dispose();

    [Benchmark]
    public long ReceiveRound()
    {
        for (int copy = 0; copy < CopiesPerVote; copy++)
        {
            foreach (Signature signature in _signatures)
            {
                _votesManager.OnReceiveVote(new Vote(_block, GapNumber, signature)).GetAwaiter().GetResult();
            }
        }

        return _votesManager.GetVotesCount(new Vote(_block, GapNumber, _signatures[0]));
    }

    private sealed class FixedSnapshotManager(Snapshot snapshot) : ISnapshotManager
    {
        public bool HasSnapshot(Hash256 headerHash) => snapshot.HeaderHash == headerHash;
        public Snapshot GetSnapshotByGapNumber(ulong gapNumber) => snapshot;
        public Snapshot GetSnapshotByBlockNumber(ulong blockNumber, IXdcReleaseSpec spec) => snapshot;
        public Snapshot CreateInitialSnapshot(ulong number, Hash256 hash, Address[] genesisMasterNodes) => snapshot;
        public void StoreSnapshot(Snapshot snapshot) { }
        public void Dispose() { }
    }

    private sealed class NoForensics : IForensicsProcessor
    {
        public event EventHandler<ForensicsEvent> ForensicsEventEmitted { add { } remove { } }
        public Task ForensicsMonitoring(IEnumerable<XdcBlockHeader> headerQcToBeCommitted, QuorumCertificate incomingQC) => Task.CompletedTask;
        public Task ProcessVoteEquivocation(Vote incomingVote) => Task.CompletedTask;
        public Task DetectEquivocationInVotePool(Vote vote, IEnumerable<Vote> votePool) => Task.CompletedTask;
    }
}
