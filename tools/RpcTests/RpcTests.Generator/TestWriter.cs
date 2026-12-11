// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using SmartFormat;
using SmartFormat.Core.Parsing;

namespace Nethermind.RpcTests.Generator;

// not thread-safe
public sealed class TestWriter(Filter filter, Format outputFormat) : IAsyncDisposable
{
    private static readonly byte[] ArrayStart = "["u8.ToArray();
    private static readonly byte[] ArrayEnd = "\n]"u8.ToArray();
    private static readonly byte[] FirstItemSeparator = "\n"u8.ToArray();
    private static readonly byte[] ItemSeparator = ",\n"u8.ToArray();

    // Case-insensitive on every platform: on a case-insensitive file system two spellings of one path
    // would otherwise truncate each other, and on a case-sensitive one merging them loses no tests.
    private readonly HashSet<string> _writtenPaths = [with(StringComparer.OrdinalIgnoreCase)];
    private int _testN;
    private string? _currentOutFile;
    private FileStream? _fileStream;
    private bool _isFileEmpty;

    public int OutputCount => _writtenPaths.Count;

    public async Task WriteAsync(TestCase testCase)
    {
        if (!filter.IncludeResponse(testCase.Response)) return;

        string outFile = Path.GetFullPath(GetOutputPath(testCase));
        if (!_writtenPaths.Comparer.Equals(outFile, _currentOutFile))
        {
            await CloseCurrentFileAsync();
            await OpenFileAsync(outFile);
        }

        await WriteTestAsync(testCase.Request, testCase.Response);
    }

    public ValueTask DisposeAsync() => CloseCurrentFileAsync();

    /// <remarks>
    /// A path written earlier in this run is reopened and its array continued: tests for one output
    /// can arrive split, e.g. when a response is recorded in the rotated file after its request's file.
    /// </remarks>
    private async Task OpenFileAsync(string outputPath)
    {
        if (_writtenPaths.TryGetValue(outputPath, out string? writtenPath))
        {
            _fileStream = new FileStream(writtenPath, FileMode.Open, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            _fileStream.SetLength(_fileStream.Length - ArrayEnd.Length);
            _fileStream.Seek(0, SeekOrigin.End);
            _currentOutFile = writtenPath;
            _isFileEmpty = false;
            return;
        }

        _fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        await _fileStream.WriteAsync(ArrayStart);
        _currentOutFile = outputPath;
        _isFileEmpty = true;
        _writtenPaths.Add(outputPath);
    }

    private async Task WriteTestAsync(JsonNode request, JsonNode response)
    {
        await _fileStream!.WriteAsync(_isFileEmpty ? FirstItemSeparator : ItemSeparator);
        _isFileEmpty = false;

        await using Utf8JsonWriter jsonWriter = new(_fileStream, new JsonWriterOptions { Indented = true, NewLine = "\n" });
        jsonWriter.WriteStartObject();
        jsonWriter.WritePropertyName("request");
        request.WriteTo(jsonWriter);
        jsonWriter.WritePropertyName("response");
        response.WriteTo(jsonWriter);
        jsonWriter.WriteEndObject();
    }

    private async ValueTask CloseCurrentFileAsync()
    {
        if (_fileStream is null) return;

        await _fileStream.WriteAsync(ArrayEnd);
        await _fileStream.DisposeAsync();

        _fileStream = null;
        _currentOutFile = null;
    }

    private string GetOutputPath(TestCase testCase)
    {
        testCase.TestN = ++_testN; // TODO: avoid mutating test case
        return Smart.Default.Format(outputFormat, testCase);
    }
}
