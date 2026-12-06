// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nevm.Native;

/// <summary>A failure the C ABI reports with <see cref="Status"/> rather than <see cref="NevmStatus.Internal"/>.</summary>
internal sealed class NativeException(NevmStatus status, string message) : Exception(message)
{
    public NevmStatus Status { get; } = status;

    public static NativeException InvalidArgument(string message) => new(NevmStatus.InvalidArgument, message);

    public static NativeException Callback(string message) => new(NevmStatus.Callback, message);
}
