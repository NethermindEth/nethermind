// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Eez.Attester;

internal static class ChainConfigLoader
{
    /// <param name="forkPath">The fork file of a chain that continues a Gnosis database; the node loads the same file.</param>
    internal static (ISpecProvider Specs, EezChainRules Rules, NativeGenesisSnapshot? Native, ulong GasLimit) LoadProfile(string path, string? forkPath = null)
    {
        if (forkPath is not null) return LoadFork(path, forkPath);

        JsonNode document = JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidDataException($"{path} is empty");
        if (document["engine"] is not null)
            throw new InvalidDataException($"{path} is an AuRa chain spec, which an attester follows only with the fork file the node uses");
        if (document["config"]?["rollupX"] is JsonObject rollup &&
            (rollup.ContainsKey("feeCollector") || rollup.ContainsKey("historyUpdateOffset")))
        {
            NativeGenesisSnapshot native = NativeGenesisSnapshot.Load(File.ReadAllBytes(path));
            return (native.Specs, native.Rules, native, native.GasLimit);
        }
        EezChainRules rules = EezChainRules.FromGenesis(JsonSerializer.SerializeToElement(document));
        ChainSpec spec = new GethGenesisLoader(new EthereumJsonSerializer()).Load(new MemoryStream(Encoding.UTF8.GetBytes(document.ToJsonString())));
        ulong gasLimit = spec.Genesis?.GasLimit ?? throw new InvalidDataException("EEZ requires a genesis block.");
        return (new EezSpecProvider(new ChainSpecBasedSpecProvider(spec), rules), rules, null, gasLimit);
    }

    /// <summary>The Gnosis chain spec, loaded as the node loads it, and the rules of the fork file, their only source.</summary>
    private static (ISpecProvider Specs, EezChainRules Rules, NativeGenesisSnapshot? Native, ulong GasLimit) LoadFork(string path, string forkPath)
    {
        LoadAuRaEngineParameters();
        EezChainRules rules = ForkAnchorFile.LoadRules(forkPath);
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(path);
        ChainSpecBasedSpecProvider legacy = new(chainSpec);
        if (rules.Fork!.SharesLegacyForkTimestamp(legacy))
            throw new InvalidDataException($"{forkPath}: {rules.Fork.LegacyForkTimestampError}");
        return (new EezSpecProvider(legacy, rules), rules, null, EezChainRules.Rollup0BlockGasLimit);
    }

    private static void LoadAuRaEngineParameters() => RuntimeHelpers.RunClassConstructor(typeof(AuRaChainSpecEngineParameters).TypeHandle);
}
