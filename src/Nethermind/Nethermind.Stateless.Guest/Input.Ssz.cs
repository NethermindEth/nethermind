// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Stateless.Execution;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Stateless.Guest;

partial class Program
{
    /// <inheritdoc cref="IO.ReadInput"/>
    /// <remarks>Plainly, even on Airbender: libairbender prehashes only a trusted input.</remarks>
    private static partial ReadOnlySpan<byte> ReadInput() => IO.ReadInput();

    /// <inheritdoc cref="StatelessExecutor.Execute(ReadOnlySpan{byte})"/>
    private static partial ReadOnlySpan<byte> Execute(ReadOnlySpan<byte> input) => StatelessExecutor.Execute(input);
}
