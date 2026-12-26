// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Evm;

/// <summary>The compiled segments of a build without a guest profile: none.</summary>
/// <remarks>A build with <c>ZkGuestProfile</c> set compiles the segments the generator renders from the profile instead
/// of this file (see <c>Nethermind.Stateless.AotGenerator</c>).</remarks>
internal static class AotSegments
{
    /// <summary>The hashes of the codes with compiled segments, ascending, 32 bytes each.</summary>
    internal static ReadOnlySpan<byte> CodeHashes => [];
    internal static ReadOnlySpan<int> CodeLengths => [];
    /// <summary>Where the segments of each code start in <see cref="SegmentPcs"/>, with one entry past the last code.</summary>
    internal static ReadOnlySpan<int> FirstSegment => [0];
    internal static ReadOnlySpan<int> SegmentPcs => [];
    internal static ReadOnlySpan<int> SegmentHandlers => [];
    /// <summary>Per segment, 1 if it holds PUSH0 and 2 if it holds a shift: what the spec must enable for it to run.</summary>
    internal static ReadOnlySpan<byte> SegmentForks => [];
}

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private static partial class RawCalliHelper
    {
        private static partial nint[] AotHandlerTable() => [];
    }
}
