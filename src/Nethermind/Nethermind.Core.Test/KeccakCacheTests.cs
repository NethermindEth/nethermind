// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using NUnit.Framework;

namespace Nethermind.Core.Test
{
    [TestFixture]
    public class KeccakCacheTests
    {
        private const string ChildMode = "NETHERMIND_KECCAK_CACHE_TEST";

        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255", Justification = "Configures the isolated Keccak cache child before NUnit discovers tests.")]
        internal static void ConfigureChildCache()
        {
            string? mode = Environment.GetEnvironmentVariable(ChildMode);
            int? bits = mode switch
            {
                "bits17" => 17,
                "bits20" or "compactOverride" => 20,
                _ => null
            };

            if (bits is int selectedBits && !KeccakCache.Configuration.TrySetBucketBits(selectedBits))
                throw new InvalidOperationException($"Could not configure the Keccak cache to {selectedBits} bits before test discovery.");

            if (mode is not null)
            {
                // Run the child checks before the test platform starts: NUnit discovery of this assembly alone
                // takes seconds, and the parent spawns a child per variant within its CancelAfter budget.
                int exitCode = 0;
                try { AssertChildCache(mode); }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"{mode}: {e}");
                    exitCode = 1;
                }
                Environment.Exit(exitCode);
            }
        }

        private static void AssertChildCache(string mode)
        {
            bool compact = mode is "compact" or "compactOverride";
            int expectedCapacity = mode switch
            {
                "compact" or "compactOverride" => 1 << 15,
                "bits17" => 1 << 17,
                "bits20" => 1 << 20,
                "default" or "invalid" or "late" => 1 << 19,
                _ => throw new UnreachableException()
            };

            int? configuredBits = mode switch
            {
                "bits17" => 17,
                "bits20" or "compactOverride" => 20,
                _ => null
            };
            if (configuredBits is int bits)
                Assert.That(KeccakCache.Configuration.TrySetBucketBits(bits), Is.False);
            else if (mode == "invalid")
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(() => KeccakCache.Configuration.TrySetBucketBits(15), Throws.TypeOf<ArgumentOutOfRangeException>());
                    Assert.That(() => KeccakCache.Configuration.TrySetBucketBits(27), Throws.TypeOf<ArgumentOutOfRangeException>());
                }
            }
            else if (mode == "late")
            {
                _ = KeccakCache.Compute(new byte[32]);
                Assert.That(KeccakCache.Configuration.TrySetBucketBits(20), Is.False);
            }

            AssertNativeCache(expectedCapacity);
            if (configuredBits is int bitsAfterUse)
                Assert.That(KeccakCache.Configuration.TrySetBucketBits(bitsAfterUse), Is.False);
            if (compact) AssertBucketCollisions();
        }

        [Test]
        [CancelAfter(60_000)]
        public async Task Native_cache_preserves_hashes_at_each_capacity(CancellationToken token)
        {
            Assert.That(KeccakCache.Count, Is.EqualTo((nuint)(1 << 19)));

            ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            string assembly = typeof(KeccakCacheTests).Assembly.Location;
            string runtimeConfig = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.runtimeconfig.json");
            JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(Path.ChangeExtension(assembly, ".runtimeconfig.json"), token))!.AsObject();
            JsonNode runtimeOptions = config["runtimeOptions"]!;
            JsonNode properties = runtimeOptions["configProperties"] ??= new JsonObject();
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--runtimeconfig");
            start.ArgumentList.Add(runtimeConfig);
            start.ArgumentList.Add(assembly);
            try
            {
                foreach (string variant in new[] { "default", "compact", "bits17", "bits20", "invalid", "compactOverride", "late" })
                {
                    properties[KeccakCache.CompactCacheSwitch] = variant is "compact" or "compactOverride";
                    await File.WriteAllTextAsync(runtimeConfig, config.ToJsonString(), token);
                    start.Environment[ChildMode] = variant;
                    using Process child = Process.Start(start)!;
                    Task<string> output = child.StandardOutput.ReadToEndAsync(token);
                    Task<string> error = child.StandardError.ReadToEndAsync(token);
                    try { await child.WaitForExitAsync(token); }
                    finally
                    {
                        if (!child.HasExited) child.Kill(entireProcessTree: true);
                        await child.WaitForExitAsync(CancellationToken.None);
                    }
                    string outputText = await output;
                    string errorText = await error;
                    Assert.That(child.ExitCode, Is.Zero, $"{variant}: {outputText}\n{errorText}");

                    string? expectedDiagnostic = variant switch
                    {
                        "bits17" => "Keccak cache: using 17-bit (16 MiB) native cache.",
                        "bits20" => "Keccak cache: using 20-bit (128 MiB) native cache.",
                        "compactOverride" => "Keccak cache: compact mode takes precedence; using 15-bit (4 MiB) native cache.",
                        _ => null
                    };
                    if (expectedDiagnostic is not null)
                        Assert.That(errorText, Does.Contain(expectedDiagnostic), variant);
                }
            }
            finally { File.Delete(runtimeConfig); }
        }

        private static void AssertNativeCache(int capacity)
        {
            Assert.That(KeccakCache.Count, Is.EqualTo((nuint)capacity));
            Random random = new(7919);
            Span<byte> buffer = stackalloc byte[88];
            foreach (int length in new[] { 20, 32, 64, 88 })
            {
                Span<byte> input = buffer[..length];
                for (int i = 0; i < 16; i++)
                {
                    random.NextBytes(input);
                    ReadOnlySpan<byte> key = input;
                    ValueHash256 expected = ValueKeccak.Compute(key);
                    ValueHash256 computed = KeccakCache.Compute(input);
                    Assert.That(KeccakCache.TryGet(input, out ValueHash256 digest), Is.True);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(KeccakCache.GetBucket(key), Is.EqualTo((uint)key.FastHash() & (uint)(capacity - 1)));
                        Assert.That(computed, Is.EqualTo(expected));
                        Assert.That(digest, Is.EqualTo(expected));
                    }
                }
            }
        }

        [Test]
        public void Multiple()
        {
            const int spins = 10;

            Random random = new(13);
            byte[] bytes = new byte[31]; // misaligned length
            random.NextBytes(bytes);

            ValueHash256 expected = ValueKeccak.Compute(bytes);

            for (int i = 0; i < spins; i++)
            {
                ValueHash256 actual = KeccakCache.Compute(bytes);
                Assert.That(actual.Equals(expected), Is.True);
            }
        }

        [Test]
        public void Empty()
        {
            ReadOnlySpan<byte> span = [];
            Assert.That(KeccakCache.Compute(span), Is.EqualTo(ValueKeccak.Compute(span)));
        }

        [Test]
        public void Very_long()
        {
            ReadOnlySpan<byte> span = new byte[192];
            Assert.That(KeccakCache.Compute(span), Is.EqualTo(ValueKeccak.Compute(span)));
        }

        [Test]
        public void Unsupported_lengths_are_not_cached([Values(0, 89, 128, 192)] int length)
        {
            byte[] input = new byte[length];
            new Random(513).NextBytes(input);
            ValueHash256 expected = ValueKeccak.Compute(input);
            Assert.That(KeccakCache.TryGet(input, out _), Is.False);
            KeccakCache.Store(input, in expected);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(KeccakCache.TryGet(input, out _), Is.False);
                Assert.That(KeccakCache.Compute(input), Is.EqualTo(expected));
            }
        }

        [Test]
        [NonParallelizable]
        public void Output_aliasing_the_input_caches_the_input([Values(20, 32, 64)] int length)
        {
            byte[] input = new byte[length];
            new Random(7919 + length).NextBytes(input);
            ValueHash256 expected = ValueKeccak.Compute(input);
            byte[] buffer = new byte[Math.Max(length, ValueHash256.MemorySize)];
            input.CopyTo(buffer, 0);
            ref ValueHash256 output = ref Unsafe.As<byte, ValueHash256>(ref buffer[0]);

            KeccakCache.ComputeTo(buffer.AsSpan(0, length), out output);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(output, Is.EqualTo(expected));
                Assert.That(KeccakCache.TryGet(input, out ValueHash256 cached), Is.True);
                Assert.That(cached, Is.EqualTo(expected));
            }
        }

        private static string[] GetBucketCollisions()
        {
            Random random = new(13);
            Span<byte> span = stackalloc byte[32];
            string[] collisions = new string[4];

            random.NextBytes(span);
            uint bucket = KeccakCache.GetBucket(span);

            Console.WriteLine(span.ToHexString());

            collisions[0] = span.ToHexString();
            int found = 1;

            ulong iterations = 0;
            while (found < 4)
            {
                random.NextBytes(span);
                if (KeccakCache.GetBucket(span) == bucket)
                {
                    collisions[found] = span.ToHexString();
                    Console.WriteLine(span.ToHexString());
                    found++;
                }
                iterations++;
            }

            Console.WriteLine($"{iterations} iterations to find");
            return collisions;
        }

        [Test]
        public void Collision() => AssertBucketCollisions();

        private static void AssertBucketCollisions()
        {
            string[] colliding = GetBucketCollisions();

            int collisions = colliding.Length;
            byte[][] array = colliding.Select(c => Bytes.FromHexString(c)).ToArray();
            ValueHash256[] values = array.Select(a => ValueKeccak.Compute(a)).ToArray();

            uint bucket = KeccakCache.GetBucket(array[0]);

            for (int i = 1; i < collisions; i++)
            {
                byte[] input = array[i];
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(bucket, Is.EqualTo(KeccakCache.GetBucket(input)));
                    Assert.That(KeccakCache.Compute(input), Is.EqualTo(values[i]));
                }
            }

            Parallel.ForEach(array, (a, state, index) =>
            {
                ValueHash256 v = values[index];

                for (int i = 0; i < 100_000; i++)
                {
                    Assert.That(KeccakCache.Compute(a), Is.EqualTo(v));
                }
            });
        }

        [Test]
        public void Spin_through_all()
        {
            Span<byte> span = stackalloc byte[4];
            for (int i = 0; i < (int)KeccakCache.Count; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(span, i);
                Assert.That(KeccakCache.Compute(span), Is.EqualTo(ValueKeccak.Compute(span)));
            }
        }

        [Test]
        [NonParallelizable]
        public void Compute_WithUnalignedInput_MatchesUncachedHash(
            [Values(20, 32, 63, 64, 65, 88)] int length,
            [Values(0, 1, 7, 15)] int offset,
            [Values] bool storeComputedHash)
        {
            Random random = new(42);
            for (int i = 0; i < 1000; i++)
            {
                byte[] buffer = new byte[length + offset];
                random.NextBytes(buffer);
                ReadOnlySpan<byte> bytes = buffer.AsSpan(offset, length);

                ValueHash256 expected = ValueKeccak.Compute(bytes);
                if (storeComputedHash) KeccakCache.Store(bytes, in expected);
                ValueHash256 actual = KeccakCache.Compute(bytes);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(actual, Is.EqualTo(expected));

                    // Second call should hit cache
                    Assert.That(KeccakCache.Compute(bytes), Is.EqualTo(expected));
                    Assert.That(KeccakCache.TryGet(bytes, out ValueHash256 cached), Is.True);
                    Assert.That(cached, Is.EqualTo(expected));
                }
            }
        }

        [Test]
        public void Concurrent_read_write_stress([Values(20, 32, 64)] int length, [Values] bool storeComputedHash)
        {
            // Stress test the seqlock pattern with concurrent readers and writers
            const int iterations = 100_000;
            byte[] bytes = new byte[length];
            new Random(123).NextBytes(bytes);

            // Prime the cache
            KeccakCache.Compute(bytes);

            // Create different keys that hash to the same bucket (will cause cache eviction)
            byte[][] collisions = new byte[4][];
            collisions[0] = bytes;
            Random random = new(456);
            uint bucket = KeccakCache.GetBucket(bytes);
            int found = 1;
            while (found < 4)
            {
                byte[] candidate = new byte[length];
                random.NextBytes(candidate);
                if (KeccakCache.GetBucket(candidate) == bucket)
                {
                    collisions[found++] = candidate;
                }
            }

            ValueHash256[] expectedValues = collisions.Select(c => ValueKeccak.Compute(c)).ToArray();

            // Parallel readers and writers hammering the same bucket
            Parallel.For(0, iterations, i =>
            {
                int idx = i % 4;
                byte[] input = collisions[idx];
                if (storeComputedHash) KeccakCache.Store(input, in expectedValues[idx]);
                ValueHash256 result = KeccakCache.Compute(input);
                Assert.That(result, Is.EqualTo(expectedValues[idx]), $"iteration {i}, index {idx}");
                if (KeccakCache.TryGet(input, out ValueHash256 cached))
                    Assert.That(cached, Is.EqualTo(expectedValues[idx]), $"cached iteration {i}, index {idx}");
            });
        }

        [Test]
        [NonParallelizable]
        public void Sequence_does_not_repeat_across_writes_to_one_entry()
        {
            const int writes = 100_000;
            byte[] bytes = new byte[48];
            new Random(789).NextBytes(bytes);
            ValueHash256 expected = ValueKeccak.Compute(bytes);
            KeccakCache.Store(bytes, in expected);

            const ulong versionMask = 0x0007_FFFF_FFFF_FF00;
            const ulong versionStep = 0x100;
            ulong previous = KeccakCache.GetSequence(bytes) & versionMask;
            for (int i = 1; i <= writes; i++)
            {
                KeccakCache.Store(bytes, in expected);
                ulong version = KeccakCache.GetSequence(bytes) & versionMask;
                Assert.That(version, Is.EqualTo(previous + versionStep), $"version step at write {i}");
                previous = version;
            }
        }
    }
}
