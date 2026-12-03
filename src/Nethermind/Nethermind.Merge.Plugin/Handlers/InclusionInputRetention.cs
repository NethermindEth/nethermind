// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Merge.Plugin.Data;

namespace Nethermind.Merge.Plugin.Handlers;

/// <summary>Inclusion inputs of payloads without a verdict, and the verdicts of checked payloads, kept while each is a
/// branch tip (bogota.md engine_newPayloadV6 point 4, engine_forkchoiceUpdatedV5 point 2).</summary>
internal sealed class InclusionInputRetention(IBlockFinder blockFinder)
{
    private readonly Lock _lock = new();

    private readonly Dictionary<ValueHash256, Inputs> _tips = [];

    private readonly Dictionary<ValueHash256, Verdict> _verdicts = [];

    private readonly ClockCache<ValueHash256, bool> _recentVerdicts = new(1024);

    private readonly Dictionary<ValueHash256, Generation> _generations = [];

    private readonly ClockCache<ValueHash256, ulong> _submittedNumbers = new(1024);

    private readonly LruKeyCache<ValueHash256> _parents = new(1024, nameof(_parents));

    private long _submissions;

    public long BeginSubmission(Hash256 blockHash)
    {
        lock (_lock)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(_generations, blockHash.ValueHash256, out _).InFlight++;
            return ++_submissions;
        }
    }

    public void EndSubmission(Hash256 blockHash)
    {
        lock (_lock)
        {
            ref Generation generation = ref CollectionsMarshal.GetValueRefOrNullRef(_generations, blockHash.ValueHash256);
            if (!Unsafe.IsNullRef(ref generation) && --generation.InFlight == 0)
                _generations.Remove(blockHash);
        }
    }

    public void Retain(long submission, ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] omissionClaims)
    {
        lock (_lock)
        {
            if (!Supersedes(submission, executionPayload.BlockHash)) return;

            _verdicts.Remove(executionPayload.BlockHash);
            _recentVerdicts.Delete(executionPayload.BlockHash);
            if (!_parents.Get(executionPayload.BlockHash))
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
    public void Decide(long submission, ExecutionPayload executionPayload, bool satisfied)
    {
        lock (_lock)
        {
            if (!Supersedes(submission, executionPayload.BlockHash)) return;

            _tips.Remove(executionPayload.BlockHash);
            KeepVerdict(executionPayload, satisfied);
        }
    }
    public void Decide(Inputs inputs, bool satisfied)
    {
        lock (_lock)
        {
            ValueHash256 blockHash = inputs.ExecutionPayload.BlockHash;
            if (!_tips.TryGetValue(blockHash, out Inputs? retained) || !ReferenceEquals(retained, inputs)) return;

            _tips.Remove(blockHash);
            KeepVerdict(inputs.ExecutionPayload, satisfied);
        }
    }
    public void Submitted(ExecutionPayload executionPayload)
    {
        lock (_lock)
        {
            _submittedNumbers.Set(executionPayload.BlockHash, executionPayload.BlockNumber);
            _parents.Set(executionPayload.ParentHash);
            _tips.Remove(executionPayload.ParentHash);
            _verdicts.Remove(executionPayload.ParentHash);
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

            foreach (KeyValuePair<ValueHash256, Verdict> verdict in _verdicts)
            {
                if (verdict.Value.BlockNumber <= finalizedNumber && verdict.Key != finalizedBlockHash.ValueHash256)
                    (passed ??= []).Add(verdict.Key);
            }

            if (passed is null) return;
            foreach (ValueHash256 blockHash in passed)
            {
                _tips.Remove(blockHash);
                _verdicts.Remove(blockHash);
            }
        }
    }

    public (bool? Verdict, Inputs? Retained) Lookup(Hash256 blockHash)
    {
        lock (_lock)
        {
            if (_verdicts.TryGetValue(blockHash, out Verdict verdict)) return (verdict.Satisfied, null);
            if (_recentVerdicts.TryGet(blockHash, out bool recent)) return (recent, null);
            return (null, _tips.TryGetValue(blockHash, out Inputs? retained) ? retained : null);
        }
    }

    public bool TryGet(Hash256 blockHash, [NotNullWhen(true)] out Inputs? inputs)
    {
        lock (_lock) return _tips.TryGetValue(blockHash, out inputs);
    }

    public bool TryGetVerdict(Hash256 blockHash, out bool satisfied)
    {
        lock (_lock)
        {
            bool found = _verdicts.TryGetValue(blockHash, out Verdict verdict);
            satisfied = verdict.Satisfied;
            return found;
        }
    }

    public bool TryGetRecentVerdict(Hash256 blockHash, out bool satisfied)
    {
        lock (_lock) return _recentVerdicts.TryGet(blockHash, out satisfied);
    }

    private void KeepVerdict(ExecutionPayload executionPayload, bool satisfied)
    {
        _recentVerdicts.Set(executionPayload.BlockHash, satisfied);
        if (!_parents.Get(executionPayload.BlockHash))
            _verdicts[executionPayload.BlockHash] = new Verdict(executionPayload.BlockNumber, satisfied);
    }

    private bool Supersedes(long submission, Hash256 blockHash)
    {
        ref Generation generation = ref CollectionsMarshal.GetValueRefOrNullRef(_generations, blockHash.ValueHash256);
        if (Unsafe.IsNullRef(ref generation)) return true;
        if (generation.Latest > submission) return false;

        generation.Latest = submission;
        return true;
    }

    private readonly record struct Verdict(ulong BlockNumber, bool Satisfied);

    private struct Generation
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
