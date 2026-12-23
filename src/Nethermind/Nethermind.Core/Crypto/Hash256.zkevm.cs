// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Core.Crypto;

public sealed partial class Hash256
{
    /// <summary>A zero hash, for a caller that writes the hash in place through <see cref="WritableValueHash256"/>.</summary>
    internal Hash256() { }

    /// <summary>A writable reference to the hash, for a caller that fills a new hash before it shares it.</summary>
    /// <remarks>The guest keeps the field writable so that a digest or a child hash goes straight into the object,
    /// with no temporary copy. <see cref="ValueHash256"/> stays <see langword="ref readonly"/>.</remarks>
    internal ref ValueHash256 WritableValueHash256 => ref _hash256;
}
