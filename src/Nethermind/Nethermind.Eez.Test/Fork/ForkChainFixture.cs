// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.IO;
using Nethermind.Eez.Execution;

namespace Nethermind.Eez.Test.Fork;

internal static class ForkChainFixture
{
    public const ulong ForkNumber = 1000;
    public const ulong GasLimit = 17_016_600;
    public const ulong EraGasLimit = 30_000_000;
    public const ulong BlockTimeSeconds = 2;
    public const ulong L1FinalizedTimestamp = 1_700_000_005;
    public const ulong FirstEraTimestamp = L1FinalizedTimestamp + 12 * 1_000;
    public const string FeeCollector = "0x6BBe000000000000000000000000000000006A92";
    public const string Eezl2Address = "0xee50000000000000000000000000000000000000";

    public static readonly Hash256 Hash = Keccak.Compute("fork-block");
    public static readonly Hash256 StateRoot = Keccak.Compute("fork-state");
    public static readonly Hash256 PrevRandao = Keccak.Compute("fork-randao");
    public static readonly byte[] Eezl2Code = [0x60, 0x01];
    public static readonly Hash256 Eezl2CodeHash = Keccak.Compute(Eezl2Code);

    public static string Config(string extra = "") =>
        $$"""{ "eezProfile": "rollup0", "feeCollector": "{{FeeCollector}}", "eezl2Address": "{{Eezl2Address}}"{{extra}} }""";

    public static string Json(string? config = null, ulong firstEraTimestamp = FirstEraTimestamp, string? eezl2CodeHash = null) =>
        Json(ForkNumber, Hash, config, firstEraTimestamp, eezl2CodeHash);

    private static string Json(ulong number, Hash256 hash, string? config, ulong firstEraTimestamp, string? eezl2CodeHash) =>
        $$"""
        {
          "config": {{config ?? Config()}},
          "fork": {
            "number": {{number}},
            "hash": "{{hash}}",
            "stateRoot": "{{StateRoot}}",
            "firstEraTimestamp": {{firstEraTimestamp}},
            "eezl2CodeHash": {{eezl2CodeHash ?? $"\"{Eezl2CodeHash}\""}}
          }
        }
        """;

    public static EezChainRules Rules(string? config = null, ulong firstEraTimestamp = FirstEraTimestamp)
    {
        using JsonDocument document = JsonDocument.Parse(Json(config, firstEraTimestamp));
        return ForkAnchorFile.Read(document.RootElement);
    }

    /// <summary>The rules of a fork at <paramref name="fork"/>, an existing block, whose era starts at <paramref name="firstEraTimestamp"/>.</summary>
    public static EezChainRules Rules(BlockHeader fork, ulong firstEraTimestamp)
    {
        using JsonDocument document = JsonDocument.Parse(Json(fork.Number, fork.Hash!, null, firstEraTimestamp, null));
        return ForkAnchorFile.Read(document.RootElement);
    }

    /// <summary>The rules of a fork at <paramref name="fork"/> whose EEZL2 contract is the code with hash <paramref name="eezl2CodeHash"/> at <paramref name="eezl2"/>.</summary>
    public static EezChainRules Rules(BlockHeader fork, ulong firstEraTimestamp, Address eezl2, Hash256 eezl2CodeHash)
    {
        string config = Config().Replace(Eezl2Address, eezl2.ToString());
        string json = Json(fork.Number, fork.Hash!, config, firstEraTimestamp, $"\"{eezl2CodeHash}\"").Replace(StateRoot.ToString(), fork.StateRoot!.ToString());
        using JsonDocument document = JsonDocument.Parse(json);
        return ForkAnchorFile.Read(document.RootElement);
    }

    public static ForkAnchor Anchor => Rules().Fork!;

    public static TempPath WriteFile(string? config = null, ulong firstEraTimestamp = FirstEraTimestamp)
    {
        TempPath path = TempPath.GetTempFile();
        File.WriteAllText(path.Path, Json(config, firstEraTimestamp));
        return path;
    }
}
