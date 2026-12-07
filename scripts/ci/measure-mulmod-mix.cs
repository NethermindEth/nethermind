// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false

using System.Globalization;
using System.Numerics;

if (args[0] == "inject")
{
    var file = args[1];
    var source = File.ReadAllText(file);
    const string anchor = "out.write(a.mul_mod(*b, *n));";
    if (source.Split(anchor).Length != 2) throw new InvalidDataException("MULMOD source anchor changed.");
    File.WriteAllText(file, source.Replace(anchor, """std::eprintln!("MULMOD_SHAPE {a:x} {b:x} {n:x}");""" + Environment.NewLine + "    " + anchor));
    return;
}

if (args[0] != "measure") throw new ArgumentException("Expected inject or measure.");
var known = new HashSet<BigInteger>
{
    Hex("30644e72e131a029b85045b68181585d2833e84879b9709143e1f593f0000001"),
    Hex("30644e72e131a029b85045b68181585d97816a916871ca8d3c208c16d87cfd47"),
    Hex("fffffffffffffffffffffffffffffffebaaedce6af48a03bbfd25e8cd0364141"),
    Hex("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff"),
    Hex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551"),
    Hex("0800000000000011000000000000000000000000000000000000000000000001"),
};
var max = (BigInteger.One << 256) - 1;
var foldFloor = (BigInteger.One << 256) - (BigInteger.One << 64) + 1;
var cache = new BigInteger[4];
var lastMiss = BigInteger.Zero;
var next = 0;
var total = 0;
var nonzero = 0;
var wide = 0;
var reduced = 0;
var powersOfTwo = 0;
var residual = 0;
var hits = 0;
var admissions = 0;
var shapes = new Dictionary<BigInteger, int>();
using var operands = File.CreateText(args[2]);
foreach (var line in File.ReadLines(args[1]))
{
    if (!line.StartsWith("MULMOD_SHAPE ", StringComparison.Ordinal)) continue;
    var fields = line.Split(' ');
    var a = Hex(fields[1]);
    var b = Hex(fields[2]);
    var m = Hex(fields[3]);
    total++;
    if (m.IsZero) continue;
    nonzero++;
    if (m.GetBitLength() <= 192 || a * b <= max) continue;
    wide++;
    if (a >= m || b >= m) continue;
    reduced++;
    if (m > foldFloor || known.Contains(m)) continue;
    if (m.IsPowerOfTwo)
    {
        powersOfTwo++;
        continue;
    }

    residual++;
    operands.WriteLine(line[13..]);
    shapes[m] = shapes.GetValueOrDefault(m) + 1;
    if (Array.IndexOf(cache, m) >= 0)
    {
        hits++;
        continue;
    }
    if (m == lastMiss)
    {
        cache[next] = m;
        next = (next + 1) & 3;
        admissions++;
    }
    lastMiss = m;
}

if (total == 0) throw new InvalidDataException("No MULMOD probes observed.");
Console.WriteLine($"MULMOD total={total} nonzero={nonzero} overflowFullModulus={wide} reduced={reduced} residualPowersOfTwo={powersOfTwo} reducedResidual={residual} fourSlotHits={hits} admissions={admissions} distinctResidual={shapes.Count}");
foreach (var shape in shapes.OrderByDescending(x => x.Value).Take(12))
    Console.WriteLine($"Residual modulus 0x{shape.Key:x}, count {shape.Value}");

static BigInteger Hex(string number) => BigInteger.Parse("0" + number, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
