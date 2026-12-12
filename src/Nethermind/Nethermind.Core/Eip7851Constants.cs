// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Core;

/// <summary>
/// Represents the <see href="https://eips.ethereum.org/EIPS/eip-7851">EIP-7851</see>
/// (code-controlled EOA delegation) parameters.
/// </summary>
public static class Eip7851Constants
{
    private static readonly byte[] _delegationHeader = [0xef, 0x01, 0x01];

    /// <summary>
    /// The ECDSA-disabled delegation prefix: an account whose code is exactly <c>0xef0101 || delegate_address</c>
    /// executes its delegate, but its ECDSA key can no longer authorize transactions or EIP-7702 authorizations.
    /// </summary>
    public static ReadOnlySpan<byte> DelegationHeader => _delegationHeader.AsSpan();

    /// <summary>The <c>SETSELFDELEGATE</c> access charge, levied on every execution attempt (EIP-8038 <c>WARM_ACCESS</c>).</summary>
    public const ulong SetSelfDelegateAccessGas = 100;

    /// <summary>The charge for recording an indicator that changes the account's code (EIP-8038 <c>ACCOUNT_WRITE</c>).</summary>
    public const ulong SetSelfDelegateWriteGas = 9_000;

    /// <summary>Whether <paramref name="code"/> is exactly an ECDSA-disabled delegation, <c>0xef0101 || delegate_address</c>.</summary>
    public static bool IsEcdsaDisabledDelegatedCode(ReadOnlySpan<byte> code) =>
        code.Length == Eip7702Constants.DelegationHeaderLength + Address.Size
        && DelegationHeader.SequenceEqual(code[..Eip7702Constants.DelegationHeaderLength]);

    /// <summary>Whether <paramref name="code"/> is exactly <c>0xef0101 || <paramref name="delegateAddress"/></c>.</summary>
    /// <param name="code">The code to test.</param>
    /// <param name="delegateAddress">The 20 address bytes of the delegate.</param>
    public static bool IsEcdsaDisabledDelegationTo(ReadOnlySpan<byte> code, ReadOnlySpan<byte> delegateAddress) =>
        IsEcdsaDisabledDelegatedCode(code)
        && code[Eip7702Constants.DelegationHeaderLength..].SequenceEqual(delegateAddress);

    /// <summary>Whether <paramref name="code"/> is exactly a delegation indicator of either form, <c>0xef0100</c> or <c>0xef0101</c>.</summary>
    public static bool IsAnyDelegatedCode(ReadOnlySpan<byte> code) =>
        Eip7702Constants.IsDelegatedCode(code) || IsEcdsaDisabledDelegatedCode(code);

    /// <summary>Builds the ECDSA-disabled delegation indicator <c>0xef0101 || <paramref name="delegateAddress"/></c>.</summary>
    public static byte[] CreateEcdsaDisabledDelegation(Address delegateAddress) =>
        CreateEcdsaDisabledDelegation(delegateAddress.Bytes);

    /// <summary>Builds the ECDSA-disabled delegation indicator <c>0xef0101 || <paramref name="delegateAddress"/></c>.</summary>
    /// <param name="delegateAddress">The 20 address bytes of the delegate.</param>
    /// <exception cref="ArgumentException"><paramref name="delegateAddress"/> is not exactly 20 bytes.</exception>
    public static byte[] CreateEcdsaDisabledDelegation(ReadOnlySpan<byte> delegateAddress)
    {
        if (delegateAddress.Length != Address.Size)
            throw new ArgumentException($"A delegate address must contain {Address.Size} bytes.", nameof(delegateAddress));

        byte[] code = new byte[Eip7702Constants.DelegationHeaderLength + Address.Size];
        DelegationHeader.CopyTo(code);
        delegateAddress.CopyTo(code.AsSpan(Eip7702Constants.DelegationHeaderLength));
        return code;
    }
}
