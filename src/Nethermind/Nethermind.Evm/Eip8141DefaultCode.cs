// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Evm;

/// <summary>EIP-8141 default code: what the account that runs it asks of the Keystore, and how the answers are read.</summary>
public static class Eip8141DefaultCode
{
    private const uint AuthenticateSelector = 0x1b78af85;
    private const uint AuthenticateTransactionSelector = 0xf3971b05;
    private const uint AddSignerSelector = 0x994a1d77;
    private const uint SignerCountSelector = 0x46f6dce2;
    private const uint SignerSelector = 0x3e8df244;
    private const int Word = ValueHash256.MemorySize;
    private const int SelectorLength = sizeof(uint);
    private const int AuthenticateTransactionHeadLength = SelectorLength + 3 * Word;
    private const int AuthenticateHeadLength = SelectorLength + 4 * Word;

    /// <summary>The input length of <c>signerCount(address)</c>.</summary>
    public const int SignerCountInputLength = SelectorLength + Word;

    /// <summary>The bytes <c>0x19 0x00</c> that open the preimage of a call message.</summary>
    private const int CallMessagePrefixLength = 2;

    /// <summary>The input length of <c>authenticateTransaction(address,bytes)</c> for an <c>auth</c> of <paramref name="authLength"/>.</summary>
    public static int AuthenticateTransactionInputLength(int authLength) => AuthenticateTransactionHeadLength + PaddedLength(authLength);

    /// <summary>The input length of <c>authenticate(address,bytes32,bytes)</c> for an <c>auth</c> of <paramref name="authLength"/>.</summary>
    public static int AuthenticateInputLength(int authLength) => AuthenticateHeadLength + PaddedLength(authLength);

    /// <summary>Whether <paramref name="input"/> asks the Keystore about <paramref name="account"/> through one of its views: the selector of
    /// <c>authenticate</c>, <c>authenticateTransaction</c>, <c>signer</c> or <c>signerCount</c>, then <paramref name="account"/> left-padded to 32 bytes.</summary>
    public static bool IsKeystoreViewCall(ReadOnlySpan<byte> input, Address account) =>
        input.Length >= SelectorLength + Word
        && BinaryPrimitives.ReadUInt32BigEndian(input) is AuthenticateSelector or AuthenticateTransactionSelector or SignerSelector or SignerCountSelector
        && NamesAccount(input, account);

    /// <summary>Whether <paramref name="input"/> starts with the selector of <c>addSigner(bytes32,bytes12,address)</c>.</summary>
    public static bool IsAddSignerCall(ReadOnlySpan<byte> input) =>
        input.Length >= SelectorLength && BinaryPrimitives.ReadUInt32BigEndian(input) == AddSignerSelector;

    /// <summary>Whether <paramref name="input"/> is at least 36 bytes and starts with the selector of <c>authenticateTransaction(address,bytes)</c>,
    /// then <paramref name="account"/> left-padded to 32 bytes.</summary>
    public static bool IsAuthenticateTransactionCall(ReadOnlySpan<byte> input, Address account) =>
        input.Length >= SelectorLength + Word
        && BinaryPrimitives.ReadUInt32BigEndian(input) == AuthenticateTransactionSelector
        && NamesAccount(input, account);

    /// <summary>The slot of the counts of <paramref name="account"/> in <c>KEYSTORE</c>: <c>keccak256(abi.encode(account, 0))</c>.</summary>
    public static UInt256 KeystoreCountsSlot(Address account)
    {
        Span<byte> preimage = stackalloc byte[2 * Word];
        account.Bytes.CopyTo(preimage[(Word - Address.Size)..]);
        return new UInt256(ValueKeccak.Compute(preimage).Bytes, isBigEndian: true);
    }

    /// <summary>The slot of the row of <paramref name="account"/> for <paramref name="id"/> in <c>KEYSTORE</c>: <c>keccak256(abi.encode(account, keccak256(abi.encode(id, 2))))</c>.</summary>
    public static UInt256 KeystoreRowSlot(Address account, ReadOnlySpan<byte> id)
    {
        Span<byte> preimage = stackalloc byte[2 * Word];
        id.CopyTo(preimage);
        preimage[^1] = 2;
        ValueHash256 rows = ValueKeccak.Compute(preimage);
        preimage.Clear();
        account.Bytes.CopyTo(preimage[(Word - Address.Size)..]);
        rows.Bytes.CopyTo(preimage[Word..]);
        return new UInt256(ValueKeccak.Compute(preimage).Bytes, isBigEndian: true);
    }

    private static bool NamesAccount(ReadOnlySpan<byte> input, Address account) =>
        input.Slice(SelectorLength, Word - Address.Size).IndexOfAnyExcept((byte)0) < 0
        && input.Slice(SelectorLength + Word - Address.Size, Address.Size).SequenceEqual(account.Bytes);

    private static int PaddedLength(int length) => (length + Word - 1) / Word * Word;

    /// <summary>Charges <c>KEYSTORE_CALL_BASE_GAS + KEYSTORE_CALL_WORD_GAS * ceil(inputLength / 32)</c> and the warm or cold access
    /// of <c>KEYSTORE</c> as one charge, and records the access.</summary>
    /// <remarks>Nothing is charged or accessed if <paramref name="gas"/> cannot cover the whole charge, or if the block access list
    /// cannot take the address of <c>KEYSTORE</c>.</remarks>
    /// <returns>Whether the charge was paid.</returns>
    public static bool TryChargeKeystoreCall<TGasPolicy>(IWorldState worldState, BalDataMeter? balDataMeter, ref TGasPolicy gas,
        in StackAccessTracker accessTracker, IReleaseSpec spec, int inputLength)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        Address keystore = Eip8141Constants.KeystoreAddress;
        ulong inputCost = Eip8141Constants.KeystoreCallBaseGas + Eip8141Constants.KeystoreCallWordGas * (ulong)((inputLength + Word - 1) / Word);
        ulong accessCost = !spec.UseHotAndColdStorage ? 0
            : accessTracker.IsCold(keystore) && !accessTracker.IsPrewarmedPrecompile(keystore, spec) ? TGasPolicy.GetColdAccountAccessCost(spec)
            : GasCostOf.WarmStateRead;
        if (TGasPolicy.GetRemainingGas(in gas) < inputCost + accessCost
            || balDataMeter?.TryMeterAddress(keystore) == false
            || !TGasPolicy.TryConsume(ref gas, inputCost)
            || !TGasPolicy.TryConsumeAccountAccessGas(ref gas, spec, in accessTracker, keystore))
        {
            return false;
        }

        worldState.AddAccountRead(keystore);
        return true;
    }

    /// <summary><c>abi_encode_call("authenticateTransaction(address,bytes)", account, auth)</c>.</summary>
    public static byte[] EncodeAuthenticateTransaction(Address account, ReadOnlySpan<byte> auth)
    {
        byte[] input = new byte[AuthenticateTransactionInputLength(auth.Length)];
        BinaryPrimitives.WriteUInt32BigEndian(input, AuthenticateTransactionSelector);
        WriteAddressWord(input.AsSpan(SelectorLength), account);
        WriteLengthWord(input.AsSpan(SelectorLength + Word), 2 * Word);
        WriteLengthWord(input.AsSpan(SelectorLength + 2 * Word), auth.Length);
        auth.CopyTo(input.AsSpan(AuthenticateTransactionHeadLength));
        return input;
    }

    /// <summary><c>abi_encode_call("authenticate(address,bytes32,bytes)", account, message, auth)</c>.</summary>
    public static byte[] EncodeAuthenticate(Address account, in ValueHash256 message, ReadOnlySpan<byte> auth)
    {
        byte[] input = new byte[AuthenticateInputLength(auth.Length)];
        BinaryPrimitives.WriteUInt32BigEndian(input, AuthenticateSelector);
        WriteAddressWord(input.AsSpan(SelectorLength), account);
        message.Bytes.CopyTo(input.AsSpan(SelectorLength + Word));
        WriteLengthWord(input.AsSpan(SelectorLength + 2 * Word), 3 * Word);
        WriteLengthWord(input.AsSpan(SelectorLength + 3 * Word), auth.Length);
        auth.CopyTo(input.AsSpan(AuthenticateHeadLength));
        return input;
    }

    /// <summary><c>abi_encode_call("signerCount(address)", account)</c>.</summary>
    public static byte[] EncodeSignerCount(Address account)
    {
        byte[] input = new byte[SignerCountInputLength];
        BinaryPrimitives.WriteUInt32BigEndian(input, SignerCountSelector);
        WriteAddressWord(input.AsSpan(SelectorLength), account);
        return input;
    }

    private static void WriteAddressWord(Span<byte> word, Address address) => address.Bytes.CopyTo(word[(Word - Address.Size)..]);

    private static void WriteLengthWord(Span<byte> word, int value) => BinaryPrimitives.WriteInt32BigEndian(word[(Word - sizeof(int))..], value);

    /// <summary><c>keystore_accepts</c>: the call succeeded with <c>abi.encode(id, config)</c> of a non-zero <c>id</c> and a zero <c>config</c>.</summary>
    public static bool KeystoreAccepts(bool success, ReadOnlySpan<byte> output) =>
        success && output.Length == 2 * Word && output[..Word].ContainsAnyExcept((byte)0) && !output[Word..].ContainsAnyExcept((byte)0);

    /// <summary>Whether a <c>signerCount</c> call succeeded with <c>abi.encode(1, 1)</c>: the account has exactly one row, a full key.</summary>
    public static bool KeystoreHoldsOneFullKey(bool success, ReadOnlySpan<byte> output) =>
        success && output.Length == 2 * Word
        && new UInt256(output[..Word], isBigEndian: true) == UInt256.One && new UInt256(output[Word..], isBigEndian: true) == UInt256.One;

    /// <summary><c>keccak256(0x19 0x00 || account || data)</c>: the message of <c>full_key_signed_data</c>.</summary>
    public static ValueHash256 ComputeCallMessage(Address account, ReadOnlySpan<byte> data)
    {
        Span<byte> preimage = stackalloc byte[CallMessagePrefixLength + Address.Size + data.Length];
        preimage[0] = 0x19;
        preimage[1] = 0x00;
        account.Bytes.CopyTo(preimage[CallMessagePrefixLength..]);
        data.CopyTo(preimage[(CallMessagePrefixLength + Address.Size)..]);
        return ValueKeccak.Compute(preimage);
    }

    /// <summary>Reads <c>hash</c> and <c>signature</c> from the input of an <c>isValidSignature</c> call, as <c>is_valid_signature</c> does.</summary>
    /// <returns>Whether <paramref name="data"/> is well formed.</returns>
    public static bool TryReadIsValidSignature(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> hash, out ReadOnlySpan<byte> signature)
    {
        const int authHead = SelectorLength + Word;
        hash = TryReadAuth(data, authHead, out signature) ? data[SelectorLength..authHead] : default;
        return !hash.IsEmpty;
    }

    /// <summary>Reads the signed <c>selector || key || value</c> and <c>auth</c> from the input of a <c>vouch</c> call, as
    /// <c>authorizes_vouch</c> does.</summary>
    /// <returns>Whether <paramref name="data"/> is well formed.</returns>
    public static bool TryReadVouchCall(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> signedData, out ReadOnlySpan<byte> auth)
    {
        const int authHead = SelectorLength + 2 * Word;
        signedData = TryReadAuth(data, authHead, out auth) ? data[..authHead] : default;
        return !signedData.IsEmpty;
    }

    /// <summary><c>decode_auth</c>: the <c>auth</c> whose ABI offset and length words start at <paramref name="head"/>.</summary>
    private static bool TryReadAuth(ReadOnlySpan<byte> data, int head, out ReadOnlySpan<byte> auth)
    {
        int lengthOffset = head + Word;
        int authOffset = lengthOffset + Word;
        auth = default;
        if (data.Length < authOffset
            || new UInt256(data[head..lengthOffset], isBigEndian: true) != (UInt256)(ulong)(head - SelectorLength + Word))
        {
            return false;
        }

        UInt256 length = new(data[lengthOffset..authOffset], isBigEndian: true);
        if (length > (ulong)(data.Length - authOffset)) return false;

        auth = data.Slice(authOffset, (int)length.u0);
        return true;
    }

    /// <summary>The answer of the default code to a call of a receiver hook, or <c>null</c> if <paramref name="selector"/> is none.</summary>
    public static byte[]? ReceiverOutput(uint selector) =>
        selector is Eip8141Constants.Erc721ReceivedSelector or Eip8141Constants.Erc1155ReceivedSelector or Eip8141Constants.Erc1155BatchReceivedSelector
            ? SelectorOutput(selector)
            : null;

    /// <summary>The 32-byte output of an <c>isValidSignature</c> call: the selector if valid, <c>0xffffffff</c> otherwise, right-padded.</summary>
    public static byte[] Erc1271Output(bool isValid) =>
        SelectorOutput(isValid ? Eip8141Constants.Erc1271Selector : Eip8141Constants.Erc1271InvalidValue);

    private static byte[] SelectorOutput(uint selector)
    {
        byte[] output = new byte[Word];
        BinaryPrimitives.WriteUInt32BigEndian(output, selector);
        return output;
    }

    /// <summary>Writes <c>value</c> to the EIP-8565 vouch storage of <paramref name="account"/> at <c>key</c>, the two words of
    /// <paramref name="keyAndValue"/>.</summary>
    internal static void WriteVouch(in StackAccessTracker accessTracker, Address account, ReadOnlySpan<byte> keyAndValue)
    {
        UInt256 key = new(keyAndValue[..Word], isBigEndian: true);
        accessTracker.Vouch(account, in key, keyAndValue[Word..(2 * Word)].ContainsAnyExcept((byte)0));
    }

    /// <summary>Whether a call to <paramref name="codeSource"/>, whose delegation indicator names <paramref name="delegated"/>, runs the
    /// default code: the account holds <c>0xef0101 || DEFAULT_ACCOUNT</c>.</summary>
    public static bool RunsDefaultCode(ICodeInfoRepository codeInfoRepository, Address codeSource, Address? delegated, IReleaseSpec spec) =>
        delegated == Eip8141Constants.DefaultAccountAddress
        && spec.IsEip8141Enabled
        && Eip7851Constants.IsEcdsaDisabledDelegatedCode(codeInfoRepository.GetCachedCodeInfoNoDelegation(codeSource, spec).CodeSpan);
}
