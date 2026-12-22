/// <summary>The command-line options of the benchmark runner.</summary>
internal static class BenchmarkOptions
{
    internal const string Usage =
        """
        Options: --group <name[|name]> --filter <substring[|substring]> --quick --no-native/--require-native
          --group    run only the groups whose name contains one of the names
                     (Hash, Sha2, Primitives, Lms, Xmss, SlhDsa, MlDsa44, LeanXmss, LeanSphincs, LeanSphincsN20, LeanSig, LeanVm)
          --filter   print only the rows whose name contains one of the substrings
          --quick    short rounds
          --no-native / --require-native   skip the native baselines, or fail when one is missing
        """;
    internal static bool Quick { get; private set; }
    internal static bool NoNative { get; private set; }
    internal static bool RequireNative { get; private set; }
    private static string[]? _filters;
    private static string[]? _groups;

    internal static bool Group(string name) => _groups is null ||
        Array.Exists(_groups, group => name.Contains(group, StringComparison.OrdinalIgnoreCase));

    internal static bool Matches(string name) => _filters is null ||
        Array.Exists(_filters, filter => name.Contains(filter, StringComparison.OrdinalIgnoreCase));

    internal static void Parse(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--quick": Quick = true; break;
                case "--no-native": NoNative = true; break;
                case "--require-native": RequireNative = true; break;
                case "--filter" when i + 1 < args.Length: _filters = args[++i].Split('|'); break;
                case "--group" when i + 1 < args.Length: _groups = args[++i].Split('|'); break;
                default: throw new ArgumentException(Usage);
            }
        }
        if (NoNative && RequireNative) throw new ArgumentException("Choose either --no-native or --require-native.");
    }
}
