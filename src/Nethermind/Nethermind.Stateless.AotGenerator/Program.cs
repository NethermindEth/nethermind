// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text;
using Nethermind.Stateless.AotGenerator;

// usage: Nethermind.Stateless.AotGenerator <profile> <segments|known-codes|known-code-bytes> <output>
if (args.Length != 3 || args[1] is not ("segments" or "known-codes" or "known-code-bytes"))
{
    Console.Error.WriteLine("usage: Nethermind.Stateless.AotGenerator <profile> <segments|known-codes|known-code-bytes> <output>");
    return 2;
}

IReadOnlyList<ProfiledCode> codes = GuestProfile.Read(args[0]);
string summary;
byte[] output = args[1] switch
{
    "segments" => Encoding.UTF8.GetBytes(Renderers.Segments(codes, out summary)),
    "known-codes" => Encoding.UTF8.GetBytes(Renderers.KnownCodes(codes, out summary)),
    _ => Renderers.KnownCodeBytes(codes, out summary)
};

// Rewrite only on change, so an unchanged profile leaves the compiler's and assembler's inputs untouched.
string path = Path.GetFullPath(args[2]);
Directory.CreateDirectory(Path.GetDirectoryName(path)!);
if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(output)) File.WriteAllBytes(path, output);
Console.WriteLine($"Guest profile {Path.GetFileName(args[0])}: {summary}");
return 0;
