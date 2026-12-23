// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>
/// Marks a tracer whose <see cref="ITxTracer.IsCancelled"/> getter, including any wrapped tracer it calls, does not
/// read the EVM operand stack.
/// </summary>
/// <remarks>
/// A cancelable tracer with its own poll keeps operand stacks on the stack slab only with this marker, because
/// reading them while the slab is active throws. Put it only on sealed types: a subclass inherits it together with
/// any <see cref="ITxTracer.IsCancelled"/> override.
/// </remarks>
internal interface IStackIndependentCancellationPoll;
