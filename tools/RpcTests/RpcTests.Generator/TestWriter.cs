// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartFormat;
using SmartFormat.Core.Parsing;

namespace Nethermind.RpcTests.Generator;

// not thread-safe
public sealed class TestWriter(Filter filter, Format outputFormat) : IAsyncDisposable
{
    private static readonly JsonWriterOptions JsonOptions = new() { Indented = true };

    // Case-insensitive on every platform: on a case-insensitive file system two spellings of one path
    // would otherwise truncate each other, and on a case-sensitive one merging them loses no tests.
    private readonly HashSet<string> _writtenPaths = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private Utf8JsonWriter? _jsonWriter;
    private int _testN;
    private string? _currentOutFile;
    private bool _isContinuation;

    public int OutputCount => _writtenPaths.Count;

    public async Task WriteAsync(TestCase testCase)
    {
        if (!filter.IncludeResponse(testCase.Response)) return;

        string outFile = Path.GetFullPath(GetOutputPath(testCase));
        if (!_writtenPaths.Comparer.Equals(outFile, _currentOutFile))
        {
            await CloseCurrentFileAsync();
            OpenFile(outFile);
        }

        WriteTest(testCase.Request, testCase.Response);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseCurrentFileAsync();
        _jsonWriter?.Dispose();
    }

    /// <remarks>
    /// A file's tests are buffered and written when it is closed, so an output error does not fault the
    /// writer while the producer still runs. A path written earlier in this run is continued: tests for
    /// one output can arrive split, e.g. when a response is recorded in the rotated file after its
    /// request's file.
    /// </remarks>
    private void OpenFile(string outputPath)
    {
        _buffer.ResetWrittenCount();
        if (_jsonWriter is null) _jsonWriter = new Utf8JsonWriter(_buffer, JsonOptions);
        else _jsonWriter.Reset();

        _jsonWriter.WriteStartArray();

        _isContinuation = _writtenPaths.TryGetValue(outputPath, out string? writtenPath);
        if (_isContinuation)
        {
            // The file already holds the array start; drop ours and separate the new tests from the old ones.
            _jsonWriter.Flush();
            _buffer.ResetWrittenCount();
            _buffer.Write(","u8);
        }

        _currentOutFile = writtenPath ?? outputPath;
        _writtenPaths.Add(_currentOutFile);
    }

    private void WriteTest(JsonNode request, JsonNode response)
    {
        _jsonWriter!.WriteStartObject();
        _jsonWriter.WritePropertyName("request");
        request.WriteTo(_jsonWriter);
        _jsonWriter.WritePropertyName("response");
        response.WriteTo(_jsonWriter);
        _jsonWriter.WriteEndObject();
    }

    private async ValueTask CloseCurrentFileAsync()
    {
        if (_currentOutFile is null) return;

        string outFile = _currentOutFile;
        _currentOutFile = null;

        _jsonWriter!.WriteEndArray();
        _jsonWriter.Flush();

        await using FileStream fileStream = new(outFile, _isContinuation ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        if (_isContinuation)
        {
            // Overwrite the array end: the writer's new line followed by ']'.
            fileStream.Seek(-(JsonOptions.NewLine.Length + 1), SeekOrigin.End);
        }

        await fileStream.WriteAsync(_buffer.WrittenMemory);
    }

    private string GetOutputPath(TestCase testCase)
    {
        testCase.TestN = ++_testN; // TODO: avoid mutating test case
        return Smart.Default.Format(outputFormat, testCase);
    }
}
