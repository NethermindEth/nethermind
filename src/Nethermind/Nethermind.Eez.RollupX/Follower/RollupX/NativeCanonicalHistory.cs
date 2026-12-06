// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class NativeCanonicalHistory(NativeL1Rpc source, EezChainRules rules) : IEezL1History, IDisposable
{
    private const int ReadConcurrency = 8;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _preparing = new(1, 1);
    private NativeL1HeaderChain? _ready;
    private long _generation;

    internal Task<NativeL1Header> ReadCanonical(ulong number, CancellationToken token) => source.Read(number, token);

    internal NativeL1HeaderChain? TryRead()
    {
        lock (_gate) return _ready;
    }

    internal NativeL1HeaderChain Read()
    {
        lock (_gate)
            return _ready ?? throw new L1SourceIncompleteException(0, "Canonical native L1 history is not ready.");
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _ready = null;
        }
    }

    internal async Task<NativeL1HeaderChain> Prepare(ulong firstNumber, L1Anchor through, CancellationToken token)
    {
        ulong bootstrap = rules.Schedule!.L1Reference.Number;
        if (firstNumber < bootstrap || firstNumber > through.Number || through.Number == ulong.MaxValue ||
            through.Number - firstNumber >= NativeL1HeaderChain.MaxHeaders)
            throw new L1SourceIncompleteException(firstNumber, "Canonical native L1 history exceeds the supported range.");
        await _preparing.WaitAsync(token);
        try
        {
            return await PrepareCore(firstNumber, through, token);
        }
        catch (EezSettlementException exception)
        {
            Invalidate();
            throw new L1SourceIncompleteException(firstNumber, $"L1 returned contradictory canonical history: {exception.Message}");
        }
        finally
        {
            _preparing.Release();
        }
    }

    /// <summary>Prepares the canonical history from <paramref name="firstNumber"/> through the canonical L1 block <paramref name="lastNumber"/>.</summary>
    internal async Task<NativeL1HeaderChain> PrepareCanonical(ulong firstNumber, ulong lastNumber, CancellationToken token) =>
        await Prepare(firstNumber, Anchor(await source.Read(lastNumber, token)), token);

    internal static L1Anchor Anchor(NativeL1Header header) =>
        new(header.Number, new Hash256(header.Hash), header.Timestamp, new Hash256(header.PrevRandao)) { ParentHash = new Hash256(header.ParentHash) };

    public void Dispose() => _preparing.Dispose();

    private async Task<NativeL1HeaderChain> PrepareCore(ulong firstNumber, L1Anchor through, CancellationToken token)
    {
        NativeL1HeaderChain? previous;
        long generation;
        lock (_gate) (previous, generation) = (_ready, _generation);
        RollupXL1Reference reference = rules.Schedule!.L1Reference;
        if (source.Rules.Specs.ChainId != reference.ChainId)
            throw NativeL1Header.Invalid("configured L1 differs from the canonical source");
        if (reference.ChainId == BlockchainIds.Chiado)
        {
            source.Rules.ValidateBootstrap(reference);
            NativeL1Header bootstrap = await source.Read(reference.Number, token);
            if (bootstrap.Hash != reference.Hash.ValueHash256 || bootstrap.Timestamp != reference.Timestamp ||
                bootstrap.PrevRandao != reference.PrevRandao.ValueHash256)
                throw NativeL1Header.Invalid("canonical L1 differs from the configured post-merge bootstrap");
        }
        else
        {
            NativeL1Header genesis = await source.Read(0, token);
            if (genesis.Hash != source.Rules.GenesisHash)
                throw NativeL1Header.Invalid("configured L1 differs from the canonical source");
        }
        NativeL1Header first = await source.Read(firstNumber, token);
        NativeL1HeaderChain prepared = new();
        if (previous is not null && previous.FirstNumber <= firstNumber && previous.Endpoint.Number >= firstNumber &&
            previous.At(firstNumber).Hash == first.Hash)
        {
            ulong last = Math.Min(previous.Endpoint.Number, through.Number);
            NativeL1Header boundary = await source.Read(last, token);
            if (boundary.Hash == previous.At(last).Hash)
            {
                ulong keepFrom = through.Number - previous.FirstNumber < NativeL1HeaderChain.MaxHeaders ? previous.FirstNumber : firstNumber;
                prepared = previous.Range(keepFrom, last);
            }
        }
        if (prepared.Count == 0) prepared.AppendChecked([first]);
        await AppendThrough(prepared, through.Number, token);
        if (prepared.Endpoint.Number != through.Number || prepared.Endpoint.Hash != through.Hash.ValueHash256 ||
            prepared.Endpoint.Timestamp != through.Timestamp || prepared.Endpoint.PrevRandao != through.MixHash.ValueHash256)
            throw NativeL1Header.Invalid("canonical history differs from the settlement anchor");
        NativeL1Header canonical = await source.Read(through.Number, token);
        if (canonical.Hash != prepared.Endpoint.Hash)
        {
            Invalidate();
            throw new L1SourceIncompleteException(through.Number, "L1 reorganized during native history preparation.");
        }
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_generation != generation)
                throw new L1SourceIncompleteException(through.Number, "Canonical native L1 history was invalidated during preparation.");
            bool contained = previous is not null && previous.FirstNumber <= prepared.FirstNumber &&
                previous.Endpoint.Number >= prepared.Endpoint.Number && previous.At(prepared.Endpoint.Number).Hash == prepared.Endpoint.Hash;
            _ready = contained ? previous : prepared;
        }
        return prepared;
    }

    private async Task AppendThrough(NativeL1HeaderChain prepared, ulong lastNumber, CancellationToken token)
    {
        for (ulong next = prepared.Endpoint.Number + 1; next <= lastNumber;)
        {
            int count = checked((int)Math.Min((ulong)ReadConcurrency, lastNumber - next + 1));
            Task<NativeL1Header>[] reads = new Task<NativeL1Header>[count];
            for (int index = 0; index < count; index++) reads[index] = source.Read(next + (ulong)index, token);
            NativeL1Header[] headers = await Task.WhenAll(reads);
            prepared.AppendChecked(headers);
            next += (ulong)count;
        }
    }
}
