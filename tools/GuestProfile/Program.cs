// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.CommandLine;
using Nethermind.GuestProfile;

// Builds the ZisK guest profile (see Nethermind.Stateless.AotGenerator): `collect` runs blocks from a node as the
// guest does and gathers what ran; `select` picks the segments to compile and the codes to know from that.

Option<string> statsOption = new("--stats")
{
    Description = "The statistics file, which collect extends and select reads.",
    HelpName = "path",
    Required = true
};

Option<string> urlOption = new("--url") { Description = "The JSON-RPC endpoint of a node with the debug namespace.", HelpName = "url", DefaultValueFactory = _ => "http://localhost:8545" };
Option<long?> fromOption = new("--from") { Description = "The first block. Default: the head.", HelpName = "number" };
Option<long?> toOption = new("--to") { Description = "The last block. Default: follow the head until stopped.", HelpName = "number" };
Option<int> parallelOption = new("--parallel") { Description = "Blocks to fetch at once.", DefaultValueFactory = _ => 3 };
Option<int> saveEveryOption = new("--save-every") { Description = "Save the statistics after this many blocks.", DefaultValueFactory = _ => 25 };
Option<int> keepEveryOption = new("--keep-every") { Description = "Keep the ZisK input of every block whose number this divides, for testing the profile on blocks outside it.", DefaultValueFactory = _ => 0 };
Option<string?> keepDirOption = new("--keep-dir") { Description = "Where to keep those inputs.", HelpName = "path" };

Command collect = new("collect", "Run blocks from a node as the guest does and add what ran to the statistics.")
{
    statsOption, urlOption, fromOption, toOption, parallelOption, saveEveryOption, keepEveryOption, keepDirOption
};
collect.SetAction(async (parseResult, cancellationToken) => await Collector.Run(
    new Uri(parseResult.GetValue(urlOption)!), parseResult.GetValue(fromOption), parseResult.GetValue(toOption),
    parseResult.GetValue(statsOption)!, parseResult.GetValue(parallelOption), parseResult.GetValue(saveEveryOption),
    parseResult.GetValue(keepEveryOption), parseResult.GetValue(keepDirOption), cancellationToken));

Option<string> outputOption = new("--output", "-o") { Description = "The guest profile to write.", HelpName = "path", Required = true };
Option<int> segmentsOption = new("--segments") { Description = "The most traces to compile.", DefaultValueFactory = _ => 100000 };
Option<long> rowsOption = new("--rows") { Description = "The most ROM rows the compiled traces may take, as the selector estimates them.", DefaultValueFactory = _ => 2_350_000 };
Option<long> knownBytesOption = new("--known-bytes") { Description = "The most code bytes to know.", DefaultValueFactory = _ => 21_500_000 };
Option<int> minBlocksOption = new("--min-blocks") { Description = "Take only codes that at least this many blocks ran or carried.", DefaultValueFactory = _ => 2 };

Command select = new("select", "Choose the segments to compile and the codes to know, and write the guest profile.")
{
    statsOption, outputOption, segmentsOption, rowsOption, knownBytesOption, minBlocksOption
};
select.SetAction(parseResult => Selector.Run(
    parseResult.GetValue(statsOption)!, parseResult.GetValue(outputOption)!, parseResult.GetValue(segmentsOption),
    parseResult.GetValue(knownBytesOption), parseResult.GetValue(minBlocksOption), parseResult.GetValue(rowsOption)));

Option<string> profileOption = new("--profile") { Description = "The guest profile.", HelpName = "path", Required = true };
Option<string> inputsOption = new("--inputs") { Description = "A directory of ZisK-framed inputs.", HelpName = "path", Required = true };
Command coverage = new("coverage", "Report how much of what the given blocks run the profile's traces cover.") { profileOption, inputsOption };
coverage.SetAction(parseResult => Coverage.Run(parseResult.GetValue(profileOption)!, parseResult.GetValue(inputsOption)!));

RootCommand root = [collect, select, coverage];
root.Description = "Builds the ZisK guest profile.";
// Interrupted, collect still saves its statistics, which takes longer than the 2 seconds a command gets by default: 20 for 1000 blocks.
return await root.Parse(args).InvokeAsync(new InvocationConfiguration { ProcessTerminationTimeout = TimeSpan.FromMinutes(5) });
