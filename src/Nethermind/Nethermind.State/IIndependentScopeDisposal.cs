// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.State;

/// <summary>Whether the provider and its scope can be disposed while a separate provider finalizes a candidate.</summary>
internal interface IIndependentScopeDisposal
{
    bool SupportsIndependentDisposal { get; }
}
