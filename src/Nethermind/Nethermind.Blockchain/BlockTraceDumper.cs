// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain;

public static class BlockTraceDumper
{
    private const string UnknownHash = "unknown";
    public static void LogDiagnosticRlp(
        Block block,
        ILogger logger,
        bool toFile,
        bool toLog)
    {
        if (toFile || toLog)
        {
            using ArrayPoolSpan<byte> rlp = Rlp.GetDecoderOrThrow<Block>().EncodeToArrayPoolSpan(block, RlpBehaviors.AllowExtraBytes);
            Hash256? blockHash = block.Hash;
            if (toFile)
            {
                string fileName = $"block_{blockHash}.rlp";
                using FileStream diagnosticFile = GetFileStream(fileName);
                diagnosticFile.Write(rlp);
                if (logger.IsInfo)
                    logger.Info($"Created a RLP dump of invalid block {blockHash} in file {diagnosticFile.Name:hide}");
            }

            if (toLog)
            {
                if (logger.IsInfo) logger.Info($"RLP dump of invalid block {blockHash} is {rlp.AsReadOnlyMemory().ToHexString()}");
            }
        }
    }

    public static void LogDiagnosticTrace(
        IBlockTracer blockTracer,
        Either<Hash256, IList<Block>> blocksOrHash,
        ILogger logger) => LogDiagnosticTrace(blockTracer, blocksOrHash, logger, long.MaxValue);

    public static void LogDiagnosticTrace(
        IBlockTracer blockTracer,
        Either<Hash256, IList<Block>> blocksOrHash,
        ILogger logger,
        long maxOutputBytes)
    {
        string fileName = string.Empty;
        bool isSuccess = GetConditionAndHashString(blocksOrHash, out string logCondition, out string blockHash);

        string state = isSuccess ? "success" : "failed";
        try
        {
            if (blockTracer is BlockReceiptsTracer receiptsTracer)
            {
                fileName = $"receipts_{blockHash}_{state}.txt";
                string path = SaveTraceFile(fileName, receiptsTracer.DiagnosticReceipts, maxOutputBytes);
                if (logger.IsInfo)
                    logger.Info($"Created a Receipts trace of {logCondition} block {blockHash} in file {path:hide}");
            }

            if (blockTracer is GethLikeBlockMemoryTracer gethTracer)
            {
                fileName = $"gethStyle_{blockHash}_{state}.txt";
                IReadOnlyCollection<GethLikeTxTrace> trace = gethTracer.BuildResult();
                string path = SaveTraceFile(fileName, trace, maxOutputBytes);
                if (logger.IsInfo)
                    logger.Info($"Created a Geth-style trace of {logCondition} block {blockHash} in file {path:hide}");
            }

            if (blockTracer is ParityLikeBlockTracer parityTracer)
            {
                fileName = $"parityStyle_{blockHash}_{state}.txt";
                IReadOnlyCollection<ParityLikeTxTrace> trace = parityTracer.BuildResult();
                string path = SaveTraceFile(fileName, trace, maxOutputBytes);
                if (logger.IsInfo)
                    logger.Info($"Created a Parity-style trace of {logCondition} block {blockHash} in file {path:hide}");
            }
        }
        catch (TraceDataLimitExceededException)
        {
            if (logger.IsWarn)
                logger.Warn($"Skipped trace of {logCondition} block {blockHash} because the output exceeds {maxOutputBytes} bytes.");
        }
        catch (IOException e)
        {
            if (logger.IsError)
                logger.Error($"Cannot save trace of {logCondition} block {blockHash} in file {fileName:hide}", SensitiveLogMasking.Enabled ? null : e);
        }
    }

    private static string SaveTraceFile<T>(string fileName, T trace, long limit)
    {
        string path = Path.Combine(Path.GetTempPath(), fileName);
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            FileStreamOptions fileOptions = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (FileStream file = new(temporaryPath, fileOptions))
            {
                JsonSerializerOptions options = EthereumJsonSerializer.JsonOptionsIndented;
                using Utf8JsonWriter writer = new(new LimitedTraceWriter(file, limit), new JsonWriterOptions
                {
                    Indented = options.WriteIndented,
                    Encoder = options.Encoder,
                    MaxDepth = options.MaxDepth,
                    NewLine = options.NewLine
                });
                TypeInfoJsonSerializer.Serialize(writer, trace, options);
                writer.Flush();
            }
            File.Move(temporaryPath, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private sealed class LimitedTraceWriter(FileStream file, long limit) : IBufferWriter<byte>
    {
        private const int WriterReserve = 4096;
        private byte[] _buffer = [];
        private long _written;

        public void Advance(int count)
        {
            if (count > limit - _written) throw new TraceDataLimitExceededException(limit);
            file.Write(_buffer.AsSpan(0, count));
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            // UTF-16 string size hints can exceed the final UTF-8 byte count.
            long capacity = Math.Min(Array.MaxLength, 3 * Math.Min(Array.MaxLength, limit - _written) + WriterReserve);
            if (sizeHint > capacity) throw new TraceDataLimitExceededException(limit);
            if (Math.Max(1, sizeHint) > _buffer.Length) _buffer = new byte[Math.Max(WriterReserve, sizeHint)];
            return _buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }

    private static bool GetConditionAndHashString(Either<Hash256, IList<Block>> blocksOrHash, out string condition, out string blockHash)
    {
        if (blocksOrHash.Is(out Hash256? failedBlockHash))
        {
            condition = "invalid";
            blockHash = failedBlockHash.ToString();
            return false;
        }

        if (blocksOrHash.Is(out IList<Block>? blocks))
        {
            condition = "valid on rerun";

            blockHash = blocks.Count == 1
                ? HashToString(blocks[0].Hash)
                : string.Join("|", blocks.Select(static b => HashToString(b.Hash)));
            return true;
        }

        condition = UnknownHash;
        blockHash = UnknownHash;
        return false;
    }

    private static string HashToString(Hash256? hash) => hash?.ToString() ?? UnknownHash;

    private static FileStream GetFileStream(string name) =>
        new(
            Path.Combine(Path.GetTempPath(), name),
            FileMode.Create,
            FileAccess.Write);

    public static void LogTraceFailure(IBlockTracer blockTracer, BlockHeader? parent, Exception exception, ILogger logger)
    {
        if (logger.IsError)
            logger.Error($"Cannot create trace of blocks starting from {parent?.Hash} of type {blockTracer.GetType().Name}", exception);
    }
}
