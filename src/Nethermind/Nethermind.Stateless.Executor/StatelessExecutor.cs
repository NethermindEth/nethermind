// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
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

        try
        {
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
                if (TryRecoverSenders(transactions, payload.EncodedTransactions, specProvider, spec))
                {
                    using Witness witness = payload.Witness.ToWitness();

                    // Reconstruction derives body roots; the hash check above binds them to the declared block hash.
                    success = Execute(block, witness, specProvider, validateHashes: false);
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
        => Execute(suggestedBlock, witness, specProvider, validateHashes: true);

    private static bool Execute(Block suggestedBlock, Witness witness, ISpecProvider specProvider, bool validateHashes,
        IBlockTracer? blockTracer = null)
    {
        InitializeKzg(specProvider.GetSpec(suggestedBlock.Header));
        StatelessBlockProcessingEnv blockProcessingEnv = new(witness, specProvider, Always.Valid, NullLogManager.Instance);
        StatelessBlockProcessingResult result = blockProcessingEnv.Process(suggestedBlock, validateHashes, blockTracer);
        if (!result.IsValid)
        {
            Debug.WriteLine(result.Error);
        }

        return result.IsValid;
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
