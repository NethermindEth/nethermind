// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;

namespace Nethermind.LightClient.Test;

public class VerifiedCacheTests
{
    [Test]
    public void Capacity_must_be_positive([Values(-1, 0)] long capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedMemoryCache(capacity));

    [Test]
    public void Verified_cache_admits_large_entries_after_warming_and_evicts_least_recently_used(
        [Values(1024L, BoundedMemoryCache.Capacity)] long capacity)
    {
        using BoundedMemoryCache cache = new(capacity);
        for (int i = 0; i < 32; i++) cache.Set(i, i, capacity / 32);
        bool foundFirst = cache.TryGetValue(0, out int first);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundFirst, Is.True);
            Assert.That(first, Is.Zero);
        }
        cache.Set("large", 42, capacity / 2);
        bool foundRetained = cache.TryGetValue(0, out int retained);
        bool foundEvicted = cache.TryGetValue(1, out int _);
        bool foundLarge = cache.TryGetValue("large", out int large);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundRetained, Is.True);
            Assert.That(retained, Is.Zero);
            Assert.That(foundEvicted, Is.False);
            Assert.That(foundLarge, Is.True);
            Assert.That(large, Is.EqualTo(42));
        }
        cache.Set("large", 43, capacity);
        cache.Set("oversized", 99, capacity + 1);
        bool foundOld = cache.TryGetValue(0, out int _);
        bool foundReplaced = cache.TryGetValue("large", out int replaced);
        bool foundOversized = cache.TryGetValue("oversized", out int _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundOld, Is.False);
            Assert.That(foundReplaced, Is.True);
            Assert.That(replaced, Is.EqualTo(43));
            Assert.That(foundOversized, Is.False);
        }
    }

    [Test]
    public async Task Payload_eviction_refetches_only_the_least_recently_used_value()
    {
        await using PayloadCache<int> cache = new(static _ => 1024, CancellationToken.None, cacheCapacity: 2048);
        Hash256 first = Keccak.Compute("first");
        Hash256 second = Keccak.Compute("second");
        Hash256 third = Keccak.Compute("third");
        int firstValue = await cache.GetAsync(first, _ => Task.FromResult(11), CancellationToken.None);
        int secondValue = await cache.GetAsync(second, _ => Task.FromResult(22), CancellationToken.None);
        int firstCached = await cache.GetAsync(first, _ => throw new AssertionException("The first entry must still be cached."), CancellationToken.None);
        int thirdValue = await cache.GetAsync(third, _ => Task.FromResult(33), CancellationToken.None);
        int firstRetained = await cache.GetAsync(first, _ => throw new AssertionException("Reading the first entry must protect it from eviction."), CancellationToken.None);
        int secondRefetched = await cache.GetAsync(second, _ => Task.FromResult(23), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstValue, Is.EqualTo(11));
            Assert.That(secondValue, Is.EqualTo(22));
            Assert.That(firstCached, Is.EqualTo(11));
            Assert.That(thirdValue, Is.EqualTo(33));
            Assert.That(firstRetained, Is.EqualTo(11));
            Assert.That(secondRefetched, Is.EqualTo(23));
        }
    }
}
