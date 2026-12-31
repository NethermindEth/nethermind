// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Stateless.Execution.IO;

namespace Nethermind.Stateless.Execution;

public static partial class StatelessExecutor
{
    private static readonly StatelessValidationResult _defaultFailureResult = new()
    {
        NewPayloadRequestRoot = Hash256.Zero,
        IsSuccess = false,
        ChainId = 0,
        SchemaId = 0
    };

    static partial void InitializeKzg(IReleaseSpec spec)
    {
        if (spec.IsEip4844Enabled && !KzgPolynomialCommitments.IsInitialized)
            KzgPolynomialCommitments.InitializeAsync().GetAwaiter().GetResult();
    }

    static partial void TraceSystemCalls(StatelessBlockProcessingEnv blockProcessingEnv, ITxTracer? tracer) =>
        blockProcessingEnv.SystemCallTracer = tracer;

    /// <summary>Executes the stateless input <paramref name="data"/> as the guest does, reporting its transactions to
    /// <paramref name="blockTracer"/> and what its system calls run to <paramref name="systemCallTracer"/>.</summary>
    /// <returns>Whether the block is valid.</returns>
    /// <remarks>Host only: for tools that study what the guest runs, such as the guest profile collector
    /// (<c>tools/GuestProfile</c>). The guest build has no tracing.</remarks>
    public static bool Trace(ReadOnlySpan<byte> data, IBlockTracer blockTracer, ITxTracer? systemCallTracer = null)
    {
        StatelessPayload payload = InputDecoder.Decode(data);
        Block block = payload.GetBlock();
        if (!BlobVersionedHashesMatch(block.Transactions, payload.VersionedHashes.Span) || !HeaderValidator.ValidateHash(block.Header))
            return false;

        ISpecProvider specProvider = payload.SpecProvider;
        IReleaseSpec spec = specProvider.GetSpec(block.Header);
        if (!SupportsExecution(specProvider, spec) || !TryRecoverSenders(block.Transactions, payload.EncodedTransactions, specProvider, spec))
            return false;

        using Witness witness = payload.Witness.ToWitness();
        return Execute(block, witness, specProvider, spec, validateHashes: false, blockTracer, systemCallTracer);
    }
}
