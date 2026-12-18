// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Stateless.Execution.IO;

/// <summary>The known codes of a build without a guest profile: none.</summary>
/// <remarks>A build with <c>ZkGuestProfile</c> set compiles the table the generator renders from the profile instead
/// of this file (see <c>Nethermind.Stateless.AotGenerator</c>).</remarks>
internal static class KnownCodeTable
{
    internal static ReadOnlySpan<byte> Hashes => [];
    /// <summary>Where each code starts in <see cref="Codes"/>, with one entry past the last.</summary>
    internal static ReadOnlySpan<int> Offsets => [0];
    internal static ReadOnlySpan<byte> Codes => [];
}
