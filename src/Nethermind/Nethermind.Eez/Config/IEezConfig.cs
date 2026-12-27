// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;

namespace Nethermind.Eez.Config;

[ConfigCategory(Description = "EEZ rollup L2 execution rules")]
public interface IEezConfig : IConfig
{
    [ConfigItem(Description = "Whether to execute the chain under the EEZ L2 rules. Requires an EEZ genesis, or a fork file in `Eez.ForkConfigPath`.", DefaultValue = "false")]
    bool Enabled { get; set; }

    [ConfigItem(Description = "The fork file that continues a Gnosis database as an EEZ chain: the fork block, the first EEZ block's timestamp, the EEZL2 predeploy and the complete EEZ profile. Requires `Eez.FollowerEnabled` and a Rollup0 profile. Refuses `Eez.SkipConsensusLayerCalls` and `Sync.SnapSync`. Requires `Eez.L2BlockTimeSeconds` to be 2 and `Eez.L1BlockTimeMs` to be 12000.", DefaultValue = "null")]
    string? ForkConfigPath { get; set; }

    [ConfigItem(Description = "Whether the EEZ L2 omits beacon-root updates, consensus requests and block rewards, and rejects mining fields and ommers. Select the same execution rules on every node and prover.", DefaultValue = "false")]
    bool SkipConsensusLayerCalls { get; set; }

    [ConfigItem(Description = "Whether to follow the rollup from L1: derive every L2 block from the batches L1 settled. Requires `Eez.Enabled`. " +
        "The follower must be the only driver of the node's engine API: a consensus client that moves the forkchoice shuts the node down. " +
        "With `Sync.SnapSync`, a follower without a processed safe head first syncs the node from its peers to the last rollup commitment " +
        "of a finalized L1 block; a sequencer or composer derives from L1 instead.", DefaultValue = "false")]
    bool FollowerEnabled { get; set; }

    [ConfigItem(Description = "Whether the node joins the EEZ peer overlay of a Rollup0 chain. A follower " +
        "receives the sequencer's signed unsafe heads there instead of over sequencer RPC; a sequencer signs its heads with " +
        "`Eez.SequencerHeadKeyFile` and publishes them there.", DefaultValue = "false")]
    bool P2PEnabled { get; set; }

    [ConfigItem(Description = "The IP address for the EEZ overlay listener.", DefaultValue = "0.0.0.0")]
    string P2PLocalIp { get; set; }

    [ConfigItem(Description = "The fixed TCP port for the EEZ overlay listener and its eez ENR entry.", DefaultValue = "30304")]
    int P2PPort { get; set; }

    [ConfigItem(Description = "The authorized sequencer signing address for EEZ unsafe heads.", DefaultValue = "null")]
    string? SequencerAddress { get; set; }

    [ConfigItem(Description = "A comma-separated list of static EEZ overlay multiaddresses with peer IDs. Discovery peers must have an identical fork ID.", DefaultValue = "null")]
    string? P2PStaticPeers { get; set; }

    [ConfigItem(Description = "The file holding the hex private key with which a sequencer signs its unsafe heads for the EEZ overlay. Its address " +
        "must be `Eez.SequencerAddress`, and on Unix only its owner may read it (`chmod 600`). Required when `Eez.SequencerEnabled` and " +
        "`Eez.P2PEnabled` are set.", DefaultValue = "null")]
    string? SequencerHeadKeyFile { get; set; }

    [ConfigItem(Description = "The JSON-RPC URL of the rollup's sequencer. When set, the follower also takes the sequencer's latest blocks as the " +
        "unsafe head before L1 settles them; the safe and finalized heads still follow L1 alone.", DefaultValue = "null")]
    string? SequencerRpcUrl { get; set; }

    [ConfigItem(Description = "The JSON-RPC URL of the L1 execution client the follower reads batches from. Required when `Eez.FollowerEnabled` is set.", DefaultValue = "null")]
    string? L1RpcUrl { get; set; }

    [ConfigItem(Description = "The JSON-RPC URL of the L1 node the follower traces a block with when a contract posted a batch for this rollup in it. " +
        "It must serve `debug_traceBlockByHash` and keep the state of that block. Defaults to `Eez.L1RpcUrl`.", DefaultValue = "null")]
    string? L1TraceRpcUrl { get; set; }

    [ConfigItem(Description = "The chain ID the L1 execution client must report. Required when `Eez.FollowerEnabled` is set.", DefaultValue = "0")]
    ulong L1ChainId { get; set; }

    [ConfigItem(Description = "The complete local Ethereum L1 genesis file or the chiado preset used to check native RollupX header layouts and chain identity.", DefaultValue = "null")]
    string? L1ChainConfigPath { get; set; }

    [ConfigItem(Description = "The most L2 blocks a native RollupX follower materializes from one settled batch. Larger batches require raising this resource limit.", DefaultValue = "16384")]
    int MaxFollowerBatchBlocks { get; set; }

    [ConfigItem(Description = "The beacon API URL of the L1 consensus client the follower reads batch blobs from. Required when `Eez.FollowerEnabled` " +
        "is set on a RollupX chain; the node must serve blobs as long as the follower may need to derive them.", DefaultValue = "null")]
    string? L1BeaconUrl { get; set; }

    [ConfigItem(Description = "The address of the EEZ registry contract on L1. Required when `Eez.FollowerEnabled` is set.", DefaultValue = "null")]
    string? RegistryAddress { get; set; }

    [ConfigItem(Description = "The L1 block the EEZ registry was deployed in; the follower scans L1 from it. Required when `Eez.FollowerEnabled` is set.", DefaultValue = "0")]
    ulong RegistryDeployBlock { get; set; }

    [ConfigItem(Description = "The rollup ID of this L2 in the EEZ registry. Required when `Eez.FollowerEnabled` is set.", DefaultValue = "0")]
    ulong RollupId { get; set; }

    [ConfigItem(Description = "The L2 block time, in whole seconds: derivation adds it to each parent's timestamp.", DefaultValue = "2")]
    ulong L2BlockTimeSeconds { get; set; }

    [ConfigItem(Description = "How often the follower polls L1 for new blocks, in milliseconds.", DefaultValue = "2000")]
    int L1PollingIntervalMs { get; set; }

    [ConfigItem(Description = "The most L1 blocks the follower reads logs for in one request.", DefaultValue = "100000")]
    ulong L1LogScanBlocks { get; set; }

    [ConfigItem(Description = "Whether to sequence the rollup: produce its blocks on the L1 slot schedule and post the batches that settle them. " +
        "Requires `Eez.FollowerEnabled`, which confirms what L1 settled, and excludes `Eez.SequencerRpcUrl`. With " +
        "`Eez.P2PEnabled` it also publishes its signed heads on the EEZ peer overlay.", DefaultValue = "false")]
    bool SequencerEnabled { get; set; }

    [ConfigItem(Description = "The L1 block time in milliseconds; an L1 slot holds this over the L2 block time L2 blocks.", DefaultValue = "12000")]
    uint L1BlockTimeMs { get; set; }

    [ConfigItem(Description = "The most time attesters take to prove a slot, in milliseconds: the slot is composed at least this long, plus " +
        "the submission slack and a margin to produce the Sync block, before the next L1 block, rounded up to whole L2 blocks.", DefaultValue = "2000")]
    uint ProofTimeMs { get; set; }

    [ConfigItem(Description = "How long before the next L1 block a proven batch must reach the builder, in milliseconds.", DefaultValue = "100")]
    uint SubmissionSlackMs { get; set; }

    [ConfigItem(Description = "The attesters asked to sign each batch, as `url=attester=proofSystem` entries: the ProveStream endpoint " +
        "(prove.v1 for Rollup0, prove.v2 for RollupX), the address it signs with and the proof system that verifies it. The node dials it over " +
        "HTTP/2 without a client certificate, so a prover behind mutual TLS is reached through a local TLS proxy that holds one. Required " +
        "when `Eez.SequencerEnabled` or `Eez.ComposerEnabled` is set; at most 16.", DefaultValue = "[]")]
    string[] Provers { get; set; }

    [ConfigItem(Description = "Send the first proving window before Ready on Rollup0. Disable while any configured prover still requires " +
        "the old handshake.", DefaultValue = "true")]
    bool ProverEarlyWindow { get; set; }

    [ConfigItem(Description = "How long to keep collecting proofs once the threshold is met, in milliseconds, so the same fastest attesters are " +
        "not the only ones ever recorded.", DefaultValue = "250")]
    int AttestationGraceMs { get; set; }

    [ConfigItem(Description = "The L1 account that signs the batches, read from the keystore with `Eez.PosterPasswordFile`. It must not be in " +
        "`KeyStore.UnlockAccounts`, where the node's JSON-RPC signing methods would reach it. Required when `Eez.SequencerEnabled` is set.",
        DefaultValue = "null")]
    string? PosterAddress { get; set; }

    [ConfigItem(Description = "The file holding the keystore password of `Eez.PosterAddress`. Required when `Eez.SequencerEnabled` is set.",
        DefaultValue = "null")]
    string? PosterPasswordFile { get; set; }

    [ConfigItem(Description = "The builder that takes each batch as a bundle pinned to its L1 block. Without one, batches go to the L1 mempool, " +
        "which cannot pin them to their slot.", DefaultValue = "null")]
    string? L1BuilderRpcUrl { get; set; }

    [ConfigItem(Description = "Optional L1 RPC that follows the canonical tip for targeting unpinned bundles. Defaults to Eez.L1RpcUrl.",
        DefaultValue = "null")]
    string? L1TargetRpcUrl { get; set; }

    [ConfigItem(Description = "The priority fee of a batch transaction, in wei.", DefaultValue = "10000000000")]
    ulong PostBatchPriorityFee { get; set; }

    [ConfigItem(Description = "The gas limit of a batch transaction. Each block's transactions are kept to the DA one slot's batch fits in, " +
        "and a longer backlog that needs more is settled in chunks ending on the slot grid.", DefaultValue = "16777216")]
    ulong MaxPostBatchGas { get; set; }

    [ConfigItem(Description = "The most L2 blocks one batch settles; a longer backlog is settled in chunks ending on the slot grid. Rounded down " +
        "to whole slots, and at least one.", DefaultValue = "300")]
    ulong MaxBlocksPerBatch { get; set; }

    [ConfigItem(Description = "How many blocks the sequencer may build above what L1 settled before it waits; 0 for no limit.", DefaultValue = "64")]
    ulong MaxSpeculativeDepth { get; set; }

    [ConfigItem(Description = "Whether to compose for a sequencer. On a RollupX chain, settle the chain the upstream sequencer produces: compose " +
        "batches from the blocks the follower takes from `Eez.SequencerRpcUrl` and post them with the proofs of `Eez.Provers`. On a Rollup0 chain, " +
        "build the blocks the sequencer at `Eez.ComposeSequencerUrl` asks for. Requires `Eez.FollowerEnabled`.", DefaultValue = "false")]
    bool ComposerEnabled { get; set; }

    [ConfigItem(Description = "The JSON-RPC URL serving `eez_executionWitnessByBlockHash` for the sequencer's blocks. Required when " +
        "`Eez.ComposerEnabled` is set.", DefaultValue = "null")]
    string? WitnessRpcUrl { get; set; }

    [ConfigItem(Description = "How many blocks above what L1 settled the composer waits for before it settles them.", DefaultValue = "150")]
    ulong ComposerSettleBlocks { get; set; }

    [ConfigItem(Description = "The beneficiary of the blocks the sequencer, or a Rollup0 composer, produces; the batch's DA carries it. The zero address when not set.",
        DefaultValue = "null")]
    string? SequencerFeeRecipient { get; set; }

    [ConfigItem(Description = "The `host:port` on which a Rollup0 sequencer serves compose.v1 to its composers. Each Live and Future block is " +
        "then asked of every connected composer first, and the sequencer builds it itself when none answers with a block it accepts. " +
        "Requires `Eez.SequencerEnabled` and `Eez.SequencerHeadKeyFile`.", DefaultValue = "null")]
    string? ComposeListen { get; set; }

    [ConfigItem(Description = "How long a sequencer waits for its composers' blocks, in milliseconds: at least 100 and below the L2 block time. " +
        "At a slot's Sync trigger each block gets at most its share of the time left before the proof starts.", DefaultValue = "500")]
    uint ComposeTicketTimeoutMs { get; set; }

    [ConfigItem(Description = "The least time between composing a slot and the last moment its proof may start, in milliseconds. Each L2 block " +
        "time of it adds a Future block to every slot.", DefaultValue = "0")]
    uint ComposeTimeMs { get; set; }

    [ConfigItem(Description = "The PEM certificate chain, its own certificate first, that a sequencer serves compose.v1 with. Set it with " +
        "`Eez.ComposeTlsKeyFile` and `Eez.ComposeTlsClientCaFile` for mutual TLS; without all three the link is plaintext.", DefaultValue = "null")]
    string? ComposeTlsCertFile { get; set; }

    [ConfigItem(Description = "The PEM private key of `Eez.ComposeTlsCertFile`.", DefaultValue = "null")]
    string? ComposeTlsKeyFile { get; set; }

    [ConfigItem(Description = "The PEM CA every composer's client certificate must chain to.", DefaultValue = "null")]
    string? ComposeTlsClientCaFile { get; set; }

    [ConfigItem(Description = "The compose.v1 URL of the Rollup0 sequencer a composer builds blocks for: `http://host:port`, or `https://host:port` " +
        "for mutual TLS. The composer follows the heads the sequencer signs there as `Eez.SequencerAddress`. Requires `Eez.ComposerEnabled`.",
        DefaultValue = "null")]
    string? ComposeSequencerUrl { get; set; }

    [ConfigItem(Description = "The name a composer gives the sequencer's logs; it proves nothing. Defaults to its instance.", DefaultValue = "null")]
    string? ComposerName { get; set; }

    [ConfigItem(Description = "The PEM CA the sequencer's certificate must chain to. Set it with `Eez.ComposeClientTlsCertFile` and " +
        "`Eez.ComposeClientTlsKeyFile` for an `https` `Eez.ComposeSequencerUrl`.", DefaultValue = "null")]
    string? ComposeSequencerTlsCaFile { get; set; }

    [ConfigItem(Description = "The PEM client certificate chain, its own certificate first, a composer presents to the sequencer.", DefaultValue = "null")]
    string? ComposeClientTlsCertFile { get; set; }

    [ConfigItem(Description = "The PEM private key of `Eez.ComposeClientTlsCertFile`.", DefaultValue = "null")]
    string? ComposeClientTlsKeyFile { get; set; }
}
