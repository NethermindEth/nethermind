// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Stateless.Execution.IO;

namespace Nethermind.Stateless.Execution;

public static partial class StatelessExecutor
{
    public static byte[] Execute(ReadOnlySpan<byte> data)
    {
        byte[] output = StatelessValidationResult.Encode(_defaultFailureResult);
        FailureOutput = output;
        StatelessPayload payload;
        ReadOnlySpan<byte> senderHints;
        ReadOnlySpan<byte> recoveryHints;

        try
        {
            HintedStatelessInput.TrySplit(data, out data, out senderHints, out recoveryHints);
            // Also installs the run's hash seed, which every hash-keyed container below depends on.
            payload = InputDecoder.Decode(data);
            // Nothing reads the input again but the state nodes kept at its front and the witness codes, which move to
            // just past them; the rest is free to reuse.
            ReadOnlySpan<byte> consumed = data[WitnessNode.EndPlacement(data)..];
            KeccakHash.DonateConsumedInput(consumed[WitnessCode.PlaceInConsumedInput(payload.Witness.Codes, consumed)..]);
        }
        catch (Exception ex) when (!IsOutOfMemory(ex))
        {
            Debug.WriteLine(ex.Message);
            return output;
        }

        StatelessValidationResult result = new()
        {
            NewPayloadRequestRoot = payload.NewPayloadRequestRoot,
            IsSuccess = false,
            ChainId = payload.ChainId,
            SchemaId = payload.SchemaId
        };
        output = StatelessValidationResult.Encode(result);
        bool success = false;

        // Published before block reconstruction, the first step that can throw, so a failure there
        // still reports the decoded metadata rather than the zero sentinel.
        FailureOutput = output;

        try
        {
            Block block = payload.GetBlock();
            Transaction[] transactions = block.Transactions;

            if (BlobVersionedHashesMatch(transactions, payload.VersionedHashes.Span) &&
                HeaderValidator.ValidateHash(block.Header))
            {
                ISpecProvider specProvider = payload.SpecProvider;
                IReleaseSpec spec = specProvider.GetSpec(block.Header);
                if (!SupportsExecution(specProvider, spec)) return output;
                if (TrySetHintedSenders(transactions, payload.EncodedTransactions, block.Header.Hash!, senderHints, recoveryHints,
                        specProvider, spec))
                {
                    using Witness witness = payload.Witness.ToWitness();

                    // Reconstruction derives body roots; the hash check above binds them to the declared block hash.
                    success = Execute(block, witness, specProvider, spec, validateHashes: false);
                }
            }
        }
        catch (Exception ex) when (!IsOutOfMemory(ex))
        {
            Debug.WriteLine(ex.Message);
        }

        if (success)
        {
            result.IsSuccess = true;
            output = StatelessValidationResult.Encode(result);
        }

        return output;
    }

    /// <summary>Returns whether <paramref name="exception"/> is running out of memory, which the validation result must not report.</summary>
    /// <remarks>
    /// Memory is a limit of the machine validating the block, not a property of the block, so a valid block can run out of it.
    /// Reporting that as an invalid block would make the guest prove a valid block invalid; letting the exception through
    /// aborts the run instead. Inner exceptions count too, at any depth, as decoders and initializers wrap what they catch.
    /// </remarks>
    private static bool IsOutOfMemory(Exception exception) => exception.IsOrWraps<OutOfMemoryException>();

    /// <summary>Loads the KZG trusted setup the block's blob transactions need; the guest verifies none.</summary>
    static partial void InitializeKzg(IReleaseSpec spec);

    public static bool Execute(Block suggestedBlock, Witness witness, ISpecProvider specProvider)
    {
        IReleaseSpec spec = specProvider.GetSpec(suggestedBlock.Header);
        return SupportsExecution(specProvider, spec) && Execute(suggestedBlock, witness, specProvider, spec, validateHashes: true);
    }

    internal static bool SupportsExecution(ISpecProvider specProvider, IReleaseSpec spec)
    {
        if (specProvider.SealEngine != SealEngineType.AuRa || !spec.WithdrawalsEnabled) return true;
        Debug.WriteLine("Stateless execution does not support AuRa withdrawal contracts.");
        return false;
    }

    private static bool Execute(Block suggestedBlock, Witness witness, ISpecProvider specProvider, IReleaseSpec spec,
        bool validateHashes, IBlockTracer? blockTracer = null)
    {
        // Every entry point executes through here, so none can run a block without the setup.
        InitializeKzg(spec);
        using ArrayPoolList<BlockHeader> headers = witness.DecodeHeaders();
        BlockHeader parentHeader;

        // The parent header must be the last one in the list
        // and must match the parent hash of the suggested block
        if (headers.Count > 0 && suggestedBlock.Header.ParentHash == headers[^1].Hash)
        {
            parentHeader = headers[^1];
        }
        else
        {
            Debug.WriteLine("Witness is missing the parent header");
            return false;
        }

        StatelessBlockTree blockTree = new(headers);
        HeaderValidator headerValidator = new(
            blockTree,
            Always.Valid,
            specProvider,
            NullLogManager.Instance
        );
        BlockValidator blockValidator = new(
            new TxValidator(specProvider.ChainId),
            headerValidator,
            new UnclesValidator(blockTree, headerValidator, Always.Valid, NullLogManager.Instance),
            specProvider,
            NullLogManager.Instance
        );

        if (!blockValidator.ValidateSuggestedBlock(suggestedBlock, parentHeader, out string? error, validateHashes))
        {
            Debug.WriteLine(error);
            return false;
        }

        StatelessBlockProcessingEnv blockProcessingEnv = new(
            witness, specProvider, Always.Valid, NullLogManager.Instance, blockTree, blockValidator);

        if (!blockProcessingEnv.WorldState.TryBeginScope(parentHeader, out IDisposable? scope))
        {
            Debug.WriteLine("The witness does not contain the parent state root.");
            return false;
        }

        using IDisposable _ = scope;
        IBlockProcessor blockProcessor = blockProcessingEnv.BlockProcessor;

        (Block processedBlock, TxReceipt[] receipts) = blockProcessor.ProcessOne(
            suggestedBlock,
            ProcessingOptions.ReadOnlyChain,
            blockTracer ?? NullBlockTracer.Instance,
            spec);

        if (!blockValidator.ValidateProcessedBlock(processedBlock, receipts, suggestedBlock, out error))
        {
            Debug.WriteLine(error);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Gets the encoded failure result of the current execution. Intended for zkVM guests.
    /// </summary>
    /// <remarks>
    /// As there's no exception unwinding in the zkVM runtime, an exception thrown during execution
    /// never reaches the catch block in <see cref="Execute(ReadOnlySpan{byte})"/>;
    /// instead, the runtime invokes the guest's <c>ZkvmThrow</c> callback.
    /// The failure result is therefore encoded up front, before execution begins, so the
    /// callback can access it.
    /// </remarks>
    public static ReadOnlyMemory<byte> FailureOutput { get; private set; }

    private static bool TryRecoverSenders(
        Transaction[] transactions, byte[][] encodedTransactions, ISpecProvider specProvider, IReleaseSpec spec)
    {
        bool? recoveredInBatch = null;
        TryRecoverSendersInBatch(transactions, encodedTransactions, specProvider, spec, ref recoveredInBatch);
        if (recoveredInBatch is { } recoveredAll)
            return recoveredAll;

        EthereumEcdsa ecdsa = new(specProvider.ChainId);
        Span<byte> recovered = stackalloc byte[PublicKey.PrefixedLengthInBytes];

        for (int i = 0; i < transactions.Length; i++)
        {
            Transaction transaction = transactions[i];

            if (!ecdsa.TryRecoverPublicKey(transaction, encodedTransactions[i], recovered, !spec.ValidateChainId))
                return false;

            transaction.SenderAddress = PublicKey.ComputeAddress(recovered[1..]);
        }

        return true;
    }

    /// <summary>Sets every sender, from the sender hints where the guest can check them all at once.</summary>
    /// <remarks>A failed check says nothing about the block, as the hints may be what is wrong, so recovery then decides.</remarks>
    private static bool TrySetHintedSenders(Transaction[] transactions, byte[][] encodedTransactions, Hash256 blockHash,
        ReadOnlySpan<byte> senderHints, ReadOnlySpan<byte> recoveryHints, ISpecProvider specProvider, IReleaseSpec spec)
    {
        bool verified = false;
        if (!senderHints.IsEmpty)
            TryVerifySendersInBatch(transactions, encodedTransactions, blockHash, senderHints, recoveryHints, specProvider, spec,
                ref verified);

        return verified || TryRecoverSenders(transactions, encodedTransactions, specProvider, spec);
    }

    /// <summary>Checks every signature against its sender hint in one call where the guest can, setting the senders and
    /// <paramref name="verified"/> when all match.</summary>
    static partial void TryVerifySendersInBatch(Transaction[] transactions, byte[][] encodedTransactions, Hash256 blockHash,
        ReadOnlySpan<byte> senderHints, ReadOnlySpan<byte> recoveryHints, ISpecProvider specProvider, IReleaseSpec spec,
        ref bool verified);

    /// <summary>Recovers every sender in one call where the guest can, setting <paramref name="recovered"/> to the outcome.</summary>
    static partial void TryRecoverSendersInBatch(
        Transaction[] transactions, byte[][] encodedTransactions, ISpecProvider specProvider, IReleaseSpec spec, ref bool? recovered);

    /// <summary>Returns whether <paramref name="transactions"/> commit to exactly <paramref name="expected"/>, in order.</summary>
    internal static bool BlobVersionedHashesMatch(Transaction[] transactions, ReadOnlySpan<Hash256> expected)
    {
        int index = 0;

        foreach (Transaction transaction in transactions)
        {
            byte[]?[]? hashes = transaction.BlobVersionedHashes;

            if (hashes is null)
                continue;

            foreach (byte[]? hash in hashes)
            {
                if (index == expected.Length || !expected[index].Bytes.SequenceEqual(hash))
                    return false;

                index++;
            }
        }

        return index == expected.Length;
    }
}
