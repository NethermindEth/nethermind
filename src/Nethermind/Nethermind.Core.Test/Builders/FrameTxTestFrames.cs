// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Core.Test.Builders;

/// <summary>Builders for the EIP-8141 frame layouts the frame transaction fixtures are exercised against.</summary>
/// <remarks>Shared so a change to the frame grammar lands in one place rather than in every fixture.</remarks>
public static class FrameTxTestFrames
{
    /// <summary>A validation-prefix gas limit in the range a real prefix uses.</summary>
    public const ulong PrefixFrameGas = 100_000;

    public static Transaction FrameTx(params TxFrame[] frames) => FrameTx(TestItem.AddressA, [], frames);

    public static Transaction FrameTx(Address sender, TxFrameSignature[] signatures, params TxFrame[] frames) => new()
    {
        Type = TxType.FrameTx,
        SenderAddress = sender,
        Frames = frames,
        FrameSignatures = signatures,
    };

    /// <summary>A secp256k1 entry of the right shape, carrying placeholder signature bytes.</summary>
    public static TxFrameSignature Secp256k1Signature(Address signer) =>
        new(TxFrameSignature.SchemeSecp256k1, signer, default, new byte[TxFrameSignature.Secp256k1SignatureLength]);

    /// <summary>Installs a single secp256k1 entry over <paramref name="tx"/>'s canonical signature hash.</summary>
    /// <remarks>compute_sig_hash covers the entry's scheme, signer and msg, so a placeholder is installed and
    /// replaced rather than returned for the caller to install.</remarks>
    public static void SignSecp256k1(Transaction tx, PrivateKey key, Address? signer)
    {
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signer, default, new byte[TxFrameSignature.Secp256k1SignatureLength])];
        byte[] raw = Secp256k1SignatureBytes(new Ecdsa().Sign(key, FrameTxSigHash.ComputeValue(tx)));
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signer, default, raw)];
    }

    /// <summary>A signature in the EIP-8141 <c>v || r || s</c> encoding, <c>v</c> being the 0/1 recovery id.</summary>
    public static byte[] Secp256k1SignatureBytes(Signature signature)
    {
        byte[] bytes = new byte[TxFrameSignature.Secp256k1SignatureLength];
        bytes[0] = signature.RecoveryId;
        signature.Bytes.CopyTo(bytes.AsSpan(1));
        return bytes;
    }

    /// <summary>A chain of secp256k1 entries that all require curve recovery, the last one failing signer
    /// validation.</summary>
    /// <remarks>The admission measurements need the worst case: no entry short-circuits before the mismatch,
    /// so the whole chain is recovered before the transaction is rejected.</remarks>
    public static TxFrameSignature[] RecoveredSecp256k1Signatures(EthereumEcdsa ecdsa, int count)
    {
        TxFrameSignature[] entries = new TxFrameSignature[count];
        for (int i = 0; i < count; i++)
        {
            byte[] msg = ValueKeccak.Compute(BitConverter.GetBytes(i)).ToByteArray();
            byte[] signed = i == count - 1 ? ValueKeccak.Compute("mismatch"u8).ToByteArray() : msg;
            entries[i] = new TxFrameSignature(
                TxFrameSignature.SchemeSecp256k1,
                TestItem.PrivateKeyA.Address,
                msg,
                Secp256k1SignatureBytes(ecdsa.Sign(TestItem.PrivateKeyA, new Hash256(signed))));
        }

        return entries;
    }

    /// <summary>A SECP256K1 entry by <paramref name="key"/> over an explicit digest, so entries can be built
    /// independently of each other and of the transaction's signature hash.</summary>
    public static TxFrameSignature DigestSignature(PrivateKey key, byte fill)
    {
        byte[] digest = new byte[Hash256.Size];
        digest[31] = fill;
        byte[] raw = Secp256k1SignatureBytes(new Ecdsa().Sign(key, new ValueHash256(digest)));
        return new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, key.Address, digest, raw);
    }

    /// <summary>A low-s P256 entry signed by a new key over a new explicit digest.</summary>
    /// <remarks>Its <c>(msg, r, s, qx, qy)</c> tuple is new to the process, so no result for it can be in the
    /// process-wide verification cache, and tests running in parallel cannot share one through it.</remarks>
    public static TxFrameSignature FreshP256DigestSignature()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters publicKey = key.ExportParameters(includePrivateParameters: false);
        byte[] digest = RandomNumberGenerator.GetBytes(Hash256.Size);
        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        key.SignHash(digest).CopyTo(raw.AsSpan()); // IEEE P1363: r || s
        publicKey.Q.X!.CopyTo(raw.AsSpan(96 - publicKey.Q.X!.Length));
        publicKey.Q.Y!.CopyTo(raw.AsSpan(128 - publicKey.Q.Y!.Length));

        // EIP-8141 accepts only the low-s encoding, which .NET does not guarantee.
        UInt256 s = new(raw.AsSpan(32, 32), isBigEndian: true);
        if (s > SecP256r1Curve.HalfN) (SecP256r1Curve.N - s).ToBigEndian(raw.AsSpan(32, 32));

        Address signer = new(Keccak.Compute(raw.AsSpan(64)).Bytes[12..]);
        return new TxFrameSignature(TxFrameSignature.SchemeP256, signer, digest, raw);
    }

    /// <summary>New entries with the same content, as a node holds after decoding a gossiped transaction.</summary>
    /// <remarks>An entry caches its recovered signer, so transactions sharing entries pay for each recovery only
    /// once; a measurement that charges recovery per transaction must give each one its own.</remarks>
    public static TxFrameSignature[] Fresh(TxFrameSignature[] entries)
    {
        TxFrameSignature[] copies = new TxFrameSignature[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            TxFrameSignature entry = entries[i];
            copies[i] = new TxFrameSignature(entry.Scheme, entry.Signer, entry.Msg, entry.Signature);
        }

        return copies;
    }

    public static TxFrame SelfVerify(ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit, UInt256.Zero, default);

    public static TxFrame OnlyVerify(ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit, UInt256.Zero, default);

    public static TxFrame Pay(ulong gasLimit = 1_000) => Pay(TestItem.AddressC, gasLimit);

    /// <remarks>A null <paramref name="target"/> is the omitted-target encoding, not a missing argument.</remarks>
    public static TxFrame Pay(Address? target, ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.ApprovePayment, target, gasLimit, UInt256.Zero, default);

    public static TxFrame Deploy(ulong gasLimit = 1_000) =>
        new(FrameMode.Default, FrameFlags.None, TestItem.AddressD, gasLimit, UInt256.Zero, default);

    public static TxFrame Execution(ulong gasLimit = 1_000) =>
        new(FrameMode.Sender, FrameFlags.None, TestItem.AddressB, gasLimit, UInt256.Zero, default);

    public static TxFrame AssertFrame(ulong gasLimit = 1_000) =>
        new(FrameMode.Assert, FrameFlags.None, TestItem.AddressB, gasLimit, UInt256.Zero, default);

    /// <summary>A VERIFY frame carrying no approval scope: a validation step ahead of the approving frame.</summary>
    /// <remarks>The prefix grammar names no shape starting with one, so a layout leading with it is unrecognized.</remarks>
    public static TxFrame ExtraVerify(ulong gasLimit = 1_000) =>
        new(FrameMode.Verify, FrameFlags.None, TestItem.AddressC, gasLimit, UInt256.Zero, default);

    /// <remarks>Approving flags on a DEFAULT frame make the layout unrecognized rather than ending the prefix.</remarks>
    public static TxFrame ApprovingDefault(ulong gasLimit = 1_000) =>
        new(FrameMode.Default, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit, UInt256.Zero, default);

    public static TxFrame Expiry(ulong gasLimit = 30_000) => ExpiryAt(deadline: 0, gasLimit);

    /// <summary>An EIP-8272 <c>recent_root_verify</c> frame carrying <paramref name="tuples"/> as packed 72-byte data.</summary>
    public static TxFrame RecentRootVerify(ulong gasLimit, params (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples) =>
        new(FrameMode.Verify, FrameFlags.None, Eip8272Constants.RecentRootAddress, gasLimit, UInt256.Zero, RecentRootTuples(tuples));

    public static byte[] RecentRootTuples(params (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples)
    {
        const int tupleBytes = Eip8272Constants.RecentRootTupleLength;
        byte[] data = new byte[tuples.Length * tupleBytes];
        for (int i = 0; i < tuples.Length; i++)
        {
            Span<byte> tuple = data.AsSpan(i * tupleBytes, tupleBytes);
            tuples[i].SourceId.Bytes.CopyTo(tuple);
            BinaryPrimitives.WriteUInt64BigEndian(tuple.Slice(32, sizeof(ulong)), tuples[i].Slot);
            tuples[i].Root.Bytes.CopyTo(tuple.Slice(40));
        }

        return data;
    }

    public static TxFrame ExpiryAt(ulong deadline, ulong gasLimit = 30_000)
    {
        byte[] data = new byte[Eip8141Constants.ExpiryDataLength];
        BinaryPrimitives.WriteUInt64BigEndian(data, deadline);
        return new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit, UInt256.Zero, data);
    }
}
