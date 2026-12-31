// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;

namespace Nethermind.Init.Snapshot;

public interface ISnapshotConfig : IConfig
{
    [ConfigItem(Description = "Whether to enable the Snapshot plugin.", DefaultValue = "false")]
    bool Enabled { get; set; }

    [ConfigItem(Description = "The URL of the snapshot file.", DefaultValue = "null", IsSensitive = true)]
    string? DownloadUrl { get; set; }

    [ConfigItem(Description = "The SHA-256 checksum of the snapshot file.", DefaultValue = "null")]
    string? Checksum { get; set; }

    [ConfigItem(Description = "The path to the directory to store the snapshot file. It must be outside the database directory and physically separate from it.", DefaultValue = "snapshot", IsSensitiveWhenMasked = true)]
    string SnapshotDirectory { get; set; }

    [ConfigItem(Description = "The name of the snapshot file. The file is removed after extraction, on checksum failure or before a streaming download. For a symbolic link, the link is kept and the target file is emptied.", DefaultValue = "snapshot.zip", IsSensitiveWhenMasked = true)]
    string SnapshotFileName { get; set; }

    [ConfigItem(Description = "Number of leading path components to strip when extracting a tar archive (passed as --strip-components to tar). Must be non-negative. Set this to match the depth of the snapshot path embedded in the archive.", DefaultValue = "1")]
    int StripComponents { get; set; }

    [ConfigItem(Description = "Whether to stream the snapshot directly into the database directory without storing the archive file, reducing peak disk usage to the extracted size. Interrupted connections are resumed automatically within a run. An extraction that is interrupted or fails cannot be resumed, since no archive is kept on disk: the database directory must then be emptied by hand before the next start. Supported for tar-based archives only.", DefaultValue = "false")]
    bool Streaming { get; set; }

    [ConfigItem(Description = "The number of parallel connections the streaming snapshot download uses when the server supports range requests. Peak buffer memory is (connections + 1) x 64 MiB. Allowed range: 1-16.", DefaultValue = "4")]
    int StreamingConnections { get; set; }
}
