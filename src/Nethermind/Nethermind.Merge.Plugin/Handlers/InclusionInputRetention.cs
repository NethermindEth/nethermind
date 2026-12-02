// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>Inclusion inputs of payloads without a verdict, kept while each is a branch tip (bogota.md engine_newPayloadV6 point 4).</summary>
internal sealed class InclusionInputRetention(IBlockFinder blockFinder)
{
    private readonly Lock _lock = new();

    private readonly Dictionary<ValueHash256, Inputs> _tips = [];

    private readonly Dictionary<ValueHash256, Generation> _generations = [];

    private readonly ClockCache<ValueHash256, ulong> _submittedNumbers = new(1024);

    private readonly LruKeyCache<ValueHash256> _parents = new(1024, nameof(_parents));

    private long _submissions;

    public long BeginSubmission(Hash256 blockHash)
    {
        lock (_lock)
        {
            ref Generation? generation = ref CollectionsMarshal.GetValueRefOrAddDefault(_generations, blockHash.ValueHash256, out _);
            (generation ??= new Generation()).InFlight++;
            return ++_submissions;
        }
    }

    public void EndSubmission(Hash256 blockHash)
    {
        lock (_lock)
        {
            if (_generations.TryGetValue(blockHash, out Generation? generation) && --generation.InFlight == 0)
                _generations.Remove(blockHash);
        }
    }

    public void Retain(long submission, ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] omissionClaims)
    {
        lock (_lock)
        {
            if (Supersedes(submission, executionPayload.BlockHash) && !_parents.Get(executionPayload.BlockHash))
                _tips[executionPayload.BlockHash] = new Inputs(executionPayload, inclusionLists, omissionClaims);
        }
    }
    public void Release(long submission, Hash256 blockHash)
    {
        lock (_lock)
        {
            if (Supersedes(submission, blockHash)) _tips.Remove(blockHash);
        }
    }
    public void Release(Inputs inputs)
    {
        lock (_lock)
        {
            ValueHash256 blockHash = inputs.ExecutionPayload.BlockHash;
            if (_tips.TryGetValue(blockHash, out Inputs? retained) && ReferenceEquals(retained, inputs)) _tips.Remove(blockHash);
        }
    }
    public void Submitted(ExecutionPayload executionPayload)
    {
        lock (_lock)
        {
            _submittedNumbers.Set(executionPayload.BlockHash, executionPayload.BlockNumber);
            _parents.Set(executionPayload.ParentHash);
            _tips.Remove(executionPayload.ParentHash);
        }
    }
    public void ReleaseFinalized(Hash256 finalizedBlockHash)
    {
        if (!_submittedNumbers.TryGet(finalizedBlockHash, out ulong finalizedNumber))
        {
            if (blockFinder.FindHeader(finalizedBlockHash) is not { } finalized) return;
            finalizedNumber = finalized.Number;
        }

        lock (_lock)
        {
            List<ValueHash256>? passed = null;
            foreach (KeyValuePair<ValueHash256, Inputs> tip in _tips)
            {
                if (tip.Value.ExecutionPayload.BlockNumber <= finalizedNumber && tip.Key != finalizedBlockHash.ValueHash256)
                    (passed ??= []).Add(tip.Key);
            }

            if (passed is null) return;
            foreach (ValueHash256 blockHash in passed) _tips.Remove(blockHash);
        }
    }

    public bool TryGet(Hash256 blockHash, [NotNullWhen(true)] out Inputs? inputs)
    {
        lock (_lock) return _tips.TryGetValue(blockHash, out inputs);
    }

    private bool Supersedes(long submission, Hash256 blockHash)
    {
        if (!_generations.TryGetValue(blockHash, out Generation? generation)) return true;
        if (generation.Latest > submission) return false;

        generation.Latest = submission;
        return true;
    }

    private sealed class Generation
    {
        public long Latest;
        public int InFlight;
    }

    public sealed class Inputs(ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] omissionClaims)
    {
        public ExecutionPayload ExecutionPayload { get; } = executionPayload;
        public byte[][][] InclusionLists { get; } = inclusionLists;
        public OmissionClaim[] OmissionClaims { get; } = omissionClaims;
    }
}
