// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core.Crypto;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.Json;
using System.IO.Abstractions;

namespace Nethermind.Blockchain.Tracing.GethStyle;

public class GethLikeBlockFileTracer : BlockTracerBase<GethLikeTxTrace, GethLikeTxFileTracer>, IDisposable, IGethFileTraceSink
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly Block _block;
    private Stream? _file;
    private GethLikeTxFileTracer? _txTracer;
    private readonly string _fileNameFormat;
    private readonly List<string> _fileNames = [];
    private readonly IFileSystem _fileSystem;
    private Utf8JsonWriter? _jsonWriter;
    private readonly GethTraceOptions _options;
    private readonly IReleaseSpec _spec;
    private readonly JsonSerializerOptions _serializerOptions = new() { TypeInfoResolver = TracingJsonContext.Default };

    /// <summary>
    /// Creates a file tracer for the transactions in a block.
    /// </summary>
    /// <param name="block">Block being traced.</param>
    /// <param name="options">Geth trace configuration.</param>
    /// <param name="fileSystem">File system used to write the trace files.</param>
    /// <param name="spec">Active specification used for intrinsic gas and self-destruct refunds.</param>
    public GethLikeBlockFileTracer(
        Block block,
        GethTraceOptions options,
        IFileSystem fileSystem,
        IReleaseSpec spec) : base(options?.TxHash == Hash256.Zero ? null : options?.TxHash) // As in Geth, a zero hash traces every transaction
    {
        _block = block ?? throw new ArgumentNullException(nameof(block));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));

        string hash = _block.GetOrCalculateHash().Bytes[..4].ToHexString(true);

        _fileNameFormat = _fileSystem.Path.Combine(_fileSystem.Path.GetTempPath(), $"block_{hash}-{{0}}-{{1}}-{{2}}.jsonl");

        _serializerOptions.Converters.Add(new GethLikeTxTraceJsonLinesConverter());
    }

    public IReadOnlyCollection<string> FileNames => _fileNames.AsReadOnly();

    public override void EndBlockTrace()
    {
        base.EndBlockTrace();

        DisposeFileStreamIfAny();
    }

    protected override void AddTrace(GethLikeTxTrace trace) { }

    protected override GethLikeTxTrace OnEnd(GethLikeTxFileTracer txTracer)
    {
        GethLikeTxTrace trace = txTracer.BuildResult();

        DumpActionEnd(trace.ReturnValue, trace.Gas, txTracer.TopLevelError);

        DisposeFileStreamIfAny();

        return trace;
    }

    protected override GethLikeTxFileTracer OnStart(Transaction? tx)
    {
        ArgumentNullException.ThrowIfNull(tx);

        // Ensure the current file stream is disposed in case of API misuse
        DisposeFileStreamIfAny();

        _fileNames.Add(GetFileName(tx.Hash ?? tx.CalculateHash()));

        _file = _fileSystem.File.OpenWrite(_fileNames.Last());
        _jsonWriter = new(_file);

        ulong? standardIntrinsicGas = TopLevelGasTracker.GetStandardIntrinsicGas(tx, _spec, _block.Header.GasLimit);
        return _txTracer = new(this, _options, (long)_spec.GasCosts.DestroyRefund, standardIntrinsicGas);
    }

    void IGethFileTraceSink.WriteEntry(GethTxFileTraceEntry entry) => DumpTraceEntry(entry);

    void IGethFileTraceSink.WriteActionEnd(ReadOnlyMemory<byte> output, ulong gas, string? error) =>
        DumpActionEnd(output, gas, error);

    private void DisposeFileStreamIfAny()
    {
        _jsonWriter?.Dispose();
        _file?.Dispose();

        _txTracer = null;
        _file = null;
        _jsonWriter = null;
    }

    private bool LimitReached => _options.Limit != 0 && _file is not null && _file.Position > _options.Limit;

    private void DumpTraceEntry(GethTxFileTraceEntry entry)
    {
        Debug.Assert(_jsonWriter is not null);
        if (!LimitReached)
            TypeInfoJsonSerializer.Serialize(_jsonWriter, entry, _serializerOptions);
        if (LimitReached) _txTracer?.StopCapture();
    }

    private void DumpActionEnd(ReadOnlyMemory<byte> output, ulong gasUsed, string? error)
    {
        if (LimitReached)
            return;

        _jsonWriter!.WriteStartObject();
        _jsonWriter.WritePropertyName("output");
        ByteArrayConverter.Convert(_jsonWriter, output.Span, skipLeadingZeros: false, addHexPrefix: false);
        _jsonWriter.WritePropertyName("gasUsed");
        HexWriter.WriteUlongHexStringValue(_jsonWriter, gasUsed);
        if (error is not null)
            GethLikeTxTraceJsonLinesConverter.WriteError(_jsonWriter, error);
        _jsonWriter.WriteEndObject();
        GethLikeTxTraceJsonLinesConverter.WriteLineEnd(_jsonWriter);
        if (LimitReached) _txTracer?.StopCapture();
    }

    private string GetFileName(Hash256 txHash)
    {
        string hash = txHash.Bytes[..4].ToHexString(true);
        int index = 0;
        string suffix = string.Create(8, Random.Shared,
            static (chars, rand) =>
            {
                for (int i = 0; i < chars.Length; i++)
                    chars[i] = Alphabet[rand.Next(0, Alphabet.Length)];
            });

        for (; index < _block.Transactions.Length; index++)
        {
            Transaction transaction = _block.Transactions[index];
            if ((transaction.Hash ?? transaction.CalculateHash()) == txHash)
                break;
        }

        return string.Format(_fileNameFormat, index, hash, suffix);
    }

    public void Dispose() => DisposeFileStreamIfAny();

    internal sealed record TxTraceSummary(
        [property: JsonPropertyName("output")] string Output,
        [property: JsonPropertyName("gasUsed")] string GasUsed);
}
