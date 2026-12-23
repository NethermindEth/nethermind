// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Ethereum.Ssz.Test;
using Ethereum.Test.Base;

namespace Ethereum.ConsensusSpec.Test;

public enum ConsensusPreset
{
    Minimal,
    Mainnet,
}

public static class ConsensusSpecArchive
{
    public const string Version = "v1.7.0-beta.4";

    /// <summary>The release that the <c>fork</c> and <c>transition</c> suites come from.</summary>
    /// <remarks>
    /// Its <c>upgrade_to_gloas</c> unsets the fork slot's payload availability (ethereum/consensus-specs#5808) and funds builders
    /// only from builder-credential deposits (ethereum/consensus-specs#5736), as the node does. The <see cref="Version"/>
    /// vectors of these two suites predate both changes.
    /// </remarks>
    public const string UpgradeVersion = "v1.7.0-beta.5";

    // Controls full-suite enumeration; required operation cases run regardless.
    public static bool MainnetEnabled { get; } =
        Environment.GetEnvironmentVariable("NETHERMIND_CONSENSUS_SPEC_MAINNET") == "1";

    private static readonly Dictionary<(ConsensusPreset, string), string> Roots = [];
    private static readonly Lock RootsLock = new();

    public static readonly string[] StateTransitionForks = ["electra", "fulu", "gloas"];

    /// <summary>The forks that are only replayed, and Fulu, which the last of them upgrades to.</summary>
    public static readonly string[] LegacyForks = ["phase0", "altair", "bellatrix", "capella", "deneb", "electra", "fulu"];

    private static readonly string[] AllStateTransitionForks = [.. LegacyForks, "gloas"];

    public static readonly string[] ForkUpgradeForks = ["gloas"];

    public static readonly string[] TransitionForks = ["gloas"];

    // Extract complete suites: fork-choice steps reference additional SSZ files.
    private static readonly (string Suite, string[]? Forks)[] ExtractedSuites =
    [
        ("ssz_static", null),
        ("operations", AllStateTransitionForks),
        ("epoch_processing", AllStateTransitionForks),
        ("sanity", AllStateTransitionForks),
        ("fork_choice", ["fulu", "gloas"]),
        ("fast_confirmation", ["fulu", "gloas"]),
        ("fork", ForkUpgradeForks),
        ("transition", TransitionForks),
        ("networking", ["fulu", "gloas"]),
        ("finality", AllStateTransitionForks),
        ("random", AllStateTransitionForks),
        ("rewards", AllStateTransitionForks),
        ("shuffling", ["phase0"]),
        ("merkle_proof", ["electra", "fulu"]),
        ("light_client", StateTransitionForks),
        ("sync", ["fulu"]),
        ("genesis", null),
    ];

    private static readonly (string Suite, string[]? Forks)[] UpgradeSuites =
    [
        ("fork", AllStateTransitionForks),
        ("transition", AllStateTransitionForks),
    ];

    // Invalidate narrower cached extractions, which would silently pass new suites with zero vectors.
    public static readonly string ExtractionTag = TagOf(ExtractedSuites);

    private static string TagOf((string Suite, string[]? Forks)[] suites) => string.Join(";",
        suites.Select(s => $"{s.Suite}={(s.Forks is null ? "*" : string.Join(",", s.Forks))}"));

    private static bool ShouldExtract(string entryPath, (string Suite, string[]? Forks)[] suites)
    {
        int firstSlash = entryPath.IndexOf('/');
        if (firstSlash < 0) return false;
        // entryPath looks like "tests/{preset}/{fork}/{suite}/...".
        string[] parts = entryPath.Split('/');
        if (parts.Length < 4 || parts[0] != "tests") return false;
        string fork = parts[2];
        string suite = parts[3];

        foreach ((string Suite, string[]? Forks) extracted in suites)
        {
            if (extracted.Suite == suite)
                return extracted.Forks is null || Array.IndexOf(extracted.Forks, fork) >= 0;
        }
        return false;
    }

    public static string GetRoot(ConsensusPreset preset) => GetRoot(preset, Version, ExtractedSuites, preset == ConsensusPreset.Mainnet
        ? "67762986572372a08d3b182535aa760433c86e174e14e0bbd756f350dd19398c"
        : "26d09aea70c62ed235a120a95082d544ab1c2e6fe36bd35ea1bd5da62f3b7b68");

    private static string GetUpgradeRoot(ConsensusPreset preset) => GetRoot(preset, UpgradeVersion, UpgradeSuites, preset == ConsensusPreset.Mainnet
        ? "b11803f2fbbf5a01910c06d37e7001f32e8ce9c16d52ee78d2cb60ddfe52d775"
        : "d27cebe9faf09dc688abd6fd046434b45a13687e3b2c7bae18fe750ac58f3bc5");

    private static string GetRoot(ConsensusPreset preset, string version, (string Suite, string[]? Forks)[] suites, string sha256)
    {
        lock (RootsLock)
        {
            if (Roots.TryGetValue((preset, version), out string? cached))
                return cached;

            string archiveName = preset == ConsensusPreset.Mainnet ? "mainnet.tar.gz" : "minimal.tar.gz";
            string suiteName = preset == ConsensusPreset.Mainnet ? "ConsensusMainnet" : "ConsensusMinimal";
            string root = TestFixtureDownloader.EnsureDownloaded(
                suiteName, SszConsensusTestLoader.ArchiveUrlTemplate, version, archiveName, entryPath => ShouldExtract(entryPath, suites), TagOf(suites), sha256);
            Roots[(preset, version)] = root;
            return root;
        }
    }

    public static string PresetDirName(ConsensusPreset preset) => preset == ConsensusPreset.Mainnet ? "mainnet" : "minimal";

    public static string? SuitePath(ConsensusPreset preset, string fork, string suite)
    {
        string root = UpgradeSuites.Any(s => s.Suite == suite) ? GetUpgradeRoot(preset) : GetRoot(preset);
        string path = Path.Combine(root, "tests", PresetDirName(preset), fork, suite);
        return Directory.Exists(path) ? path : null;
    }

    public static IEnumerable<string> SubDirs(string? path)
    {
        if (path is null || !Directory.Exists(path))
            yield break;

        foreach (string dir in Directory.GetDirectories(path))
            yield return dir;
    }

    public static IEnumerable<string> LeafDirs(string? path, string marker)
    {
        if (path is null || !Directory.Exists(path))
            yield break;

        foreach (string dir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (File.Exists(Path.Combine(dir, marker)))
                yield return dir;
        }
    }
}
