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

    [ConfigItem(Description = "The folder of the GolemDB store holding Arkiv's state: the store itself in `store`, its copies and a swap's directories beside it. Defaults to `arkiv_golemdb` under `Init.BaseDbPath`.", DefaultValue = "null")]
    string? StoreDirectory { get; set; }

    [ConfigItem(Description = "Path of the native Arkiv library (libarkiv_ffi.so). When set, that file is the only one loaded: a relative path, a bare file name included, names the file under the working directory at startup and is not searched for by name; a set path with no file there is refused at startup, and a file that does not load fails the start with the loader's reason. When unset, the first `libarkiv_ffi.so` found beside the plugin, in the application's base directory or beside the executable is loaded (one that does not load fails the start, and the next is not tried); with none there, the loader searches by name (`LD_LIBRARY_PATH`, the ld cache). The first configuration that succeeds selects the library for the plugin assembly as loaded. Startup refuses a library of another ABI version, or one without a version, and checks nothing else: use one built from the same source as the plugin.", DefaultValue = "null")]
    string? NativeLibrary { get; set; }

    [ConfigItem(Description = "Keep every entity's state after every block, so `arkiv_getEntity` and `arkiv_debugEntityExists` answer at past blocks. Past lookups return -32006 while this is off and, once it is on again, from the first block whose entities were not recorded (imported while it was off, or skipped by a state sync).", DefaultValue = "true")]
    bool EntityHistory { get; set; }

    [ConfigItem(Description = "Copy the GolemDB store every this many blocks, so that a reorg below the store's head can restore a copy and replay from it. A copy is made in the background; block import waits only while its last step reads the store once more for what changed meanwhile. Two copies are kept, and a third, unfinished, exists while the next is made: reserve the disk for them, and for one more store during a restore. The interval only schedules the copies: a replay is as long as the distance from the copy the restore could use. 0 makes none; without a copy on the new branch GolemDB cannot go back, and the node has to sync again.", DefaultValue = "0")]
    ulong CheckpointInterval { get; set; }

    [ConfigItem(Description = "Commit a block to the GolemDB store only once a block builds on it (or this node builds on it). An imported competing block at the same height then executes over the same parent and avoids a store restore. While the head is held, the `arkiv_*` state reads and `eth_call` see the block before it: a read that names no block and a call at the head run over the committed parent, and a read that names the held block's number answers -32006; `arkiv_getBlockTiming` reads the head's header. That lasts until the held block is committed, when a child is imported over it or this node builds on it. Local payload construction commits the held parent before building, even if the payload is discarded; a later same-height competing tip can then require checkpoint restore and replay. Without a checkpoint on that ancestry, GolemDB cannot rewind: resync from a known-good store or from genesis. When disabled, each block is committed while it is imported, before forkchoice makes it the head; in between, the `arkiv_*` state reads answer -32006 and `eth_call` at the head is refused.", DefaultValue = "true")]
    bool HoldHeadBlock { get; set; }

    [ConfigItem(Description = "Serve the state of a recent block to nodes that join with `Arkiv.StateSync` (`arkiv/1`). Any peer can ask. The state file is made in the background from a copy of the store when a peer needs a later block than the last file has, at most one every ten minutes; block import waits only while the copy's last step reads the store once more for what changed meanwhile. The two newest files are kept beside the store, in `<store>.served`, and removed at the next start; making one needs up to twice the size of the store's `mdbx.dat` free.", DefaultValue = "false")]
    bool ServeState { get; set; }

    [ConfigItem(Description = "Join the network by taking the state of a recent block from any peer that serves it (`Arkiv.ServeState`), instead of executing every block from genesis. The node builds its store from the state's rows and uses it only if the state root it computes is the one in that block's header, so no peer is trusted. Sets `Sync.FastSync` and `Sync.SnapSync`. Only a node whose store is at genesis can take a state: one that executed blocks refuses to start with this on, while one that took a state keeps starting with it. The node keeps no entity history from before that block, so `Arkiv.EntityHistory` must be off.", DefaultValue = "false")]
    bool StateSync { get; set; }

    [ConfigItem(Description = "The largest state file, in bytes, the node downloads with `Arkiv.StateSync`; a peer offering a larger one is passed over. Must be positive.", DefaultValue = "68719476736")]
    long MaxStateSyncBytes { get; set; }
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
    public bool StateSync { get; set; }
    public long MaxStateSyncBytes { get; set; } = 64L * 1024 * 1024 * 1024;
}
