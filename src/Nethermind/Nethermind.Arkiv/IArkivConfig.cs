// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;

namespace Nethermind.Arkiv;

public interface IArkivConfig : IConfig
{
    [ConfigItem(Description = "Whether to run an Arkiv database chain, such as Rabdi.", DefaultValue = "false")]
    bool Enabled { get; set; }

    [ConfigItem(Description = "The path to the network's execution genesis file, the one with `config.arkiv.golemdb`. If not set, `Init.ChainSpecPath` is used.", DefaultValue = "null")]
    string? GenesisFile { get; set; }

    [ConfigItem(Description = "The directory of the GolemDB store, which holds Arkiv's state, and of its copies. If not set, `arkiv_golemdb` in `Init.BaseDbPath` is used.", DefaultValue = "null")]
    string? StoreDirectory { get; set; }

    [ConfigItem(Description = "Path of the native Arkiv library (libarkiv_ffi.so). When set, that file is the only one loaded: a relative path, a bare file name included, names the file under the working directory at startup and is not searched for by name; a set path with no file there is refused at startup, and a file that does not load fails the start with the loader's reason. When unset, the first `libarkiv_ffi.so` found beside the plugin, in the application's base directory or beside the executable is loaded (one that does not load fails the start, and the next is not tried); with none there, the loader searches by name (`LD_LIBRARY_PATH`, the ld cache). The first configuration that succeeds selects the library for the plugin assembly as loaded. Startup refuses a library of another ABI version, or one without a version, and checks nothing else: use one built from the same source as the plugin.", DefaultValue = "null")]
    string? NativeLibrary { get; set; }

    [ConfigItem(Description = "Whether to keep every entity as it was after every block, so that `arkiv_getEntity` and `arkiv_debugEntityExists` answer at past blocks. Once a block was imported with this off, past blocks from there on stay unanswered until the node syncs from genesis again.", DefaultValue = "true")]
    bool EntityHistory { get; set; }

    [ConfigItem(Description = "The number of blocks between copies of the GolemDB store, from which the node recovers after a reorg below the store's head; `0` makes none, and such a reorg then needs a new sync. Reserve free space for three more stores.", DefaultValue = "0")]
    ulong CheckpointInterval { get; set; }

    [ConfigItem(Description = "Whether to commit a block to the GolemDB store only when a child is imported or this node builds on it, so that a competing block at the same height needs no checkpoint. Until then, `arkiv_*` reads that name no block and `eth_call` answer from the parent's state.", DefaultValue = "true")]
    bool HoldHeadBlock { get; set; }

    [ConfigItem(Description = "Whether to serve the state of a recent block to any peer that joins with `Arkiv.StateSync`. The node makes a state file at most every ten minutes and keeps the two newest; each needs free space of twice the store's `mdbx.dat` while it is made.", DefaultValue = "false")]
    bool ServeState { get; set; }

    [ConfigItem(Description = "Whether a new node takes the state of a recent block from a peer with `Arkiv.ServeState`, checked against that block's state root, instead of executing every block from genesis. Needs `Arkiv.EntityHistory=false`; sets `Sync.FastSync` and `Sync.SnapSync`.", DefaultValue = "false")]
    bool StateSync { get; set; }

    [ConfigItem(Description = "The size, in bytes, of the largest state file to download with `Arkiv.StateSync`. Peers that offer a larger one are passed over.", DefaultValue = "68719476736")]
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
