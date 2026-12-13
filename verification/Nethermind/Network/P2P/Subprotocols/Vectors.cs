// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the compiled eth and snap serializers on the vectors in Vectors.txt and exits with 1 when
// one reads or rejects a vector otherwise than its Nethermind column says, or rejects it with an
// exception other than RlpReaderException.
// Run from this directory: dotnet run Vectors.cs
#:project ../../../../../src/Nethermind/Nethermind.Network/Nethermind.Network.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using Nethermind.Network;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V71.Messages;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Serialization.FluentRlp;
using Eth66 = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;

int checkedCount = 0;
int mismatches = 0;

foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] fields = line.Split(' ');
    byte[] data = Convert.FromHexString(fields[2]);
    string actual = fields[1] switch
    {
        "status68" => Reencode(new StatusMessageSerializer(), data),
        "status69" => Reencode(new StatusMessageSerializer69(), data),
        "blockRangeUpdate" => Reencode(new BlockRangeUpdateMessageSerializer(), data),
        "newBlockHashes" => Reencode(new NewBlockHashesMessageSerializer(), data),
        "getBlockBodies" => Reencode(new Eth66.GetBlockBodiesMessageSerializer(), data),
        "getPooledTransactions" => Reencode(new Eth66.GetPooledTransactionsMessageSerializer(), data),
        "getReceipts" => Reencode(new Eth66.GetReceiptsMessageSerializer(), data),
        "getBlockAccessLists" => Reencode(new GetBlockAccessListsMessageSerializer(), data),
        "getAccountRange" => Reencode(new GetAccountRangeMessageSerializer(), data),
        string kind => throw new InvalidOperationException($"Unknown kind {kind}"),
    };
    checkedCount++;
    if (actual != fields[3])
    {
        mismatches++;
        Console.Error.WriteLine($"Nethermind disagrees on {fields[0]}: {actual}");
    }
}

Console.WriteLine($"{checkedCount} vectors, {mismatches} mismatches");
return mismatches == 0 ? 0 : 1;

// The bytes Nethermind writes back for the message it reads from data, or "-" if it rejects them.
static string Reencode<T>(IMessageSerializer<T> serializer, byte[] data) where T : Nethermind.Network.MessageBase
{
    T message;
    try
    {
        message = serializer.Deserialize(data);
    }
    catch (RlpReaderException)
    {
        return "-";
    }
    catch (Exception e)
    {
        return $"threw {e.GetType().Name}";
    }

    byte[] written = new byte[serializer.GetLength(message)];
    int length = serializer.Serialize(written, message);
    (message as IDisposable)?.Dispose();
    return length == written.Length ? Convert.ToHexStringLower(written) : $"wrote {length} of {written.Length}";
}
