using Ethereum.PostQuantum;
using Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// leanVM aggregate verification against leanVM's own verifier (Rust, through its .NET bindings Ethereum.LeanPq), on
/// the fixed aggregates of the tests that benchmarks/native/leanvm_bench.rs writes and also times.
/// </summary>
internal static class LeanVmBenchmarks
{
    internal static void Run()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        LeanVmAggregate.Prepare();
        long prepared = GC.GetAllocatedBytesForCurrentThread() - before;
        string reason = "";
        bool native = !BenchmarkOptions.NoNative && LeanVmReference.IsAvailable(out reason);
        if (!native && BenchmarkOptions.RequireNative)
            throw new InvalidOperationException($"The Ethereum.LeanPq native verifier is unavailable. {reason}");

        Bench.Header("leanVM aggregates: microseconds per verification, and bytes allocated by one",
            "this", "leanVM (Rust)", "bytes this allocates");
        foreach ((string name, string file) in new[] { ("leaf of three leanSPHINCS claims", "LeanVmLeaf"), ("node over two leaves", "LeanVmRoot") })
        {
            if (!BenchmarkOptions.Matches(name)) continue;
            byte[] proof = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", file + ".proof"));
            (byte[] xmss, byte[] sphincs) = LeanVmReference.ReadClaims(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Data", file + ".claims")));
            void VerifyManaged()
            {
                if (!LeanVmAggregate.Verify(proof, xmss, sphincs)) throw new InvalidOperationException($"{file} does not verify.");
            }
            Action? rust = null;
            if (native)
            {
                SignatureClaim[] xmssClaims = LeanVmReference.Claims(xmss), sphincsClaims = LeanVmReference.Claims(sphincs);
                rust = () => Aggregate.FromBytes(proof, xmssClaims, sphincsClaims).Dispose();
            }
            double managed = Bench.Time(VerifyManaged);
            double other = Bench.Time(rust);
            long start = GC.GetAllocatedBytesForCurrentThread();
            VerifyManaged();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{name},{managed:F3},{other:F3},{allocated}"));
        }
        const string preparation = "program preparation (bytes allocated once per process)";
        if (BenchmarkOptions.Matches(preparation))
            Console.WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{preparation},NaN,NaN,{prepared}"));
    }
}
