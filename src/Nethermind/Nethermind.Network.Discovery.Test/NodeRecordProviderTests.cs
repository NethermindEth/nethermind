// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Network.Config;
using Nethermind.Network.Enr;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test;

public class NodeRecordProviderTests
{
    [TestCase(DiscoveryVersion.V4, true, false)]
    [TestCase(DiscoveryVersion.V5, true, true)]
    [TestCase(DiscoveryVersion.All, true, true)]
    [TestCase(DiscoveryVersion.V4, false, false)]
    [TestCase(DiscoveryVersion.V5, false, false)]
    [TestCase(DiscoveryVersion.All, false, false)]
    public async Task GetCurrentAsync_ShouldAdvertiseTopicDiscoveryOnlyWhenDiscv5TopicDiscoveryEnabled(
        DiscoveryVersion discoveryVersion,
        bool enableTopicDiscovery,
        bool expected)
    {
        NetworkConfig networkConfig = new()
        {
            ExternalIp = IPAddress.Loopback.ToString()
        };
        NodeRecordProvider provider = new(
            new InsecureProtectedPrivateKey(TestItem.PrivateKeyA),
            new FixedIpResolver(networkConfig),
            new EthereumEcdsa(0),
            networkConfig,
            new DiscoveryConfig { DiscoveryVersion = discoveryVersion, EnableTopicDiscovery = enableTopicDiscovery });

        NodeRecord record = await provider.GetCurrentAsync(CancellationToken.None);

        Assert.That(record.HasEntry(EnrContentKey.TopicDiscovery), Is.EqualTo(expected));
        if (expected)
        {
            Assert.That(record.GetValue<int>(EnrContentKey.TopicDiscovery), Is.EqualTo(TopicDiscoveryEntry.SupportedVersion));
        }
    }
}
