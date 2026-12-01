// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

    private readonly ClockCache<ValueHash256, long> _latestSubmissions = new(1024);

    private readonly ClockCache<ValueHash256, ulong> _submittedNumbers = new(1024);

    private readonly LruKeyCache<ValueHash256> _parents = new(1024, nameof(_parents));

    private long _submissions;

    public long BeginSubmission() => Interlocked.Increment(ref _submissions);

    public void Retain(long submission, ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] omissionClaims)
    {
        lock (_lock)
        {
            if (Supersedes(submission, executionPayload.BlockHash) && !_parents.Get(executionPayload.BlockHash))
                _tips[executionPayload.BlockHash] = new Inputs(submission, executionPayload, inclusionLists, omissionClaims);
        }
    }
    public void Release(long submission, Hash256 blockHash)
    {
        lock (_lock)
        {
            if (Supersedes(submission, blockHash)) _tips.Remove(blockHash);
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
        if (_latestSubmissions.TryGet(blockHash, out long latest) && latest > submission) return false;

        _latestSubmissions.Set(blockHash, submission);
        return true;
    }

    public sealed class Inputs(long submission, ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] omissionClaims)
    {
        public long Submission { get; } = submission;
        public ExecutionPayload ExecutionPayload { get; } = executionPayload;
        public byte[][][] InclusionLists { get; } = inclusionLists;
        public OmissionClaim[] OmissionClaims { get; } = omissionClaims;
    }
}
