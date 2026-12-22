using System.Diagnostics;
using System.Runtime.InteropServices;
using Nethermind.PQ.Hashing;

// Run with: dotnet run -c Release --project tests/Nethermind.PQ.Tests [-- --filter <name[|name]>] [--quick]
string[]? filters = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--filter" when i + 1 < args.Length: filters = args[++i].Split('|'); break;
        case "--quick": TestOptions.Quick = true; break;
        default: Console.WriteLine("Options: --filter <name[|name]> --quick"); return 2;
    }
}
Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; process {RuntimeInformation.ProcessArchitecture}; Keccak states per instruction: {KeccakF1600.VectorWidth}");

(string Name, Action Run)[] groups =
[
    ("Keccak", KeccakTests.Run),
    ("KeccakSingle", KeccakSingleTests.Run),
    ("Sha2", Sha2Tests.Run),
    ("Primitives", PrimitivesTests.Run),
    ("Lms", LmsTests.Run),
    ("Xmss", XmssTests.Run),
    ("SlhDsa", SlhDsaTests.Run),
    ("MlDsa44", MlDsa44Tests.Run),
    ("LeanXmss", LeanXmssTests.Run),
    ("LeanXmssEthLib", LeanXmssEthLibTests.Run),
    ("LeanSphincs", LeanSphincsTests.Run),
    ("LeanSphincsCross", LeanSphincsCrossTests.Run),
    ("LeanSphincsEthLib", LeanSphincsEthLibTests.Run),
    ("LeanSphincsBindings", LeanSphincsBindingsTests.Run),
    ("LeanSphincsN20", LeanSphincsN20Tests.Run),
    ("LeanSig", LeanSigTests.Run),
    ("ProofFrame", ProofFrameTests.Run),
    ("LeanVm", LeanVmTests.Run),
    ("Readme", ReadmeTests.Run),
];

Stopwatch total = Stopwatch.StartNew();
foreach ((string name, Action run) in groups)
{
    if (filters is not null && !Array.Exists(filters, f => name.Contains(f, StringComparison.OrdinalIgnoreCase))) continue;
    long before = Check.Count;
    Stopwatch watch = Stopwatch.StartNew();
    run();
    Console.WriteLine($"{name}: {Check.Count - before:N0} checks, {watch.Elapsed.TotalSeconds:F2} s");
}
Console.WriteLine($"PASS: {Check.Count:N0} total checks, {total.Elapsed.TotalSeconds:F2} s.");
return 0;
