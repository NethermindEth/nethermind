#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include script-process.helpers.cs

using System.Buffers.Binary;

var root = new DirectoryInfo(Environment.CurrentDirectory);
while (root is not null && !File.Exists(Path.Combine(root.FullName, "scripts/ci/add-openvm-jump-targets.cs")))
    root = root.Parent;
var script = Path.Combine(root!.FullName, "scripts/ci/add-openvm-jump-targets.cs");
var temporary = Directory.CreateTempSubdirectory("openvm jump targets ");
var count = 0;

const uint Text = 0x200800, Zero = 0, Ra = 1, T0 = 5, T1 = 6, T2 = 7, A0 = 10, A1 = 11, T3 = 28, T4 = 29;
const uint Table1 = 0x201000, Table2 = 0x201010, Data = 0x1000000;

// Each code address below is reached only through the rule its comment names
var code = new uint[37];
Pair(0x00, A1, Text + 0x40); // a delegate: auipc+addi of function C
code[2] = Ret();
code[3] = Nop(); // function B after alignment padding
code[4] = Addi(A0, Zero, 1);
code[5] = Ret();
Pair(0x18, T0, Table1); // clang's switch: case offsets from the table
code[8] = Slli(A0, A0, 2);
code[9] = Add(A0, A0, T0);
code[10] = Lw(A0, A0);
code[11] = Add(A0, A0, T0);
code[12] = Jr(A0);
code[13] = code[14] = code[15] = Ret();
code[16] = Addi(A0, Zero, 2); // function C
code[17] = Ret();
Pair(0x48, T1, Table2); // RyuJIT's switch: case offsets from the method start, 0x48
code[20] = Slli(A0, A0, 2);
code[21] = Add(A0, A0, T1);
code[22] = Lw(A0, A0);
Pair(0x5c, T2, Text + 0x48);
code[25] = Add(A0, A0, T2);
code[26] = Jr(A0);
code[27] = code[28] = code[29] = Ret();
code[30] = Addi(A0, Zero, 3); // function D, through a relative pointer in data
code[31] = Ret();
code[32] = Addi(A0, Zero, 4); // nothing refers to this
code[33] = Ret(); // a label the addi falls into
code[34] = 0;
code[35] = Addi(A0, Zero, 5); // a function after zero padding that nothing refers to
code[36] = Ret();

var rodata = new byte[0x20];
foreach (var (k, target) in new[] { (0, 0x3cu), (1, 0x34u), (2, 0x38u) })
    BinaryPrimitives.WriteInt32LittleEndian(rodata.AsSpan(k * 4), (int)(Text + target - Table1));
foreach (var (k, target) in new[] { (0, 0x74u), (1, 0x6cu), (2, 0x70u) })
    BinaryPrimitives.WriteInt32LittleEndian(rodata.AsSpan(0x10 + k * 4), (int)(target - 0x48));
var data = new byte[8];
BinaryPrimitives.WriteInt32LittleEndian(data, unchecked((int)(Text + 0x78 - Data)));

try
{
    var elf = Path.Combine(temporary.FullName, "guest");
    File.WriteAllBytes(elf, Elf(243, 0x800, Table1, Data));
    var original = File.ReadAllBytes(elf);
    var result = await Run(elf);
    Assert(result.Code == 0, $"exit {result.Code}: {result.Output}{result.Error}");
    var patched = File.ReadAllBytes(elf);
    var table = JumpTable(patched);
    foreach (var offset in new uint[] { 0x10, 0x34, 0x38, 0x3c, 0x40, 0x6c, 0x70, 0x74, 0x78 })
        Assert(table.Contains(Text + offset), $"0x{Text + offset:x} is not in the table");
    Assert(!table.Contains(Text + 0x80), "an address nothing refers to is in the table");
    Assert(patched.AsSpan(0x800, original.Length - 0x800).SequenceEqual(original.AsSpan(0x800)), "the segments changed");
    Pass("targets");

    await Refused(elf, patched, "a second run");
    await Refused(Path.Combine(temporary.FullName, "x86"), Elf(62, 0x800, Table1, Data), "another machine");
    await Refused(Path.Combine(temporary.FullName, "full"), Elf(243, 64 + 3 * 56, Table1, Data), "no room for a header");
    await Refused(Path.Combine(temporary.FullName, "overlap"), Elf(243, 0x800, Table1, 0x202000), "an overlapping segment");
    await Refused(Path.Combine(temporary.FullName, "high"), Elf(243, 0x800, 0x1fffffe0, Data), "the memory limit");

    // The functions of a linker map must be jump targets, the local labels and mapping symbols at 0x84 aside
    var map = Path.Combine(temporary.FullName, "link.map");
    File.WriteAllText(map, Map(0x10, 0x40, 0x48, 0x78));
    File.WriteAllBytes(elf, Elf(243, 0x800, Table1, Data));
    result = await Run(elf, map);
    Assert(result.Code == 0 && result.Output.Contains("cover the 4 functions", StringComparison.Ordinal), $"exit {result.Code}: {result.Output}{result.Error}");
    Pass("a linker map");

    File.WriteAllText(map, Map(0x10, 0x84));
    File.WriteAllBytes(elf, Elf(243, 0x800, Table1, Data));
    result = await Run(elf, map);
    Assert(result.Code == 0 && result.Output.Contains("1 of them labels the instruction before falls into, added: function_84", StringComparison.Ordinal)
        && JumpTable(File.ReadAllBytes(elf)).Contains(Text + 0x84), $"exit {result.Code}: {result.Output}{result.Error}");
    Pass("a label the instruction before falls into");

    File.WriteAllText(map, Map(0x10, 0x40, 0x8c));
    await Refused(elf, Elf(243, 0x800, Table1, Data), "a function nothing refers to", map);
    File.WriteAllText(map, "not a map\n");
    await Refused(elf, Elf(243, 0x800, Table1, Data), "not a map", map);
    var unreadSwitch = code.ToArray();
    unreadSwitch[32] = Add(T3, T3, T4); // registers nothing sets
    unreadSwitch[33] = Jr(T3);
    File.WriteAllText(map, Map(0x10));
    await Refused(elf, Elf(243, 0x800, Table1, Data, unreadSwitch), "a switch whose table is not read", map);

    // clang's switch with 4097 cases, the last of them 0x14, over the table of RyuJIT's, whose jump is cut. The others
    // are 0x90, the last instruction, so that no entry read as a relative pointer refers to 0x14.
    var longSwitch = code.ToArray();
    longSwitch[26] = Nop();
    var longTable = new byte[4097 * 4];
    for (var k = 0; k < 4097; k++)
        BinaryPrimitives.WriteInt32LittleEndian(longTable.AsSpan(k * 4), (int)(Text + (k < 4096 ? 0x90u : 0x14u) - Table1));
    File.WriteAllText(map, Map(0x14));
    File.WriteAllBytes(elf, Elf(243, 0x800, Table1, Data, longSwitch, longTable));
    result = await Run(elf, map);
    Assert(result.Code == 0 && JumpTable(File.ReadAllBytes(elf)).Contains(Text + 0x14), $"exit {result.Code}: {result.Output}{result.Error}");
    Pass("a switch of 4097 cases");
    Console.WriteLine($"Passed {count} tests.");
}
finally
{
    temporary.Delete(recursive: true);
}

async Task Refused(string path, byte[] elf, string name, string? map = null)
{
    File.WriteAllBytes(path, elf);
    var result = await Run(path, map);
    Assert(result.Code == 1, $"{name}: exit {result.Code}: {result.Output}{result.Error}");
    Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(elf), $"{name}: the file changed");
    Pass(name);
}

Task<(int Code, string Output, string Error)> Run(string elf, string? map = null) =>
    ScriptProcess.Run("dotnet", ["run", "--file", script, "--", elf, .. map is null ? Array.Empty<string>() : [map]], CancellationToken.None);

// An lld map listing functions at the offsets into the text, with a local label and a mapping symbol
static string Map(params uint[] offsets)
{
    const string Header = "             VMA              LMA     Size Align Out     In      Symbol";
    var column = Header.IndexOf("Symbol", StringComparison.Ordinal);
    var lines = new List<string> { Header, $"{Text,16:x} {Text,16:x} {0x94,8:x} {16,5} .text" };
    foreach (var (offset, name) in offsets.Select(o => (o, $"function_{o:x}")).Append((0x84u, ".L0")).Append((0x84u, "$xrv64i2p1_m2p0")))
    {
        var prefix = $"{Text + offset,16:x} {Text + offset,16:x} {0,8:x} {1,5}";
        lines.Add(prefix + new string(' ', column - prefix.Length) + name);
    }
    return string.Join('\n', lines) + '\n';
}

void Pass(string name)
{
    Console.WriteLine($"PASS: {name}");
    count++;
}

// Three PT_LOADs: text (R+X), rodata (R) and data (R+W)
byte[] Elf(ushort machine, int textOffset, uint rodataAddress, uint dataAddress, uint[]? instructions = null, byte[]? tables = null)
{
    instructions ??= code;
    tables ??= rodata;
    var dataOffset = 0x1000 + ((tables.Length + 0xfff) & ~0xfff);
    var elf = new byte[dataOffset + 0x1000];
    BinaryPrimitives.WriteUInt32LittleEndian(elf, 0x464C457F);
    elf[4] = 2;
    elf[5] = 1;
    elf[6] = 1;
    BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(0x10), 2);
    BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(0x12), machine);
    BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(0x14), 1);
    BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x18), Text);
    BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(0x20), 64);
    BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(0x34), 64);
    BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(0x36), 56);
    BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(0x38), 3);
    for (var i = 0; i < instructions.Length; i++)
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(textOffset + i * 4), instructions[i]);
    tables.CopyTo(elf, 0x1000);
    data.CopyTo(elf, dataOffset);
    Header(0, 5, textOffset, Text, code.Length * 4);
    Header(1, 4, 0x1000, rodataAddress, tables.Length);
    Header(2, 6, dataOffset, dataAddress, data.Length);
    return elf;

    void Header(int index, uint flags, int offset, uint address, int size)
    {
        var header = elf.AsSpan(64 + index * 56);
        BinaryPrimitives.WriteUInt32LittleEndian(header, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], flags);
        BinaryPrimitives.WriteUInt64LittleEndian(header[8..], (ulong)offset);
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(header[24..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(header[32..], (ulong)size);
        BinaryPrimitives.WriteUInt64LittleEndian(header[40..], (ulong)size);
        BinaryPrimitives.WriteUInt64LittleEndian(header[48..], 0x1000);
    }
}

// The u32s of the read-only segment after the first, which the script appends
static HashSet<uint> JumpTable(byte[] elf)
{
    var count = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(0x38));
    var readOnly = Enumerable.Range(0, count).Select(i => elf.AsSpan(64 + i * 56, 56).ToArray())
        .Where(h => BinaryPrimitives.ReadUInt32LittleEndian(h) == 1 && (BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4)) & 3) == 0)
        .ToList();
    Assert(readOnly.Count == 2, $"{readOnly.Count} read-only segments");
    var offset = (int)BinaryPrimitives.ReadUInt64LittleEndian(readOnly[1].AsSpan(8));
    var size = (int)BinaryPrimitives.ReadUInt64LittleEndian(readOnly[1].AsSpan(32));
    return Enumerable.Range(0, size / 4).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(offset + i * 4))).ToHashSet();
}

void Pair(uint at, uint rd, uint target)
{
    var delta = (int)(target - (Text + at));
    var high = (delta + 0x800) & ~0xfff;
    code[at / 4] = (uint)high | rd << 7 | 0x17;
    code[at / 4 + 1] = Addi(rd, rd, delta - high);
}

static uint Addi(uint rd, uint rs1, int immediate) => (uint)(immediate & 0xfff) << 20 | rs1 << 15 | rd << 7 | 0x13;
static uint Slli(uint rd, uint rs1, int shift) => (uint)shift << 20 | rs1 << 15 | 1 << 12 | rd << 7 | 0x13;
static uint Add(uint rd, uint rs1, uint rs2) => rs2 << 20 | rs1 << 15 | rd << 7 | 0x33;
static uint Lw(uint rd, uint rs1) => rs1 << 15 | 2 << 12 | rd << 7 | 0x03;
static uint Jr(uint rs1) => rs1 << 15 | 0x67;
static uint Ret() => Jr(Ra);
static uint Nop() => Addi(Zero, Zero, 0);

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
