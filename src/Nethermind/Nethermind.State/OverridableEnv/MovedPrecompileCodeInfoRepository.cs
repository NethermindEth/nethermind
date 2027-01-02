// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;

namespace Nethermind.State.OverridableEnv;

/// <summary>Applies the precompile overrides of an overridable env over the code repository of a block access list worker.</summary>
/// <remarks>
/// A worker keeps one code repository for every transaction it runs, and resolves code against its execution world
/// state. Code overrides are already in that state, so only what changes precompile dispatch, which lives in the env's
/// <see cref="CodeOverrideStore"/>, needs applying: a moved precompile runs at its destination, and an overridden
/// precompile address runs its code unless its env retained native dispatch. Both retain the account's visible code
/// and plain delegation view. Every other lookup reads through <paramref name="codeInfoRepository"/>, which sees later
/// state changes such as EIP-7702 delegations.
/// </remarks>
public class MovedPrecompileCodeInfoRepository(ICodeInfoRepository codeInfoRepository, IWorldState worldState, CodeOverrideStore overrides) : ICodeInfoRepository
{
    /// <summary>
    /// Views of overridden addresses whose code changed after the override, kept for the worker's lifetime: a view is
    /// reused only while the account has the code hash and the entry has the precompile it was built for.
    /// </summary>
    private Dictionary<Address, (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash)>? _refreshed;

    public bool IsCodeOverridable => true;

    public CodeInfo GetCachedCodeInfo(Address codeSource, bool followDelegation, IReleaseSpec vmSpec, out Address? delegationAddress)
    {
        if (TryGetMoved(codeSource, out CodeInfo? codeInfo) || TryGetOverriddenPrecompileAddress(codeSource, vmSpec, out codeInfo))
        {
            worldState.AddAccountRead(codeSource);
            worldState.RecordAccountAccess(codeSource);
            if (vmSpec.IsEip7702Enabled && !codeInfo.IsPrecompile && !codeInfo.IsEmpty && ICodeInfoRepository.TryGetDelegatedAddress(codeInfo.CodeSpan, vmSpec, out delegationAddress))
            {
                return followDelegation ? GetDelegatedCodeInfo(delegationAddress, vmSpec) : codeInfo;
            }

            delegationAddress = null;
            return codeInfo;
        }

        // Same as OverridableCodeInfoRepository: follow through GetDelegatedCodeInfo so a restored precompile
        // (stale override bytecode still in state) answers empty for authorization-set designators (#16464).
        CodeInfo innerCodeInfo = codeInfoRepository.GetCachedCodeInfo(codeSource, followDelegation: false, vmSpec, out delegationAddress);
        return followDelegation && delegationAddress is not null
            ? GetDelegatedCodeInfo(delegationAddress, vmSpec)
            : innerCodeInfo;
    }

    public IPrecompile? GetPrecompile(Address codeSource, IReleaseSpec vmSpec) =>
        TryGetMoved(codeSource, out CodeInfo? codeInfo) ? codeInfo.Precompile
        // Reads no state: the current entry selects native dispatch, and the code lookup reuses a rebuilt view only for
        // the code hash and the precompile it was built with, so both lookups agree.
        : TryGetOverrideEntry(codeSource, vmSpec, out (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) entry) ? entry.codeInfo.Precompile
        : codeInfoRepository.GetPrecompile(codeSource, vmSpec);

    /// <inheritdoc/>
    /// <remarks>
    /// An override that turns off a precompile resolves to that account's code. When the native precompile is active
    /// again, EIP-7702 treats a delegation target as empty code even if an earlier override left bytecode in the
    /// state. A move destination that is not a fork precompile resolves to its own code.
    /// </remarks>
    public CodeInfo GetDelegatedCodeInfo(Address target, IReleaseSpec vmSpec) =>
        TryGetOverriddenPrecompileAddress(target, vmSpec, out CodeInfo? result, forDelegation: true) ? result
        : codeInfoRepository.GetDelegatedCodeInfo(target, vmSpec);

    public void InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec) =>
        codeInfoRepository.InsertCode(worldState, code, codeOwner, spec);

    public void InsertTransientCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec) =>
        codeInfoRepository.InsertTransientCode(worldState, code, codeOwner, spec);

    public void SetDelegation(IWorldState worldState, Address codeSource, Address authority, IReleaseSpec spec) =>
        codeInfoRepository.SetDelegation(worldState, codeSource, authority, spec);

    public bool TryGetDelegation(Address address, IReleaseSpec spec, [NotNullWhen(true)] out Address? delegatedAddress) =>
        codeInfoRepository.TryGetDelegation(address, spec, out delegatedAddress);

    /// <summary>Returns the precompile moved to <paramref name="codeSource"/>.</summary>
    private bool TryGetMoved(Address codeSource, [NotNullWhen(true)] out CodeInfo? codeInfo)
    {
        Dictionary<Address, CodeInfo> precompiles = overrides.Precompiles;
        codeInfo = null;
        return precompiles.Count != 0 && precompiles.TryGetValue(codeSource, out codeInfo);
    }

    /// <summary>Returns the env's dispatch or plain-code view of an overridden precompile, including a moved-away origin.</summary>
    /// <remarks>
    /// The env's views hold the code the override set. When the account's code has changed since, for example by an
    /// EIP-7702 authorization at an address a plugin dispatches natively, both views are rebuilt from the world state,
    /// as <see cref="OverridableCodeInfoRepository"/> does: a retained native dispatch keeps its precompile with the new
    /// visible code, and any other override is replaced by that code. The rebuilt views stay in this repository and
    /// leave the env's shared store as it is.
    /// </remarks>
    private bool TryGetOverriddenPrecompileAddress(Address codeSource, IReleaseSpec vmSpec, [NotNullWhen(true)] out CodeInfo? codeInfo, bool forDelegation = false)
    {
        if (TryGetOverrideEntry(codeSource, vmSpec, out (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) entry))
        {
            ValueHash256 codeHash = worldState.GetCodeHash(codeSource);
            if (codeHash != entry.codeHash)
                entry = GetRefreshedViews(codeSource, entry.codeInfo.Precompile, codeHash);

            codeInfo = forDelegation ? entry.delegatedCodeInfo : entry.codeInfo;
            return true;
        }

        codeInfo = null;
        return false;
    }

    /// <summary>
    /// Finds the env's store entry when it applies at a precompile address: one of <paramref name="vmSpec"/>, a
    /// moved-away origin included, or one where the env retained native dispatch.
    /// </summary>
    private bool TryGetOverrideEntry(Address codeSource, IReleaseSpec vmSpec, out (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) entry)
    {
        if (overrides.Code.Count != 0 && overrides.Code.TryGetValue(codeSource, out entry))
            return vmSpec.IsPrecompile(codeSource) || entry.codeInfo.IsPrecompile;

        entry = default;
        return false;
    }

    private (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) GetRefreshedViews(Address codeSource, IPrecompile? precompile, in ValueHash256 codeHash)
    {
        _refreshed ??= [];
        // A view built under an earlier override of this address may carry that override's native dispatch.
        if (_refreshed.TryGetValue(codeSource, out (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) refreshed)
            && refreshed.codeHash == codeHash && ReferenceEquals(refreshed.codeInfo.Precompile, precompile))
            return refreshed;

        CodeInfo delegatedCodeInfo = codeHash == ValueKeccak.OfAnEmptyString ? CodeInfo.Empty : new CodeInfo(worldState.GetCode(codeSource));
        CodeInfo dispatchCodeInfo = precompile is null ? delegatedCodeInfo : new CodeInfo(precompile, delegatedCodeInfo.Code);
        return _refreshed[codeSource] = (dispatchCodeInfo, delegatedCodeInfo, codeHash);
    }
}
