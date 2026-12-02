// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using K = Nethermind.Core.Crypto.SszMerkle<Nethermind.Core.Crypto.Keccak256MerkleHasher>;

namespace Nethermind.Core;

/// <summary>A proof stripped from a proof frame: what remains of it is enough to recompute its subtree root.</summary>
/// <param name="DataRoot">The progressive Merkleization of the proof bytes, before the length mix-in.</param>
/// <param name="Length">The proof's byte length.</param>
public readonly record struct ElidedProof(ValueHash256 DataRoot, ulong Length)
{
    /// <summary>The <c>ProgressiveByteList</c> root of the proof, <c>mix_in_length(DataRoot, Length)</c>.</summary>
    public ValueHash256 Root => K.MixInLength(DataRoot, Length);

    /// <summary>Strips <paramref name="proof"/>.</summary>
    public static ElidedProof Of(ReadOnlySpan<byte> proof) => new(K.MerkleizeProgressive(proof), (ulong)proof.Length);
}

/// <summary>PROTOTYPE: an EIP-8141 frame transaction identity and signature hash as EIP-8526 Keccak
/// <c>hash_tree_root</c>s, with each proof its own subtree.</summary>
/// <remarks>
/// <para>No spec defines an SSZ schema for frame transactions; this one mirrors the RLP payload. The wire encoding stays
/// RLP, SSZ is only hashed. Every composite type below is Merkleized with <c>hash=keccak256</c>:</para>
/// <code>
/// class FrameTx(Container):        chain_id: uint256, nonce_keys: Union[None, ProgressiveList[uint256]], nonce: uint64,
///                                  sender: Bytes20, frames: ProgressiveList[Frame], fees: Fees,
///                                  blob_versioned_hashes: ProgressiveList[Bytes32]
/// class Fees(Container):           max_fee: uint256, max_priority_fee_per_gas: uint256
/// class Frame(Container):          mode: uint8, flags: uint8, target: Union[None, Bytes20], limits: Limits,
///                                  value: uint256, data: Union[ProgressiveByteList, ProofData]
/// class Limits(Container):         execution: uint64, state: uint64
/// class ProofData(Container):      key: Bytes32, msg: Bytes32, proof: ProgressiveByteList
/// </code>
/// <para>A stripped proof keeps its <see cref="ElidedProof"/>, from which its subtree root is recomputed, so the
/// transaction hash is the same for the full and the stripped form. The signature hash replaces every uncommitted
/// proof with a length-only node, <c>mix_in_length(Bytes32(), len)</c>, and keeps a committed proof's root, which is
/// then the proof's commitment in place of <c>keccak(proof)</c>.</para>
/// <para>Both are domain separated per EIP-8526 Security Considerations, as the root of a two-field container
/// <c>(domain, root)</c>, i.e. <c>keccak(domain || root)</c>.</para>
/// </remarks>
public static class FrameTxSszHash
{
    /// <summary>Whether type-6 transaction hashes and signature hashes use this scheme instead of keccak over RLP.</summary>
    /// <remarks>
    /// The prototype's single switch, read by the frame transaction decoders, <see cref="Transaction.Hash"/>,
    /// <c>CalculateHash</c>, receipt recovery and <c>FrameTxSigHash</c>. Process-wide: set it before any frame
    /// transaction is decoded. Unlike the RLP hash, which snapshots the decoded bytes, the lazy hash reads the
    /// transaction's fields when first requested, so code that strips a proof in place must read the hash first.
    /// Always off in the zkEVM guest, whose compiler then folds every branch on it and drops the scheme from the image.
    /// </remarks>
    public static bool IsEnabled
    {
        get => !ZkEvmFlag.IsActive && _isEnabled;
        set
        {
            if (value && ZkEvmFlag.IsActive) throw new NotSupportedException("The SSZ frame transaction hash is not built into the zkEVM guest.");
            _isEnabled = value;
        }
    }

    private static bool _isEnabled;

    /// <summary>The domain of the transaction identity.</summary>
    /// <remarks>
    /// <c>0xff</c> opens a long RLP list whose 8-byte length would have to be at most 55 with a leading zero, so the
    /// 64-byte preimage is never canonical RLP; nor is <c>0xff</c> an EIP-2718 type. The next bytes name EIP-8141's
    /// <c>FRAME_TX_TYPE</c> and the purpose.
    /// </remarks>
    public static readonly ValueHash256 TxHashDomain = Domain(0x00);

    /// <summary>The domain of the canonical signature hash. See <see cref="TxHashDomain"/>.</summary>
    public static readonly ValueHash256 SigHashDomain = Domain(0x01);

    /// <summary>Roots hashed from the stack rather than an array: covers <c>MAX_FRAMES</c>.</summary>
    private const int MaxStackChunks = Eip8141Constants.MaxFrames;

    private const byte UnionSelectorNone = 0;
    private const byte UnionSelectorSome = 1;
    private const byte DataSelectorBytes = 0;
    private const byte DataSelectorProof = 1;

    private static ValueHash256 Domain(byte purpose)
    {
        ValueHash256 domain = default;
        Span<byte> bytes = domain.BytesAsSpan;
        bytes[0] = 0xff;
        bytes[1] = (byte)TxType.FrameTx;
        bytes[2] = purpose;
        return domain;
    }

    /// <summary>The transaction hash: <c>keccak(TxHashDomain || hash_tree_root(tx))</c>.</summary>
    /// <param name="transaction">The transaction, in full or stripped form.</param>
    /// <param name="stripped">Per frame, the proof stripped from it, whose data then holds only the claim; empty when
    /// no proof is stripped.</param>
    public static ValueHash256 ComputeTxHash(Transaction transaction, ReadOnlySpan<ElidedProof?> stripped = default) =>
        Separate(TxHashDomain, HashTreeRoot(transaction, stripped, forSigning: false));

    /// <summary>The canonical signature hash: <c>keccak(SigHashDomain || hash_tree_root(elided tx))</c>.</summary>
    /// <inheritdoc cref="ComputeTxHash" path="/param"/>
    public static ValueHash256 ComputeSigHash(Transaction transaction, ReadOnlySpan<ElidedProof?> stripped = default) =>
        Separate(SigHashDomain, HashTreeRoot(transaction, stripped, forSigning: true));

    /// <summary>The <c>hash_tree_root</c> of the transaction, with uncommitted proofs replaced by their length when
    /// <paramref name="forSigning"/>.</summary>
    /// <inheritdoc cref="ComputeTxHash" path="/param"/>
    public static ValueHash256 HashTreeRoot(Transaction transaction, ReadOnlySpan<ElidedProof?> stripped, bool forSigning)
    {
        Address sender = transaction.SenderAddress
            ?? throw new ArgumentException("A frame transaction has an explicit sender.", nameof(transaction));
        TxFrame[] frames = transaction.Frames ?? [];
        if (!stripped.IsEmpty && stripped.Length != frames.Length)
        {
            throw new ArgumentException($"Expected one entry per frame, got {stripped.Length} for {frames.Length}.", nameof(stripped));
        }

        Span<ValueHash256> frameRoots = frames.Length <= MaxStackChunks ? stackalloc ValueHash256[frames.Length] : new ValueHash256[frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            frameRoots[i] = FrameRoot(frames[i], stripped.IsEmpty ? null : stripped[i], forSigning);
        }

        ValueHash256 fees = K.Hash(Uint256Chunk(transaction.MaxFee), Uint256Chunk(transaction.GasPrice));

        ReadOnlySpan<ValueHash256> fields =
        [
            Uint256Chunk(transaction.ChainId ?? 0),
            NonceKeysRoot(transaction.NonceKeys),
            K.Uint64Chunk(transaction.Nonce),
            K.BytesChunk(sender.Bytes),
            K.MixInLength(K.MerkleizeProgressive(frameRoots), (ulong)frames.Length),
            fees,
            BlobVersionedHashesRoot(transaction.BlobVersionedHashes),
        ];
        return K.Merkleize(fields);
    }

    private static ValueHash256 FrameRoot(TxFrame frame, ElidedProof? stripped, bool forSigning)
    {
        ValueHash256 target = frame.Target is null
            ? K.MixInSelector(default, UnionSelectorNone)
            : K.MixInSelector(K.BytesChunk(frame.Target.Bytes), UnionSelectorSome);

        ReadOnlySpan<ValueHash256> fields =
        [
            K.Uint64Chunk((byte)frame.Mode),
            K.Uint64Chunk((byte)frame.Flags),
            target,
            K.Hash(K.Uint64Chunk(frame.ExecutionGasLimit), K.Uint64Chunk(frame.StateGasLimit)),
            Uint256Chunk(frame.Value),
            DataRoot(frame, stripped, forSigning),
        ];
        return K.Merkleize(fields);
    }

    /// <remarks>The selector follows the mode: a proof frame's data is a <c>ProofData</c>. A malformed proof frame too
    /// short to hold a claim hashes as plain bytes, so the hash stays total; its mode keeps it apart from other frames.</remarks>
    private static ValueHash256 DataRoot(TxFrame frame, ElidedProof? stripped, bool forSigning)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        if (!frame.IsProof || (stripped is null && data.Length < TxFrame.ClaimLength))
        {
            if (stripped is not null)
            {
                throw new ArgumentException("Only a proof frame's proof can be stripped.", nameof(stripped));
            }

            return K.MixInSelector(ByteListRoot(data), DataSelectorBytes);
        }

        if (stripped is not null && data.Length != TxFrame.ClaimLength)
        {
            throw new ArgumentException("A stripped proof frame's data must hold exactly its claim.", nameof(stripped));
        }

        ElidedProof proof = stripped ?? ElidedProof.Of(data[TxFrame.ClaimLength..]);
        bool isCommitted = (frame.Flags & FrameFlags.ProofCommit) != 0;
        ValueHash256 proofRoot = forSigning && !isCommitted
            ? K.MixInLength(default, proof.Length)
            : proof.Root;

        ValueHash256 claim = K.Hash(new ValueHash256(data[..32]), new ValueHash256(data[32..TxFrame.ClaimLength]));
        ValueHash256 proofData = K.Hash(in claim, K.Hash(in proofRoot, default));
        return K.MixInSelector(proofData, DataSelectorProof);
    }

    private static ValueHash256 ByteListRoot(ReadOnlySpan<byte> bytes) =>
        K.MixInLength(K.MerkleizeProgressive(bytes), (ulong)bytes.Length);

    private static ValueHash256 NonceKeysRoot(UInt256[]? nonceKeys)
    {
        if (nonceKeys is null)
        {
            return K.MixInSelector(default, UnionSelectorNone);
        }

        Span<ValueHash256> chunks = nonceKeys.Length <= MaxStackChunks ? stackalloc ValueHash256[nonceKeys.Length] : new ValueHash256[nonceKeys.Length];
        for (int i = 0; i < chunks.Length; i++)
        {
            chunks[i] = Uint256Chunk(nonceKeys[i]);
        }

        return K.MixInSelector(K.MixInLength(K.MerkleizeProgressive(chunks), (ulong)chunks.Length), UnionSelectorSome);
    }

    /// <remarks>No hashes and an empty list share a root, as they share the RLP encoding <c>0xc0</c>.</remarks>
    private static ValueHash256 BlobVersionedHashesRoot(byte[]?[]? hashes)
    {
        int count = hashes?.Length ?? 0;
        Span<ValueHash256> chunks = count <= MaxStackChunks ? stackalloc ValueHash256[count] : new ValueHash256[count];
        for (int i = 0; i < count; i++)
        {
            chunks[i] = new ValueHash256(hashes![i] ?? throw new ArgumentException("A blob versioned hash is null.", nameof(hashes)));
        }

        return K.MixInLength(K.MerkleizeProgressive(chunks), (ulong)count);
    }

    private static ValueHash256 Uint256Chunk(in UInt256 value)
    {
        ValueHash256 chunk = default;
        value.ToLittleEndian(chunk.BytesAsSpan);
        return chunk;
    }

    private static ValueHash256 Separate(in ValueHash256 domain, in ValueHash256 root) => K.Hash(in domain, in root);
}
