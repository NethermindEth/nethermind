// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false

// Writes inputs that differ from a framed ZisK stateless input in its witness, beside it, one line each:
// `<file> <expected>`, where <expected> is `zeros` for an input the generated SSZ code rejects, which the guest
// answers with the all-zero result, `same` for the input itself, whose result inputs.json pins, and `decodes` for
// one that decodes, so its result is not all zeros, though its block may not validate.
//
// The ZisK guest decodes the witness by hand and hands its state list to libziskos's tries
// (InputDecoder.zkevm.cs), and only where the tries have no memory for it through the generated code. Both must
// accept and reject the same inputs and give the same result, so CI runs each case on both: the guest as built,
// and nethermind-no-memory, whose tries never have the memory.

using System.Buffers.Binary;

const int SchemaLength = 2;
const int InputFixedLength = 16; // The offsets of the request and of the witness, and the chain id.
const int WitnessFixedLength = 12; // The offsets of the state, code and header lists.
const int MaxNode = 1024;
const int MaxHeaders = 256;

if (args.Length != 1) throw new ArgumentException("usage: zisk-witness-cases.cs <framed input>");

string source = args[0];
byte[] framed = File.ReadAllBytes(source);
int dataLength = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(framed));
if (dataLength < SchemaLength + InputFixedLength || dataLength > framed.Length - 8) throw new InvalidDataException("Expected a framed ZisK input.");
byte[] schema = framed[8..(8 + SchemaLength)];
byte[] ssz = framed[(8 + SchemaLength)..(8 + dataLength)];

int requestOffset = Read(ssz, 0);
int witnessOffset = Read(ssz, 4);
if (requestOffset != InputFixedLength || witnessOffset < requestOffset || witnessOffset > ssz.Length - WitnessFixedLength)
    throw new InvalidDataException("Unexpected StatelessInput offsets.");
byte[] head = ssz[..witnessOffset]; // The fixed part and the request, which no case changes.
byte[] witness = ssz[witnessOffset..];
int stateOffset = Read(witness, 0), codesOffset = Read(witness, 4), headersOffset = Read(witness, 8);
if (stateOffset != WitnessFixedLength || codesOffset < stateOffset || headersOffset < codesOffset || headersOffset > witness.Length)
    throw new InvalidDataException("Unexpected ExecutionWitness offsets.");

List<byte[]> state = Items(witness[stateOffset..codesOffset]);
List<byte[]> codes = Items(witness[codesOffset..headersOffset]);
List<byte[]> headers = Items(witness[headersOffset..]);
if (state.Count < 3 || codes.Count == 0 || headers.Count == 0 || headers.Count >= MaxHeaders)
    throw new InvalidDataException("The input must carry at least three state nodes, a code and fewer than 256 headers.");

// The input as it is, encoded back: the cases below that re-encode the witness differ from it in their change alone.
if (!Encode(state, codes, headers).AsSpan().SequenceEqual(ssz)) throw new InvalidDataException("The input does not encode back to itself.");
Write("same", "same", Encode(state, codes, headers));

// Lists that decode, whatever the block makes of them.
Write("state-empty", "decodes", Encode([], codes, headers));
Write("codes-empty", "decodes", Encode(state, [], headers));
Write("headers-empty", "decodes", Encode(state, codes, []));
Write("state-node-empty", "decodes", Encode([.. state, []], codes, headers));
Write($"state-node-{MaxNode}", "decodes", Encode([.. state, Filled(MaxNode)], codes, headers));
Write($"headers-{MaxHeaders}", "decodes", Encode(state, codes, Padded(headers, MaxHeaders)));

// Lists that do not.
Write($"state-node-{MaxNode + 1}", "zeros", Encode([.. state, Filled(MaxNode + 1)], codes, headers));
Write($"headers-{MaxHeaders + 1}", "zeros", Encode(state, codes, Padded(headers, MaxHeaders + 1)));

// The offsets of the state list, changed in place.
int stateList = witnessOffset + stateOffset, stateLength = codesOffset - stateOffset;
WriteOffset("state-first-zero", stateList, 0);
WriteOffset("state-first-unaligned", stateList, Read(ssz, stateList) + 1);
WriteOffset("state-first-past-end", stateList, stateLength + 4);
WriteOffset("state-offset-past-end", stateList + 4, stateLength + 1);
WriteOffset("state-offset-backwards", stateList + 8, Read(ssz, stateList + 4) - 1);
WriteOffset("state-offset-before-first", stateList + 4, Read(ssz, stateList) - 4);

// The offsets of the containers.
WriteOffset("witness-past-end", 4, ssz.Length + 1);
WriteOffset("witness-state-after-codes", witnessOffset, codesOffset + 4);
WriteOffset("witness-codes-past-end", witnessOffset + 4, witness.Length + 1);
WriteOffset("witness-headers-before-codes", witnessOffset + 8, codesOffset - 1);
WriteOffset("headers-first-unaligned", witnessOffset + headersOffset, Read(witness, headersOffset) + 1);
// The last header a byte shorter: a list that still decodes, of a header that does not.
Write("truncated", "decodes", ssz[..^1]);

static int Read(byte[] bytes, int offset) => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)));

// The items of an SSZ list of variable-size items; checked, as the input is well formed.
static List<byte[]> Items(byte[] list)
{
    List<byte[]> items = [];
    if (list.Length == 0) return items;
    int count = Read(list, 0) / 4;
    for (int i = 0; i < count; i++)
    {
        int start = Read(list, 4 * i), end = i + 1 < count ? Read(list, 4 * (i + 1)) : list.Length;
        if (start < 4 * count || end < start || end > list.Length) throw new InvalidDataException("Malformed SSZ list.");
        items.Add(list[start..end]);
    }

    return items;
}

static byte[] List(List<byte[]> items)
{
    using MemoryStream stream = new();
    int offset = 4 * items.Count;
    foreach (byte[] item in items)
    {
        stream.Write(BitConverter.GetBytes((uint)offset));
        offset += item.Length;
    }

    foreach (byte[] item in items) stream.Write(item);
    return stream.ToArray();
}

byte[] Encode(List<byte[]> stateNodes, List<byte[]> codeList, List<byte[]> headerList)
{
    byte[] s = List(stateNodes), c = List(codeList), h = List(headerList);
    using MemoryStream stream = new();
    stream.Write(head);
    stream.Write(BitConverter.GetBytes((uint)WitnessFixedLength));
    stream.Write(BitConverter.GetBytes((uint)(WitnessFixedLength + s.Length)));
    stream.Write(BitConverter.GetBytes((uint)(WitnessFixedLength + s.Length + c.Length)));
    stream.Write(s);
    stream.Write(c);
    stream.Write(h);
    return stream.ToArray();
}

// A node no trie reaches, of `length` bytes.
static byte[] Filled(int length) => Enumerable.Repeat((byte)0xa5, length).ToArray();

// The headers, the first repeated until there are `count`.
static List<byte[]> Padded(List<byte[]> items, int count) => [.. items, .. Enumerable.Repeat(items[0], count - items.Count)];

void WriteOffset(string name, int position, int value)
{
    byte[] mutated = (byte[])ssz.Clone();
    BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(position), (uint)value);
    Write(name, "zeros", mutated);
}

void Write(string name, string expected, byte[] data)
{
    int padded = (SchemaLength + data.Length + 7) & ~7;
    byte[] file = new byte[8 + padded];
    BinaryPrimitives.WriteUInt64LittleEndian(file, (ulong)(SchemaLength + data.Length));
    schema.CopyTo(file, 8);
    data.CopyTo(file, 8 + SchemaLength);
    string path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(source))!, $"{Path.GetFileNameWithoutExtension(source)}-{name}.ssz");
    File.WriteAllBytes(path, file);
    Console.WriteLine($"{Path.GetFileName(path)} {expected}");
}
