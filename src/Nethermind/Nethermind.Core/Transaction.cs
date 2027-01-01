// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Extensions.ObjectPool;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

[assembly: InternalsVisibleTo("Nethermind.Consensus")]
[assembly: InternalsVisibleTo("Nethermind.State")]
namespace Nethermind.Core
{
    [DebuggerDisplay("{Hash}, Value: {Value}, To: {To}, Gas: {GasLimit}")]
    public partial class Transaction
    {
        public const byte MaxTxType = 0x7F;
        public const uint BaseTxGasCost = 21000;

        public ulong? ChainId { get; set; }

        /// <summary>
        /// EIP-2718 transaction type
        /// </summary>
        public TxType Type { get; set; }

        // Taiko Anchor transaction
        public bool IsAnchorTx { get; set; }

        /// <summary>
        /// Plugin-owned transaction data that is not part of the core transaction model.
        /// </summary>
        /// <remarks>
        /// Plugins must assign immutable data. Copies share the same reference, and the transaction pool clears
        /// the reference when a transaction is returned to the pool.
        /// </remarks>
        public object? ExtensionData { get; set; }

        /// <summary>Whether this transaction is a system transaction for fee and execution rules.</summary>
        public bool IsSystemTransaction { get; set; }

        public ulong Nonce { get; set; }
        public UInt256 GasPrice { get => _gasPrice; set => _gasPrice = value; }
        public ref readonly UInt256 MaxPriorityFeePerGas => ref _gasPrice;
        public UInt256 DecodedMaxFeePerGas { get; set; }
        public UInt256 MaxFeePerGas => Supports1559 ? DecodedMaxFeePerGas : GasPrice;
        public UInt256 CalculateFeeCap() => !MaxFeePerGas.IsZero ? MaxFeePerGas : GasPrice;
        public bool SupportsAccessList => Type.SupportsAccessList();
        public bool Supports1559 => Type.Supports1559();
        public bool SupportsBlobs => Type.SupportsBlobs();
        public bool SupportsAuthorizationList => Type.SupportsAuthorizationList();
        public bool SupportsFrames => Type.SupportsFrames();

        /// <summary>Whether this instance actually carries blobs, unlike <see cref="SupportsBlobs"/>, which is a
        /// capability of the transaction type: an EIP-8141 frame transaction may carry blobs too.</summary>
        public bool CarriesBlobs => BlobVersionedHashes is { Length: > 0 };
        public ulong GasLimit { get; set; }
        private ulong _spentGas;
        private ulong _blockGasUsed;
        [JsonIgnore]
        public ulong SpentGas { get => _spentGas > 0 ? _spentGas : GasLimit; set => _spentGas = value; }
        /// <summary>
        /// Gas used for block accounting (pre-refund when EIP-7778 is enabled).
        /// Defaults to <see cref="GasLimit"/> when unknown.
        /// </summary>
        [JsonIgnore]
        public ulong BlockGasUsed { get => _blockGasUsed > 0 ? _blockGasUsed : GasLimit; set => _blockGasUsed = value; }
        /// <summary>Whether <see cref="BlockGasUsed"/> was set by an execution rather than falling back to <see cref="GasLimit"/>.</summary>
        internal bool HasBlockGasUsed => _blockGasUsed > 0;
        public Address? To { get; set; }
        private UInt256 _gasPrice;
        private UInt256 _value;
        public UInt256 Value { get => _value; set => _value = value; }
        [JsonIgnore]
        public ref readonly UInt256 ValueRef { get => ref _value; }
        public ReadOnlyMemory<byte> Data { get; set; }
        public Address? SenderAddress { get; set; }
        public Signature? Signature { get; set; }
        public bool IsSigned => Signature is not null;
        public bool IsContractCreation => To is null;
        public bool IsMessageCall => To is not null;

        /// <summary>Whether the transaction creates a contract at the top level, so a receipt names a <c>contractAddress</c>.</summary>
        /// <remarks>An EIP-8141 frame transaction has no <c>to</c> field, making <see cref="IsContractCreation"/> true
        /// for it, yet it creates nothing at the top level — any creation happens inside a deploy frame.</remarks>
        public bool CreatesTopLevelContract => IsContractCreation && !SupportsFrames;

        [MemberNotNullWhen(true, nameof(AuthorizationList))]
        public bool HasAuthorizationList =>
            Type == TxType.SetCode &&
            AuthorizationList is not null &&
            AuthorizationList.Length > 0;

        [JsonIgnore]
        public IIntrinsicGasMemo? IntrinsicGasMemo;

        private Hash256? _hash;

        [JsonIgnore]
        internal bool IsHashCalculated => _hash is not null;
        private Hash256 CalculateHashInternal()
        {
            Hash256? hash = _hash;
            if (hash is not null) return hash;

            return CalculateHashSynchronized();
        }

        /// <summary>Computes and memoizes the hash, holding whatever exclusion the target needs.</summary>
        /// <remarks>Split per target: see <c>Transaction.std.cs</c> and <c>Transaction.zkevm.cs</c>.</remarks>
        private partial Hash256 CalculateHashSynchronized();

        internal bool TryGetUnownedPreHash(ref byte[]? sharedSource, out ArraySegment<byte> preHash, out Hash256? hash)
        {
            hash = _hash;
            if (hash is not null)
            {
                preHash = default;
                return false;
            }

            return TryGetUnownedPreHashSynchronized(ref sharedSource, out preHash, out hash);
        }

        private partial bool TryGetUnownedPreHashSynchronized(ref byte[]? sharedSource, out ArraySegment<byte> preHash, out Hash256? hash);

        private bool TryGetUnownedPreHashCore(ref byte[]? sharedSource, out ArraySegment<byte> preHash, out Hash256? hash)
        {
            hash = _hash;
            if (hash is not null)
            {
                preHash = default;
                return false;
            }

            if (_preHashMemoryOwner is null
                && _preHash.Length > 0
                && MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)_preHash, out preHash)
                && preHash.Array is not null)
            {
                sharedSource ??= preHash.Array;
                if (ReferenceEquals(sharedSource, preHash.Array))
                {
                    return true;
                }
            }

            preHash = default;
            hash = ComputeAndMemoizeHash();
            return false;
        }

        /// <summary>The memoizing computation itself, with no exclusion of its own.</summary>
        private Hash256 ComputeAndMemoizeHash()
        {
            Hash256? hash = _hash;
            if (hash is not null) return hash;

            if (_preHash.Length > 0)
            {
                _hash = hash = Keccak.Compute(_preHash.Span);
                ClearPreHashInternal();
            }

            return hash!;
        }

        public Hash256? Hash
        {
            get
            {
                Hash256? hash = _hash;
                if (hash is not null) return hash;

                return CalculateHashInternal();
            }
            set
            {
                lock (this)
                {
                    ClearPreHash();
                    IntrinsicGasMemo = null;
                    FrameSigHash = null;
                    FullHash = null;
                    _hash = value;
                }
            }
        }

        private Memory<byte> _preHash;
        internal ref readonly Memory<byte> PreHash => ref _preHash;

        /// <summary>Sets the hash while keeping the encoding the transaction root reads.</summary>
        /// <remarks>For an EIP-8141 frame transaction, whose hash is not that of its encoding.</remarks>
        internal void SetHashKeepingPreHashNoLock(Hash256 hash) => _hash = hash;
        private IMemoryOwner<byte>? _preHashMemoryOwner;
        public void SetPreHash(ReadOnlySpan<byte> transactionSequence)
        {
            lock (this)
            {
                SetPreHashNoLock(transactionSequence);
            }
        }

        public void SetPreHashNoLock(ReadOnlySpan<byte> transactionSequence)
        {
            // Used to delay hash generation, as may be filtered as having too low gas etc
            _hash = null;
            IntrinsicGasMemo = null;
            FrameSigHash = null;
            FullHash = null;

            int size = transactionSequence.Length;
            _preHashMemoryOwner = MemoryPool<byte>.Shared.Rent(size);
            _preHash = _preHashMemoryOwner.Memory[..size];
            transactionSequence.CopyTo(_preHash.Span);
        }

        public void SetPreHashMemoryNoLock(Memory<byte> transactionSequence, IMemoryOwner<byte>? preHashMemoryOwner = null)
        {
            // Used to delay hash generation, as may be filtered as having too low gas etc
            _hash = null;
            IntrinsicGasMemo = null;
            FrameSigHash = null;
            FullHash = null;
            _preHash = transactionSequence;
            _preHashMemoryOwner = preHashMemoryOwner;
        }

        /// <summary>Publishes a batched hash only if this transaction still borrows exactly the bytes hashed.</summary>
        internal void TrySetBorrowedHash(byte[] source, in ValueHash256 hash)
        {
            lock (this)
            {
                if (_hash is not null || _preHashMemoryOwner is not null || _preHash.IsEmpty || !_preHash.Equals(source.AsMemory())) return;
                _hash = new Hash256(hash);
                _preHash = default;
            }
        }

        public void ClearPreHash()
        {
            if (_preHash.Length > 0)
            {
                lock (this)
                {
                    ClearPreHashInternal();
                }
            }
        }

        private void ClearPreHashInternal()
        {
            if (_preHash.Length > 0)
            {
                _preHashMemoryOwner?.Dispose();
                _preHashMemoryOwner = null;
                _preHash = default;
            }
        }

        public int DataLength => Data.Length;

        public AccessList? AccessList { get; set; } // eip2930

        public UInt256? MaxFeePerBlobGas { get; set; } // eip4844

        /// <summary>
        /// The EIP-8141 <c>max_fee</c>: the total fee, in wei, a frame transaction pays at most for its execution,
        /// state and blob gas. Zero for every other type.
        /// </summary>
        /// <remarks>A frame transaction has no <c>max_fee_per_gas</c>; <see cref="DecodedMaxFeePerGas"/> holds
        /// <see cref="FrameTxValidation.ImpliedMaxFeePerGas"/>, the per-gas view mempool and block-building policy read.</remarks>
        public UInt256 MaxFee { get; set; }

        public byte[]?[]? BlobVersionedHashes { get; set; } // eip4844

        /// <summary>
        /// List of EOA code authorizations.
        /// https://eips.ethereum.org/EIPS/eip-7702
        /// </summary>
        public AuthorizationTuple[]? AuthorizationList { get; set; }

        private sealed class FrameData
        {
            public TxFrame[]? Frames;
            public UInt256[]? NonceKeys;
            public Hash256? SigHash;
            public Hash256? FullHash;
            public FrameTxRootCache? RootCache;
            public (int ZeroBytes, int NonZeroBytes) FrameCalldataStats;

            public FrameData Copy() => (FrameData)MemberwiseClone();
        }

        private FrameData? _frameData;

        internal FrameTxRootCache? FrameRootCache
        {
            get => _frameData?.RootCache;
            set => EnsureFrameData().RootCache = value;
        }

        /// <summary>Copies the cached 40-byte SSZ root if it still matches this transaction and the destination is large enough.</summary>
        public bool TryGetFrameRoot(Span<byte> root) =>
            FrameRootCache is { } cache && cache.Matches(this) && cache.Root.TryCopyTo(root);

        /// <summary>Copies the leading bytes of the cached 40-byte signature hash if it still matches this transaction and the destination is no longer than it.</summary>
        public bool TryGetFrameWideSigHash(Span<byte> output) =>
            FrameRootCache is { } cache && cache.Matches(this) && output.Length <= cache.WideSigHash.Length
            && cache.WideSigHash[..output.Length].TryCopyTo(output);

        private FrameData EnsureFrameData() => _frameData ?? Interlocked.CompareExchange(ref _frameData, new FrameData(), null) ?? _frameData!;

        /// <summary>
        /// List of frames of a frame transaction.
        /// https://eips.ethereum.org/EIPS/eip-8141
        /// </summary>
        public TxFrame[]? Frames
        {
            get => _frameData?.Frames;
            set
            {
                if (value is not null || _frameData is not null) EnsureFrameData().Frames = value;
            }
        }

        /// <summary>The EIP-8141 signature hash memoized when <see cref="Hash"/> was last computed from the transaction's fields.</summary>
        /// <remarks>Whatever resets the hash drops it; a caller that changes a signed field but keeps the hash must drop it
        /// too. Held by reference, so a concurrent reader never sees a torn value.</remarks>
        public Hash256? FrameSigHash
        {
            get => _frameData?.SigHash;
            internal set
            {
                if (value is not null || _frameData is not null) EnsureFrameData().SigHash = value;
            }
        }

        /// <summary>The EIP-8141 payload hash, the first 32 bytes of the SSZ transaction root including proofs.</summary>
        /// <remarks>Dropped with <see cref="FrameSigHash"/>. Read it through <c>FrameTxHash.GetFullHash</c>, which computes it when absent.</remarks>
        public Hash256? FullHash
        {
            get => _frameData?.FullHash;
            internal set
            {
                if (value is not null || _frameData is not null) EnsureFrameData().FullHash = value;
            }
        }

        /// <summary>The EIP-8141 expiry deadline recovered from storage, for a transaction reloaded without
        /// its frames. Null for every in-memory transaction, which carries the deadline in its frames.</summary>
        public virtual ulong? PersistedExpiryDeadline => null;

        /// <summary>The EIP-8141 prefix paymaster frozen onto a pool record held without its frames. Null for an
        /// in-memory transaction, which derives it from the frames, and after a reload: it is not encoded.</summary>
        public virtual Address? PersistedPaymaster => null;

        /// <summary>
        /// Nonce keys selected by a frame transaction, sharing the sequence number held by <see cref="Nonce"/>.
        /// https://eips.ethereum.org/EIPS/eip-8250
        /// </summary>
        /// <remarks><see langword="null"/> for the EIP-8141 envelope, whose single nonce is the sender's
        /// linear account nonce — the domain EIP-8250 selects with the empty key set.</remarks>
        public UInt256[]? NonceKeys
        {
            get => _frameData?.NonceKeys;
            set
            {
                if (value is not null || _frameData is not null) EnsureFrameData().NonceKeys = value;
            }
        }

        /// <summary>Zero and non-zero byte counts of EIP-8250's <c>nonce_calldata</c>, priced in addition to frame and
        /// signature data. In-memory only; set from the canonical encoding rather than recomputed.</summary>
        public (int ZeroBytes, int NonZeroBytes) FrameCalldataStats
        {
            get => _frameData?.FrameCalldataStats ?? default;
            set
            {
                if (value != default || _frameData is not null) EnsureFrameData().FrameCalldataStats = value;
            }
        }

        /// <summary>
        /// Service transactions are free. The field added to handle baseFee validation after 1559
        /// </summary>
        /// <remarks>Used for AuRa consensus.</remarks>
        public bool IsServiceTransaction { get; set; }

        protected int? _size = null;

        /// <summary>
        /// Encoded transaction length
        /// </summary>
        public int GetLength(ITransactionSizeCalculator sizeCalculator) => _size ??= sizeCalculator.GetLength(this);

        /// <summary>
        /// Clears the cached encoded length after mutating fields that affect network serialization.
        /// </summary>
        public void ClearLengthCache() => _size = null;

        public string ToShortString()
        {
            string gasPriceString =
                Supports1559 ? $"maxPriorityFeePerGas: {MaxPriorityFeePerGas}, MaxFeePerGas: {MaxFeePerGas}" : $"gas price {GasPrice}";
            return $"[TX: hash {Hash} from {SenderAddress} to {To} with data {Data.AsArray().ToHexString()}, {gasPriceString} and limit {GasLimit}, nonce {Nonce}]";
        }

        public string ToString(string indent)
        {
            StringBuilder builder = new();
            builder.AppendLine($"{indent}Hash:      {Hash}");
            builder.AppendLine($"{indent}From:      {SenderAddress}");
            builder.AppendLine($"{indent}To:        {To}");
            builder.AppendLine($"{indent}TxType:    {Type}");
            if (Supports1559)
            {
                builder.AppendLine($"{indent}MaxPriorityFeePerGas: {MaxPriorityFeePerGas}");
                builder.AppendLine($"{indent}MaxFeePerGas: {MaxFeePerGas}");
            }
            else
            {
                builder.AppendLine($"{indent}Gas Price: {GasPrice}");
            }

            builder.AppendLine($"{indent}System:    {IsSystemTransaction}");
            builder.AppendLine($"{indent}Gas Limit: {GasLimit}");
            builder.AppendLine($"{indent}Nonce:     {Nonce}");
            builder.AppendLine($"{indent}Value:     {Value}");
            builder.AppendLine($"{indent}Data:      {Data.AsArray().ToHexString()}");
            builder.AppendLine($"{indent}Signature: {Signature?.Bytes.ToHexString()}");
            builder.AppendLine($"{indent}V:         {Signature?.V}");
            builder.AppendLine($"{indent}ChainId:   {Signature?.ChainId}");

            if (AccessList is not null)
            {
                builder.AppendLine($"{indent}{nameof(AccessList)}: {AccessList?.Count}");
            }

            if (SupportsBlobs)
            {
                builder.AppendLine($"{indent}{nameof(MaxFeePerBlobGas)}: {MaxFeePerBlobGas}");
                builder.AppendLine($"{indent}{nameof(BlobVersionedHashes)}: {BlobVersionedHashes?.Length}");
            }

            return builder.ToString();
        }

        public override string ToString() => ToString(string.Empty);

        public class PoolPolicy : IPooledObjectPolicy<Transaction>
        {
            public Transaction Create() => new();

            public bool Return(Transaction obj)
            {

                // Only pool pure Transaction objects, not subclasses
                // This prevents other subclasses from contaminating the pool
                if (obj.GetType() != typeof(Transaction))
                    return false;

                obj.ClearPreHash();
                obj.IntrinsicGasMemo = null;
                obj.Hash = default;
                obj.ChainId = default;
                obj.Type = default;
                obj.IsAnchorTx = default;
                obj.ExtensionData = default;
                obj.IsSystemTransaction = default;
                obj.Nonce = default;
                obj.GasPrice = default;
                obj.DecodedMaxFeePerGas = default;
                obj.GasLimit = default;
                obj._spentGas = default;
                obj._blockGasUsed = default;
                obj.To = default;
                obj.Value = default;
                obj.Data = default;
                obj.SenderAddress = default;
                obj.Signature = default;
                obj.AccessList = default;
                obj.MaxFeePerBlobGas = default;
                obj.MaxFee = default;
                obj.BlobVersionedHashes = default;
                obj.IsServiceTransaction = default;
                obj._size = default;
                obj.AuthorizationList = default;
                obj._frameData = null;

                return true;
            }
        }

        /// <summary>
        /// Copies this transaction to <paramref name="tx"/> without its cached hash.
        /// </summary>
        /// <param name="tx">The destination transaction.</param>
        public void CopyTo(Transaction tx) => CopyTo(tx, copyHash: false);

        /// <summary>
        /// Copies this transaction to <paramref name="tx"/> and optionally copies its cached hash.
        /// </summary>
        /// <param name="tx">The destination transaction.</param>
        /// <param name="copyHash">Whether to copy the cached transaction hash.</param>
        public void CopyTo(Transaction tx, bool copyHash)
        {
            if (copyHash)
            {
                tx.Hash = Hash;
            }

            tx.ChainId = ChainId;
            tx.Type = Type;
            tx.IsAnchorTx = IsAnchorTx;
            tx.ExtensionData = ExtensionData;
            tx.IsSystemTransaction = IsSystemTransaction;
            tx.Nonce = Nonce;
            tx.GasPrice = GasPrice;
            tx.DecodedMaxFeePerGas = DecodedMaxFeePerGas;
            tx.GasLimit = GasLimit;
            tx.To = To;
            tx.Value = Value;
            tx.Data = Data;
            tx.SenderAddress = SenderAddress;
            tx.Signature = Signature;
            tx.AccessList = AccessList;
            tx.MaxFeePerBlobGas = MaxFeePerBlobGas;
            tx.MaxFee = MaxFee;
            tx.BlobVersionedHashes = BlobVersionedHashes;
            tx.IsServiceTransaction = IsServiceTransaction;
            tx._size = _size;
            tx.AuthorizationList = AuthorizationList;
            tx._frameData = _frameData?.Copy();
            if (!copyHash)
            {
                tx.FrameSigHash = null;
                tx.FullHash = null;
            }
        }

        /// <summary>A copy of this transaction, of its runtime type and with its hash.</summary>
        /// <remarks>
        /// Unlike <see cref="CopyTo(Transaction, bool)"/> into a new <see cref="Transaction"/>, it keeps the state of a
        /// subclass. Like it, it is shallow: reference-typed fields are shared. It also keeps
        /// <see cref="IntrinsicGasMemo"/>, which holds for the copy as long as its payload is not changed.
        /// </remarks>
        internal Transaction ShallowCopy()
        {
            lock (this)
            {
                // The pre-hash memory has a single owner, so it is hashed and released here rather than shared.
                CalculateHashInternal();
                Transaction copy = (Transaction)MemberwiseClone();
                copy._frameData = _frameData?.Copy();
                return copy;
            }
        }
    }

    /// <summary>
    /// Transaction that is generated by the node to be included in future block. After included in the block can be handled as regular <see cref="Transaction"/>.
    /// </summary>
    public sealed class GeneratedTransaction : Transaction;

    /// <summary>
    /// System transaction that is to be executed by the node without including in the block.
    /// </summary>
    public sealed class SystemTransaction : Transaction;

    /// <summary>
    /// System call like transaction that is to be executed by the node without including in the block.
    /// </summary>
    public sealed class SystemCall : Transaction;

    /// <summary>
    /// Used inside Transaction::GetSize to calculate encoded transaction size
    /// </summary>
    /// <remarks>Created because of cyclic dependencies between Core and Rlp modules</remarks>
    public interface ITransactionSizeCalculator
    {
        int GetLength(Transaction tx);
    }

    /// <summary>
    /// Holds network form fields for <see cref="TxType.Blob" /> transactions.
    /// </summary>
    /// <param name="Blobs">Complete blob payloads, or empty entries when only cells are available.</param>
    /// <param name="Commitments">One KZG commitment per blob.</param>
    /// <param name="Proofs">
    /// Blob proofs for V0 or all cell proofs in blob-major order for V1, each <see cref="BytesPerProof"/> bytes long,
    /// back to back.
    /// </param>
    /// <param name="Version">The proof representation used by this wrapper.</param>
    /// <param name="CellMask">The cell indices available for every blob when full blobs are absent.</param>
    /// <param name="Cells">Sparse cells in blob-major order and ascending cell-index order.</param>
    public record ShardBlobNetworkWrapper(
        byte[][] Blobs,
        byte[][] Commitments,
        byte[] Proofs,
        ProofVersion Version,
        BlobCellMask CellMask = default,
        byte[][]? Cells = null)
    {
        /// <summary>The length of one KZG proof in <see cref="Proofs"/>.</summary>
        public const int BytesPerProof = 48;

        /// <remarks>
        /// Record copies share this token. Disown the transaction before publishing any additional
        /// reference to its wrapper or blob arrays; idempotent returns alone do not prevent use after return.
        /// </remarks>
        internal PooledBlobBuffers? PooledBuffers { get; init; }

        /// <summary>Returns the pooled blob buffers this wrapper was decoded into, if any.</summary>
        /// <remarks>The caller must drop the wrapper: its blob arrays may be reused by the pool.</remarks>
        public void ReturnPooledBuffers() => PooledBuffers?.Return();

        /// <inheritdoc/>
        /// <remarks>Pool ownership is excluded so equality depends only on the payload and record type.</remarks>
        public virtual bool Equals(ShardBlobNetworkWrapper? other) =>
            ReferenceEquals(this, other)
            || (other is not null
                && EqualityContract == other.EqualityContract
                && Blobs == other.Blobs
                && Commitments == other.Commitments
                && Proofs == other.Proofs
                && Version == other.Version
                && CellMask.Equals(other.CellMask)
                && Cells == other.Cells);

        /// <inheritdoc/>
        public override int GetHashCode() => HashCode.Combine(EqualityContract, Blobs, Commitments, Proofs, Version, CellMask, Cells);

        /// <summary>
        /// Creates a blob network wrapper without sparse-cell data.
        /// </summary>
        /// <param name="blobs">Complete blob payloads.</param>
        /// <param name="commitments">One KZG commitment per blob.</param>
        /// <param name="proofs">Proofs corresponding to <paramref name="version"/>.</param>
        /// <param name="version">The proof representation used by this wrapper.</param>
        public ShardBlobNetworkWrapper(byte[][] blobs, byte[][] commitments, byte[] proofs, ProofVersion version)
            : this(blobs, commitments, proofs, version, default, null)
        {
        }

        /// <summary>
        /// Deconstructs the wrapper into the fields exposed before sparse-cell support.
        /// </summary>
        /// <param name="blobs">Complete blob payloads.</param>
        /// <param name="commitments">KZG commitments.</param>
        /// <param name="proofs">Blob or cell proofs.</param>
        /// <param name="version">The proof representation.</param>
        public void Deconstruct(out byte[][] blobs, out byte[][] commitments, out byte[] proofs, out ProofVersion version)
        {
            blobs = Blobs;
            commitments = Commitments;
            proofs = Proofs;
            version = Version;
        }

        /// <summary>The number of proofs in <see cref="Proofs"/>.</summary>
        public int ProofCount => Proofs.Length / BytesPerProof;

        /// <summary>Returns <paramref name="count"/> proofs from index <paramref name="start"/>, back to back, without a copy.</summary>
        public ReadOnlyMemory<byte> GetProofs(int start, int count = 1) =>
            Proofs.AsMemory(start * BytesPerProof, count * BytesPerProof);

        /// <summary>Copies each proof in <see cref="Proofs"/> to an array of its own.</summary>
        public byte[][] SplitProofs() => SplitProofs(Proofs);

        /// <summary>Copies each proof in <paramref name="proofs"/>, held back to back as in <see cref="Proofs"/>, to an array of its own.</summary>
        public static byte[][] SplitProofs(ReadOnlySpan<byte> proofs)
        {
            byte[][] split = new byte[proofs.Length / BytesPerProof][];
            for (int i = 0; i < split.Length; i++)
            {
                split[i] = proofs.Slice(i * BytesPerProof, BytesPerProof).ToArray();
            }

            return split;
        }

        /// <summary>Copies separate proofs back to back, as <see cref="Proofs"/> holds them.</summary>
        /// <returns><see langword="false"/> when a proof is missing or is not <see cref="BytesPerProof"/> bytes long.</returns>
        public static bool TryJoinProofs(ReadOnlySpan<byte[]?> proofs, [NotNullWhen(true)] out byte[]? joined)
        {
            joined = null;
            // Checked before the allocation, so that invalid input cannot make a large buffer.
            foreach (byte[]? proof in proofs)
            {
                if (proof is not { Length: BytesPerProof }) return false;
            }

            byte[] buffer = new byte[proofs.Length * BytesPerProof];
            for (int i = 0; i < proofs.Length; i++)
            {
                proofs[i]!.CopyTo(buffer, i * BytesPerProof);
            }

            joined = buffer;
            return true;
        }

        /// <summary>
        /// Returns whether every blob payload is available locally.
        /// </summary>
        public bool HasFullBlobs()
        {
            for (int i = 0; i < Blobs.Length; i++)
            {
                if (Blobs[i].Length == 0)
                {
                    return false;
                }
            }

            return Blobs.Length != 0;
        }

        /// <summary>
        /// Returns the complete mask for full blobs, or the stored sparse-cell mask otherwise.
        /// </summary>
        public BlobCellMask GetAvailableCellMask() => HasFullBlobs() ? BlobCellMask.Full : CellMask;
    }

    public enum ProofVersion : byte
    {
        V0 = 0x00,
        V1 = 0x01,
    }
}
