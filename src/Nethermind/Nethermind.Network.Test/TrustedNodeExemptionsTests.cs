// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Network.Test;

[Parallelizable(ParallelScope.Self)]
public class TrustedNodeExemptionsTests
{
    [Test]
    public async Task IsExempt_tracks_loaded_added_and_removed_nodes()
    {
        using TempPath file = TempPath.GetTempFile();
        Enode enode = new(TestItem.PublicKeyB, IPAddress.Parse("8.8.8.2"), 30303);
        await System.IO.File.WriteAllTextAsync(file.Path, System.Text.Json.JsonSerializer.Serialize(new[] { enode.ToString() }));
        TrustedNodesManager manager = new(file.Path, LimboLogs.Instance);
        TrustedNodeExemptions exemptions = new(manager);

        Assert.That(exemptions.IsExempt(enode.PublicKey), Is.False, "trusted nodes are not active before InitAsync");

        await manager.InitAsync();
        Assert.That(exemptions.IsExempt(enode.PublicKey), Is.True, "nodes loaded from the trusted nodes file are exempt");

        await manager.RemoveAsync(enode, updateFile: false);
        Assert.That(exemptions.IsExempt(enode.PublicKey), Is.False, "removing a trusted node revokes its exemption");

        await manager.AddAsync(enode, updateFile: false);
        Assert.That(exemptions.IsExempt(enode.PublicKey), Is.True, "adding a trusted node grants its exemption");
    }
}
