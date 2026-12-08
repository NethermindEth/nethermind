// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

/// <summary>Leaves every block's state-dependent gossip rules to the import pipeline.</summary>
public sealed class NoBlockHeaderCheck : IBlockHeaderGossipCheck
{
    public static readonly NoBlockHeaderCheck Instance = new();

    public bool CanRejectBlockFields(ForkedSignedBeaconBlock block) => false;

    public bool HasFinalizedAncestor(Hash256 blockRoot) => false;

    public BlockHeaderCheck CheckBlockHeader(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature, BeaconBlockBody body) => BlockHeaderCheck.Unchecked;
}

/// <summary>Applies no proposer-signature rule.</summary>
public sealed class UncheckedProposerSignatures : IProposerSignatureCheck
{
    public static readonly UncheckedProposerSignatures Instance = new();

    public HeaderSignature Verify(BeaconBlockHeader header, Hash256 blockRoot, BlsSignature signature) => HeaderSignature.Unchecked;
}

/// <summary>Applies no expected-proposer rule.</summary>
public sealed class NoExpectedProposerRule : IExpectedProposerRule
{
    public static readonly NoExpectedProposerRule Instance = new();

    public ProposerLookaheadSnapshot? Current => null;

    public ExpectedProposer Check(IReadOnlyDictionary<Hash256, ForkChoiceSnapshotNode>? nodes, ForkChoiceSnapshotNode? parent, BeaconBlockHeader header) =>
        ExpectedProposer.Unchecked;
}

/// <summary>Checks no header's parent or finalized ancestry.</summary>
public sealed class NoForkChoiceView : IGossipForkChoiceView
{
    public static readonly NoForkChoiceView Instance = new();

    public ForkChoiceSnapshot? Current => null;

    public bool ChecksAncestry => false;
}
