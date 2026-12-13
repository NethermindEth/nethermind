// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the compiled discv4 layout check and the ENR size limit on the vectors in Vectors.txt and
// exits with 1 on any difference.
//
// `dotnet run Vectors.cs -- --write` builds the vectors instead, from a Ping that Nethermind's
// PingMsgSerializer signs and from records written byte by byte, and writes Vectors.txt and the
// #guard lines of Vectors.lean. The expected results are the ones the vectors were built to have.
// Run from this directory: dotnet run Vectors.cs
#:project ../../../../src/Nethermind/Nethermind.Network.Discovery/Nethermind.Network.Discovery.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using System.Net;
using System.Reflection;
using System.Text;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Network;
using Nethermind.Network.Discovery;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Network.Discovery.Discv4.Serializers;
using Nethermind.Network.Enr;
using Nethermind.Serialization.FluentRlp;

PrivateKey key = new("49a7b37aa6f6645917e7b807e9d1c00d4fa71f18343b0d4122a4d2df64dd6fee");
Ecdsa ecdsa = new();
LayoutProbe probe = new(ecdsa, key);
NodeRecordSigner signer = new(ecdsa, key);
int maxPacketSize = (int)typeof(DiscoveryConnectionsPool)
    .GetField("MaxPacketSize", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

if (args is ["--write"])
{
    Write();
    return 0;
}

int checkedCount = 0;
int mismatches = 0;
foreach (string line in File.ReadLines("Vectors.txt"))
{
    string[] f = line.Split(' ');
    byte[] input = f[2] == "-" ? [] : Convert.FromHexString(f[2]);
    string actual = f[0] switch
    {
        "layout" => Layout(input) ? "1" : "0",
        "record" => Record(input) ? "1" : "0",
        _ => "",
    };
    if (actual == "") continue;
    checkedCount++;
    if (actual != f[3])
    {
        mismatches++;
        Console.Error.WriteLine($"Nethermind disagrees on {f[0]} {f[1]}: {actual}, expected {f[3]}");
    }
}

Console.Error.WriteLine($"{checkedCount - mismatches} of {checkedCount} vectors agree");
return mismatches == 0 && checkedCount > 0 ? 0 : 1;

// The datagram size check of DiscoveryConnectionsPool, then PrepareForDeserialization.
bool Layout(byte[] packet)
{
    if (packet.Length is 0 || packet.Length > maxPacketSize) return false;
    try
    {
        probe.Prepare(packet);
        return true;
    }
    catch (NetworkingException)
    {
        return false;
    }
}

// Whether the record passes NodeRecordSigner's size limit. Any other rejection is not one these
// vectors were built for, so it propagates and fails the run.
bool Record(byte[] record)
{
    RlpReader reader = new(record);
    try
    {
        signer.Deserialize(ref reader);
        return true;
    }
    catch (RlpReaderException e) when (e.Message.Contains("bigger than 300 bytes", StringComparison.Ordinal))
    {
        return false;
    }
}

void Write()
{
    List<string> lines = [];
    PingMsgSerializer serializer = new(ecdsa, new SameKey(key), new NodeIdResolver(ecdsa));
    IPEndPoint address = new(IPAddress.Parse("192.168.1.2"), 30303);
    PingMsg ping = new(key.PublicKey, 1_000_000_000_000, address, address, new byte[32]) { FarAddress = address };
    byte[] packet = new byte[serializer.GetLength(ping)];
    serializer.Serialize(packet, ping);

    lines.Add($"layout ping {Hex(packet)} 1");
    lines.Add($"layout hash_changed {Hex(Flip(packet, 0))} 0");
    lines.Add($"layout body_changed {Hex(Flip(packet, packet.Length - 1))} 0");
    lines.Add($"layout type_only {Hex(Rehash(new byte[98]))} 1");
    lines.Add($"layout no_type {Hex(Rehash(new byte[97]))} 0");
    lines.Add($"layout hash_only {Hex(new byte[32])} 0");
    lines.Add($"layout empty - 0");
    lines.Add($"layout at_limit {Hex(Rehash(new byte[1280]))} 1");
    lines.Add($"layout over_limit {Hex(Rehash(new byte[1281]))} 0");

    lines.Add($"record at_limit {Hex(BuildRecord(219))} 1");
    lines.Add($"record over_limit {Hex(BuildRecord(220))} 0");
    File.WriteAllLines("Vectors.txt", lines);
    WriteLean(lines);
}

// The packet with its first 32 bytes set to the Keccak-256 hash of the rest.
static byte[] Rehash(byte[] packet)
{
    ValueKeccak.Compute(packet.AsSpan(32)).Bytes.CopyTo(packet);
    return packet;
}

// `[signature, 1, "id", "v4", "zz", value]` with a value of `valueLength` bytes: 300 bytes for 219.
static byte[] BuildRecord(int valueLength)
{
    List<byte> payload = [0xb8, 0x40, .. new byte[64], 0x01, 0x82, (byte)'i', (byte)'d', 0x82, (byte)'v', (byte)'4',
        0x82, (byte)'z', (byte)'z', 0xb8, (byte)valueLength, .. Enumerable.Repeat((byte)0x61, valueLength)];
    return [0xf9, (byte)(payload.Count >> 8), (byte)payload.Count, .. payload];
}

void WriteLean(List<string> lines)
{
    string lean = File.ReadAllText("Vectors.lean");
    const string begin = "-- Vectors from Vectors.txt.\n";
    const string end = "\n-- Negative controls";
    StringBuilder guards = new();
    foreach (string line in lines)
    {
        string[] f = line.Split(' ');
        string input = f[2] == "-" ? "" : f[2];
        bool accepted = f[3] == "1";
        switch (f[0])
        {
            case "layout":
                guards.Append($"#guard acceptsLayout (bytes \"{input}\").data.toList == {(accepted ? "true" : "false")} -- {f[1]}\n");
                // EthLib rejects what the layout check rejects; it decodes the signed Ping.
                if (!accepted) guards.Append($"#guard specRejects \"{input}\" -- {f[1]}\n");
                if (f[1] == "ping") guards.Append($"#guard specDecodes \"{input}\" -- {f[1]}\n");
                break;
            case "record":
                guards.Append($"#guard recordTooLarge (bytes \"{input}\") == {(accepted ? "false" : "true")} -- {f[1]}\n");
                guards.Append($"#guard {(accepted ? "specDecodesRecord" : "specRecordTooLarge")} \"{input}\" -- {f[1]}\n");
                break;
        }
    }

    int start = lean.IndexOf(begin, StringComparison.Ordinal) + begin.Length;
    int stop = lean.IndexOf(end, start, StringComparison.Ordinal);
    File.WriteAllText("Vectors.lean", lean[..start] + guards + lean[stop..]);
}

static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

static byte[] Flip(byte[] bytes, int index)
{
    byte[] copy = [.. bytes];
    copy[index] ^= 0x01;
    return copy;
}

// PrepareForDeserialization, with a resolver that recovers no key, so only the layout is checked.
sealed class LayoutProbe(IEcdsa ecdsa, PrivateKey key)
    : DiscoveryMsgSerializerBase(ecdsa, new SameKey(key), new FixedNodeId(key.PublicKey))
{
    public void Prepare(byte[] packet) => PrepareForDeserialization(packet, out _);
}

sealed class FixedNodeId(PublicKey key) : INodeIdResolver
{
    public PublicKey GetNodeId(ReadOnlySpan<byte> signature, int recoveryId, ReadOnlySpan<byte> typeAndData) => key;
}

sealed class SameKey(PrivateKey key) : IPrivateKeyGenerator
{
    public PrivateKey Generate() => key;
}
