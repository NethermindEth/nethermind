// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Config.Test;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Receipts;

public class ReceiptConfigTests
{
    /// <remarks>
    /// <c>StandardConfigTests.ForEachProperty</c> globs only <c>Nethermind.JsonRpc.dll</c>, so a config
    /// declared in <c>Nethermind.Blockchain.dll</c> is free to drift from its documented defaults - which
    /// are what the docs publish and what an operator reads before overriding one.
    /// </remarks>
    [TestCaseSource(nameof(PropertyNames))]
    public void Documented_default_matches_the_implementation(string propertyName)
    {
        PropertyInfo property = typeof(IReceiptConfig).GetProperty(propertyName)!;
        ConfigItemAttribute? attribute = property.GetCustomAttribute<ConfigItemAttribute>();
        Assert.That(attribute, Is.Not.Null, "every config property is published, so every one needs a documented default");

        StandardConfigTests.CheckDefault(property, new ReceiptConfig());
    }

    [Test]
    public void Earlier_direct_implementations_use_defaults_for_new_cache_options()
    {
        IReceiptConfig config = new EarlierReceiptConfig();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.ReceiptsCacheSize, Is.EqualTo(128));
            Assert.That(config.TxLookupCacheSize, Is.EqualTo(65536));
        }
    }

    private static IEnumerable<string> PropertyNames() => typeof(IReceiptConfig).GetProperties().Select(static p => p.Name);

    private sealed class EarlierReceiptConfig : IReceiptConfig
    {
        public bool StoreReceipts { get; set; }
        public bool DeriveFromState { get; set; }
        public bool ReceiptsMigration { get; set; }
        public int ReceiptsMigrationDegreeOfParallelism { get; set; }
        public bool ForceReceiptsMigration { get; set; }
        public bool CompactReceiptStore { get; set; }
        public bool StoreTxHashes { get; set; }
        public bool CompactTxIndex { get; set; }
        public ulong? TxLookupLimit { get; set; }
        public bool DeferredPersistence { get; set; }
        public int MaxDeferredWrites { get; set; }
        public int MaxBlockDepth { get; set; }
    }
}
