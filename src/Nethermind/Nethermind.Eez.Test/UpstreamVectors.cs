// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

/// <summary>Resolves test vectors inside the upstream eez-rollup0 and eez-rollupX checkouts at the pinned revisions.</summary>
internal static class UpstreamVectors
{
    public const string Rollup0 = "eez-rollup0/";
    public const string RollupXRoot = "eez-rollupX";
    public const string RollupX = RollupXRoot + "/";
    public const string Rollup0Stateless = Rollup0 + "provers/stateless-ecdsa/crates/eez-prover-stateless/tests/fixtures/";
    public const string RollupXSigner = RollupX + "crates/eez-proof-signer/tests/fixtures/";
    public const string Rollup0Variable = "EEZ_UPSTREAM_ROLLUP0_DIR";
    public const string RollupXVariable = "EEZ_UPSTREAM_ROLLUPX_DIR";

    public static string PathOf(string path) => TryPathOf(path) ?? throw new ArgumentException("not an upstream vector path", nameof(path));

    public static IEnumerable<TestCaseData> Cases(string path, Func<IEnumerable<TestCaseData>> cases, params object?[] placeholder) =>
        IsSelected(path) || IsRequired ? cases() : [new TestCaseData(placeholder).Ignore($"{VariableOf(path)} is not set")];

    public static bool IsSelected(string path) => VariableOf(path) is { } variable && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable));

    public static string? TryPathOf(string path)
    {
        string? variable = VariableOf(path);
        if (variable is null) return null;
        string root = Root(Environment.GetEnvironmentVariable(variable), IsRequired, variable);
        return Path.Combine(root, path[(path.IndexOf('/') + 1)..]);
    }

    private static bool IsRequired => Environment.GetEnvironmentVariable("EEZ_REQUIRE_UPSTREAM_VECTORS") == "true";

    private static string? VariableOf(string path) =>
        path.StartsWith(Rollup0, StringComparison.Ordinal) ? Rollup0Variable
        : path.StartsWith(RollupX, StringComparison.Ordinal) ? RollupXVariable : null;

    internal static string Root(string? root, bool required, string variable)
    {
        if (!string.IsNullOrEmpty(root)) return root;
        string message = $"{variable} does not name an upstream checkout at the pinned revision";
        throw required ? new AssertionException(message) : new IgnoreException(message);
    }
}
