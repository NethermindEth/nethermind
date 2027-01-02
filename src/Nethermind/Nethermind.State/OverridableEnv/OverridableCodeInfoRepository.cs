// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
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

public class OverridableCodeInfoRepository(
    ICodeInfoRepository codeInfoRepository,
    IWorldState worldState,
    CodeOverrideStore? overrides = null,
    PrecompileOverridePolicy? precompileOverridePolicy = null) : IOverridableCodeInfoRepository
{
    private readonly Dictionary<Address, (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash)> _codeOverrides = (overrides ??= new CodeOverrideStore()).Code;
    private readonly Dictionary<Address, CodeInfo> _precompileOverrides = overrides.Precompiles;

    public bool IsCodeOverridable => true;
    public bool DisablePrecompileOnAccountOverride => precompileOverridePolicy?.DisableOnAccountOverride ?? true;

    public CodeInfo GetCachedCodeInfo(Address codeSource, bool followDelegation, IReleaseSpec vmSpec, out Address? delegationAddress)
    {
        delegationAddress = null;
        // Moved precompiles are rare, so skip the hash lookup when there are none.
        if (_precompileOverrides.Count != 0 && _precompileOverrides.TryGetValue(codeSource, out CodeInfo? precompile)) return precompile;

        if (TryGetCodeOverride(codeSource, vmSpec, out CodeInfo? result))
        {
            return vmSpec.IsEip7702Enabled &&
                   !result.IsPrecompile &&
                   !result.IsEmpty &&
                   ICodeInfoRepository.TryGetDelegatedAddress(result.CodeSpan, vmSpec, out delegationAddress) &&
                   followDelegation
                ? GetDelegatedCodeInfo(delegationAddress, vmSpec)
                : result;
        }

        // Always resolve the designator without following it here, then route through GetDelegatedCodeInfo so a
        // restored precompile (stale override bytecode still in state) answers empty code. Letting the inner
        // repository followDelegation would skip that check for authorization-set designators (#16464).
        CodeInfo innerCodeInfo = codeInfoRepository.GetCachedCodeInfo(codeSource, followDelegation: false, vmSpec, out delegationAddress);
        return followDelegation && delegationAddress is not null
            ? GetDelegatedCodeInfo(delegationAddress, vmSpec)
            : innerCodeInfo;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A protocol verifier always resolves to empty code. A code override that turns off a precompile runs as code
    /// through delegation. When the native precompile is active again (no override in this block), EIP-7702 treats a
    /// delegation target as empty code even if an earlier override left bytecode in the state. A move destination
    /// resolves to its own code, not to the precompile moved there.
    /// </remarks>
    public CodeInfo GetDelegatedCodeInfo(Address target, IReleaseSpec vmSpec) =>
        vmSpec.IsEip8141Enabled && Eip8141Constants.IsProtocolVerifier(target) ? codeInfoRepository.GetDelegatedCodeInfo(target, vmSpec)
        : TryGetCodeOverride(target, vmSpec, out CodeInfo? result, forDelegation: true) ? result
        : codeInfoRepository.GetDelegatedCodeInfo(target, vmSpec);

    public IPrecompile? GetPrecompile(Address codeSource, IReleaseSpec vmSpec) =>
        _precompileOverrides.TryGetValue(codeSource, out CodeInfo? precompile) ? precompile.Precompile
        // A protocol verifier is no precompile, so code overriding its account leaves it to the inner repository.
        : !Eip8141Constants.IsProtocolVerifier(codeSource) && TryGetCodeOverride(codeSource, vmSpec, out CodeInfo? result) ? result.Precompile
        : codeInfoRepository.GetPrecompile(codeSource, vmSpec);

    public void InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec) =>
        codeInfoRepository.InsertCode(worldState, code, codeOwner, spec);

    public void InsertTransientCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec) =>
        codeInfoRepository.InsertTransientCode(worldState, code, codeOwner, spec);

    public void SetCodeOverride(
        IReleaseSpec vmSpec,
        Address key,
        CodeInfo value)
    {
        CodeInfo delegatedCodeInfo = value;
        if (!DisablePrecompileOnAccountOverride &&
            (!_codeOverrides.TryGetValue(key, out (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) previous) || previous.codeInfo.IsPrecompile) &&
            !Eip8141Constants.IsProtocolVerifier(key) &&
            codeInfoRepository.GetPrecompile(key, vmSpec) is { } precompile)
        {
            value = new CodeInfo(precompile, value.Code);
        }

        _codeOverrides[key] = (value, delegatedCodeInfo, worldState.GetCodeHash(key));
    }

    public void MovePrecompile(IReleaseSpec vmSpec, Address precompileAddr, Address targetAddr)
    {
        CodeInfo source = this.GetCachedCodeInfo(precompileAddr, vmSpec);
        _precompileOverrides[targetAddr] = new CodeInfo(source.Precompile!, worldState.GetCode(targetAddr));
        CodeInfo origin = new(worldState.GetCode(precompileAddr));
        _codeOverrides[precompileAddr] = (origin, origin, worldState.GetCodeHash(precompileAddr));
    }

    public void SetDelegation(IWorldState worldState, Address codeSource, Address authority, IReleaseSpec spec) =>
        codeInfoRepository.SetDelegation(worldState, codeSource, authority, spec);

    public bool TryGetDelegation(Address address, IReleaseSpec vmSpec,
        [NotNullWhen(true)] out Address? delegatedAddress) =>
        TryGetCodeOverride(address, vmSpec, out CodeInfo? result)
            ? ICodeInfoRepository.TryGetDelegatedAddress(result.CodeSpan, out delegatedAddress)
            : codeInfoRepository.TryGetDelegation(address, vmSpec, out delegatedAddress);

    /// <summary>Finds the code this repository answers <paramref name="address"/> with, ahead of the inner repository.</summary>
    /// <remarks>
    /// An override answers while the account still has the code hash it had when the override was set, so any change
    /// of the account's code ends it: code written while the call runs, an authorization, and destroying the account
    /// (a SELFDESTRUCT before Cancun), which does not pass through this repository. The world state journals the code
    /// hash, so a reverted change brings the override back. At a precompile's address, which an override turned into
    /// an ordinary account, an ended override leaves the world state's code, not the precompile the inner repository
    /// would answer with. When native dispatch is retained, code changes and reverts refresh both cached views
    /// instead; the native precompile itself is not replaced by that code.
    /// </remarks>
    private bool TryGetCodeOverride(Address address, IReleaseSpec vmSpec, [NotNullWhen(true)] out CodeInfo? codeInfo, bool forDelegation = false)
    {
        if (_codeOverrides.TryGetValue(address, out (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) entry))
        {
            ValueHash256 codeHash = worldState.GetCodeHash(address);
            if (codeHash == entry.codeHash)
            {
                codeInfo = forDelegation ? entry.delegatedCodeInfo : entry.codeInfo;
                return true;
            }

            if (!DisablePrecompileOnAccountOverride && entry.codeInfo.IsPrecompile)
            {
                CodeInfo delegatedCodeInfo = codeHash == ValueKeccak.OfAnEmptyString ? CodeInfo.Empty : new CodeInfo(worldState.GetCode(address));
                CodeInfo nativeCodeInfo = new(entry.codeInfo.Precompile!, delegatedCodeInfo.Code);
                _codeOverrides[address] = (nativeCodeInfo, delegatedCodeInfo, codeHash);
                codeInfo = forDelegation ? delegatedCodeInfo : nativeCodeInfo;
                return true;
            }

            if (vmSpec.IsPrecompile(address))
            {
                codeInfo = codeHash == ValueKeccak.OfAnEmptyString ? CodeInfo.Empty : new CodeInfo(worldState.GetCode(address));
                return true;
            }
        }

        codeInfo = null;
        return false;
    }

    public void ResetOverrides()
    {
        _precompileOverrides.Clear();
        _codeOverrides.Clear();
    }

    /// <remarks>
    /// Also drops the code overrides at <paramref name="spec"/>'s precompile addresses, moved-away origins included,
    /// so each block dispatches its precompiles again, even at an address a fork made a precompile since.
    /// Retained native overrides keep their visible-code views, refreshing them if the account or active precompile changed.
    /// </remarks>
    public void ResetPrecompileOverrides(IReleaseSpec spec)
    {
        foreach (Address address in _codeOverrides.Keys)
        {
            if (!spec.IsPrecompile(address)) continue;
            if (DisablePrecompileOnAccountOverride)
            {
                _codeOverrides.Remove(address);
                continue;
            }

            (CodeInfo codeInfo, CodeInfo delegatedCodeInfo, ValueHash256 codeHash) entry = _codeOverrides[address];
            ValueHash256 codeHash = worldState.GetCodeHash(address);
            IPrecompile precompile = codeInfoRepository.GetPrecompile(address, spec)!;
            if (codeHash == entry.codeHash && ReferenceEquals(entry.codeInfo.Precompile, precompile)) continue;

            CodeInfo delegatedCodeInfo = codeHash == entry.codeHash ? entry.delegatedCodeInfo
                : codeHash == ValueKeccak.OfAnEmptyString ? CodeInfo.Empty : new CodeInfo(worldState.GetCode(address));
            _codeOverrides[address] = (new CodeInfo(precompile, delegatedCodeInfo.Code), delegatedCodeInfo, codeHash);
        }
        _precompileOverrides.Clear();
    }
}
