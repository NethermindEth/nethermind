// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Arkiv.Native;

/// <summary>Stands in for the native state export and import until the library with ABI version 4 is merged, which removes this file.</summary>
internal static unsafe partial class ArkivNative
{
    public static byte[] ExportState(string directory, string file, long* control) => throw new NotSupportedException("the native library exports no state yet");

    public static byte[] ImportState(string genesisJson, string file, string directory, ReadOnlySpan<byte> blockHash, ReadOnlySpan<byte> stateRoot, long* control) =>
        throw new NotSupportedException("the native library imports no state yet");
}
