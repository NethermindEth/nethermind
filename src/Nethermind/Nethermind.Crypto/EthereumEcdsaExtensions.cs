// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Crypto;

public static class EthereumEcdsaExtensions
{
    private static readonly TxDecoder _txDecoder = TxDecoder.Instance;

    /// <remarks>
    /// Cross-context cache of recovered secp256k1 signers: a transaction sender, EIP-7702 authorization authority,
    /// or EIP-8141 frame signature recovered on mempool ingress becomes a lookup on block arrival. The key is
    /// derived from exactly what recovery reads, the signing hash and the signature
    /// (<see cref="CalculateSenderCacheKey"/>), so an entry is correct for every caller that maps to it. That holds
    /// for legacy transactions too: the signing hash already reflects the chain id the signature was checked against,
    /// so a legacy transaction recovered on ingress is not recovered again. The zkEVM guest has no ingress and keeps
    /// legacy senders, authorization tuples, and frame signatures uncached.
    /// </remarks>
    private const int DefaultSenderCacheCapacity = 1 << 15;
    // Bounds what a misconfigured pool size can make the cache allocate.
    private const int MaxSenderCacheCapacity = 1 << 23;
    private static AssociativeCache<ValueHash256, Address> _senderCache = new(DefaultSenderCacheCapacity);
    private static int _senderCacheCapacity = DefaultSenderCacheCapacity;
    private static readonly Lock _senderCacheResizeLock = new();

    /// <summary>Clears the process-wide sender cache. Intended for test isolation only.</summary>
    internal static void ClearSenderCache()
    {
        _senderCache.Clear();
        SigningMessages.Clear();
    }

    /// <summary>The number of senders the process-wide cache is sized for.</summary>
    public static int SenderCacheCapacity => Volatile.Read(ref _senderCacheCapacity);

    /// <summary>Grows the process-wide sender cache to hold at least <paramref name="minEntries"/> senders; never shrinks it.</summary>
    /// <remarks>
    /// The cache only pays off for transactions recovered on ingress and read again when their block arrives, so a pool
    /// holding more transactions than the cache thrashes it: with blocks of that size every sender is recovered twice.
    /// Called with the pool size; swapping caches drops the cached senders, which a reader that still sees the old one
    /// tolerates, since every entry is derived from the signature alone.
    /// </remarks>
    public static void EnsureSenderCacheCapacity(int minEntries)
    {
        minEntries = Math.Min(minEntries, MaxSenderCacheCapacity);
        lock (_senderCacheResizeLock)
        {
            if (minEntries <= _senderCacheCapacity) return;
            Volatile.Write(ref _senderCache, new AssociativeCache<ValueHash256, Address>(minEntries));
            Volatile.Write(ref _senderCacheCapacity, minEntries);
        }
    }

    public static AuthorizationTuple Sign(this IEthereumEcdsa ecdsa, PrivateKey signer, ulong chainId, Address codeAddress, ulong nonce)
    {
        Signature sig = ecdsa.Sign(signer, AuthorizationSignatureHash(chainId, codeAddress, nonce));
        return new AuthorizationTuple(chainId, codeAddress, nonce, sig);
    }

    public static void Sign(this IEthereumEcdsa ecdsa, PrivateKey privateKey, Transaction tx, bool isEip155Enabled = true)
    {
        if (tx.Type != TxType.Legacy)
        {
            tx.ChainId = ecdsa.ChainId;
        }

        ValueHash256 hash = _txDecoder.ComputeValueHash(tx, RlpBehaviors.SkipTypedWrapping, true, isEip155Enabled, ecdsa.ChainId);
        tx.Signature = ecdsa.Sign(privateKey, in hash);

        if (tx.Type == TxType.Legacy && isEip155Enabled)
        {
            tx.Signature.V = CalculateV(ecdsa.ChainId, tx.Signature.RecoveryId == 1);
        }
    }

    /// <summary>
    ///
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="tx"></param>
    /// <returns></returns>
    public static bool Verify(this IEthereumEcdsa ecdsa, Address sender, Transaction tx) =>
        ecdsa.TryRecoverAddress(tx, out Address? recovered) && recovered.Equals(sender);

    /// <summary>
    /// Recovers the address that signed the transaction.
    /// </summary>
    /// <param name="ecdsa">The ECDSA implementation used for recovery.</param>
    /// <param name="tx">The transaction whose signature should be recovered.</param>
    /// <param name="useSignatureChainId">Whether to use the chain id encoded in a legacy EIP-155 signature.</param>
    /// <returns>The recovered address, or <see langword="null"/> when recovery fails.</returns>
    public static Address? RecoverAddress(this IEthereumEcdsa ecdsa, Transaction tx, bool useSignatureChainId = false)
    {
        Signature signature = tx.Signature
            ?? throw new InvalidDataException("Cannot recover sender address from a transaction without a signature.");

        return RecoverAddress(ecdsa, tx, signature, default, useSignatureChainId);
    }

    /// <summary>
    /// Recovers the address that signed the transaction, reading the signed payload out of the
    /// transaction's own encoding rather than encoding it again.
    /// </summary>
    /// <param name="ecdsa">The ECDSA implementation used for recovery.</param>
    /// <param name="tx">The transaction the encoding belongs to.</param>
    /// <param name="encoded">
    /// The transaction's canonical encoding with typed transactions left unwrapped, as
    /// <see cref="RlpBehaviors.SkipTypedWrapping"/> produces and an execution payload carries.
    /// </param>
    /// <param name="useSignatureChainId">Whether to use the chain id encoded in a legacy EIP-155 signature.</param>
    /// <returns>The recovered address, or <see langword="null"/> when recovery fails.</returns>
    /// <remarks>
    /// Shares the sender cache with <see cref="RecoverAddress(IEthereumEcdsa, Transaction, bool)"/>. An encoding whose
    /// trailing r and s differ from the transaction's signature is ignored and the transaction is encoded instead.
    /// </remarks>
    public static Address? RecoverAddress(this IEthereumEcdsa ecdsa, Transaction tx, ReadOnlySpan<byte> encoded, bool useSignatureChainId = false)
    {
        Signature signature = tx.Signature
            ?? throw new InvalidDataException("Cannot recover sender address from a transaction without a signature.");

        return RecoverAddress(ecdsa, tx, signature, encoded, useSignatureChainId);
    }

    /// <summary>
    /// Tries to recover the address that signed the transaction.
    /// </summary>
    /// <param name="ecdsa">The ECDSA implementation used for recovery.</param>
    /// <param name="tx">The transaction whose signature should be recovered.</param>
    /// <param name="address">The recovered address when recovery succeeds.</param>
    /// <param name="useSignatureChainId">Whether to use the chain id encoded in a legacy EIP-155 signature.</param>
    /// <returns><see langword="true"/> when the transaction has a recoverable sender address; otherwise <see langword="false"/>.</returns>
    public static bool TryRecoverAddress(this IEthereumEcdsa ecdsa, Transaction tx, [NotNullWhen(true)] out Address? address, bool useSignatureChainId = false)
    {
        if (tx.Signature is not { } signature)
        {
            address = null;
            return false;
        }

        if (!ZkEvmFlag.IsActive && tx.Type == TxType.EIP1559 && tx.Data.Length <= SigningMessages.MaxLength)
        {
            address = RecoverAndRemember(ecdsa, tx, signature, useSignatureChainId);
        }
        else
        {
            address = RecoverAddress(ecdsa, tx, signature, default, useSignatureChainId);
        }
        return address is not null;
    }

    private static Address? RecoverAndRemember(IEthereumEcdsa ecdsa, Transaction tx, Signature signature, bool useSignatureChainId)
    {
        (bool applyEip155, ulong chainId) = SigningParameters(ecdsa, tx, signature, useSignatureChainId);
        RlpWriter size = RlpWriter.LengthWriter();
        _txDecoder.EncodeTx(ref size, tx, RlpBehaviors.SkipTypedWrapping, true, applyEip155, chainId);
        if (size.Length > SigningMessages.MaxLength)
            return RecoverAddress(ecdsa, tx, signature, default, useSignatureChainId);

        Span<byte> message = stackalloc byte[SigningMessages.MaxLength];
        message = message[..size.Length];
        RlpWriter writer = RlpWriter.ContentWriter(message);
        _txDecoder.EncodeTx(ref writer, tx, RlpBehaviors.SkipTypedWrapping, true, applyEip155, chainId);
        Rlp.CheckLength(in writer, message.Length);
        RlpReader reader = new(message[1..]);
        RlpReader fields = reader.EnterSequence<OffFlag>(out _);
        ReadOnlySpan<byte> payload = message[^fields.Remaining..];
        if (SigningMessages.TryGet(signature, payload, out Address? sender)) return sender;

        ValueHash256 hash = ValueKeccak.Compute(message);
        sender = RecoverAddressCached(ecdsa, signature, in hash, cacheable: true);
        if (sender is not null) SigningMessages.Remember(signature, payload, sender);
        return sender;
    }

    // EIP-1559 only. The canonical list contents determine its prefix and include the chain id.
    // The slot index is just a hint. Every hit compares all fields, r, s and parity.
    private static class SigningMessages
    {
        internal const int MaxLength = 640;
        private static readonly Bucket?[] Entries = new Bucket?[2048];

        private sealed class Bucket
        {
            internal Entry? Newest;
            internal Entry? Previous;
        }

        private sealed class Entry
        {
            internal readonly byte[] Bytes = new byte[MaxLength + 64];
            internal int Length;
            internal byte Parity;
            internal Address? Sender;

            internal bool Matches(Signature signature, ReadOnlySpan<byte> payload) =>
                Length == payload.Length && Parity == signature.RecoveryId &&
                signature.Bytes.SequenceEqual(Bytes.AsSpan(0, 64)) && payload.SequenceEqual(Bytes.AsSpan(64, Length));
        }

        internal static void Clear() => Array.Clear(Entries);

        private static int Index(Signature signature) => BitConverter.ToUInt16(signature.RAsSpan) & (Entries.Length - 1);

        internal static void Remember(Signature signature, ReadOnlySpan<byte> payload, Address sender)
        {
            ref Bucket? slot = ref Entries[Index(signature)];
            Bucket bucket = LazyInitializer.EnsureInitialized(ref slot, static () => new Bucket());
            lock (bucket)
            {
                Entry entry = bucket.Previous ?? new Entry();
                bucket.Previous = bucket.Newest;
                bucket.Newest = entry;
                signature.Bytes.CopyTo(entry.Bytes);
                payload.CopyTo(entry.Bytes.AsSpan(64));
                entry.Length = payload.Length;
                entry.Parity = signature.RecoveryId;
                entry.Sender = sender;
            }
        }

        internal static bool TryGet(Signature signature, ReadOnlySpan<byte> payload, [NotNullWhen(true)] out Address? sender)
        {
            if (Volatile.Read(ref Entries[Index(signature)]) is { } bucket)
            {
                lock (bucket)
                {
                    sender = bucket.Newest is { } first && first.Matches(signature, payload) ? first.Sender
                        : bucket.Previous is { } second && second.Matches(signature, payload) ? second.Sender : null;
                    return sender is not null;
                }
            }
            sender = null;
            return false;
        }
    }

    // An exact cache hit establishes the end of the signed fields without walking the list again.
    // The common typed suffix is one parity byte followed by two 32-byte RLP strings.
    private static bool TryGetVerifiedSender(Signature signature, ReadOnlySpan<byte> encoded, [NotNullWhen(true)] out Address? sender)
    {
        const byte scalarPrefix = Rlp.EmptyByteArrayByte + 32;
        const int scalarLength = 1 + 32;
        const int suffixLength = 1 + 2 * scalarLength;
        sender = null;
        if (encoded.Length <= suffixLength || encoded.Length > SigningMessages.MaxLength + suffixLength + 4 ||
            encoded[0] != (byte)TxType.EIP1559 || encoded[1] < Rlp.EmptyListByte)
            return false;

        ReadOnlySpan<byte> suffix = encoded[^suffixLength..];
        if (suffix[0] != (signature.RecoveryId == 0 ? Rlp.EmptyByteArrayByte : 1) ||
            suffix[1] != scalarPrefix || suffix[1 + scalarLength] != scalarPrefix)
            return false;

        RlpReader reader = new(encoded[1..]);
        RlpReader fields = reader.EnterSequence<OffFlag>(out int total);
        if (total != encoded.Length - 1 || fields.Remaining <= suffixLength) return false;

        ReadOnlySpan<byte> payload = encoded[^fields.Remaining..^suffixLength];
        return SigningMessages.TryGet(signature, payload, out sender) &&
            suffix.Slice(2, 32).SequenceEqual(signature.RAsSpan) && suffix[^32..].SequenceEqual(signature.SAsSpan);
    }

    private static Address? RecoverAddress(IEthereumEcdsa ecdsa, Transaction tx, Signature signature, ReadOnlySpan<byte> encoded, bool useSignatureChainId)
    {
        if (!ZkEvmFlag.IsActive && tx.Type == TxType.EIP1559 && tx.ChainId.HasValue &&
            TryGetVerifiedSender(signature, encoded, out Address? verified)) return verified;

        // The result is this transaction's sender, so an encoding of another transaction must not be hashed.
        ValueHash256 hash = SignatureHash(ecdsa, tx, signature, encoded, useSignatureChainId, checkOwnership: true);
        // The guest has no pool ingress to warm the cache, so it hashes no key for legacy senders.
        return RecoverAddressCached(ecdsa, signature, in hash, cacheable: !ZkEvmFlag.IsActive || tx.Type != TxType.Legacy);
    }

    /// <summary>
    /// Recovers the signer address for a compact 64-byte <c>r || s</c> secp256k1 signature and recovery id,
    /// consulting the process-wide sender cache.
    /// </summary>
    internal static Address? RecoverAddressCached(this IEthereumEcdsa ecdsa, ReadOnlySpan<byte> signature64, byte recoveryId, in ValueHash256 message)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(signature64.Length, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recoveryId, (byte)1);

        ValueHash256 key = default;
        if (!ZkEvmFlag.IsActive)
        {
            key = CalculateSenderCacheKey(in message, signature64, recoveryId);
            if (_senderCache.TryGet(in key, out Address? cached))
            {
                return cached;
            }
        }

        Address? recovered = ecdsa.RecoverAddress(new Signature(signature64, recoveryId), in message);

        if (!ZkEvmFlag.IsActive && recovered is not null)
        {
            _senderCache.Set(in key, recovered);
        }

        return recovered;
    }

    private static Address? RecoverAddressCached(IEthereumEcdsa ecdsa, Signature signature, in ValueHash256 hash, bool cacheable)
    {
        ValueHash256 key = default;
        if (cacheable)
        {
            key = CalculateSenderCacheKey(in hash, signature.Bytes, signature.RecoveryId);
            if (_senderCache.TryGet(in key, out Address? cached))
            {
                return cached;
            }
        }

        Address? recovered = ecdsa.RecoverAddress(signature, in hash);

        if (cacheable && recovered is not null)
        {
            _senderCache.Set(in key, recovered);
        }

        return recovered;
    }

    /// <summary>The sender cache key: keccak(signing hash || r || s || recovery id).</summary>
    [SkipLocalsInit]
    private static ValueHash256 CalculateSenderCacheKey(in ValueHash256 signingHash, ReadOnlySpan<byte> signature64, byte recoveryId)
    {
        Span<byte> input = stackalloc byte[ValueHash256.MemorySize + Signature.Size];
        signingHash.Bytes.CopyTo(input);
        signature64.CopyTo(input.Slice(ValueHash256.MemorySize, 64));
        input[ValueHash256.MemorySize + 64] = recoveryId;
        return ValueKeccak.Compute(input);
    }

    /// <summary>
    /// Recovers the public key that signed the transaction.
    /// </summary>
    /// <param name="ecdsa">The ECDSA implementation used for recovery.</param>
    /// <param name="tx">The transaction whose signature should be recovered.</param>
    /// <param name="useSignatureChainId">Whether to use the chain id encoded in a legacy EIP-155 signature.</param>
    /// <returns>The recovered public key, or <see langword="null"/> when recovery fails.</returns>
    public static PublicKey? RecoverPublicKey(this IEthereumEcdsa ecdsa, Transaction tx, bool useSignatureChainId = false)
    {
        Signature signature = tx.Signature
            ?? throw new InvalidDataException("Cannot recover public key from a transaction without a signature.");
        ValueHash256 hash = CalculateSignatureHash(ecdsa, tx, signature, useSignatureChainId);

        return ecdsa.RecoverPublicKey(signature, in hash);
    }

    private static ValueHash256 CalculateSignatureHash(IEthereumEcdsa ecdsa, Transaction tx, Signature signature, bool useSignatureChainId)
    {
        (bool applyEip155, ulong chainId) = SigningParameters(ecdsa, tx, signature, useSignatureChainId);

        return _txDecoder.ComputeValueHash(tx, RlpBehaviors.SkipTypedWrapping, true, applyEip155, chainId);
    }

    /// <summary>Resolves whether the EIP-155 chain id triplet is part of the signed payload, and which chain id it carries.</summary>
    private static (bool ApplyEip155, ulong ChainId) SigningParameters(
        IEthereumEcdsa ecdsa, Transaction tx, Signature signature, bool useSignatureChainId)
    {
        useSignatureChainId &= signature.ChainId.HasValue;

        // Compared through the chain id the signature carries: 2 * chainId + 35 overflows a ulong for the largest chain ids.
        bool applyEip155 = useSignatureChainId || signature.ChainId == ecdsa.ChainId;
        ulong chainId = tx.Type switch
        {
            TxType.Legacy when useSignatureChainId => signature.ChainId
                ?? throw new InvalidDataException("Cannot recover signature hash from a legacy EIP-155 signature without a chain id."),
            TxType.Legacy => ecdsa.ChainId,
            _ => tx.ChainId
                ?? throw new InvalidDataException("Cannot recover signature hash from a typed transaction without a chain id."),
        };

        return (applyEip155, chainId);
    }

    /// <summary>
    /// Recovers the public key that signed the transaction, reading the signed payload out of the
    /// transaction's own encoding rather than encoding it again.
    /// </summary>
    /// <param name="ecdsa">The ECDSA implementation used for recovery.</param>
    /// <param name="tx">The transaction the encoding belongs to.</param>
    /// <param name="encoded">
    /// The transaction's canonical encoding with typed transactions left unwrapped, as
    /// <see cref="RlpBehaviors.SkipTypedWrapping"/> produces and an execution payload carries.
    /// </param>
    /// <param name="publicKey">Receives the 65-byte SEC1 uncompressed public key, <c>0x04</c> prefix included, when recovery succeeds.</param>
    /// <param name="useSignatureChainId">Whether to use the chain id encoded in a legacy EIP-155 signature.</param>
    /// <returns><see langword="true"/> when the transaction's signature yields a public key; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// A transaction's signed payload is its encoding without the trailing three signature items, so the hash
    /// can be taken over bytes that are already on the wire plus a shorter sequence header - and, for a legacy
    /// EIP-155 transaction, the chain id triplet that replaces the signature. That skips a full re-encode of the
    /// transaction, which is the bulk of recovery's cost inside a zkVM guest, and allocates nothing: the key goes
    /// to the caller's buffer.
    /// </remarks>
    public static bool TryRecoverPublicKey(
        this IEthereumEcdsa ecdsa, Transaction tx, ReadOnlySpan<byte> encoded, Span<byte> publicKey, bool useSignatureChainId = false)
    {
        if (tx.Signature is not { } signature) return false;

        ValueHash256 hash = SignatureHash(ecdsa, tx, signature, encoded, useSignatureChainId);

        return EthereumEcdsa.RecoverPublicKeyRaw(signature.Bytes, signature.RecoveryId, hash.Bytes, publicKey);
    }

    // A type whose signed bytes are not a prefix of its encoding, no encoding at all, or, when checked, the encoding
    // of another transaction falls back to encoding the transaction.
    internal static ValueHash256 SignatureHash(
        IEthereumEcdsa ecdsa, Transaction tx, Signature signature, ReadOnlySpan<byte> encoded, bool useSignatureChainId, bool checkOwnership = false) =>
        TxDecoder.TryGetSignedPayload(encoded, tx.Type, out ReadOnlySpan<byte> signedPayload)
            && (!checkOwnership || EndsWithSignature(encoded, signedPayload, signature))
            ? SignedPayloadHash(ecdsa, tx, signature, signedPayload, useSignatureChainId)
            : CalculateSignatureHash(ecdsa, tx, signature, useSignatureChainId);

    // The r and s that follow the signed payload tie the encoding to the transaction it was decoded with.
    private static bool EndsWithSignature(ReadOnlySpan<byte> encoded, ReadOnlySpan<byte> signedPayload, Signature signature)
    {
        encoded.Overlaps(signedPayload, out int offset);
        RlpReader reader = new(encoded[(offset + signedPayload.Length)..]);
        reader.SkipItem();
        return reader.DecodeByteArraySpan().SequenceEqual(signature.RAsSpan.WithoutLeadingZeros())
            && reader.DecodeByteArraySpan().SequenceEqual(signature.SAsSpan.WithoutLeadingZeros());
    }

    /// <summary>Hashes a signed payload that is already encoded, behind the sequence header the signer used.</summary>
    /// <remarks>The message is assembled in one buffer and hashed in one pass, which is cheaper than feeding an
    /// incremental sponge write by write.</remarks>
    [SkipLocalsInit]
    private static ValueHash256 SignedPayloadHash(
        IEthereumEcdsa ecdsa, Transaction tx, Signature signature, scoped ReadOnlySpan<byte> signedPayload, bool useSignatureChainId)
    {
        (bool applyEip155, ulong chainId) = SigningParameters(ecdsa, tx, signature, useSignatureChainId);
        bool typed = tx.Type != TxType.Legacy;
        int eip155Length = !typed && applyEip155 && chainId != 0 ? Rlp.LengthOf(chainId) + 2 : 0;
        int contentLength = signedPayload.Length + eip155Length;
        int length = (typed ? 1 : 0) + Rlp.LengthOfSequence(contentLength);

        byte[]? rented = null;
        Span<byte> message = length <= StackMessageLimit
            ? stackalloc byte[StackMessageLimit]
            : rented = SafeArrayPool<byte>.Shared.Rent(length);

        RlpWriter writer = RlpWriter.ContentWriter(message[..length]);
        if (typed) writer.WriteByte((byte)tx.Type);
        RlpSequence sequence = writer.StartSequence(contentLength);
        writer.WriteEncoded(signedPayload);

        if (eip155Length > 0)
        {
            writer.Encode(chainId);
            // The two empty byte arrays standing in for r and s, as LegacyTxDecoder encodes them.
            writer.WriteByte(Rlp.EmptyByteArrayByte);
            writer.WriteByte(Rlp.EmptyByteArrayByte);
        }

        writer.EndSequence(sequence);

        ValueHash256 hash = ValueKeccak.Compute(message[..length]);

        if (rented is not null) SafeArrayPool<byte>.Shared.Return(rented);

        return hash;
    }

    private const int StackMessageLimit = 1024;

    /// <summary>The largest chain id for which both EIP-155 <c>v</c> values fit a ulong.</summary>
    public const ulong MaxEip155ChainId = (ulong.MaxValue - 36) / 2;

    /// <summary>EIP-155 <c>v</c> for <paramref name="chainId"/>; throws <see cref="OverflowException"/> where no such <c>v</c> fits a ulong.</summary>
    public static ulong CalculateV(ulong chainId, bool addParity = true)
        => TryCalculateV(chainId, addParity, out ulong v) ? v : throw new OverflowException($"No EIP-155 v fits a ulong for chain id {chainId}.");

    /// <summary>EIP-155 <c>v</c> for <paramref name="chainId"/>; false where no such <c>v</c> fits a ulong.</summary>
    public static bool TryCalculateV(ulong chainId, bool addParity, out ulong v)
    {
        ulong parity = addParity ? 1u : 0u;
        // Past the shared bound, only the parity-0 v (2^64 - 1) still fits.
        bool fits = chainId <= MaxEip155ChainId + (1 - parity);
        v = fits ? chainId * 2 + 35 + parity : 0;
        return fits;
    }

    public static Address? RecoverAddress(this IEthereumEcdsa ecdsa, AuthorizationTuple tuple)
    {
        ValueHash256 hash = AuthorizationSignatureHash(tuple.ChainId, tuple.CodeAddress, tuple.Nonce);
        return RecoverAddressCached(ecdsa, tuple.AuthoritySignature, in hash, cacheable: !ZkEvmFlag.IsActive);
    }

    [SkipLocalsInit]
    private static ValueHash256 AuthorizationSignatureHash(in UInt256 chainId, Address codeAddress, ulong nonce)
    {
        // Magic byte, sequence prefix, chain id, address and nonce.
        Span<byte> buffer = stackalloc byte[1 + 3 + 33 + 21 + 9];
        buffer = buffer[..AuthorizationTupleDecoder.GetSignaturePayloadLength(chainId, codeAddress, nonce)];
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        AuthorizationTupleDecoder.EncodeSignaturePayload(ref writer, chainId, codeAddress, nonce);
        Rlp.CheckLength(in writer, buffer.Length);
        return ValueKeccak.Compute(buffer);
    }
}
