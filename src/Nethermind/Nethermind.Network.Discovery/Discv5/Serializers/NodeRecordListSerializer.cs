// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Crypto;
using Nethermind.Network.Enr;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal static class NodeRecordListSerializer
{
    private const int MaxNodeRecordsPerMessage = 16;

    public static int GetLength(IReadOnlyList<NodeRecord> records)
    {
        int contentLength = 0;
        for (int i = 0; i < records.Count; i++)
        {
            contentLength += records[i].GetRlpLengthWithSignature();
        }

        return Rlp.LengthOfSequence(contentLength);
    }

    public static void Encode<TWriter>(ref TWriter writer, IReadOnlyList<NodeRecord> records)
        where TWriter : struct, IRlpWriteBackend, allows ref struct
    {
        int contentLength = 0;
        for (int i = 0; i < records.Count; i++)
        {
            contentLength += records[i].GetRlpLengthWithSignature();
        }

        writer.StartSequence(contentLength);
        for (int i = 0; i < records.Count; i++)
        {
            records[i].Encode(ref writer);
        }
    }

    public static NodeRecord[] Decode(ref RlpReader ctx, IEcdsa ecdsa)
    {
        int checkPosition = ctx.ReadSequenceLength() + ctx.Position;
        int count = ctx.PeekNumberOfItemsRemaining(checkPosition);
        if (count > MaxNodeRecordsPerMessage)
        {
            throw new RlpException($"discv5 node record count {count} exceeds {MaxNodeRecordsPerMessage}.");
        }

        NodeRecord[] records = new NodeRecord[count];
        int recordCount = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> record = ctx.PeekNextItem();
            ctx.SkipItem();
            if (TryDecodeNodeRecord(record, ecdsa, out NodeRecord? nodeRecord))
            {
                records[recordCount++] = nodeRecord;
            }
        }

        ctx.Check(checkPosition);
        if (recordCount != count)
        {
            Array.Resize(ref records, recordCount);
        }

        return records;
    }

    private static bool TryDecodeNodeRecord(ReadOnlySpan<byte> record, IEcdsa ecdsa, [NotNullWhen(true)] out NodeRecord? nodeRecord)
    {
        try
        {
            nodeRecord = NodeRecord.FromBytes(record, ecdsa);
            return true;
        }
        catch (Exception e) when (IsMalformedNodeRecordException(e))
        {
            nodeRecord = null;
            return false;
        }
    }

    private static bool IsMalformedNodeRecordException(Exception exception)
        => exception is RlpException or ArgumentException or InvalidOperationException or FormatException;
}
