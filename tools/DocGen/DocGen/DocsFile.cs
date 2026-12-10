// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text;
using Spectre.Console;

namespace Nethermind.DocGen;

internal static class DocsFile
{
    private const string StartMark = "<!--[start autogen]-->";
    private const string EndMark = "<!--[end autogen]-->";

    /// <summary>
    /// Replaces the content between the autogen marks of a docs page, keeping the rest of the page.
    /// </summary>
    /// <exception cref="InvalidDataException">The page lacks either mark. The page is left unchanged.</exception>
    internal static void ReplaceAutogen(string fileName, Action<StreamWriter> writeContent)
    {
        string tempFileName = Path.Join(Path.GetDirectoryName(fileName), $"~{Path.GetFileName(fileName)}");

        File.Delete(tempFileName);

        try
        {
            using StreamReader readStream = new(File.OpenRead(fileName));
            using StreamWriter writeStream = new(File.Open(tempFileName, FileMode.CreateNew));

            writeStream.NewLine = "\n";

            string? line;

            do
            {
                line = readStream.ReadLine();

                writeStream.WriteLine(line);
            }
            while (line is not null && !line.Equals(StartMark, StringComparison.Ordinal));

            if (line is null)
                throw new InvalidDataException($"{fileName} has no {StartMark} mark");

            writeStream.WriteLine();

            writeContent(writeStream);

            bool skip = true;

            for (line = readStream.ReadLine(); line is not null; line = readStream.ReadLine())
            {
                if (skip)
                {
                    if (line.Equals(EndMark, StringComparison.Ordinal))
                        skip = false;
                    else
                        continue;
                }

                writeStream.WriteLine(line);
            }

            // Without the end mark, the rest of the page would be dropped
            if (skip)
                throw new InvalidDataException($"{fileName} has no {EndMark} mark");
        }
        catch
        {
            File.Delete(tempFileName);
            throw;
        }

        File.Move(tempFileName, fileName, true);

        AnsiConsole.MarkupLine($"[green]Updated[/] {fileName}");
    }
}

internal static class MdxText
{
    /// <summary>
    /// Escapes <c>&lt;</c> and <c>{</c>, which MDX parses as JSX in plain text, skipping backtick code spans
    /// where a backslash would render verbatim.
    /// </summary>
    internal static string Escape(string text)
    {
        if (text.AsSpan().IndexOfAny('<', '{') < 0)
            return text;

        StringBuilder sb = new(text.Length + 8);
        bool inCodeSpan = false;

        foreach (char c in text)
        {
            if (c == '`')
                inCodeSpan = !inCodeSpan;
            else if (!inCodeSpan && c is '<' or '{')
                sb.Append('\\');

            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Makes a single-line, double-quoted YAML scalar for front matter.
    /// </summary>
    internal static string YamlString(string text) =>
        $"\"{text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
}
