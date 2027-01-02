// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using SmartFormat;
using SmartFormat.Core.Parsing;

namespace Nethermind.RpcTests.Generator;

// not thread-safe
public sealed class TestWriter : IAsyncDisposable
{
    private const int BufferSize = 64 * 1024;
    private static readonly JsonWriterOptions JsonOptions = new() { Indented = true };

    private readonly Filter _filter;
    private readonly Format _outputFormat;
    private readonly HashSet<string> _writtenPaths = [with(new OutputPathComparer())];
    private ArrayBufferWriter<byte> _buffer = new();
    private readonly Utf8JsonWriter _jsonWriter;
    private int _testN;
    private FileStream? _fileStream;

    public TestWriter(Filter filter, Format outputFormat)
    {
        _filter = filter;
        _outputFormat = outputFormat;
        _jsonWriter = new Utf8JsonWriter(_buffer, JsonOptions);
    }

    public int OutputCount => _writtenPaths.Count;

    public async Task WriteAsync(TestCase testCase, CancellationToken ct = default)
    {
        if (!_filter.IncludeResponse(testCase.Response)) return;

        string outFile = Path.GetFullPath(GetOutputPath(testCase));
        if (_fileStream is null || !_writtenPaths.Comparer.Equals(outFile, _fileStream.Name))
        {
            await CloseCurrentFileAsync();
            OpenFile(outFile);
        }
        else if (_buffer.Capacity > BufferSize)
        {
            StartArray(continuation: true);
        }

        _jsonWriter.WriteStartObject();
        _jsonWriter.WritePropertyName("request");
        testCase.Request.WriteTo(_jsonWriter);
        _jsonWriter.WritePropertyName("response");
        testCase.Response.WriteTo(_jsonWriter);
        _jsonWriter.WriteEndObject();

        // Only stage one test at a time. The file stream batches the writes.
        _jsonWriter.Flush();
        await _fileStream.WriteAsync(_buffer.WrittenMemory, ct);
        _buffer.ResetWrittenCount();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseCurrentFileAsync();
        }
        finally
        {
            _jsonWriter.Dispose();
        }
    }

    [MemberNotNull(nameof(_fileStream))]
    private void OpenFile(string outputPath)
    {
        bool continuation = _writtenPaths.Contains(outputPath);
        _fileStream = new FileStream(outputPath, continuation ? FileMode.Open : FileMode.Create,
            FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        if (continuation)
        {
            // Overwrite the newline and ']' left by the previous run of tests for this path.
            _fileStream.Seek(-(JsonOptions.NewLine.Length + 1), SeekOrigin.End);
        }
        else
        {
            _writtenPaths.Add(outputPath);
        }

        StartArray(continuation);
    }

    private void StartArray(bool continuation)
    {
        // Do not retain a large response for the rest of the run.
        if (_buffer.Capacity > BufferSize) _buffer = new();
        _jsonWriter.Reset(_buffer);
        _jsonWriter.WriteStartArray();
        if (continuation)
        {
            // Keep the writer at array depth, but replace its opening bracket with a separator.
            _jsonWriter.Flush();
            _buffer.ResetWrittenCount();
            _buffer.Write(","u8);
        }
    }

    private async ValueTask CloseCurrentFileAsync()
    {
        if (_fileStream is null) return;

        await using FileStream file = _fileStream;
        _fileStream = null;
        _buffer.ResetWrittenCount();
        _jsonWriter.WriteEndArray();
        _jsonWriter.Flush();
        await file.WriteAsync(_buffer.WrittenMemory);
        _buffer.ResetWrittenCount();
    }

    private string GetOutputPath(TestCase testCase)
    {
        testCase.TestN = ++_testN; // TODO: avoid mutating test case
        return Smart.Default.Format(_outputFormat, testCase);
    }

    private sealed class OutputPathComparer : IEqualityComparer<string>
    {
        private readonly Dictionary<(string, string), bool> _aliases = [];

        public int GetHashCode(string path) => StringComparer.OrdinalIgnoreCase.GetHashCode(path);

        public bool Equals(string? x, string? y)
        {
            if (x == y) return true;
            if (x is null || y is null || !StringComparer.OrdinalIgnoreCase.Equals(x, y)) return false;

            if (_aliases.TryGetValue((x, y), out bool sameFile)) return sameFile;

            // Only probe ambiguous spellings. Directory names and filenames may differ in case,
            // and the destination volume need not have the same case rules as the system volume.
            string probe = $"rpc-{Guid.NewGuid():N}";
            using FileStream marker = new(Path.Join(Path.GetDirectoryName(x), probe),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 1, FileOptions.DeleteOnClose);
            if (Path.GetFileName(x) != Path.GetFileName(y)) probe = probe.ToUpperInvariant();
            sameFile = File.Exists(Path.Join(Path.GetDirectoryName(y), probe));
            _aliases[(x, y)] = sameFile;
            return sameFile;
        }
    }
}
