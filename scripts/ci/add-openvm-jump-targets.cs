// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false

using System.Buffers.Binary;

// Usage: add-openvm-jump-targets.cs <elf> [<linker map>]
//
// ere-server's OpenVM translates a guest to C with rvr before running it, and an indirect jump can enter only a
// basic block that rvr found statically: a direct jump or call target, an instruction after control flow, or a code
// address stored as an absolute u32 in the initial memory. NativeAOT reaches code that none of these find, through
// relative pointers in data (the eager class constructor table, for one), addresses formed in code for delegates and
// function pointers, and switch tables of offsets. Jumping there traps (rvr error code 3). This appends a read-only
// segment that lists every code address the image can form as an absolute u32; an address never jumped to only
// splits a block.
//
// With the linker's map of the image, it also checks that rvr can enter every function the map lists, and fails on a
// switch whose table it cannot read: new code shapes from a compiler or runtime package bump fail the build instead of
// trapping on the paths a block happens to take.

if (args.Length is not (1 or 2))
{
    Console.Error.WriteLine("Usage: add-openvm-jump-targets.cs <elf> [<linker map>]");
    return 2;
}

const uint PtLoad = 1, PfX = 1, PfW = 2, PfR = 4, Nop = 0x13;
const ulong PageSize = 0x1000;
// Ere's OpenVM, v2.1.0-preview, has MEM_BITS 29 and rejects a segment at or above it
const ulong MemoryEnd = 1UL << 29;

var elf = File.ReadAllBytes(args[0]);
if (elf.Length < 64 || BinaryPrimitives.ReadUInt32LittleEndian(elf) != 0x464C457F || elf[4] != 2 || elf[5] != 1
    || U16(0x12) != 243)
    return Fail("not a little-endian 64-bit RISC-V ELF");

var phOffset = (int)U64(0x20);
var phSize = U16(0x36);
var phCount = U16(0x38);
var segments = Enumerable.Range(0, phCount).Select(i => phOffset + i * phSize).Select(at => new Segment(
    U32(at), U32(at + 4), U64(at + 8), U64(at + 16), U64(at + 32), U64(at + 40))).ToList();
var loads = segments.Where(s => s.Type == PtLoad).ToList();
var code = loads.Where(s => (s.Flags & PfX) != 0).ToList();

// The linker script makes a single read-only segment, so a second one is this table
if (loads.Count(s => (s.Flags & (PfX | PfW)) == 0) > 1)
    return Fail("the image already has a jump target segment");

var targets = new HashSet<uint>();
// rvr's block starts besides the table's, as far as the check below needs them: direct targets, the instruction after
// control flow and absolute u32 code addresses in memory
var blockStarts = new HashSet<long>();
var unreadSwitches = new List<long>();

// Relative pointers, possibly with flags in the low bits, anywhere in data
foreach (var segment in loads.Where(s => (s.Flags & PfX) == 0))
{
    for (var address = (segment.Address + 3) & ~3UL; address + 4 <= segment.Address + segment.FileSize; address += 4)
        Add(((long)address + BinaryPrimitives.ReadInt32LittleEndian(At(segment, address))) & ~3L);
}

foreach (var segment in loads)
{
    for (var address = (segment.Address + 3) & ~3UL; address + 4 <= segment.Address + segment.FileSize; address += 4)
        blockStarts.Add(BinaryPrimitives.ReadUInt32LittleEndian(At(segment, address)));
}

foreach (var segment in code)
{
    var instructions = new uint[segment.FileSize / 4];
    for (var i = 0; i < instructions.Length; i++)
        instructions[i] = BinaryPrimitives.ReadUInt32LittleEndian(At(segment, segment.Address + (ulong)i * 4));

    var known = new long?[32];
    known[0] = 0;
    for (var i = 0; i < instructions.Length; i++)
    {
        var pc = (long)segment.Address + i * 4L;
        var word = instructions[i];
        var opcode = word & 0x7f;
        var rd = (int)(word >> 7) & 31;
        var rs1 = (int)(word >> 15) & 31;
        var immediate = (int)word >> 20;
        var addImmediate = ((word >> 12) & 7) == 0;

        if (opcode is 0x6f or 0x63 or 0x67 or 0x73) // jal, branches, jalr, system
            blockStarts.Add(pc + 4);
        if (opcode == 0x6f)
            blockStarts.Add(pc + ((int)(word & 0x80000000) >> 11 | (int)(word & 0xff000) | (int)(word >> 9) & 0x800 | (int)(word >> 20) & 0x7fe));
        if (opcode == 0x63)
            blockStarts.Add(pc + ((int)(word & 0x80000000) >> 19 | (int)(word << 4) & 0x800 | (int)(word >> 20) & 0x7e0 | (int)(word >> 7) & 0x1e));

        // A function after alignment padding is entered only through its address
        if (i > 0 && instructions[i - 1] == Nop && word != Nop)
            Add(pc);

        var value = opcode switch
        {
            0x17 => (long?)(pc + (int)(word & 0xfffff000)), // auipc
            0x37 => (int)(word & 0xfffff000), // lui
            0x13 when addImmediate => known[rs1] + immediate, // addi
            0x1b when addImmediate => known[rs1] is { } x ? (int)(x + immediate) : null, // addiw
            _ => null
        };
        Add(value);

        if (opcode == 0x67) // jalr
            Add((known[rs1] + immediate) & ~1L);

        // A switch adds a case offset to a base and jumps there: `add rd, a, b; jalr zero, 0(rd)`
        if ((word & 0xfe00707f) == 0x33 && i + 1 < instructions.Length && (instructions[i + 1] & 0xfff07fff) == 0x67
            && ((instructions[i + 1] >> 15) & 31) == rd)
        {
            if (AddSwitchCases(known[rs1], instructions, i, segment.Address) + AddSwitchCases(known[(int)(word >> 20) & 31], instructions, i, segment.Address) == 0)
                unreadSwitches.Add(pc + 4);
        }

        // Stores, branches and fences write no register
        if (rd != 0 && opcode is not (0x23 or 0x63 or 0x0f))
            known[rd] = value;
    }
}

if (args.Length == 2)
{
    if (MapFunctions(args[1]) is not { } functions)
        return Fail($"{args[1]} is not an lld map");

    var uncovered = functions.Where(f => !targets.Contains((uint)f.Address) && !blockStarts.Contains(f.Address)).ToList();
    var labels = uncovered.Where(f => FallenInto(f.Address)).ToList();
    var missing = uncovered.Except(labels).ToList();
    if (functions.Count == 0 || missing.Count > 0 || unreadSwitches.Count > 0)
    {
        foreach (var (address, name) in missing.Take(20))
            Console.Error.WriteLine($"  0x{address:x} {name}: not a jump target");
        foreach (var address in unreadSwitches.Take(20))
            Console.Error.WriteLine($"  0x{address:x}: a switch whose table is not read");
        return Fail($"{missing.Count} of the {functions.Count} functions in {args[1]} are not jump targets, and {unreadSwitches.Count} switches are not read. "
            + "The OpenVM guest may trap on ere-server: see the top of scripts/ci/add-openvm-jump-targets.cs, and ask the code owners of src/Nethermind/Nethermind.Stateless*");
    }

    // The instruction before a label reaches it, but an indirect jump still may
    foreach (var (address, _) in labels)
        targets.Add((uint)address);

    Console.WriteLine($"Jump targets cover the {functions.Count} functions in {Path.GetFileName(args[1])}"
        + (labels.Count > 0 ? $", {labels.Count} of them labels the instruction before falls into, added: {string.Join(", ", labels.Select(l => l.Name))}" : ""));
}

var table = targets.Order().SelectMany(t => BitConverter.GetBytes(t)).ToArray();
var tableAddress = (loads.Where(s => (s.Flags & PfW) == 0).Max(s => s.Address + s.MemorySize) + PageSize - 1) & ~(PageSize - 1);
var tableEnd = tableAddress + (ulong)table.Length;
if (tableEnd > MemoryEnd || segments.Any(s => s.MemorySize > 0 && s.Address < tableEnd && tableAddress < s.Address + s.MemorySize))
    return Fail($"no room for {table.Length} bytes at 0x{tableAddress:x}");

// The new program header goes in the gap before the first segment's contents
var headersEnd = phOffset + (phCount + 1) * phSize;
if (segments.Any(s => s.FileSize > 0 && s.Offset < (ulong)headersEnd))
    return Fail("no room for another program header");

var tableOffset = ((ulong)elf.Length + PageSize - 1) & ~(PageSize - 1);
var output = new byte[tableOffset + (ulong)table.Length];
elf.CopyTo(output, 0);
table.CopyTo(output, (int)tableOffset);

// Program headers of loadable segments are sorted by address
var index = segments.FindLastIndex(s => s.Type == PtLoad && s.Address < tableAddress) + 1;
var insertAt = phOffset + index * phSize;
elf.AsSpan(insertAt, (phCount - index) * phSize).CopyTo(output.AsSpan(insertAt + phSize));
var header = output.AsSpan(insertAt, phSize);
header.Clear();
BinaryPrimitives.WriteUInt32LittleEndian(header, PtLoad);
BinaryPrimitives.WriteUInt32LittleEndian(header[4..], PfR);
BinaryPrimitives.WriteUInt64LittleEndian(header[8..], tableOffset);
BinaryPrimitives.WriteUInt64LittleEndian(header[16..], tableAddress);
BinaryPrimitives.WriteUInt64LittleEndian(header[24..], tableAddress);
BinaryPrimitives.WriteUInt64LittleEndian(header[32..], (ulong)table.Length);
BinaryPrimitives.WriteUInt64LittleEndian(header[40..], (ulong)table.Length);
BinaryPrimitives.WriteUInt64LittleEndian(header[48..], PageSize);
BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(0x38), (ushort)(phCount + 1));

var temporary = args[0] + ".tmp";
File.WriteAllBytes(temporary, output);
File.Move(temporary, args[0], overwrite: true);
Console.WriteLine($"Jump targets: {targets.Count} at 0x{tableAddress:x}");
return 0;

// The case offsets of a switch are relative to the table itself in clang's code, and to the method start in RyuJIT's,
// which addresses the table separately before the jump:
//   clang:  auipc/addi table; ...; lw offset; add target, offset, table; jalr zero
//   RyuJIT: auipc/addi table; ...; lw offset; auipc/addi base; add target, offset, base; jalr zero
// The entries are read while they are code offsets, as the bound is not always found: a neighbouring table only adds
// targets, which only split blocks.
int AddSwitchCases(long? @base, uint[] instructions, int add, ulong start)
{
    if (@base is not { } b)
        return 0;

    long? table = IsCode(b) ? null : b;
    for (var i = add - 1; table is null && i >= 0 && i >= add - 24; i--)
    {
        if (IsAuipcAddi(instructions, i))
        {
            var address = (long)start + i * 4L + (int)(instructions[i] & 0xfffff000) + ((int)instructions[i + 1] >> 20);
            if (!IsCode(address))
                table = address;
        }
    }

    var k = 0;
    for (; table is { } t; k++)
    {
        var segment = loads.FirstOrDefault(s => (ulong)t + (ulong)k * 4 >= s.Address && (ulong)t + (ulong)k * 4 + 4 <= s.Address + s.FileSize);
        if (segment.Type != PtLoad)
            break;

        var target = b + BinaryPrimitives.ReadInt32LittleEndian(At(segment, (ulong)t + (ulong)k * 4));
        if (!IsCode(target))
            break;

        targets.Add((uint)target);
    }

    return k;
}

// The symbols an lld map lists in code: lines whose name starts in its Symbol column, without local labels (.L) and
// the mapping symbols ($x, $d) that mark where code or data starts
List<(long Address, string Name)>? MapFunctions(string path)
{
    var lines = File.ReadAllLines(path);
    var column = lines.Length > 0 ? lines[0].IndexOf("Symbol", StringComparison.Ordinal) : -1;
    if (column < 1)
        return null;

    return lines.Skip(1)
        .Where(line => line.Length > column && line[column - 1] == ' ' && line[column] != ' ')
        .Select(line => (Address: Convert.ToInt64(line.AsSpan(0, column).Trim().ToString().Split(' ')[0], 16), Name: line[column..].TrimEnd()))
        .Where(symbol => IsCode(symbol.Address) && !symbol.Name.StartsWith(".L", StringComparison.Ordinal)
            && !symbol.Name.StartsWith("$x", StringComparison.Ordinal) && !symbol.Name.StartsWith("$d", StringComparison.Ordinal))
        .ToList();
}

// A label inside a function, such as DoCardsXchg in the runtime's write barriers, which the instruction before it
// falls into. A function is never entered so: control flow or padding comes before it.
bool FallenInto(long address) =>
    code.FirstOrDefault(s => (ulong)address >= s.Address + 4 && (ulong)address <= s.Address + s.FileSize) is { Type: PtLoad } segment
    && BinaryPrimitives.ReadUInt32LittleEndian(At(segment, (ulong)address - 4)) is var previous
    && previous is not (0 or Nop) && (previous & 0x7f) is not (0x63 or 0x67 or 0x6f or 0x73);

static bool IsAuipcAddi(uint[] instructions, int i) =>
    (instructions[i] & 0x7f) == 0x17 && (instructions[i + 1] & 0x707f) == 0x13
    && ((instructions[i] >> 7) & 31) == ((instructions[i + 1] >> 15) & 31);

bool IsCode(long address) =>
    (address & 3) == 0 && code.Any(s => address >= (long)s.Address && address < (long)(s.Address + s.FileSize));

void Add(long? address)
{
    if (address is { } a && IsCode(a))
        targets.Add((uint)a);
}

Span<byte> At(Segment segment, ulong address) => elf.AsSpan((int)(segment.Offset + address - segment.Address));

ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(at));
uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(at));
ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(at));

static int Fail(string message)
{
    Console.Error.WriteLine($"error: {message}");
    return 1;
}

record struct Segment(uint Type, uint Flags, ulong Offset, ulong Address, ulong FileSize, ulong MemorySize);
