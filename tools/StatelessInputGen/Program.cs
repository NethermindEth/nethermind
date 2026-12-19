// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.CommandLine;
using System.Globalization;
using System.Text;
using Nethermind.StatelessInputGen;
using Spectre.Console;

Console.OutputEncoding = Encoding.UTF8;

Option<bool> noZiskOption = new("--no-zisk")
{
    Description = "Don't wrap the serialized data in Zisk input frame.",
    DefaultValueFactory = r => false
};
Option<bool> trustedOption = new("--trusted")
{
    Description = "Write trusted inputs (.nti), which the guests built with GuestInput=Trusted take, instead of stateless inputs (.ssz).",
    DefaultValueFactory = r => false
};
Option<string> outputOption = new("--output", "-o")
{
    Description = "The directory in which to place the generated files.",
    HelpName = "path",
    DefaultValueFactory = r => Environment.CurrentDirectory
};

Command rpcCommand = CreateRpcCommand();
Command fixtureCommand = CreateFixtureCommand();
Command convertCommand = CreateConvertCommand();
RootCommand rootCommand = [rpcCommand, fixtureCommand, convertCommand];

return await rootCommand.Parse(args).InvokeAsync();

Command CreateRpcCommand()
{
    Option<string> urlOption = new("--url")
    {
        Description = "The JSON-RPC endpoint.",
        HelpName = "url",
        DefaultValueFactory = r => "http://localhost:8545"
    };
    Option<string?> beaconUrlOption = new("--beacon-url")
    {
        Description = "An optional beacon node REST endpoint. When set, execution requests are read from the beacon block instead of being recovered by replaying the block.",
        HelpName = "url"
    };
    Option<string> blockOption = new("--block", "-b")
    {
        Description = "The block number to generate input from. Also allows `earliest`, `finalized`, `latest`, `pending`, or `safe`.",
        HelpName = "number",
        DefaultValueFactory = r => "latest"
    };

    urlOption.Validators.Add(optionResult =>
    {
        if (!Uri.TryCreate(optionResult.GetValueOrDefault<string>(), UriKind.Absolute, out _))
            optionResult.AddError($"{urlOption.Name} must be a valid absolute URL");
    });

    beaconUrlOption.Validators.Add(optionResult =>
    {
        string? value = optionResult.GetValueOrDefault<string?>();
        if (value is not null && !Uri.TryCreate(value, UriKind.Absolute, out _))
            optionResult.AddError($"{beaconUrlOption.Name} must be a valid absolute URL");
    });

    blockOption.Validators.Add(optionResult =>
    {
        string? value = optionResult.GetValueOrDefault<string>();

        if (string.IsNullOrWhiteSpace(value))
        {
            optionResult.AddError($"{blockOption.Name} must be specified");
        }
        else
        {
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                value = value[2..];

            if (!(value is "earliest" or "finalized" or "latest" or "pending" or "safe") &&
                !ulong.TryParse(value, NumberStyles.HexNumber, null, out _))
            {
                optionResult.AddError($"{blockOption.Name} must be a valid block number or either of `earliest`, `finalized`, `latest`, `pending`, or `safe`");
            }
        }
    });

    Command command = new("rpc");
    command.Options.Add(urlOption);
    command.Options.Add(blockOption);
    command.Options.Add(beaconUrlOption);
    command.Options.Add(noZiskOption);
    command.Options.Add(trustedOption);
    command.Options.Add(outputOption);

    command.SetAction((parseResult, cancellationToken) => RunCommand(() => InputGenerator.Generate(
        parseResult.GetValue(blockOption)!,
        new Uri(parseResult.GetValue(urlOption)!, UriKind.Absolute),
        parseResult.GetValue(beaconUrlOption) is { } beaconUrl ? new Uri(beaconUrl.TrimEnd('/') + '/', UriKind.Absolute) : null,
        parseResult.GetValue(outputOption)!,
        !parseResult.GetValue(noZiskOption),
        parseResult.GetValue(trustedOption),
        cancellationToken
    )));

    return command;
}

Command CreateFixtureCommand()
{
    Option<string> sourceOption = new("--source", "-s")
    {
        Description = "The directory with fixtures or the fixture file.",
        HelpName = "path",
        DefaultValueFactory = r => Environment.CurrentDirectory
    };

    Command command = new("fixture");
    command.Options.Add(sourceOption);
    command.Options.Add(noZiskOption);
    command.Options.Add(trustedOption);
    command.Options.Add(outputOption);

    command.SetAction((parseResult, cancellationToken) => RunCommand(() => InputExtractor.ExtractFromFixtures(
        parseResult.GetValue(sourceOption)!,
        parseResult.GetValue(outputOption)!,
        !parseResult.GetValue(noZiskOption),
        parseResult.GetValue(trustedOption),
        cancellationToken
    )));

    return command;
}

Command CreateConvertCommand()
{
    Option<string> sourceOption = new("--source", "-s")
    {
        Description = "A stateless input (.ssz) or a directory of stateless inputs to convert.",
        HelpName = "path",
        DefaultValueFactory = r => Environment.CurrentDirectory
    };

    Option<bool> noHintsOption = new("--no-hints")
    {
        Description = "Omit sender and recovery hints for guests that recover signatures directly."
    };
    Option<bool> hintedOption = new("--hinted")
    {
        Description = "Write hinted stateless inputs (.hssz), the stateless inputs with sender and recovery hints, instead of trusted inputs."
    };
    Command command = new("convert")
    {
        Description = "Converts stateless inputs to trusted inputs (.nti) or, with --hinted, to hinted stateless inputs (.hssz)."
    };
    command.Options.Add(sourceOption);
    command.Options.Add(noZiskOption);
    command.Options.Add(noHintsOption);
    command.Options.Add(hintedOption);
    command.Validators.Add(result =>
    {
        if (result.GetValue(hintedOption) && result.GetValue(noHintsOption))
            result.AddError("--hinted and --no-hints cannot be combined.");
    });
    command.Options.Add(outputOption);

    command.SetAction((parseResult, cancellationToken) => RunCommand(() => parseResult.GetValue(hintedOption)
        ? InputConverter.ConvertToHinted(
            parseResult.GetValue(sourceOption)!,
            parseResult.GetValue(outputOption)!,
            !parseResult.GetValue(noZiskOption),
            cancellationToken)
        : InputConverter.Convert(
            parseResult.GetValue(sourceOption)!,
            parseResult.GetValue(outputOption)!,
            !parseResult.GetValue(noZiskOption),
            !parseResult.GetValue(noHintsOption),
            cancellationToken
        )));

    return command;
}

static async Task<int> RunCommand(Func<Task<int>> command)
{
    try
    {
        return await command();
    }
    catch (OperationCanceledException)
    {
        AnsiConsole.MarkupLine("[yellow]Cancelled[/]");
        return 130; // The conventional exit code for termination by Ctrl+C
    }
    catch (Exception ex)
    {
        AnsiConsole.MarkupLine($"[red]{ex.Message.EscapeMarkup()}[/]");
        return 1;
    }
}
