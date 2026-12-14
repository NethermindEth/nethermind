// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal sealed class NativeL1Header
{
    internal const int MaxBytes = 2048;
    private readonly byte[] _encoded;
    internal ulong Number { get; }
    internal ulong Timestamp { get; }
    internal ValueHash256 ParentHash { get; }
    internal ValueHash256 Hash { get; }
    internal ValueHash256 PrevRandao { get; }
    internal ReadOnlyMemory<byte> Encoded => _encoded;

    private NativeL1Header(byte[] encoded, ulong number, ulong timestamp, in ValueHash256 parent, in ValueHash256 prevRandao)
    {
        _encoded = encoded;
        Number = number;
        Timestamp = timestamp;
        ParentHash = parent;
        PrevRandao = prevRandao;
        Hash = ValueKeccak.Compute(encoded);
    }

    internal static NativeL1Header Decode(ReadOnlySpan<byte> input, in NativeL1HeaderRules rules)
    {
        if (input.IsEmpty || input.Length > MaxBytes) throw Invalid("header byte limit");
        byte[] encoded = input.ToArray();
        try
        {
            RlpReader outer = new(encoded);
            RlpReader reader = outer.EnterSequence(out int length);
            if (length != encoded.Length) throw Invalid("trailing or truncated header");
            int fields = reader.CountItems(22);
            if (fields is not (15 or 16 or 17 or 20 or 21)) throw Invalid("unsupported header layout");
            ulong number = 0, timestamp = 0;
            ValueHash256 parent = default, randao = default;
            for (int index = 0; index < fields; index++)
            {
                ReadOnlySpan<byte> value = reader.DecodeByteArraySpan();
                switch (index)
                {
                    case 0: RequireWidth(value, Hash256.Size); parent = new ValueHash256(value); break;
                    case 2: RequireWidth(value, Address.Size); break;
                    case 6: RequireWidth(value, Bloom.ByteLength); break;
                    case 7: RequireInteger(value, 32); break;
                    case 8: number = ReadUInt64(value); break;
                    case 11: timestamp = ReadUInt64(value); break;
                    case 9 or 10 or 15 or 17 or 18: _ = ReadUInt64(value); break;
                    case 12: if (value.Length > 32) throw Invalid("extra data exceeds 32 bytes"); break;
                    case 13: RequireWidth(value, Hash256.Size); randao = new ValueHash256(value); break;
                    case 14: RequireWidth(value, sizeof(ulong)); break;
                    default: RequireWidth(value, Hash256.Size); break;
                }
            }
            outer.ExitSequence(in reader, length);
            outer.CheckEnd();
            if (!rules.Matches(number, timestamp, fields)) throw Invalid("configured fork layout mismatch");
            return new NativeL1Header(encoded, number, timestamp, in parent, in randao);
        }
        catch (Exception exception) when (exception is RlpReaderException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            throw Invalid("invalid header RLP");
        }
    }

    private static ulong ReadUInt64(ReadOnlySpan<byte> value)
    {
        RequireInteger(value, sizeof(ulong));
        ulong result = 0;
        foreach (byte digit in value) result = (result << 8) | digit;
        return result;
    }

    private static void RequireInteger(ReadOnlySpan<byte> value, int width)
    {
        if (value.Length > width || !value.IsEmpty && value[0] == 0) throw Invalid("noncanonical header integer");
    }

    private static void RequireWidth(ReadOnlySpan<byte> value, int width)
    {
        if (value.Length != width) throw Invalid("invalid header field width");
    }

    internal static EezSettlementException Invalid(string reason) =>
        new(EezSettlementFailure.InvalidDaPayload, $"Invalid native L1 evidence: {reason}.");
}

internal readonly record struct NativeL1HeaderRules(ulong? LondonBlock, ulong? ShanghaiTime, ulong? CancunTime, ulong? PragueTime, ulong? UnsupportedTime)
{
    internal bool Matches(ulong number, ulong timestamp, int fields) =>
        !(UnsupportedTime is { } unsupported && timestamp >= unsupported) &&
        (LondonBlock is { } london && number >= london) == (fields >= 16) &&
        (ShanghaiTime is { } shanghai && timestamp >= shanghai) == (fields >= 17) &&
        (CancunTime is { } cancun && timestamp >= cancun) == (fields >= 20) &&
        (PragueTime is { } prague && timestamp >= prague) == (fields == 21);
}

internal sealed class NativeL1HeaderChain
{
    internal const int MaxHeaders = 131_072;
    private readonly List<NativeL1Header> _headers;
    private readonly int _limit;
    internal int Count => _headers.Count;
    internal ulong FirstNumber => Count != 0 ? _headers[0].Number : throw NativeL1Header.Invalid("missing headers");
    internal NativeL1Header Endpoint => Count != 0 ? _headers[^1] : throw NativeL1Header.Invalid("missing headers");

    internal NativeL1HeaderChain(int limit = MaxHeaders)
    {
        if (limit is < 1 or > MaxHeaders) throw new ArgumentOutOfRangeException(nameof(limit));
        _headers = [];
        _limit = limit;
    }

    private NativeL1HeaderChain(List<NativeL1Header> headers, int limit) => (_headers, _limit) = (headers, limit);

    internal void Append(IReadOnlyList<ReadOnlyMemory<byte>> segment, in NativeL1HeaderRules rules)
    {
        if (segment.Count > _limit - Count) throw NativeL1Header.Invalid("header count limit");
        using ArrayPoolListRef<NativeL1Header> checkedHeaders = new(segment.Count);
        NativeL1Header? previous = Count == 0 ? null : _headers[^1];
        for (int index = 0; index < segment.Count; index++)
        {
            NativeL1Header header = NativeL1Header.Decode(segment[index].Span, in rules);
            EnsureNext(previous, header);
            checkedHeaders.Add(header);
            previous = header;
        }
        _headers.AddRange(checkedHeaders.AsSpan());
    }

    internal void AppendChecked(ReadOnlySpan<NativeL1Header> segment)
    {
        if (segment.Length > _limit - Count) throw NativeL1Header.Invalid("header count limit");
        NativeL1Header? previous = Count == 0 ? null : _headers[^1];
        foreach (NativeL1Header header in segment)
        {
            EnsureNext(previous, header);
            previous = header;
        }
        _headers.AddRange(segment);
    }

    internal void AppendRange(NativeL1HeaderChain source, ulong firstNumber, ulong lastNumber)
    {
        (int offset, int count) = source.Bounds(firstNumber, lastNumber);
        AppendChecked(CollectionsMarshal.AsSpan(source._headers).Slice(offset, count));
    }

    internal NativeL1HeaderChain Range(ulong firstNumber, ulong lastNumber)
    {
        (int offset, int count) = Bounds(firstNumber, lastNumber);
        return new NativeL1HeaderChain(_headers.GetRange(offset, count), _limit);
    }

    private (int Offset, int Count) Bounds(ulong firstNumber, ulong lastNumber)
    {
        _ = At(firstNumber);
        _ = At(lastNumber);
        if (lastNumber < firstNumber) throw NativeL1Header.Invalid("reversed history range");
        return (checked((int)(firstNumber - FirstNumber)), checked((int)(lastNumber - firstNumber + 1)));
    }

    private static void EnsureNext(NativeL1Header? previous, NativeL1Header header)
    {
        if (previous is not null && (previous.Number == ulong.MaxValue || header.Number != previous.Number + 1 ||
            header.ParentHash != previous.Hash || header.Timestamp <= previous.Timestamp)) throw NativeL1Header.Invalid("nonconsecutive ancestry");
    }

    internal NativeL1Header At(ulong number)
    {
        if (Count == 0 || number < _headers[0].Number || number - _headers[0].Number >= (ulong)Count)
            throw NativeL1Header.Invalid("header outside supplied evidence");
        return _headers[(int)(number - _headers[0].Number)];
    }

    internal NativeL1Header Select(ulong cutoff)
    {
        int low = 0, high = Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_headers[middle].Timestamp <= cutoff) low = middle + 1;
            else high = middle;
        }
        return low == 0 ? throw NativeL1Header.Invalid("missing source at cutoff") : _headers[low - 1];
    }

    internal NativeL1HeaderChain Prefix(int count) => count < 0 || count > Count
        ? throw NativeL1Header.Invalid("checkpoint exceeds retained evidence")
        : new NativeL1HeaderChain(_headers.GetRange(0, count), _limit);

    internal void VerifyAnchor(in NativeEvidenceAnchor anchor)
    {
        NativeL1Header end = Endpoint;
        if (anchor.Number == ulong.MaxValue || anchor.Hash == default || anchor.Number != end.Number || anchor.Hash != end.Hash ||
            (anchor.TargetTimestamp is { } target ? target <= end.Timestamp : anchor.Number == 0))
            throw NativeL1Header.Invalid("evidence does not end at exact anchor");
    }

    internal void VerifyOrigin(ulong number, in ValueHash256 selected, in NativeEvidenceAnchor anchor)
    {
        VerifyAnchor(in anchor);
        if (At(number).Hash != selected) throw NativeL1Header.Invalid("evidence contradicts recorded origin");
    }
}

internal readonly record struct NativeEvidenceAnchor(ulong Number, ValueHash256 Hash, ulong? TargetTimestamp)
{
    internal ulong Selector => TargetTimestamp is null ? Number : ulong.MaxValue;
}
