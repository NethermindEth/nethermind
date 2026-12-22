// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Eez.Attester;

internal static class ChainConfigLoader
{
    internal static (ISpecProvider Specs, EezChainRules Rules, NativeGenesisSnapshot? Native, ulong GasLimit) LoadProfile(string path)
    {
        JsonNode document = JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidDataException($"{path} is empty");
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
}
