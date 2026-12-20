#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:include ../profiles.helpers.cs
#:include rpc-script-tests.helpers.cs

using System.Text.RegularExpressions;

using var tests = new RpcScriptTests();
var managed = "instance void [Nethermind.Trie] Nethermind.Trie.TrieStore`1<class System.Object>::Commit(int64)";
tests.Case("folding preserves unknown DSOs, managed generic names, trailing whitespace and sample order", () =>
{
    using var input = new StringReader($".NET 100 cycles:\n\t0000 [unknown] (/usr/lib/libmystery.so)\n\n.NET 101 cycles:\n\t0000 {managed}+0x1 (/tmp/perf-101.map)\n\t0001 root+0x2 (/tmp/perf-101.map)\n\n.NET 100 cycles:\n\t0000 [unknown] (/usr/lib/libmystery.so)  \n");
    var counts = Profiles.Fold(input);
    RpcScriptTests.Assert(counts.Count == 2 && counts[".NET;[unknown] (libmystery.so)"] == 2 && counts[$".NET;root;{managed}"] == 1, "folded stacks differ");
});
var valid = tests.Write("valid.folded", $".NET;{managed} 7\n.NET;rocksdb::DBImpl::BackgroundCall 5\n.NET;[unknown] (librocksdb.so) 3\n");
tests.Case("native view excludes generic managed frames", () =>
{
    var result = RpcScriptTests.Run("scripts/perf-report.cs", "native", valid, "10");
    RpcScriptTests.Assert(result.Code == 0 && !result.Output.Contains(managed) && result.Output.Contains("rocksdb::DBImpl::BackgroundCall") && result.Output.Contains("[unknown] (librocksdb.so)"), result.ToString());
});
tests.Case("inclusive totals deduplicate recursion", () =>
{
    var path = tests.Write("recursion.folded", "root;recursive;recursive;leaf 5\nroot;leaf 2\n");
    var (counts, total) = Profiles.Aggregate(path, true);
    RpcScriptTests.Assert(total == 7 && counts["recursive"] == 5 && counts["leaf"] == 7, "recursion double counted");
});
tests.Case("aggregation counts samples without a stack", () =>
{
    var path = tests.Write("stackless.folded", "root;Hot Path 5\n 5\n");
    var (counts, total) = Profiles.Aggregate(path, false);
    RpcScriptTests.Assert(total == 10 && counts.GetValueOrDefault("Hot Path") == 5 &&
        counts.GetValueOrDefault("") == 5, "stackless sample was not included in the frame counts and total");
});
tests.Case("total label and truncation preserve method tail", () =>
{
    var path = tests.Write("long.folded", $"root;{new string('x', 150)}::MethodNameTailForDiscrimination(int32) 5\n");
    foreach (var view in new[] { "top", "total" })
    {
        var result = RpcScriptTests.Run("scripts/perf-report.cs", view, path, "1");
        RpcScriptTests.Assert(result.Code == 0 && result.Output.Contains(view == "top" ? "Self %" : "Total %") && result.Output.Contains("MethodNameTailForDiscrimination"), result.ToString());
    }
});
var before = tests.Write("before.folded", "root;Negative 50\nroot;Middle 10\nroot;Positive 10\nroot;Other 20\nroot;Small 10\n");
var after = tests.Write("after.folded", "root;Negative 5\nroot;Middle 10\nroot;Positive 55\nroot;Other 20\nroot;Small 10\n");
foreach (var (limit, expected) in new[] { (1, 2), (3, 4) })
    tests.Case($"comparison limit {limit} preserves both tails", () =>
    {
        var result = RpcScriptTests.Run("scripts/perf-report.cs", "compare", before, after, limit.ToString());
        RpcScriptTests.Assert(result.Code == 0 && ComparisonRowRegex().Matches(result.Output).Count == expected && result.Output.Contains("Negative") && result.Output.Contains("Positive") && result.Output.Contains("..."), result.ToString());
    });
tests.Case("profile comparison ignores padding before the sample count", () =>
{
    var first = tests.Write("unpadded.folded", "root;Hot Path 5\n");
    var second = tests.Write("padded.folded", "root;Hot Path    5\n");
    var result = RpcScriptTests.Run("scripts/perf-report.cs", "compare", first, second, "2");
    var rows = ComparisonRowRegex().Matches(result.Output);
    RpcScriptTests.Assert(result.Code == 0 && rows.Count == 1 &&
        rows[0].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is ["100.00%", "100.00%", "+0.00"] &&
        result.Output.Contains("Hot Path"), result.ToString());
});
tests.Case("aggregation ignores tabs and mixed padding before the sample count", () =>
{
    var path = tests.Write("mixed-padding.folded", "root;Hot Path 5\nroot;Hot Path\t\t3\nroot;Hot Path \t 2\n");
    var (counts, total) = Profiles.Aggregate(path, false);
    RpcScriptTests.Assert(total == 10 && counts.GetValueOrDefault("Hot Path") == 10, "padding split or dropped samples");
});
foreach (var (name, contents) in new[] { ("empty", ""), ("whitespace", " \t\n\n"), ("zero", ".NET;Frame 0\n") })
    tests.Case($"validator rejects {name}", () =>
    {
        var result = RpcScriptTests.Run("scripts/validate-folded-profile.cs", tests.Write(name + ".folded", contents));
        RpcScriptTests.Assert(result.Code != 0 && result.Error.Contains("no positive-sample stack"), result.ToString());
    });
foreach (var (name, contents, code, split) in new[]
{
    ("unknown", ".NET;[unknown] (libcoreclr.so) 7\n", 1, "unknown=7 (100.00%)"),
    ("native", ".NET;rocksdb::DBImpl::BackgroundCall 5\n", 1, "native=5 (100.00%)"),
    ("mixed", $".NET;{managed} 5\n.NET;rocksdb::DBImpl::BackgroundCall 3\n.NET;[unknown] (libcoreclr.so) 2\n", 0, "managed=5 (50.00%), native=3 (30.00%), unknown=2 (20.00%)")
})
    tests.Case($"validator reports {name} leaf split", () =>
    {
        var result = RpcScriptTests.Run("scripts/validate-folded-profile.cs", tests.Write(name + ".folded", contents));
        RpcScriptTests.Assert(result.Code == code && result.Output.Contains(split), result.ToString());
    });
foreach (var view in new[] { "top", "total", "native", "compare" })
    tests.Case($"{view} rejects zero counts", () =>
    {
        var zero = tests.Write("zero.folded", "root;Frame 0\n");
        var result = view == "compare" ? RpcScriptTests.Run("scripts/perf-report.cs", view, valid, zero) : RpcScriptTests.Run("scripts/perf-report.cs", view, zero);
        RpcScriptTests.Assert(result.Code != 0 && result.Error.Contains("no positive sample counts"), result.ToString());
    });
tests.Case("profile comparison keeps distinct punctuation under UTF8 locale", () =>
{
    var colon = "instance void [Nethermind.Evm] Namespace.Type::Method(int32)";
    var spaced = "instance void [Nethermind.Evm] Namespace Type Method(int32)";
    var first = tests.Write("locale-before.folded", $"root;{colon} 50\nroot;{spaced} 50\n");
    var second = tests.Write("locale-after.folded", $"root;{colon} 25\nroot;{spaced} 75\n");
    var previous = Environment.GetEnvironmentVariable("LC_ALL");
    try
    {
        Environment.SetEnvironmentVariable("LC_ALL", "en_US.utf8");
        var result = RpcScriptTests.Run("scripts/perf-report.cs", "compare", first, second, "2");
        RpcScriptTests.Assert(result.Code == 0 && result.Output.Contains(colon, StringComparison.Ordinal) && result.Output.Contains(spaced, StringComparison.Ordinal), result.ToString());
    }
    finally { Environment.SetEnvironmentVariable("LC_ALL", previous); }
});
tests.Complete();

partial class Program
{
    [GeneratedRegex(@"\s\d+\.\d+%\s+\d+\.\d+%\s+[+-]\d+\.\d+")]
    private static partial Regex ComparisonRowRegex();
}
