// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// Builds a small state trie, runs the compiled SnapProviderHelper.VerifyAccountRange on account
// ranges cut from it, and writes each range and Nethermind's result to Vectors.lean, where EthLib's
// verifyRange and the transcription are checked against them.
// Run from this directory: `dotnet run Vectors.cs` checks Vectors.lean, and `-- --write` rewrites it.
#:project ../../../../src/Nethermind/Nethermind.Synchronization/Nethermind.Synchronization.csproj
#:property NuGetAudit=false
#:property PublishAot=false

using System.Text;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.State.Snap;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

const int AccountCount = 8;

// Paths spread over the key space, so the trie has a branch root with several children.
PathWithAccount[] accounts = Enumerable.Range(0, AccountCount)
    .Select(i => new PathWithAccount(Keccak.Compute([(byte)i]), new Account((ulong)(i + 1), (UInt256)(1000 * i + 7)).ToStruct()))
    .OrderBy(a => a.Path)
    .ToArray();

StateTree tree = new(new RawScopedTrieStore(new NodeStorage(new MemDb())), LimboLogs.Instance);
foreach (PathWithAccount account in accounts) tree.Set(account.Path.Bytes, account.ToRlpValue());
tree.Commit();
ValueHash256 root = tree.RootHash;

byte[][] ProofFor(in ValueHash256 path)
{
    AccountProofCollector collector = new(path.Bytes);
    tree.Accept(collector, tree.RootHash);
    return collector.BuildResult().Proof;
}

byte[][] Proofs(params ValueHash256[] paths) =>
    paths.SelectMany(p => ProofFor(p)).DistinctBy(Convert.ToHexStringLower).ToArray();

PathWithAccount Tampered(PathWithAccount account) =>
    new(account.Path, new Account(account.Account.Nonce, account.Account.Balance + 1).ToStruct());

ValueHash256 zero = ValueKeccak.Zero;
ValueHash256 justBefore(int i) => Shifted(accounts[i].Path, -1);
ValueHash256 justAfter(int i) => Shifted(accounts[i].Path, 1);
ValueHash256 otherRoot = Keccak.Compute("other root"u8);
byte[] garbageNode = [0xc3, 0x01, 0x02, 0x03];

List<(string Name, ValueHash256 Root, ValueHash256 Start, PathWithAccount[] Entries, byte[][] Proof)> cases =
[
    ("whole", root, zero, accounts, []),
    ("whole_start_at_first", root, accounts[0].Path, accounts, []),
    ("whole_swapped", root, zero, [accounts[1], accounts[0], .. accounts[2..]], []),
    ("whole_repeated", root, zero, [accounts[0], .. accounts], []),
    ("whole_missing", root, zero, [.. accounts[..3], .. accounts[4..]], []),
    ("whole_tampered", root, zero, [.. accounts[..3], Tampered(accounts[3]), .. accounts[4..]], []),
    ("whole_wrong_root", otherRoot, zero, accounts, []),
    ("whole_before_start", root, accounts[1].Path, accounts, []),
    ("whole_empty_trie_root", Keccak.EmptyTreeHash, zero, accounts, []),
    ("first_three", root, zero, accounts[..3], Proofs(zero, accounts[2].Path)),
    ("middle", root, justBefore(2), accounts[2..5], Proofs(justBefore(2), accounts[4].Path)),
    ("middle_from_key", root, accounts[2].Path, accounts[2..5], Proofs(accounts[2].Path, accounts[4].Path)),
    ("tail", root, justBefore(5), accounts[5..], Proofs(justBefore(5), accounts[^1].Path)),
    ("single", root, accounts[3].Path, accounts[3..4], Proofs(accounts[3].Path)),
    ("middle_missing", root, justBefore(2), [accounts[2], accounts[4]], Proofs(justBefore(2), accounts[4].Path)),
    ("middle_tampered", root, justBefore(2), [accounts[2], Tampered(accounts[3]), accounts[4]], Proofs(justBefore(2), accounts[4].Path)),
    ("middle_swapped", root, justBefore(2), [accounts[3], accounts[2], accounts[4]], Proofs(justBefore(2), accounts[4].Path)),
    ("middle_before_start", root, accounts[3].Path, accounts[2..5], Proofs(accounts[3].Path, accounts[4].Path)),
    ("middle_wrong_root", otherRoot, justBefore(2), accounts[2..5], Proofs(justBefore(2), accounts[4].Path)),
    ("middle_no_root_node", root, justBefore(2), accounts[2..5], Proofs(justBefore(2), accounts[4].Path)[1..]),
    ("absent_after_last", root, justAfter(AccountCount - 1), [], Proofs(justAfter(AccountCount - 1))),
    ("absent_but_present", root, justBefore(3), [], Proofs(justBefore(3))),
];

StringBuilder lean = new();
foreach ((string name, ValueHash256 expectedRoot, ValueHash256 start, PathWithAccount[] entries, byte[][] proof) in cases)
{
    PatriciaSnapTrieFactory factory = new(new NodeStorage(new MemDb()), new MemDb(), LimboLogs.Instance);
    using ArrayPoolList<byte[]>? proofList = proof.Length == 0 ? null : new(proof.Length, proof);
    AddRangeResult result = SnapProviderHelper.VerifyAccountRange(
        factory, expectedRoot, start, ValueKeccak.MaxValue, entries,
        proofList is null ? null : new ByteArrayListAdapter(proofList));
    lean.AppendLine($"#guard agrees {Vector(expectedRoot, start, entries, proof)} .{LeanName(result)} -- {name}");
}

lean.AppendLine();
lean.AppendLine("-- Negative controls: a changed expected result makes the check fail.");
lean.AppendLine($"#guard !agrees {Vector(root, zero, accounts, [])} .differentRootHash");
lean.AppendLine($"#guard !agrees {Vector(root, zero, [accounts[1], accounts[0], .. accounts[2..]], [])} .differentRootHash");
lean.AppendLine($"#guard !agrees {Vector(otherRoot, zero, accounts, [])} .ok");

const string path = "Vectors.lean";
string generated = lean.ToString();
string existing = File.ReadAllText(path);
int marker = existing.IndexOf(Marker, StringComparison.Ordinal);
if (marker < 0) throw new InvalidOperationException($"{path} lacks the line '{Marker}'");
int header = marker + Marker.Length + 1;
if (args.Contains("--write"))
{
    File.WriteAllText(path, existing[..header] + generated + Footer);
    Console.Error.WriteLine($"Wrote {cases.Count} vectors to {path}");
    return 0;
}

bool matches = existing[header..] == generated + Footer;
Console.Error.WriteLine(matches
    ? $"All {cases.Count} vectors match the compiled VerifyAccountRange"
    : "Vectors.lean differs from the compiled VerifyAccountRange; rerun with --write and review the diff");
return matches ? 0 : 1;

static string Vector(in ValueHash256 root, in ValueHash256 start, PathWithAccount[] entries, byte[][] proof) =>
    $"\"{Hex(root.Bytes)}\" \"{Hex(start.Bytes)}\" " +
    $"[{string.Join(", ", entries.Select(e => $"(\"{Hex(e.Path.Bytes)}\", \"{Hex(e.ToRlpValue())}\")"))}] " +
    $"[{string.Join(", ", proof.Select(p => $"\"{Hex(p)}\""))}]";

static ValueHash256 Shifted(in ValueHash256 path, int delta)
{
    UInt256 value = new(path.Bytes, isBigEndian: true);
    value = delta < 0 ? value - 1 : value + 1;
    return new ValueHash256(value.ToBigEndian());
}

static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

static string LeanName(AddRangeResult result)
{
    string name = result.ToString();
    return result == AddRangeResult.OK ? "ok" : char.ToLowerInvariant(name[0]) + name[1..];
}

partial class Program
{
    private const string Marker = "-- Generated by Vectors.cs from here on.";
    private const string Footer = "\nend SnapRangeProof.Vectors\n";
}
