// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.CommandLine;
using Spectre.Console;

namespace Nethermind.DocGen;

internal static class Program
{
    internal static int Main(string[] args)
    {
        Option<bool> configOption = new("--config") { Description = "Generate configuration options docs" };
        Option<bool> dbSizeOption = new("--dbsize") { Description = "Generate DB sizes" };
        Option<string> dbSizeSourceOption = new("--dbsize-src")
        {
            Description = "The path to the directory containing JSON database size reports",
            HelpName = "path"
        };
        Argument<string> docsDirArg = new("docs-dir")
        {
            Description = "The path to the docs directory",
            HelpName = "path"
        };
        Option<bool> jsonRpcOption = new("--jsonrpc") { Description = "Generate JSON-RPC API docs" };
        Option<bool> metricsOption = new("--metrics") { Description = "Generate metrics options docs" };
        Option<bool> networksOption = new("--networks") { Description = "Generate the supported networks page" };
        Option<bool> openRpcOption = new("--openrpc") { Description = "Generate the OpenRPC document of the JSON-RPC API" };

        dbSizeOption.Validators.Add(optionResult =>
        {
            if (optionResult.GetValueOrDefault<bool>() && optionResult.Parent?.GetValue(dbSizeSourceOption) is null)
                optionResult.AddError($"{dbSizeSourceOption.Name} must be specified when {dbSizeOption.Name} is set");
        });

        RootCommand rootCommand =
        [
            configOption,
            dbSizeOption,
            dbSizeSourceOption,
            docsDirArg,
            jsonRpcOption,
            metricsOption,
            networksOption,
            openRpcOption
        ];
        rootCommand.SetAction(parseResult =>
        {
            string docsPath = parseResult.GetValue(docsDirArg)!;

            if (!Directory.Exists(docsPath))
            {
                AnsiConsole.MarkupLine("[red]The specified docs directory not found[/]");
                return 1;
            }

            if (parseResult.GetValue(configOption))
                ConfigGenerator.Generate(docsPath);

            bool dbSizeSucceeded = !parseResult.GetValue(dbSizeOption) ||
                DBSizeGenerator.Generate(docsPath, parseResult.GetValue(dbSizeSourceOption));

            if (parseResult.GetValue(jsonRpcOption))
                JsonRpcGenerator.Generate(docsPath);

            if (parseResult.GetValue(metricsOption))
                MetricsGenerator.Generate(docsPath);

            if (parseResult.GetValue(networksOption))
                NetworksGenerator.Generate(docsPath);

            if (parseResult.GetValue(openRpcOption))
                JsonRpcGenerator.GenerateOpenRpc(docsPath);

            return dbSizeSucceeded ? 0 : 1;
        });

        return rootCommand.Parse(args).Invoke();
    }
}
