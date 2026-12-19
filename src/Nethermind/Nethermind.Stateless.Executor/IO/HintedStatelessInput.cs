// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;

namespace Nethermind.Stateless.Execution.IO;

/// <summary>A stateless input followed by the sender and recovery hints of a <see cref="TrustedInput"/>.</summary>
/// <remarks>
/// <para>
/// Layout, little-endian: <see cref="Magic"/>, <see cref="Version"/>, the lengths of the stateless input, of the sender
/// hints and of the recovery hints, and padding to <see cref="HeaderLength"/>; then the stateless input, padded to 8 bytes;
/// then the sender hints and the recovery hints, laid out as in a trusted input.
/// </para>
/// <para>
/// The result commits to the stateless input alone. The hints only save the guest work: it checks them all in one batch
/// and recovers the signatures itself when the batch fails, so a wrong hint costs time but never changes the result.
/// A stateless input never starts with <see cref="Magic"/>: its first two bytes are its schema id, and 0x4E53 is none.
/// </para>
/// </remarks>
public static class HintedStatelessInput
{
    public const uint Magic = 0x4853534E; // "NSSH"
    public const uint Version = 1;
    public const int HeaderLength = 32;

    /// <summary>Splits <paramref name="data"/> into its stateless input and hints when it is a hinted stateless input.</summary>
    /// <returns>Whether <paramref name="data"/> is a hinted stateless input; when not, it is all the stateless input.</returns>
    /// <exception cref="ArgumentException">The header declares sections beyond <paramref name="data"/>.</exception>
    public static bool TrySplit(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> statelessInput,
        out ReadOnlySpan<byte> senderHints, out ReadOnlySpan<byte> recoveryHints)
    {
        statelessInput = data;
        senderHints = default;
        recoveryHints = default;
        if (data.Length < HeaderLength || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic
            || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != Version)
            return false;

        ulong inputLength = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        ulong senderLength = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        ulong recoveryLength = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        ulong senderStart = HeaderLength + ((inputLength + 7) & ~7UL);
        if (senderStart + senderLength + recoveryLength > (ulong)data.Length)
            throw new ArgumentException("Hinted stateless input out of bounds", nameof(data));

        statelessInput = data.Slice(HeaderLength, (int)inputLength);
        // Malformed hints cannot be checked in a batch. Keep the payload and fall back to ordinary recovery.
        if (senderLength % TrustedInput.SenderHintLength != 0 || recoveryLength % TrustedInput.RecoveryHintLength != 0)
            return true;
        senderHints = data.Slice((int)senderStart, (int)senderLength);
        recoveryHints = data.Slice((int)(senderStart + senderLength), (int)recoveryLength);
        return true;
    }

    /// <summary>Encodes <paramref name="statelessInput"/> with the hints a trusted input made from it carries.</summary>
    public static byte[] FromStatelessInput(ReadOnlySpan<byte> statelessInput)
    {
        byte[] trusted = TrustedInput.FromStatelessInput(statelessInput, includeHints: true);
        ReadOnlySpan<byte> senderHints = TrustedInput.SenderHintsOf(trusted);
        ReadOnlySpan<byte> recoveryHints = TrustedInput.RecoveryHintsOf(trusted);

        int senderStart = HeaderLength + ((statelessInput.Length + 7) & ~7);
        byte[] data = new byte[senderStart + senderHints.Length + recoveryHints.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)statelessInput.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), (uint)senderHints.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), (uint)recoveryHints.Length);
        statelessInput.CopyTo(data.AsSpan(HeaderLength));
        senderHints.CopyTo(data.AsSpan(senderStart));
        recoveryHints.CopyTo(data.AsSpan(senderStart + senderHints.Length));
        return data;
    }
}
