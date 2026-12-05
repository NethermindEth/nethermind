// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;

namespace Nevm;

/// <summary>A native library that a precompile needs cannot be loaded on this platform.</summary>
/// <remarks>
/// Thrown by <see cref="NevmEngine.Create"/> when a library that the fork's precompiles need is missing, built for another
/// platform or lacks an export, and by <see cref="NevmEngine.Call"/> or <see cref="NevmEngine.Transact"/> when a
/// precompile meets such a failure while it runs. The failed call leaves the state source unchanged.
/// </remarks>
public sealed class NativeLibraryUnavailableException : Exception
{
    internal NativeLibraryUnavailableException(string message, IReadOnlyList<string> libraries, Exception? innerException)
        : base(message, innerException) => Libraries = libraries;

    /// <summary>The libraries that cannot be loaded, such as <c>secp256k1</c>, <c>GMP</c>, <c>MCL</c>, <c>blst</c> or <c>secp256r1</c>.</summary>
    /// <remarks>
    /// <see cref="Exception.InnerException"/> holds the loader's error, or, when <see cref="NevmEngine.Create"/> finds several
    /// libraries missing, an <see cref="AggregateException"/> with each library's error in the order of this list. Empty when a
    /// precompile failed during a call because of a library outside that list, such as c-kzg or one that an extra precompile loads.
    /// </remarks>
    public IReadOnlyList<string> Libraries { get; }
}
