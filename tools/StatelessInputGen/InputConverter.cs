// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Core.Crypto;
using Nethermind.Stateless.Execution;
using Nethermind.Stateless.Execution.IO;
using Spectre.Console;

namespace Nethermind.StatelessInputGen;

internal static class InputConverter
{
    /// <summary>Converts each stateless input (.ssz) at <paramref name="source"/> to a trusted input (.nti) in
    /// <paramref name="output"/>, printing the result and its keccak a trusted guest validating it reports.</summary>
    /// <param name="zisk">Whether the inputs are, and the outputs are to be, in the Zisk input frame.</param>
    internal static async Task<int> Convert(string source, string output, bool zisk, bool includeHints, CancellationToken cancellationToken = default)
    {
        string[] files = File.Exists(source) ? [source] : Directory.GetFiles(source, "*.ssz");
        if (files.Length == 0)
        {
            AnsiConsole.MarkupLine($"[red]No .ssz input found at {source.EscapeMarkup()}[/]");
            return 1;
        }

        Directory.CreateDirectory(output);
        foreach (string file in files)
        {
            ReadOnlyMemory<byte> data = await ReadStatelessInput(file, zisk, cancellationToken);
            byte[] trusted = TrustedInput.FromStatelessInput(data.Span, includeHints);
            byte[] result = StatelessValidationResult.Encode(new StatelessValidationResult
            {
                NewPayloadRequestRoot = Keccak.Compute(TrustedInput.BlockHeaderOf(trusted)),
                IsSuccess = StatelessExecutor.SupportsTrustedExecution(trusted),
                ChainId = TrustedInput.ChainIdOf(trusted),
                SchemaId = TrustedInput.SchemaIdOf(trusted)
            });

            string name = Path.ChangeExtension(Path.GetFileName(file), ".nti");
            await File.WriteAllBytesAsync(Path.Join(output, name), zisk ? ZiskFrame.Wrap(trusted) : trusted, cancellationToken);

            // Plain output a workflow can read: the file, the result a guest validating it reports, and its keccak.
            Console.WriteLine($"{name} {System.Convert.ToHexStringLower(result)} {Keccak.Compute(result).ToString(withZeroX: false)}");
        }

        return 0;
    }

    /// <summary>Converts each stateless input (.ssz) at <paramref name="source"/> to a hinted stateless input (.hssz) in
    /// <paramref name="output"/>, which a stateless guest validates to the same result.</summary>
    /// <param name="zisk">Whether the inputs are, and the outputs are to be, in the Zisk input frame.</param>
    internal static async Task<int> ConvertToHinted(string source, string output, bool zisk, CancellationToken cancellationToken = default)
    {
        string[] files = File.Exists(source) ? [source] : Directory.GetFiles(source, "*.ssz");
        if (files.Length == 0)
        {
            AnsiConsole.MarkupLine($"[red]No .ssz input found at {source.EscapeMarkup()}[/]");
            return 1;
        }

        Directory.CreateDirectory(output);
        foreach (string file in files)
        {
            byte[] hinted = HintedStatelessInput.FromStatelessInput((await ReadStatelessInput(file, zisk, cancellationToken)).Span);
            string name = Path.ChangeExtension(Path.GetFileName(file), ".hssz");
            await File.WriteAllBytesAsync(Path.Join(output, name), zisk ? ZiskFrame.Wrap(hinted) : hinted, cancellationToken);
            Console.WriteLine(name);
        }

        return 0;
    }

    private static async Task<ReadOnlyMemory<byte>> ReadStatelessInput(string file, bool zisk, CancellationToken cancellationToken)
    {
        byte[] data = await File.ReadAllBytesAsync(file, cancellationToken);
        if (!zisk)
            return data;

        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(data);
        if (length > (ulong)(data.Length - ZiskFrame.HeaderLength))
            throw new InvalidDataException($"{file}: the framed length {length} exceeds the {data.Length}-byte file");

        return data.AsMemory(ZiskFrame.HeaderLength, (int)length);
    }
}
