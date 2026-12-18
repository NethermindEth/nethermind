// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Numerics;

namespace Nethermind.Crypto;

/// <summary>Looks up public keys whose recovery inputs have already been verified.</summary>
internal sealed class VerifiedRecoveries
{
    private readonly byte[] _messages;
    private readonly byte[] _signatures;
    private readonly byte[] _recoveryIds;
    private readonly byte[] _keys;
    /// <summary>An open-addressing table of index + 1 by message and signature, built on the first search of a long list.</summary>
    /// <remarks>Not a dictionary: its instantiation over a key of its own would cost a zkVM guest image kilobytes.</remarks>
    private int[]? _table;
    private int _next;

    internal VerifiedRecoveries(byte[] messages, byte[] signatures, byte[] recoveryIds, byte[] keys)
    {
        _messages = messages;
        _signatures = signatures;
        _recoveryIds = recoveryIds;
        _keys = keys;
    }

    internal bool TryGetKey(ReadOnlySpan<byte> signature, byte recoveryId, ReadOnlySpan<byte> message, Span<byte> publicKey)
    {
        if (message.Length != 32 || signature.Length != 64) return false;

        // ECRECOVER hints come in call order; EIP-7702 authorization hints follow all of them, so those fall back to the search.
        int index = _next;
        if (index >= _recoveryIds.Length || !Matches(index, signature, recoveryId, message))
        {
            if (_recoveryIds.Length > 64)
            {
                int[] table = _table ??= BuildTable();
                index = table[FindSlot(table, signature, recoveryId, message)] - 1;
                if (index < 0) return false;
            }
            else
            {
                for (index = 0; index < _recoveryIds.Length; index++)
                    if (Matches(index, signature, recoveryId, message)) break;

                if (index == _recoveryIds.Length) return false;
            }
        }

        _keys.AsSpan(index * 64, 64).CopyTo(publicKey);
        _next = index + 1;
        return true;
    }

    private bool Matches(int index, ReadOnlySpan<byte> signature, byte recoveryId, ReadOnlySpan<byte> message) =>
        _recoveryIds[index] == recoveryId
        && message.SequenceEqual(_messages.AsSpan(index * 32, 32))
        && signature.SequenceEqual(_signatures.AsSpan(index * 64, 64));

    private int[] BuildTable()
    {
        int[] table = new int[(int)BitOperations.RoundUpToPowerOf2((uint)_recoveryIds.Length * 2)];
        for (int i = 0; i < _recoveryIds.Length; i++)
        {
            int slot = FindSlot(table, _signatures.AsSpan(i * 64, 64), _recoveryIds[i], _messages.AsSpan(i * 32, 32));
            if (table[slot] == 0) table[slot] = i + 1;
        }

        return table;
    }

    private int FindSlot(int[] table, ReadOnlySpan<byte> signature, byte recoveryId, ReadOnlySpan<byte> message)
    {
        // Several signers can sign the same message, and repeated calls can reuse the same hint.
        int mask = table.Length - 1;
        int slot = (BinaryPrimitives.ReadInt32LittleEndian(message) ^ BinaryPrimitives.ReadInt32LittleEndian(signature)) & mask;
        while (table[slot] != 0 && !Matches(table[slot] - 1, signature, recoveryId, message))
            slot = (slot + 1) & mask;
        return slot;
    }
}
