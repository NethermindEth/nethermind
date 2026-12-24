// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;

namespace Nethermind.Evm;

/// <remarks>
/// Implementation without any cache so that it always goes through
/// the world state, which captures touched bytecodes.
/// Relevant for witness generation (and therefore stateless reprocessing).
/// </remarks>
public class CodeInfoRepository : ICodeInfoRepository
{
    private readonly FrozenDictionary<AddressAsKey, CodeInfo> _localPrecompiles;
    private readonly IWorldState _worldState;
    /// <summary>Precompile <see cref="CodeInfo"/> indexed by precompile number, for the low numbers.</summary>
    /// <remarks>Replaces a <see cref="FrozenDictionary{TKey, TValue}"/> hash and probe on every precompile
    /// call with an array index. A number above <see cref="MaxIndexedNumber"/> — a plugin may register one
    /// far away, as Taiko does at 0x10001 — is left out and served by <see cref="_localPrecompiles"/>
    /// instead, so the array never has to cover the whole address space to be correct.</remarks>
    private readonly CodeInfo?[] _localPrecompileArray;

    /// <summary>Highest precompile number the index array covers.</summary>
    /// <remarks>Fixed at 0x100 — RIP-7212, the highest Ethereum registers — rather than derived from what
    /// the chain registers, so that a distant one, as Taiko's at 0x10001, cannot size the array to itself.
    /// 2 KB of references covers every number an in-tree chain indexes, sparsely: mainnet fills 18 of the
    /// 257 slots, and anything outside the range falls back to the dictionary.</remarks>
    private const int MaxIndexedNumber = 0x100;

    private readonly CodeInfo _emptyCodeInfo = CodeInfo.Empty;

    public CodeInfoRepository(IWorldState worldState, IPrecompileProvider precompileProvider)
    {
        _localPrecompiles = precompileProvider.GetPrecompiles();
        _worldState = worldState;
        _localPrecompileArray = BuildPrecompileArray(_localPrecompiles);
    }

    /// <summary>Indexes the precompiles numbered at or below <see cref="MaxIndexedNumber"/>.</summary>
    /// <param name="precompiles">Every precompile the chain knows.</param>
    /// <returns>An array holding those within the cap, indexed by number, and nothing else.</returns>
    /// <remarks>Public so that a decorator answering precompile calls ahead of this repository can index
    /// its own map the same way; a decorator left probing a dictionary puts the probe back on the path.</remarks>
    public static CodeInfo?[] BuildPrecompileArray(FrozenDictionary<AddressAsKey, CodeInfo> precompiles)
    {
        CodeInfo?[] byIndex = new CodeInfo?[MaxIndexedNumber + 1];
        foreach (KeyValuePair<AddressAsKey, CodeInfo> entry in precompiles)
        {
            int index = ((Address)entry.Key).PrecompileIndexOrNegative();
            if ((uint)index < (uint)byIndex.Length) byIndex[index] = entry.Value;
        }

        return byIndex;
    }

    internal FrozenDictionary<AddressAsKey, CodeInfo> Precompiles => _localPrecompiles;

    public bool IsCodeOverridable => false;

    public CodeInfo GetCachedCodeInfo(Address codeSource, bool followDelegation, IReleaseSpec vmSpec, out Address? delegationAddress)
    {
        delegationAddress = null;
        if (vmSpec.IsPrecompile(codeSource))
        {
            _worldState.AddAccountRead(codeSource);
            _worldState.RecordAccountAccess(codeSource);
            return PrecompileCodeInfo(codeSource);
        }

        CodeInfo codeInfo = InternalGetCodeInfo(codeSource);

        delegationAddress = codeInfo.GetDelegatedAddress(vmSpec);
        if (delegationAddress is not null)
        {
            if (followDelegation)
            {
                codeInfo = GetDelegatedCodeInfo(delegationAddress, vmSpec);
            }
        }

        return codeInfo;
    }

    public IPrecompile? GetPrecompile(Address codeSource, IReleaseSpec vmSpec) =>
        vmSpec.IsPrecompile(codeSource) ? PrecompileCodeInfo(codeSource).Precompile
        : ProtocolVerifiers.IsActive(codeSource, vmSpec) ? _localPrecompiles.GetValueOrDefault(codeSource)?.Precompile
        : null;

    public CodeInfo GetDelegatedCodeInfo(Address target, IReleaseSpec vmSpec)
    {
        if (!vmSpec.IsPrecompile(target) && !ProtocolVerifiers.IsActive(target, vmSpec))
            return InternalGetCodeInfo(target);

        _worldState.AddAccountRead(target);
        _worldState.RecordAccountAccess(target);
        return _emptyCodeInfo;
    }

    /// <summary>Resolves a precompile's <see cref="CodeInfo"/> from its number, then from the map.</summary>
    /// <remarks>The map still has to answer for a number above <see cref="MaxIndexedNumber"/>, which the
    /// index array deliberately leaves out.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private CodeInfo PrecompileCodeInfo(Address codeSource)
    {
        int index = codeSource.PrecompileIndexOrNegative();
        CodeInfo?[] byIndex = _localPrecompileArray;
        return (uint)index < (uint)byIndex.Length && byIndex[index] is { } precompile
            ? precompile
            : _localPrecompiles[codeSource];
    }

    private CodeInfo InternalGetCodeInfo(Address codeSource)
    {
        ValueHash256 codeHash = _worldState.GetCodeHash(codeSource);
        return LoadCodeInfo(codeSource, in codeHash);
    }

    /// <summary>Resolves the code stored under <paramref name="codeHash"/> for <paramref name="address"/>.</summary>
    /// <remarks>Overridden by a repository that serves code from a cache instead of the world state.</remarks>
    protected virtual CodeInfo LoadCodeInfo(Address address, in ValueHash256 codeHash) =>
        codeHash == ValueKeccak.OfAnEmptyString ? _emptyCodeInfo : GetCodeInfo(_worldState, address, in codeHash);

    [SkipLocalsInit]
    internal static CodeInfo GetCodeInfo(IWorldState worldState, Address address, in ValueHash256 codeHash)
    {
        // The one chokepoint where code is resolved by hash; record here so the witness also captures the account's trie path.
        worldState.RecordBytecodeAccess(address);
        // When executing in parallel must get by address. Null, not empty, means not served: empty code is real.
        ReadOnlyMemory<byte> code = worldState.GetCode(in codeHash);
        if (code.IsNull()) code = worldState.GetCode(address);
        if (code.IsNull())
        {
            MissingCode(in codeHash);
        }

        // Counts code reads that miss the in-memory code cache (i.e. require a DB fetch via
        // IWorldState.GetCode). Cache hits served by CacheCodeInfoRepository.GetOrCacheCodeInfo
        // are counted separately as Metrics.CodeDbCache, so state_reads.code in the slow-block
        // JSON tracks DB-backed code reads only and equals cache.code.misses by construction.
        Metrics.IncrementCodeReads();
        Metrics.IncrementCodeBytesRead(code.Length);

        return new CodeInfo(code);

        [DoesNotReturn, StackTraceHidden]
        static void MissingCode(in ValueHash256 codeHash) => throw new DataException($"Code {codeHash} missing in the state");
    }


    public void InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec) =>
        InsertCode(worldState, code, codeOwner, spec, out _);

    public static bool InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec, out ValueHash256 codeHash)
    {
        codeHash = code.Length == 0 ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(code.Span);
        return worldState.InsertCode(codeOwner, in codeHash, code, spec);
    }

    public void InsertTransientCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec)
    {
        ValueHash256 codeHash = code.Length == 0 ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(code.Span);
        worldState.InsertTransientCode(codeOwner, in codeHash, code, spec);
    }

    public void SetDelegation(IWorldState worldState, Address codeSource, Address authority, IReleaseSpec spec) =>
        SetDelegation(worldState, codeSource, authority, spec, out _, out _);

    public static bool SetDelegation(
        IWorldState worldState,
        Address codeSource,
        Address authority,
        IReleaseSpec spec,
        out ValueHash256 codeHash,
        out byte[] authorizedBuffer)
    {
        if (codeSource != Address.Zero)
        {
            authorizedBuffer = new byte[Eip7702Constants.DelegationHeaderLength + Address.Size];
            Eip7702Constants.DelegationHeader.CopyTo(authorizedBuffer);
            codeSource.Bytes.CopyTo(authorizedBuffer.AsSpan(Eip7702Constants.DelegationHeaderLength));
            codeHash = ValueKeccak.Compute(authorizedBuffer);
        }
        else
        {
            authorizedBuffer = Array.Empty<byte>();
            codeHash = ValueKeccak.OfAnEmptyString;
        }

        bool result = worldState.InsertCode(authority, codeHash, authorizedBuffer, spec);
        if (result)
        {
            if (codeSource != Address.Zero)
            {
                Metrics.IncrementEip7702DelegationsSet();
            }
            else
            {
                Metrics.IncrementEip7702DelegationsCleared();
            }
        }

        return result;
    }

    public bool TryGetDelegation(Address address, IReleaseSpec spec, [NotNullWhen(true)] out Address? delegatedAddress)
    {
        if (!_worldState.HasCode(address))
        {
            delegatedAddress = null;
            return false;
        }

        // An EIP-7851 ECDSA-disabled delegation is no EIP-7702 delegation here: its authority signs neither
        // transactions nor authorizations, which is what callers of this method decide.
        CodeInfo codeInfo = InternalGetCodeInfo(address);
        delegatedAddress = codeInfo.IsEcdsaDisabledDelegation ? null : codeInfo.DelegatedAddress;
        return delegatedAddress is not null;
    }
}
