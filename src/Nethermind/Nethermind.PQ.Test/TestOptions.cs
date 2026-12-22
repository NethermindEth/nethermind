/// <summary>The command-line options of the test runner.</summary>
internal static class TestOptions
{
    /// <summary>Set by --quick: skip the checks that take more than a few seconds.</summary>
    internal static bool Quick;

    /// <summary>Set by --require-native: fail if the leanVM comparison cannot run.</summary>
    internal static bool RequireNative;
}
