// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Stateless.Execution;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Stateless.Guest;

partial class Program
{
    /// <inheritdoc cref="AirbenderRuntime.ReadPrehashedInput"/>
    private static partial ReadOnlySpan<byte> ReadInput() =>
        Nethermind.Core.AirbenderFlag.IsActive ? AirbenderRuntime.ReadPrehashedInput() : IO.ReadInput();

    /// <inheritdoc cref="StatelessExecutor.ExecuteTrusted(ReadOnlySpan{byte})"/>
    private static partial ReadOnlySpan<byte> Execute(ReadOnlySpan<byte> input) => StatelessExecutor.ExecuteTrusted(input);
}
