// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Ethereum.Test.Base;
using Evm.T8n.Errors;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Evm.T8n.JsonTypes;

public class InputData
{
    public Dictionary<Address, AccountState>? Alloc { get; set; }
    public EnvJson? Env { get; set; }
    public TransactionForRpc[]? Txs { get; set; }
    public TransactionMetaData[]? TransactionMetaDataList { get; set; }
    public string? TxRlp { get; set; }

    public Transaction[] GetTransactions(IRlpDecoder<Transaction> decoder, ulong chainId)
    {
        if (TxRlp is not null)
        {
            RlpReader ctx = new(Bytes.FromHexString(TxRlp));
            return decoder.DecodeNonNullArray(ref ctx);
        }

        List<Transaction> transactions = [];
        if (Txs is not null && TransactionMetaDataList is not null)
        {
            EthereumEcdsa ecdsa = new(chainId);

            for (int i = 0; i < Txs.Length; i++)
            {
                Transaction transaction = (Transaction)Txs[i].ToTransaction();

                if (transaction.Type.SupportsFrames())
                {
                    FrameTransactionForRpc frameTransactionForRpc = (FrameTransactionForRpc)Txs[i];
                    transaction.SenderAddress = frameTransactionForRpc.From;
                    transaction.ChainId ??= chainId;
                    SignFrameTransaction(transaction, TransactionMetaDataList[i]);
                    transaction.Hash = transaction.CalculateHash();

                    transactions.Add(transaction);
                    continue;
                }

                transaction.SenderAddress = null; // t8n does not accept SenderAddress from input, so need to reset senderAddress

                SignTransaction(transaction, TransactionMetaDataList[i], (LegacyTransactionForRpc)Txs[i]);

                transaction.ChainId ??= chainId;
                transaction.SenderAddress ??= ecdsa.RecoverAddress(transaction);
                transaction.Hash = transaction.CalculateHash();

                transactions.Add(transaction);
            }
        }

        return transactions.ToArray();
    }

    private static void SignTransaction(Transaction transaction, TransactionMetaData transactionMetaData, LegacyTransactionForRpc txLegacy)
    {
        if (transactionMetaData.SecretKey is not null)
        {
            PrivateKey privateKey = new(transactionMetaData.SecretKey);
            transaction.SenderAddress = privateKey.Address;

            EthereumEcdsa ecdsa = new(transaction.ChainId ?? TestBlockchainIds.ChainId);

            ecdsa.Sign(privateKey, transaction, transactionMetaData.Protected ?? true);
        }
        else if (txLegacy.R.HasValue && txLegacy.S.HasValue && txLegacy.V.HasValue)
        {
            transaction.Signature = new Signature(txLegacy.R.Value, txLegacy.S.Value, txLegacy.V.Value.ToUInt64(null));
        }
    }

    private static void SignFrameTransaction(Transaction transaction, TransactionMetaData transactionMetaData)
    {
        using PrivateKey? privateKey = transactionMetaData.SecretKey is null ? null : new PrivateKey(transactionMetaData.SecretKey);

        if (privateKey is not null)
        {
            transaction.SenderAddress ??= privateKey.Address;
        }

        if (transaction.SenderAddress is null)
        {
            throw new T8nException("frame transaction requires a sender or a secretKey", T8nErrorCodes.ErrorJson);
        }

        if (privateKey is null || transaction.Frames is null)
        {
            return;
        }

        // A secp256k1 proof frame over the canonical signature hash with no proof yet is filled with the secret key's
        // signature. The hash commits to the proof's length, so the placeholder is sized before it is taken.
        TxFrame[] frames = transaction.Frames;
        bool[] fillable = new bool[frames.Length];
        for (int i = 0; i < frames.Length && frames[i].IsProof; i++)
        {
            TxFrame frame = frames[i];
            if (frame.Proof.IsEmpty && frame.Data.Length == TxFrame.ClaimLength
                && (frame.Target ?? transaction.SenderAddress) == Eip8141Constants.Secp256k1VerifierAddress && frame.ProvesSigHash)
            {
                ReadOnlySpan<byte> key = frame.GetProofKey();
                if (!key[..^Address.Size].IsZero() || !key[^Address.Size..].SequenceEqual(privateKey.Address.Bytes))
                {
                    throw new T8nException($"proof frame {i} key does not match secretKey", T8nErrorCodes.ErrorJson);
                }

                fillable[i] = true;
                frames[i] = WithProof(frame, new byte[Eip8141Constants.Secp256k1ProofLength]);
            }
        }

        Ecdsa ecdsa = new();
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(transaction);
        for (int i = 0; i < frames.Length; i++)
        {
            if (!fillable[i]) continue;

            Signature ecdsaSignature = ecdsa.Sign(privateKey, in sigHash);
            byte[] vrs = new byte[Eip8141Constants.Secp256k1ProofLength];
            vrs[0] = ecdsaSignature.RecoveryId;
            ecdsaSignature.Bytes.CopyTo(vrs.AsSpan(1));
            frames[i] = WithProof(frames[i], vrs);
        }
    }

    private static TxFrame WithProof(TxFrame frame, byte[] proof)
    {
        byte[] data = new byte[TxFrame.ClaimLength + proof.Length];
        frame.Data.Span[..TxFrame.ClaimLength].CopyTo(data);
        proof.CopyTo(data, TxFrame.ClaimLength);
        return new TxFrame(frame.Mode, frame.Flags, frame.Target, frame.ExecutionGasLimit, frame.StateGasLimit, frame.Value, data);
    }
}
