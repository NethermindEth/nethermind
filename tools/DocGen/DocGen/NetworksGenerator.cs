// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Spectre.Console;

namespace Nethermind.DocGen;

/// <summary>
/// Generates the supported networks page from the built-in configurations, or presets, and their chain specifications,
/// the same files the <c>--config</c> option loads.
/// </summary>
internal static class NetworksGenerator
{
    // Chain specification fixtures for tests rather than networks
    private static readonly string[] _excludedPresets = ["AuraTest"];

    // Rollups whose chain specification declares an L1 engine, Clique
    private static readonly string[] _rollupsWithoutRollupEngine = ["linea-mainnet", "linea-sepolia"];

    internal enum Layer { L1, L2, Development }

    internal sealed record Network(
        string Preset,
        string Name,
        ulong ChainId,
        ulong NetworkId,
        string Consensus,
        Layer Layer,
        bool EngineApi,
        string? ArchivePreset,
        IReadOnlyList<string> OtherPresets);

    internal static void Generate(string path)
    {
        path = Path.Join(path, "docs", "get-started", "running-node");

        IReadOnlyList<Network> networks = GetNetworks();
        string fileName = Path.Join(path, "supported-networks.md");

        using (StreamWriter file = new(File.Open(fileName, FileMode.Create)))
        {
            file.NewLine = "\n";
            WriteMarkdown(file, networks);
        }

        AnsiConsole.MarkupLine($"[green]Generated[/] {fileName} with {networks.Count} networks");
    }

    /// <summary>
    /// Gets a network per preset, ordered by preset, with the variants of the preset, such as <c>mainnet_archive</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">An override names no network preset.</exception>
    internal static IReadOnlyList<Network> GetNetworks()
    {
        // Like the runner, add the presets plugins ship
        foreach (System.Reflection.Assembly plugin in NethermindAssemblies.GetExportedTypes()
            .Where(t => !t.IsInterface && typeof(INethermindPlugin).IsAssignableFrom(t))
            .Select(t => t.Assembly)
            .Distinct())
            BuiltInConfigs.AddFrom(plugin);

        IReadOnlyList<string> presets = BuiltInConfigs.Names;
        HashSet<string> presetNames = [with(StringComparer.OrdinalIgnoreCase), .. presets];
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        Dictionary<string, ChainSpec> chainSpecs = [with(StringComparer.Ordinal)];
        List<Network> networks = [];

        foreach (string preset in presets)
        {
            // A variant, such as `mainnet_archive`, is listed with its base preset
            int separator = preset.IndexOf('_', StringComparison.Ordinal);

            if (_excludedPresets.Contains(preset) || (separator > 0 && presetNames.Contains(preset[..separator])) ||
                ReadChainSpecPath(preset) is not { } chainSpecPath)
                continue;

            if (!chainSpecs.TryGetValue(chainSpecPath, out ChainSpec? chainSpec))
                chainSpecs[chainSpecPath] = chainSpec = loader.LoadEmbeddedOrFromFile(chainSpecPath);

            List<string> variants = [.. presets.Where(p => p.StartsWith($"{preset}_", StringComparison.OrdinalIgnoreCase))];
            string? archive = variants.FirstOrDefault(v => v.Equals($"{preset}_archive", StringComparison.OrdinalIgnoreCase));

            networks.Add(new(
                preset,
                chainSpec.Name ?? preset,
                chainSpec.ChainId,
                chainSpec.NetworkId,
                GetConsensus(chainSpec),
                GetLayer(preset, chainSpec),
                chainSpec.SealEngineType is SealEngineType.Taiko || chainSpec.TerminalTotalDifficulty is not null,
                archive,
                [.. variants.Where(v => v != archive)]));
        }

        // Fail rather than skip an override that no longer matches a preset
        string[] stale = [
            .. _excludedPresets.Where(p => !presetNames.Contains(p)).Select(p => $"excluded preset {p}"),
            .. _rollupsWithoutRollupEngine.Where(p => !networks.Any(n => n.Preset == p)).Select(p => $"rollup preset {p}")];

        if (stale.Length != 0)
            throw new InvalidOperationException($"Stale DocGen network overrides: {string.Join(", ", stale)}");

        return networks;
    }

    private static string? ReadChainSpecPath(string preset)
    {
        using Stream stream = BuiltInConfigs.Open(preset)!;

        return new JsonConfigSource(stream).GetRawValue(nameof(IInitConfig)[1..], nameof(IInitConfig.ChainSpecPath)).Value;
    }

    private static Layer GetLayer(string preset, ChainSpec chainSpec) => chainSpec.SealEngineType switch
    {
        SealEngineType.Taiko => Layer.L2,
        SealEngineType.NethDev => Layer.Development,
        _ => _rollupsWithoutRollupEngine.Contains(preset) ? Layer.L2 : Layer.L1
    };

    private static string GetConsensus(ChainSpec chainSpec) => chainSpec.SealEngineType switch
    {
        SealEngineType.Taiko => "Taiko",
        // A terminal total difficulty means the chain moved to proof of stake, whatever engine it started with
        _ when chainSpec.TerminalTotalDifficulty is not null => "Proof of stake",
        SealEngineType.AuRa => "AuRa (proof of authority)",
        SealEngineType.Clique => "Clique (proof of authority)",
        _ => chainSpec.SealEngineType
    };

    private static void WriteMarkdown(StreamWriter file, IReadOnlyList<Network> networks)
    {
        file.WriteLine($"""
            ---
            title: Supported networks
            sidebar_label: Supported networks
            description: {MdxText.YamlString($"The {networks.Count} networks Nethermind {NethermindAssemblies.Version} has built-in configurations for, with chain IDs, consensus engines, and archive presets.")}
            ---

            Nethermind {NethermindAssemblies.Version} ships a built-in configuration, or preset, for each network below. Pass the preset name to `-c` (`--config`), for example `-c {(networks.Any(n => n.Preset == "mainnet") ? "mainnet" : networks[0].Preset)}`. A preset with an archive variant runs as an archive node with `-c <preset>_archive`.

            The table is generated from the presets and chain specifications bundled with the client.

            """);

        foreach (Layer layer in Enum.GetValues<Layer>())
        {
            List<Network> group = networks.Where(n => n.Layer == layer).ToList();

            if (group.Count == 0)
                continue;

            file.WriteLine($"""
                ## {layer switch { Layer.L1 => "Layer 1 networks", Layer.L2 => "Layer 2 networks", _ => "Development networks" }}

                | Network | Preset | Chain ID | Network ID | Consensus | Engine API | Archive preset | Other presets |
                | --- | --- | ---: | ---: | --- | --- | --- | --- |
                """);

            foreach (Network n in group)
            {
                file.WriteLine(
                    $"| {MdxText.Escape(n.Name.Replace("|", "\\|", StringComparison.Ordinal))} | `{n.Preset}` | {n.ChainId} | {n.NetworkId} | {n.Consensus} | " +
                    $"{(n.EngineApi ? "Yes" : "No")} | {(n.ArchivePreset is null ? "-" : $"`{n.ArchivePreset}`")} | " +
                    $"{(n.OtherPresets.Count == 0 ? "-" : string.Join(", ", n.OtherPresets.Select(p => $"`{p}`")))} |");
            }

            file.WriteLine();
        }

        file.WriteLine("""
            _Engine API_ is _Yes_ for a network whose node follows a consensus client, or a rollup client on layer 2, through the Engine API.
            """);
    }
}
