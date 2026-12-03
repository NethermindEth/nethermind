// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Spectre.Console;
using System.Text.Json;

namespace Nethermind.DocGen;

internal static class DBSizeGenerator
{
    private const string _startMark = "<!--[start autogen]-->";
    private const string _endMark = "<!--[end autogen]-->";

    private static readonly List<string> _dbList =
    [
        "state",
        "receipts",
        "blocks",
        "headers",
        "code",
        "blobTransactions"
    ];

    internal static bool Generate(string docsPath, string? dbSizeSourcePath)
    {
        IList<string> chainOrder =
        [
            "mainnet",
            "sepolia",
            "gnosis",
            "chiado",
            "energyweb",
            "volta"
        ];

        dbSizeSourcePath ??= AppDomain.CurrentDomain.BaseDirectory;

        List<string?> chains = Directory
            .EnumerateFiles(dbSizeSourcePath, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(c =>
            {
                int i = chainOrder.IndexOf(c!);

                return i == -1 ? int.MaxValue : i;
            })
            .ToList();

        if (chains.Count == 0)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]No JSON database size reports found in[/] {dbSizeSourcePath}");
            return false;
        }

        GenerateFile(Path.Join(docsPath, "docs", "fundamentals"), dbSizeSourcePath, chains!);
        GenerateFile(Path.Join(docsPath, "versioned_docs", $"version-{GetLatestVersion(docsPath)}", "fundamentals"), dbSizeSourcePath, chains!);
        return true;
    }

    private static void GenerateFile(string docsPath, string dbSizeSourcePath, IList<string> chains)
    {
        string fileName = Path.Join(docsPath, "database.md");
        string tempFileName = Path.Join(docsPath, "~database.md");

        // Delete the temp file if it exists
        File.Delete(tempFileName);

        using StreamReader readStream = new(File.OpenRead(fileName));
        using StreamWriter writeStream = new(File.OpenWrite(tempFileName));

        writeStream.NewLine = "\n";

        string? line = string.Empty;

        do
        {
            line = readStream.ReadLine();

            writeStream.WriteLine(line);
        }
        while (!line?.Equals(_startMark, StringComparison.Ordinal) ?? false);

        writeStream.WriteLine();

        WriteMarkdown(writeStream, dbSizeSourcePath, chains!);

        bool skip = true;

        for (line = readStream.ReadLine(); line is not null; line = readStream.ReadLine())
        {
            if (skip)
            {
                if (line?.Equals(_endMark, StringComparison.Ordinal) ?? false)
                    skip = false;
                else
                    continue;
            }

            writeStream.WriteLine(line);
        }

        readStream.Close();
        writeStream.Close();

        File.Move(tempFileName, fileName, true);

        AnsiConsole.MarkupLine($"[green]Updated[/] {fileName}");
    }

    private static void WriteMarkdown(StreamWriter file, string dbSizeSourcePath, IList<string> chains)
    {
        file.WriteLine("<Tabs>");

        foreach (string chain in chains)
            WriteChainSize(file, dbSizeSourcePath, chain);

        file.WriteLine("""
            </Tabs>

            """);
    }

    private static void WriteChainSize(StreamWriter file, string dbSizeSourcePath, string chain)
    {
        string path = Path.Join(dbSizeSourcePath, $"{chain}.json");
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));

        if (json.RootElement.ValueKind != JsonValueKind.Object)
            return;

        string chainCapitalized = $"{char.ToUpper(chain[0])}{chain[1..]}";

        file.WriteLine($"""
            <TabItem value="{chain}" label="{chainCapitalized}">

            """);

        JsonElement.ObjectEnumerator items = json.RootElement.EnumerateObject();

        foreach (string db in _dbList)
        {
            string size = items
                .FirstOrDefault(e => e.Name.Contains(db, StringComparison.Ordinal))
                .Value.ToString();

            file.WriteLine($"- `{db}`: {FormatSize(size)}");
        }

        string totalSize = items
            .FirstOrDefault(e => e.Name.EndsWith("nethermind_db", StringComparison.Ordinal))
            .Value.ToString();

        file.WriteLine($"""
            - ...
            - **Total: {FormatSize(totalSize)}**

            </TabItem>
            """);
    }

    private static string FormatSize(string value) => value
        .Replace("G", " GB")
        .Replace("M", " MB")
        .Replace("K", " KB");

    private static string GetLatestVersion(string path)
    {
        using FileStream versionsJson = File.OpenRead(Path.Join(path, "versions.json"));
        string[] versions = JsonSerializer.Deserialize<string[]>(versionsJson)!;

        return versions[0];
    }
}
