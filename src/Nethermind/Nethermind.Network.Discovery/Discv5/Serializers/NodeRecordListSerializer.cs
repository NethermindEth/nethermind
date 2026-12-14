// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Crypto;
using Nethermind.Network.Enr;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal static class NodeRecordListSerializer
{
    private const int MaxNodeRecordsPerMessage = 16;
    private static readonly NodeRecordSigner Signer = new(new Ecdsa());

    public static int GetLength(IReadOnlyList<NodeRecord> records) => Rlp.LengthOfSequence(GetContentLength(records));

    private static int GetContentLength(IReadOnlyList<NodeRecord> records)
    {
        int contentLength = 0;
        for (int i = 0; i < records.Count; i++)
        {
            contentLength += records[i].GetRlpLengthWithSignature();
        }

        return contentLength;
    }

    public static void Encode(ref RlpWriter writer, IReadOnlyList<NodeRecord> records)
    {
        RlpSequence sequence = writer.StartSequence(GetContentLength(records));
        for (int i = 0; i < records.Count; i++)
        {
            records[i].Encode(ref writer);
        }

        writer.EndSequence(sequence);
    }

    public static NodeRecord[] Decode(ref RlpReader reader)
    {
        RlpReader ctx = reader.EnterSequence(out int itemLength);
        int count = ctx.CountItems();
        if (count > MaxNodeRecordsPerMessage)
        {
            throw new RlpReaderException($"discv5 node record count {count} exceeds {MaxNodeRecordsPerMessage}.");
        }

        NodeRecord[] records = new NodeRecord[count];
        int recordCount = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> record = ctx.ReadEncodedItem();
            if (TryDecodeNodeRecord(record, out NodeRecord? nodeRecord))
            {
                records[recordCount++] = nodeRecord;
            }
        }

        reader.ExitSequence(ctx, itemLength);
        if (recordCount != count)
        {
            Array.Resize(ref records, recordCount);
        }

        return records;
    }

    private static bool TryDecodeNodeRecord(ReadOnlySpan<byte> record, [NotNullWhen(true)] out NodeRecord? nodeRecord)
    {
        if (record.IsEmpty || record[0] < 0xc0 || record.Length > 300)
        {
            nodeRecord = null;
            return false;
        }

        try
        {
            RlpReader reader = new(record);
            if (!Signer.TryDeserialize(ref reader, out nodeRecord) || reader.HasNext || !Signer.Verify(nodeRecord))
            {
                nodeRecord = null;
                return false;
            }
            return true;
        }
        catch (Exception e) when (IsMalformedNodeRecordException(e))
        {
            nodeRecord = null;
            return false;
        }
    }

    private static bool IsMalformedNodeRecordException(Exception exception)
        => exception is RlpReaderException or ArgumentException or InvalidOperationException or FormatException;
}
