// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Consensus.Processing;

public class BlockHashEventArgs(Hash256 blockHash, ProcessingResult processingResult, Exception? exception = null) : EventArgs
{
    public Hash256 BlockHash { get; } = blockHash;
    public ProcessingResult ProcessingResult { get; } = processingResult;
    public Exception? Exception { get; } = exception;
}

public enum ProcessingResult
{
    /// <summary>
    /// Processing was successful
    /// </summary>
    Success,

    /// <summary>
    /// Queue exception on adding block, or on loading it once queued
    /// </summary>
    QueueException,

    /// <summary>
    /// Block hash wasn't found
    /// </summary>
    MissingBlock,

    /// <summary>
    /// Exception during processing
    /// </summary>
    Exception,

    /// <summary>
    /// Processing failed
    /// </summary>
    ProcessingError,

    /// <summary>
    /// Invalid inclusion list
    /// </summary>
    InclusionListUnsatisfied
}
