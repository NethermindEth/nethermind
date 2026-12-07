// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;

namespace Nethermind.Arkiv;

public interface IArkivConfig : IConfig
{
    [ConfigItem(Description = "Runs Nethermind as an Arkiv database-chain execution node (Rabdi and other GolemDB networks).", DefaultValue = "false")]
    bool Enabled { get; set; }

    [ConfigItem(Description = "The network's execution genesis file, the one carrying `config.arkiv.golemdb`. Defaults to `Init.ChainSpecPath`, which is that file for the networks Nethermind ships (`chainspec/rabdi.json`). A relative path resolves against the working directory, then against Nethermind's directory.", DefaultValue = "null")]
    string? GenesisFile { get; set; }

    [ConfigItem(Description = "Directory of the GolemDB store holding Arkiv's state. Defaults to `arkiv_golemdb` under `Init.BaseDbPath` (the early `arkiv/golemdb` there while it holds a store), resolved as Nethermind resolves its databases: a relative path from Nethermind's directory, one starting with `./` or `../` from the working directory. Earlier versions resolved a relative path from the working directory: while either layout there holds a store (its `mdbx.dat`) or a restore's directories, a node with this unset refuses to start, whatever the default holds, without opening or changing either location or creating the arkiv database, and names the paths found and the default. Set this to the store to keep.", DefaultValue = "null")]
    string? StoreDirectory { get; set; }

    [ConfigItem(Description = "Path of the native Arkiv library (libarkiv_ffi). Defaults to the one beside the plugin, or beside the application when the plugin copy is absent. A set path with no file there is refused at startup. Whichever is loaded must be built from the same source as the plugin: a library of another ABI version, or one without a version, is refused at startup.", DefaultValue = "null")]
    string? NativeLibrary { get; set; }

    [ConfigItem(Description = "Keep every entity's state after every block, so `arkiv_getEntity` and `arkiv_debugEntityExists` answer at past blocks. When disabled, the first disabled committed height and its suffix are marked unknown: past entity lookups there return -32006 while reads at the recorded head remain available (while it is the canonical head or its held parent, and except while a block the store may have applied is not yet recorded), and they stay unavailable after it is turned back on. A missing cached replay result or a peer snapshot with no entity baseline leaves its historical range unavailable. An arkiv database past genesis written before history tracking has its entity history rebuilt once from its cached block results while this is on, at the first block import or build, or the first arkiv state read that is answered; history stays unknown from the lowest block it cannot prove. Over a database that cannot remove rows or scan keys in order (Init.DiagnosticMode=ReadOnlyDb) the rebuild writes no stamp and past entity reads stay unavailable. The node logs the first unknown block.", DefaultValue = "true")]
    bool EntityHistory { get; set; }

    [ConfigItem(Description = "Copy the GolemDB store every this many committed blocks, so a reorg below the store's head can be replayed from a copy; the two newest copies are kept. Each copy holds the execution lock and pauses block import for the time it takes to copy the whole store (in a full-chain benchmark the slowest newPayload, 2.449 s, included a copy of a store of about 4 GB). A restore costs more, also under the lock: it stages the newest usable copy on the new branch beside the live store (skipping one that does not fit or does not validate) and briefly keeps the old store as a backup, rewrites the entity archive in one pass over the whole arkiv database, and replays from the checkpoint, so a longer interval means a slower recovery. Reserve temporary disk for a restore in addition to the copies. 0 stops making copies; usable copies already on disk can still be restored.", DefaultValue = "0")]
    ulong CheckpointInterval { get; set; }

    [ConfigItem(Description = "Commit a block to the GolemDB store only once a block builds on it (or this node builds on it). An imported competing block at the same height then executes over the same parent and avoids a store restore. While the head is held, the `arkiv_*` state reads and `eth_call` see the block before it: a read that names no block and a call at the head run over the committed parent, and a read that names the held block's number answers -32006; `arkiv_getBlockTiming` reads the head's header. That lasts until the held block is committed, when a child is imported over it or this node builds on it. Local payload construction commits the held parent before building, even if the payload is discarded; a later same-height competing tip can then require checkpoint restore and replay. Without a checkpoint on that ancestry, GolemDB cannot rewind: resync from a known-good store or from genesis. When disabled, each block is committed while it is imported, before forkchoice makes it the head; in between, the `arkiv_*` state reads answer -32006 and `eth_call` at the head is refused.", DefaultValue = "true")]
    bool HoldHeadBlock { get; set; }

    [ConfigItem(Description = "Serve a copy of the GolemDB store to peers that state-sync (`arkiv/1`). The copy is made at the head the arkiv database records when a peer asks and the last one is stale, and only while that head is the canonical head (or, with `Arkiv.HoldHeadBlock`, its parent), no block the store may have applied is unrecorded, and the store's files hold that block at its header's state root: after a block that changed nothing (the store commits nothing for it), none is made until a block commits state. A copy is offered under the block its files hold. The first serving request after a start offers the labelled copies on disk and removes the node's unlabelled ones (an earlier build's, which labelled copies by the live head, or one a stopped process left) and unfinished ones; other entries beside them stay.", DefaultValue = "false")]
    bool ServeState { get; set; }

    [ConfigItem(Description = "Allow state sync from peer-supplied native database files whose records are not verified against the state root. Only trusted peers are used and the manifest's limits are checked first, but native code parses the files before the genesis, head and record checks, and only the copy's head commit is checked, so this trusts the supplying peers with the node's state. Enable only when their authenticated public keys are listed in the operator's --Init.TrustedNodesPath; with it and state sync on, the node waits for such a peer. When disabled, fast/snap sync is off and the chain syncs from genesis.", DefaultValue = "false")]
    bool AllowUnverifiedStateSync { get; set; }

    [ConfigItem(Description = "Maximum total size in bytes accepted in a peer's state-sync manifest.", DefaultValue = "68719476736")]
    long MaxStateSyncBytes { get; set; }

    [ConfigItem(Description = "The fewest blocks between two attempts to make a store copy to serve to peers that state-sync (a copy is several GB). An attempt counts at the head it was queued at; one that passes the head checks (see `Arkiv.ServeState`) then counts at the block it copied or tried to copy instead, whether it succeeded or failed, even below the queued head after a reorg; one refused by those checks keeps the queued head. After a restart the count starts from the newest labelled copy on disk. A new one is made, at the head, when a peer needs a newer copy than the last; none starts while one is running or for a request past the head, none is made if the head has fallen below the request by then, and a copy is refused before it writes anything when the drive lacks free space for the store, which counts at its block like a failed copy.", DefaultValue = "64")]
    ulong ServedCopyAge { get; set; }
}

public class ArkivConfig : IArkivConfig
{
    public bool Enabled { get; set; }
    public string? GenesisFile { get; set; }
    public string? StoreDirectory { get; set; }
    public string? NativeLibrary { get; set; }
    public bool EntityHistory { get; set; } = true;
    public ulong CheckpointInterval { get; set; }
    public bool HoldHeadBlock { get; set; } = true;
    public bool ServeState { get; set; }
    public ulong ServedCopyAge { get; set; } = 64;
    public bool AllowUnverifiedStateSync { get; set; }
    public long MaxStateSyncBytes { get; set; } = 64L * 1024 * 1024 * 1024;
}
