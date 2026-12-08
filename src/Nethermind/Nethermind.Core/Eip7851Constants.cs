// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Core;

/// <summary>https://github.com/ethereum/EIPs/blob/master/EIPS/eip-7851.md</summary>
public static class Eip7851Constants
{
    public const ulong SetSelfDelegateGas = 9_500;

    public const int DelegationIndicatorLength = Eip7702Constants.DelegationHeaderLength + Address.Size;
}
