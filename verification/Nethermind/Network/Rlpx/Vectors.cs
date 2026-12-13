// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Runs the compiled RLPx frame decoder, Snappy block check, frame padding and Snappy size limit on
// the vectors in Vectors.txt and exits with 1 on any difference.
//
// `dotnet run Vectors.cs -- --write` builds the vectors instead: it encrypts the frames with
// Nethermind's frame cipher and MAC, compresses the Snappy blocks with Snappier, and writes
// Vectors.txt and the #guard lines of Vectors.lean. The expected results are the ones the
// vectors were built to have, not the decoder's.
// Run from this directory: dotnet run Vectors.cs
#:project ../../../../src/Nethermind/Nethermind.Network/Nethermind.Network.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using System.Reflection;
using System.Text;
using DotNetty.Buffers;
using DotNetty.Codecs;
using DotNetty.Transport.Channels.Embedded;
using Nethermind.Core.Crypto;
using Nethermind.Network.Rlpx;

const int MaxFrameSize = 64;
byte[] aesSecret = Convert.FromHexString("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
byte[] macSecret = Convert.FromHexString("202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f");
byte[] macSeed = Encoding.ASCII.GetBytes("nethermind rlpx frame vectors");

Assembly network = typeof(Frame).Assembly;
IsValidFn isValid = network.GetType("Nethermind.Network.Rlpx.SnappyBlockValidator")!
    .GetMethod("IsValid", BindingFlags.Public | BindingFlags.Static)!.CreateDelegate<IsValidFn>();
Func<int, bool> isWithinSizeLimit = network.GetType("Nethermind.Network.Rlpx.SnappyDecoder")!
    .GetMethod("IsWithinSizeLimit", BindingFlags.Public | BindingFlags.Static)!.CreateDelegate<Func<int, bool>>();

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
    string actual;
    string expected;
    switch (f[0])
    {
        case "frame":
            // The decoder passes on a frame, rejects it, or waits for more bytes.
            // Whole, the decoder decrypts in place; in 16-byte chunks, it copies block by block.
            byte[] frameBytes = Convert.FromHexString(f[2]);
            string whole = DecodeFrame(frameBytes, frameBytes.Length);
            string chunked = DecodeFrame(frameBytes, Frame.BlockSize);
            actual = whole == chunked ? whole : $"{whole} whole, {chunked} in chunks";
            expected = f[3] switch
            {
                "short" => "none",
                _ when f[3].StartsWith("ok:") => f[3],
                _ => "reject",
            };
            break;
        case "snappy":
            actual = isValid(Convert.FromHexString(f[2] == "-" ? "" : f[2]), int.Parse(f[3])) ? "1" : "0";
            expected = f[4];
            break;
        case "padding":
            actual = Frame.CalculatePadding(int.Parse(f[1])).ToString();
            expected = f[2];
            break;
        case "limit":
            actual = isWithinSizeLimit(int.Parse(f[1])) ? "1" : "0";
            expected = f[2];
            break;
        default:
            continue;
    }

    checkedCount++;
    if (actual != expected)
    {
        mismatches++;
        Console.Error.WriteLine($"Nethermind disagrees on {f[0]} {f[1]}: {actual}, expected {expected}");
    }
}

Console.Error.WriteLine($"{checkedCount - mismatches} of {checkedCount} vectors agree");
return mismatches == 0 && checkedCount > 0 ? 0 : 1;

string DecodeFrame(byte[] frame, int chunkSize)
{
    EmbeddedChannel channel = new(new ZeroFrameDecoder(new FrameCipher(aesSecret), new FrameMacProcessor(Secrets()), MaxFrameSize));
    try
    {
        for (int i = 0; i < frame.Length; i += chunkSize)
            channel.WriteInbound(Unpooled.WrappedBuffer(frame[i..Math.Min(i + chunkSize, frame.Length)]));
    }
    catch (CorruptedFrameException)
    {
        return "reject";
    }

    IByteBuffer? output = channel.ReadInbound<IByteBuffer>();
    if (output is null) return "none";
    byte[] bytes = new byte[output.ReadableBytes];
    output.ReadBytes(bytes);
    output.Release();
    int size = bytes[0] << 16 | bytes[1] << 8 | bytes[2];
    return "ok:" + Convert.ToHexStringLower(bytes.AsSpan(Frame.HeaderSize, size));
}

EncryptionSecrets Secrets()
{
    KeccakHash egress = KeccakHash.Create();
    egress.Update(macSeed);
    KeccakHash ingress = KeccakHash.Create();
    ingress.Update(macSeed);
    return new EncryptionSecrets { AesSecret = aesSecret, MacSecret = macSecret, EgressMac = egress, IngressMac = ingress };
}

// The sending side, as ZeroFrameEncoder writes a frame, from a header that gives `size`.
byte[] EncodeFrame(int size, byte[] payload)
{
    FrameCipher cipher = new(aesSecret);
    FrameMacProcessor mac = new(Secrets());
    byte[] header = new byte[Frame.HeaderSize];
    header[0] = (byte)(size >> 16);
    header[1] = (byte)(size >> 8);
    header[2] = (byte)size;
    header[3] = 0xc2;
    header[4] = 0x80;
    header[5] = 0x80;
    List<byte> frame = [];
    byte[] block = new byte[Frame.BlockSize];
    byte[] tag = new byte[Frame.MacSize];
    cipher.Encrypt(header, block);
    frame.AddRange(block);
    mac.AddMac(block, tag, true);
    frame.AddRange(tag);
    byte[] padded = new byte[payload.Length + Frame.CalculatePadding(payload.Length)];
    payload.CopyTo(padded, 0);
    for (int i = 0; i < padded.Length; i += Frame.BlockSize)
    {
        cipher.Encrypt(padded.AsSpan(i, Frame.BlockSize), block);
        mac.UpdateEgressMac(block);
        frame.AddRange(block);
    }

    mac.CalculateMac(tag);
    frame.AddRange(tag);
    return [.. frame];
}

void Write()
{
    List<string> lines = [];
    byte[] text = Encoding.ASCII.GetBytes("rlpx frame data");
    byte[] block = Encoding.ASCII.GetBytes("thirty-two bytes of frame data!!");
    byte[] ok = EncodeFrame(text.Length, text);

    lines.Add($"frame padded {Hex(ok)} ok:{Hex(text)}");
    lines.Add($"frame whole_blocks {Hex(EncodeFrame(block.Length, block))} ok:{Hex(block)}");
    lines.Add($"frame at_cap {Hex(EncodeFrame(MaxFrameSize, new byte[MaxFrameSize]))} ok:{Hex(new byte[MaxFrameSize])}");
    lines.Add($"frame header_mac {Hex(Flip(ok, Frame.HeaderSize))} headerMac");
    lines.Add($"frame header_ciphertext {Hex(Flip(ok, 0))} headerMac");
    lines.Add($"frame frame_mac {Hex(Flip(ok, ok.Length - 1))} frameMac");
    lines.Add($"frame frame_ciphertext {Hex(Flip(ok, 2 * Frame.BlockSize))} frameMac");
    lines.Add($"frame truncated {Hex(ok[..^1])} short");
    lines.Add($"frame header_only {Hex(ok[..(2 * Frame.BlockSize)])} short");
    // EthLib reads these two; the decoder rejects them on their size.
    lines.Add($"frame empty {Hex(EncodeFrame(0, []))} empty");
    lines.Add($"frame over_cap {Hex(EncodeFrame(MaxFrameSize + 1, new byte[MaxFrameSize + 1]))} tooLarge");

    byte[] repeated = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("snappy block ", 12)));
    byte[] mixed = new byte[300];
    for (int i = 0; i < mixed.Length; i++) mixed[i] = (byte)(i * 7 % 251);
    byte[] zeros = new byte[100];
    byte[] compressed = Snappier.Snappy.CompressToArray(repeated);
    lines.Add($"snappy repeated {Hex(compressed)} {repeated.Length} 1");
    lines.Add($"snappy mixed {Hex(Snappier.Snappy.CompressToArray(mixed))} {mixed.Length} 1");
    lines.Add($"snappy zeros {Hex(Snappier.Snappy.CompressToArray(zeros))} {zeros.Length} 1");
    lines.Add($"snappy empty 00 0 1");
    // A long literal: tag 60 << 2 with one length byte, 70 bytes.
    lines.Add($"snappy long_literal 46f045{Hex(mixed[..70])} 70 1");
    // The same literal with its length in 2, 3 and 4 bytes (tags 61, 62 and 63 << 2).
    lines.Add($"snappy literal_length2 46f44500{Hex(mixed[..70])} 70 1");
    lines.Add($"snappy literal_length3 46f8450000{Hex(mixed[..70])} 70 1");
    lines.Add($"snappy literal_length4 46fc45000000{Hex(mixed[..70])} 70 1");
    // A 1-byte-offset copy whose tag carries the offset's high bits (tag 21: 256 + 4 = 260 back).
    lines.Add($"snappy copy1_high 8802f40301{Hex(mixed[..260])}2104 264 1");
    // Copies of each offset width over the 4 bytes "abcd": 1-byte (tag 01), 2-byte (tag 10), 4-byte (tag 11).
    lines.Add($"snappy copy1 080c61626364{"0104"} 8 1");
    lines.Add($"snappy copy2 080c61626364{"0e0400"} 8 1");
    lines.Add($"snappy copy4 080c61626364{"0f04000000"} 8 1");
    lines.Add($"snappy truncated {Hex(compressed[..^1])} {repeated.Length} 0");
    lines.Add($"snappy trailing {Hex(compressed)}00 {repeated.Length} 0");
    lines.Add($"snappy other_length {Hex(compressed)} {repeated.Length + 1} 0");
    lines.Add($"snappy short_output 0a0c61626364 10 0");
    lines.Add($"snappy literal_past_declared 030c61626364 3 0");
    lines.Add($"snappy literal_past_end 080c616263 8 0");
    lines.Add($"snappy copy_offset_zero 080c616263640100 8 0");
    lines.Add($"snappy copy_before_start 080c616263640105 8 0");
    lines.Add($"snappy copy1_high_before_start 080c616263642104 8 0");
    lines.Add($"snappy copy_past_declared 070c616263640104 7 0");
    lines.Add($"snappy copy_past_end 080c6162636401 8 0");
    lines.Add($"snappy no_preamble - 0 0");
    lines.Add($"snappy preamble_unfinished 80 0 0");
    lines.Add($"snappy preamble_fifth_high 8080808010 0 0");
    lines.Add($"snappy over_limit 81808008 16777217 0");
    lines.Add($"snappy at_limit_empty 80808008 16777216 0");

    foreach (int size in new[] { 0, 1, 15, 16, 17, 31, 32, 33, 12582912, 16777215, 2147483647 })
        lines.Add($"padding {size} {Frame.CalculatePadding(size)}");
    foreach (int length in new[] { int.MinValue, -1, 0, 1, 16777215, 16777216, 16777217, int.MaxValue })
        lines.Add($"limit {length} {(length <= 16777216 ? 1 : 0)}");

    File.WriteAllLines("Vectors.txt", lines);
    WriteLean(lines);
}

// The #guard lines of Vectors.lean: EthLib and the transcriptions on every vector.
void WriteLean(List<string> lines)
{
    string lean = File.ReadAllText("Vectors.lean");
    const string begin = "-- Vectors from Vectors.txt.\n";
    const string end = "\n-- Negative controls";
    StringBuilder guards = new();
    foreach (string line in lines)
    {
        string[] f = line.Split(' ');
        string comment = $" -- {f[1]}";
        switch (f[0])
        {
            case "frame":
                string input = f[2];
                // EthLib has no cap and no check for an empty frame: it reads these two.
                string spec = f[3] switch
                {
                    "empty" => "ok:0x",
                    "tooLarge" => "ok:0x" + Hex(new byte[MaxFrameSize + 1]),
                    _ => Lean(f[3]),
                };
                guards.Append($"#guard specFrame \"{input}\" == \"{spec}\"{comment}\n");
                guards.Append($"#guard modelFrame \"{input}\" == \"{Lean(f[3])}\"{comment}\n");
                break;
            case "snappy":
                string block = f[2] == "-" ? "" : f[2];
                string valid = f[4] == "1" ? "true" : "false";
                guards.Append($"#guard specValid \"{block}\" {f[3]} == {valid}{comment}\n");
                guards.Append($"#guard isValid (bytes \"{block}\").toList {f[3]} == {valid}{comment}\n");
                break;
            case "padding":
                guards.Append($"#guard (calculatePadding (BitVec.ofNat 32 {f[1]})).toNat == {f[2]} && paddedSize {f[1]} - {f[1]} == {f[2]}\n");
                break;
            case "limit":
                guards.Append($"#guard isWithinSizeLimit (BitVec.ofInt 32 ({f[1]})) == {f[2]}#32\n");
                break;
        }
    }

    int start = lean.IndexOf(begin, StringComparison.Ordinal) + begin.Length;
    int stop = lean.IndexOf(end, start, StringComparison.Ordinal);
    File.WriteAllText("Vectors.lean", lean[..start] + guards + lean[stop..]);

    static string Lean(string expected) => expected.StartsWith("ok:") ? "ok:0x" + expected[3..] : expected;
}

static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

static byte[] Flip(byte[] bytes, int index)
{
    byte[] copy = [.. bytes];
    copy[index] ^= 0x01;
    return copy;
}

delegate bool IsValidFn(ReadOnlySpan<byte> input, int expectedLength);
