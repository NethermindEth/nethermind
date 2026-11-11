// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Config;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Init.Modules;
using Nethermind.Logging;
using Nethermind.Merge.AuRa.Withdrawals;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.LightClient;

internal sealed partial class ExecutionPeerTransport
{
    private static ChainSpec LoadChainSpec(string network, ILogManager logManager, out Hash256 genesisHash)
    {
        _ = typeof(AuRaChainSpecEngineParameters).Assembly;
        TypeDiscovery.Initialize();
        string chainSpecFile;
        (chainSpecFile, genesisHash) = network switch
        {
            "mainnet" => ("foundation.json", KnownHashes.MainnetGenesis),
            "hoodi" => ("hoodi.json", KnownHashes.HoodiGenesis),
            "sepolia" => ("sepolia.json", KnownHashes.SepoliaGenesis),
            "gnosis" => ("gnosis.json", KnownHashes.GnosisGenesis),
            _ => throw new ArgumentException("Supported networks: mainnet, hoodi, sepolia, gnosis.", nameof(network)),
        };
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), logManager)
            .LoadEmbeddedOrFromFile(chainSpecFile);
        if (network == "gnosis") AuRaChainSpecLoader.ProcessChainSpec(chainSpec);
        return chainSpec;
    }

    private static void RegisterModules(ContainerBuilder builder, ChainSpec chainSpec, IConfigProvider config, ILogManager logs, bool isGnosis)
    {
        builder.RegisterModule(new NethermindModule(chainSpec, config, logs));
        if (isGnosis)
        {
            builder.AddModule(new AuRaHeaderModule())
                .AddSingleton(chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<AuRaChainSpecEngineParameters>())
                .AddModule(new AuRaWithdrawalModule());
        }
    }

    static partial void CopyPlatformHeaderFields(BlockHeader copy)
    {
        if (copy is AuRaBlockHeader { AuRaSignature: { } signature } aura)
            aura.AuRaSignature = signature.AsSpan().ToArray();
    }
}
