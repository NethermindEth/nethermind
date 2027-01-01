// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Compression;

using Nethermind.Core.Resettables;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.TraceStore;

public class ParityLikeTraceSerializer(ILogManager logManager, int maxDepth = ParityLikeTraceSerializer.DefaultDepth, bool verifySerialized = false) : ITraceSerializer<ParityLikeTxTrace>
{
    public const int DefaultDepth = 3200;

    /// <summary>The <see cref="ParityLikeTxTrace.StoreVersion"/> of the traces written now.</summary>
    /// <remarks>Version 1 reports EIP-8037 state gas apart from the execution gas, which earlier traces count it in.</remarks>
    public const int CurrentVersion = 1;

    private static readonly byte[] _emptyBytes = { 0 };
    private static readonly List<ParityLikeTxTrace> _emptyTraces = [];

    private readonly ILogger _logger = logManager?.GetClassLogger<ParityLikeTraceSerializer>() ?? default;
    private readonly IJsonSerializer _jsonSerializer = new EthereumJsonSerializer(maxDepth);
    private readonly int _maxDepth = maxDepth;
    private readonly bool _verifySerialized = verifySerialized;

    public unsafe List<ParityLikeTxTrace>? Deserialize(Span<byte> serialized)
    {
        if (serialized.Length <= 1) return _emptyTraces;

        fixed (byte* pBuffer = &serialized[0])
        {
            using UnmanagedMemoryStream input = new(pBuffer, serialized.Length);
            return Deserialize(input);
        }
    }

    public List<ParityLikeTxTrace>? Deserialize(Stream serialized)
    {
        using GZipStream compressionStream = new(serialized, CompressionMode.Decompress);
        return _jsonSerializer.Deserialize<List<ParityLikeTxTrace>>(compressionStream);
    }

    public byte[] Serialize(IReadOnlyCollection<ParityLikeTxTrace> traces)
    {
        if (traces.Count == 0) return _emptyBytes;

        CheckDepth(traces);

        foreach (ParityLikeTxTrace trace in traces)
        {
            trace.StoreVersion = CurrentVersion;
        }

        using MemoryStream output = RecyclableStream.GetStream("Parity");
        using (GZipStream compressionStream = new(output, CompressionMode.Compress, leaveOpen: true))
        {
            _jsonSerializer.Serialize(compressionStream, traces);
        }

        byte[] result = output.ToArray();

        // This is for testing
        if (_verifySerialized)
        {
            Task.Run(() =>
            {
                try
                {
                    Deserialize(result);
                }
                catch (Exception e)
                {
                    ParityLikeTxTrace? trace = traces.FirstOrDefault();
                    string tracesWrittenToPath = Path.Combine(Path.GetTempPath(), $"{trace?.BlockNumber}-{trace?.BlockHash}.zip");
                    if (_logger.IsError) _logger.Error($"Can't deserialize trace logs for block {trace?.BlockNumber} ({trace?.BlockHash}), size {result.Length}, dump: {tracesWrittenToPath}", e);
                    File.WriteAllBytes(tracesWrittenToPath, result);
                }
            });
        }

        return result;
    }

    private void CheckDepth(IReadOnlyCollection<ParityLikeTxTrace> parityLikeTxTraces)
    {
        int depth = 0;
        foreach (ParityLikeTxTrace trace in parityLikeTxTraces)
        {
            if (trace.Action is not null)
            {
                CheckDepth(trace.Action, depth);
            }
        }
    }

    private void CheckDepth(ParityTraceAction action, int depth)
    {
        depth++;

        if (depth >= _maxDepth)
        {
            throw new ArgumentException("Trace depth is too high");
        }

        for (int index = 0; index < action.Subtraces.Count; index++)
        {
            CheckDepth(action.Subtraces[index], depth);
        }
    }
}
