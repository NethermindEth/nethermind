using System.Runtime.InteropServices;
using Nethermind.PQ.Hashing;

// Run with: dotnet run -c Release --project benchmarks/Nethermind.PQ.Benchmarks -- [options]
if (args.Contains("--help"))
{
    Console.WriteLine(BenchmarkOptions.Usage);
    return;
}
BenchmarkOptions.Parse(args);
Bench.PinProcessor();
Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; process {RuntimeInformation.ProcessArchitecture}");
Console.WriteLine($"Keccak states per instruction: {KeccakF1600.VectorWidth}; logical processors: {Environment.ProcessorCount}; {(BenchmarkOptions.Quick ? "short" : "full")} rounds.");
(string Name, Action Run)[] groups =
[
    ("Hash", HashBenchmarks.Run),
    ("KeccakSingle", KeccakSingleBenchmarks.Run),
    ("Sha2", Sha2Benchmarks.Run),
    ("Primitives", PrimitivesBenchmarks.Run),
    ("Lms", LmsBenchmarks.Run),
    ("Xmss", XmssBenchmarks.Run),
    ("SlhDsa", SlhDsaBenchmarks.Run),
    ("MlDsa44", MlDsa44Benchmarks.Run),
    ("LeanXmss", LeanXmssBenchmarks.Run),
    ("LeanSphincs", LeanSphincsBenchmarks.Run),
    ("LeanSphincsN20", LeanSphincsN20Benchmarks.Run),
    ("LeanSig", LeanSigBenchmarks.Run),
    ("LeanVm", LeanVmBenchmarks.Run),
];
foreach ((string name, Action run) in groups)
    if (BenchmarkOptions.Group(name)) run();
