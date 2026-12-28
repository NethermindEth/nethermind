// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Evm;

/// <summary>EIP-8141 default code: the account keys it tests, in a frame or a message call, against the transaction's proof frames.</summary>
public static class Eip8141DefaultCode
{
    /// <summary>The bytes <c>0x19 0x00</c> that open the preimage of a call message.</summary>
    private const int CallMessagePrefixLength = 2;

    private const int MaxStackCallMessagePreimageLength = 256;

    /// <summary><c>row_slot(account, key_id(key))</c>: the storage slot of <see cref="Eip8141Constants.KeystoreAddress"/> holding the
    /// row of <paramref name="account"/> for <paramref name="key"/>.</summary>
    [SkipLocalsInit]
    public static UInt256 KeystoreRowSlot(Address account, ReadOnlySpan<byte> key)
    {
        Span<byte> preimage = stackalloc byte[2 * ValueHash256.MemorySize];
        if (key.Length == ValueHash256.MemorySize) key.CopyTo(preimage);
        else ValueKeccak.Compute(key).Bytes.CopyTo(preimage);
        preimage[ValueHash256.MemorySize..].Clear();
        preimage[^1] = Eip8141Constants.KeystoreRowsSlot;
        ValueHash256 rows = ValueKeccak.Compute(preimage);

        preimage[..ValueHash256.MemorySize].Clear();
        account.Bytes.CopyTo(preimage[(ValueHash256.MemorySize - Address.Size)..]);
        rows.Bytes.CopyTo(preimage[ValueHash256.MemorySize..]);
        return new UInt256(ValueKeccak.Compute(preimage).Bytes, isBigEndian: true);
    }

    /// <summary><c>call_msg_40(account, data)</c>: <c>shake256(0x19 0x00 || account || data, 40)</c>.</summary>
    [SkipLocalsInit]
    public static void ComputeCallMessage(Address account, ReadOnlySpan<byte> data, Span<byte> msg40)
    {
        int length = CallMessagePrefixLength + Address.Size + data.Length;
        if (length <= MaxStackCallMessagePreimageLength)
        {
            Span<byte> buffer = stackalloc byte[MaxStackCallMessagePreimageLength];
            HashCallMessage(account, data, buffer[..length], msg40);
            return;
        }

        using ArrayPoolSpan<byte> pooled = new(length);
        HashCallMessage(account, data, pooled, msg40);
    }

    private static void HashCallMessage(Address account, ReadOnlySpan<byte> data, Span<byte> preimage, Span<byte> msg40)
    {
        preimage[0] = 0x19;
        preimage[1] = 0x00;
        account.Bytes.CopyTo(preimage[CallMessagePrefixLength..]);
        data.CopyTo(preimage[(CallMessagePrefixLength + Address.Size)..]);
        KeccakHash.ComputeShake256(preimage, msg40[..FrameTxSigHash.WideLength]);
    }

    /// <summary>Whether the transaction proves, over <paramref name="msg40"/>, the key of <paramref name="account"/> that
    /// <paramref name="name"/> names: <c>proves(tx, *account_key(account, name), [msg40[:32], msg40])</c>.</summary>
    /// <remarks>An account delegated to the default code has its key's verifier read from its Keystore row, with the charges of
    /// <see cref="TryReadKeystoreVerifier{TGasPolicy}"/>. Any other account's only key is its address under <c>SECP256K1_VERIFIER</c>,
    /// named by the empty string. Outside a frame transaction <paramref name="frameContext"/> is absent, and nothing is proven.</remarks>
    /// <param name="usesKeystore">Whether <paramref name="account"/> holds <c>0xef0101 || DEFAULT_ACCOUNT</c>.</param>
    /// <returns><see cref="EvmExceptionType.None"/> if proven, <see cref="EvmExceptionType.OutOfGas"/> if a read cannot be paid for,
    /// otherwise <see cref="EvmExceptionType.Revert"/>.</returns>
    [SkipLocalsInit]
    public static EvmExceptionType ProvesAccountKey<TGasPolicy>(IWorldState worldState, BalDataMeter? balDataMeter, FrameTxContext? frameContext,
        Address account, bool usesKeystore, ReadOnlySpan<byte> name, ReadOnlySpan<byte> msg40, ref TGasPolicy gas, in StackAccessTracker accessTracker, IReleaseSpec spec)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        if (!usesKeystore)
        {
            if (!name.IsEmpty || frameContext is null) return EvmExceptionType.Revert;

            Span<byte> addressKey = stackalloc byte[ValueHash256.MemorySize];
            addressKey.Clear();
            account.Bytes.CopyTo(addressKey[(ValueHash256.MemorySize - Address.Size)..]);
            return frameContext.Proves(Eip8141Constants.Secp256k1VerifierAddress, addressKey, msg40) ? EvmExceptionType.None : EvmExceptionType.Revert;
        }

        EvmExceptionType read = TryReadKeystoreVerifier(worldState, balDataMeter, account, name, ref gas, in accessTracker, spec, out Address? verifier);
        if (read != EvmExceptionType.None) return read;

        return verifier is not null && frameContext is not null && frameContext.Proves(verifier, name, msg40)
            ? EvmExceptionType.None
            : EvmExceptionType.Revert;
    }

    /// <summary><c>keystore_verifier(account, key)</c>: the verifier of the full row that <paramref name="account"/> holds for
    /// <paramref name="key"/>, or <c>null</c> if the key is not 32 to 64 bytes long or has no such row.</summary>
    /// <remarks>A key of a valid length costs one charge from <paramref name="gas"/>: the warm or cold access of <c>KEYSTORE</c> and the
    /// warm or cold <c>SLOAD</c> of the row's slot, which both warm. The row is then read as a storage read of <c>KEYSTORE</c>.</remarks>
    /// <returns><see cref="EvmExceptionType.OutOfGas"/> if the charge cannot be covered, and nothing is read; otherwise
    /// <see cref="EvmExceptionType.None"/>.</returns>
    [SkipLocalsInit]
    public static EvmExceptionType TryReadKeystoreVerifier<TGasPolicy>(IWorldState worldState, BalDataMeter? balDataMeter, Address account,
        ReadOnlySpan<byte> key, ref TGasPolicy gas, in StackAccessTracker accessTracker, IReleaseSpec spec, out Address? verifier)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        verifier = null;
        if (key.Length is < Eip8141Constants.MinAccountKeyLength or > Eip8141Constants.MaxAccountKeyLength) return EvmExceptionType.None;

        Address keystore = Eip8141Constants.KeystoreAddress;
        StorageCell cell = new(keystore, KeystoreRowSlot(account, key));
        if (!TGasPolicy.TryConsumeAccountAccessGas(ref gas, spec, in accessTracker, keystore)
            || !TGasPolicy.TryConsumeStorageAccessGas(ref gas, in accessTracker, in cell, StorageAccessType.SLOAD, spec)
            || balDataMeter?.TryMeterAddress(keystore) == false
            || balDataMeter?.TryMeterStorageKey(in cell) == false)
        {
            return EvmExceptionType.OutOfGas;
        }

        worldState.AddAccountRead(keystore);
        worldState.Get(in cell, out UInt256 word);
        Span<byte> row = stackalloc byte[ValueHash256.MemorySize];
        word.ToBigEndian(row);
        ReadOnlySpan<byte> rowVerifier = row[Eip8141Constants.KeystoreRowConfigLength..];
        if (!row[..Eip8141Constants.KeystoreRowConfigLength].ContainsAnyExcept((byte)0) && rowVerifier.ContainsAnyExcept((byte)0))
        {
            verifier = new Address(rowVerifier);
        }

        return EvmExceptionType.None;
    }

    /// <summary><c>is_valid_signature(tx, account, data)</c> of an ERC-1271 call: whether the transaction proves the call message of
    /// <c>hash</c> under the key that <c>signature</c> names.</summary>
    /// <remarks>Only a <c>signature</c> at offset 64 that the data holds in full names a key, and only then is the row read.</remarks>
    public static EvmExceptionType IsValidSignature<TGasPolicy>(IWorldState worldState, BalDataMeter? balDataMeter, FrameTxContext? frameContext,
        Address account, ReadOnlySpan<byte> data, ref TGasPolicy gas, in StackAccessTracker accessTracker, IReleaseSpec spec)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        const int hashOffset = sizeof(uint);
        const int offsetOffset = hashOffset + ValueHash256.MemorySize;
        const int lengthOffset = offsetOffset + ValueHash256.MemorySize;
        const int signatureOffset = lengthOffset + ValueHash256.MemorySize;
        if (data.Length < signatureOffset
            || new UInt256(data[offsetOffset..lengthOffset], isBigEndian: true) != (UInt256)(ulong)(2 * ValueHash256.MemorySize))
        {
            return EvmExceptionType.Revert;
        }

        UInt256 length = new(data[lengthOffset..signatureOffset], isBigEndian: true);
        if (length > (ulong)(data.Length - signatureOffset)) return EvmExceptionType.Revert;

        return ProvesCall(worldState, balDataMeter, frameContext, account, data.Slice(signatureOffset, (int)length.u0),
            data[hashOffset..offsetOffset], ref gas, in accessTracker, spec);
    }

    /// <summary><c>proves_call(tx, account, name, data)</c>: whether the transaction proves <c>call_msg_40(account, data)</c> under the
    /// key of <paramref name="account"/> that <paramref name="name"/> names.</summary>
    [SkipLocalsInit]
    public static EvmExceptionType ProvesCall<TGasPolicy>(IWorldState worldState, BalDataMeter? balDataMeter, FrameTxContext? frameContext,
        Address account, ReadOnlySpan<byte> name, ReadOnlySpan<byte> data, ref TGasPolicy gas, in StackAccessTracker accessTracker, IReleaseSpec spec)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        Span<byte> msg40 = stackalloc byte[FrameTxSigHash.WideLength];
        ComputeCallMessage(account, data, msg40);
        return ProvesAccountKey(worldState, balDataMeter, frameContext, account, usesKeystore: true, name, msg40, ref gas, in accessTracker, spec);
    }

    /// <summary>Writes <c>value</c> to the EIP-8565 vouch storage of <paramref name="account"/> at <c>key</c>, the two words that
    /// follow <see cref="Eip8141Constants.VouchSelector"/> in <paramref name="data"/>.</summary>
    internal static void WriteVouch(in StackAccessTracker accessTracker, Address account, ReadOnlySpan<byte> data)
    {
        const int keyOffset = 1;
        const int valueOffset = keyOffset + ValueHash256.MemorySize;
        UInt256 key = new(data[keyOffset..valueOffset], isBigEndian: true);
        accessTracker.Vouch(account, in key, data[valueOffset..Eip8141Constants.VouchDataLength].ContainsAnyExcept((byte)0));
    }

    /// <summary>The 32-byte output of an <c>isValidSignature</c> call: the selector if proven, <c>0xffffffff</c> otherwise, right-padded.</summary>
    public static byte[] Erc1271Output(bool isValid)
    {
        byte[] output = new byte[ValueHash256.MemorySize];
        BinaryPrimitives.WriteUInt32BigEndian(output, isValid ? Eip8141Constants.Erc1271Selector : Eip8141Constants.Erc1271InvalidValue);
        return output;
    }
}
