// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;

namespace Nethermind.Evm;

public partial class CacheCodeInfoRepository : ICodeInfoRepository
{
    private readonly IWorldState _worldState;
    private readonly ICodeCache _codeCache;
    private readonly CachingCodeInfoRepository _inner;

    public CacheCodeInfoRepository(IWorldState worldState, IPrecompileProvider precompileProvider, ICodeCache codeCache)
    {
        _worldState = worldState;
        _codeCache = codeCache;
        PrecompileProvider = precompileProvider;
        _inner = new CachingCodeInfoRepository(worldState, precompileProvider, this);
    }

    /// <summary>The two most recent stamped bodies from shared lookups, so alternating calls skip the shared cache probe.</summary>
    /// <remarks>
    /// Each reference is self-validating. A storing <see cref="ICodeCache"/> assigns <c>CodeHash</c> when it
    /// stores, so matching against the hash re-read from the world state costs no allocation, and a stale
    /// read can only miss (a partially-written hash has no keccak preimage), never answer with the wrong
    /// body. A reverted deployment can match the other entry by restoring its hash. Each entry keeps
    /// its own hit count between ticker refreshes. Under <c>NoopCodeCache</c> (witness
    /// generation) the hash stays default and the memo never fires, which is exactly the
    /// every-lookup-through-the-world-state behaviour that mode requires.
    /// </remarks>
    private CodeInfo? _lastResolved;
    private CodeInfo? _previousResolved;
    private int _memoHits;
    private int _previousMemoHits;

    private CodeInfo GetOrCacheCodeInfo(Address address, in ValueHash256 codeHash)
    {
        if (codeHash == ValueKeccak.OfAnEmptyString)
        {
            return CodeInfo.Empty;
        }

        CodeInfo? resolved = _lastResolved;
        if (resolved is not null && resolved.CodeHash == codeHash)
        {
            if (MemoHitsPerTickerRefresh != int.MaxValue && ++_memoHits >= MemoHitsPerTickerRefresh)
                return ProbeCache(address, in codeHash, rotate: false);
        }
        else
        {
            resolved = _previousResolved;
            if (resolved is null || resolved.CodeHash != codeHash
                || (MemoHitsPerTickerRefresh != int.MaxValue && ++_previousMemoHits >= MemoHitsPerTickerRefresh))
                return ProbeCache(address, in codeHash, rotate: true);
        }

        // A memo hit is a cache hit: keep cache.code.hits and the cached-contracts-used stats counting.
        Metrics.IncrementCodeDbCache();
        return resolved;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CodeInfo ProbeCache(Address address, in ValueHash256 codeHash, bool rotate)
    {
        CodeInfo? cachedCodeInfo = _codeCache.Get(in codeHash);
        if (cachedCodeInfo is null)
        {
            cachedCodeInfo = CodeInfoRepository.GetCodeInfo(_worldState, address, in codeHash);
            _codeCache.Set(in codeHash, cachedCodeInfo);
        }
        else
        {
            Metrics.IncrementCodeDbCache();
        }

        if (cachedCodeInfo.CodeHash != default)
        {
            if (rotate)
            {
                _previousResolved = _lastResolved;
                _previousMemoHits = _memoHits;
            }
            _lastResolved = cachedCodeInfo;
            _memoHits = 0;
        }
        return cachedCodeInfo;
    }

    internal IPrecompileProvider PrecompileProvider { get; }
    internal FrozenDictionary<AddressAsKey, CodeInfo> Precompiles => _inner.Precompiles;

    public bool IsCodeOverridable => _inner.IsCodeOverridable;

    public CodeInfo GetCachedCodeInfo(Address codeSource, bool followDelegation, IReleaseSpec vmSpec, out Address? delegationAddress) =>
        _inner.GetCachedCodeInfo(codeSource, followDelegation, vmSpec, out delegationAddress);

    public IPrecompile? GetPrecompile(Address codeSource, IReleaseSpec vmSpec) =>
        _inner.GetPrecompile(codeSource, vmSpec);

    public CodeInfo GetDelegatedCodeInfo(Address target, IReleaseSpec vmSpec) =>
        _inner.GetDelegatedCodeInfo(target, vmSpec);

    public bool TryGetDelegation(Address address, IReleaseSpec spec, [NotNullWhen(true)] out Address? delegatedAddress) =>
        _inner.TryGetDelegation(address, spec, out delegatedAddress);

    public void InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec)
    {
        if (CodeInfoRepository.InsertCode(worldState, code, codeOwner, spec, out ValueHash256 codeHash) && _codeCache.Get(in codeHash) is null)
        {
            _codeCache.Set(in codeHash, new CodeInfo(code));
        }
    }

    /// <remarks>Not added to the shared code cache: the code lives for one transaction, and a read caches it anyway.</remarks>
    public void InsertTransientCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address codeOwner, IReleaseSpec spec) =>
        _inner.InsertTransientCode(worldState, code, codeOwner, spec);

    public void SetDelegation(IWorldState worldState, Address codeSource, Address authority, IReleaseSpec spec)
    {
        bool result = CodeInfoRepository.SetDelegation(worldState, codeSource, authority, spec, out ValueHash256 codeHash, out byte[] authorizedBuffer);
        if (result && codeSource != Address.Zero && _codeCache.Get(in codeHash) is null)
        {
            _codeCache.Set(in codeHash, new CodeInfo(authorizedBuffer));
        }
    }

    private sealed class CachingCodeInfoRepository(IWorldState worldState, IPrecompileProvider precompileProvider, CacheCodeInfoRepository owner)
        : CodeInfoRepository(worldState, precompileProvider)
    {
        protected override CodeInfo LoadCodeInfo(Address address, in ValueHash256 codeHash) =>
            owner.GetOrCacheCodeInfo(address, in codeHash);
    }
}
