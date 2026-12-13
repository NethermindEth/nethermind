// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using NUnit.Framework;

namespace Nethermind.DocGen.Test;

public class NetworksGeneratorTests
{
    private static readonly Lazy<IReadOnlyList<NetworksGenerator.Network>> _networks = new(NetworksGenerator.GetNetworks);

    [TestCase("mainnet", 1ul, "L1", "Proof of stake", true, "mainnet_archive", new[] { "mainnet_aztec" })]
    [TestCase("poacore", 99ul, "L1", "AuRa (proof of authority)", false, "poacore_archive", new[] { "poacore_validator" })]
    [TestCase("linea-mainnet", 59144ul, "L2", "Clique (proof of authority)", false, "linea-mainnet_archive", new string[0])]
    [TestCase("linea-sepolia", 59141ul, "L2", "Clique (proof of authority)", false, "linea-sepolia_archive", new string[0])]
    [TestCase("taiko-alethia", 167000ul, "L2", "Taiko", true, null, new string[0])]
    [TestCase("spaceneth", 99ul, "Development", "NethDev", false, null, new[] { "spaceneth_persistent" })]
    public void Lists_a_preset_with_its_chain_and_variants(
        string preset, ulong chainId, string layer, string consensus, bool engineApi, string? archivePreset, string[] otherPresets)
    {
        NetworksGenerator.Network network = _networks.Value.Single(n => n.Preset == preset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(network.ChainId, Is.EqualTo(chainId));
            Assert.That(network.Layer.ToString(), Is.EqualTo(layer));
            Assert.That(network.Consensus, Is.EqualTo(consensus));
            Assert.That(network.EngineApi, Is.EqualTo(engineApi));
            Assert.That(network.ArchivePreset, Is.EqualTo(archivePreset));
            Assert.That(network.OtherPresets, Is.EqualTo(otherPresets));
        }
    }

    [Test]
    public void Lists_no_test_fixture_preset_without_chain_or_variant([Values("AuraTest", "none", "mainnet_archive", "spaceneth_persistent")] string preset) =>
        Assert.That(_networks.Value.Select(n => n.Preset), Does.Not.Contain(preset));

    [Test]
    public void Lists_every_linea_preset_as_layer_2() =>
        Assert.That(_networks.Value.Where(n => n.Preset.StartsWith("linea-", StringComparison.Ordinal)).Select(n => n.Layer),
            Is.Not.Empty.And.All.EqualTo(NetworksGenerator.Layer.L2));

    [Test]
    public void Lists_each_preset_once_in_order() =>
        Assert.That(_networks.Value.Select(n => n.Preset), Is.Unique.And.Ordered.Using((IComparer)StringComparer.OrdinalIgnoreCase));
}
