// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    /// <summary>A native read of the open store <paramref name="handle"/> at its head commit <paramref name="commit"/>. It must not take the execution lock.</summary>
    internal delegate byte[] StoreRead(ulong handle, ulong commit);

    // The last of these tries runs under the execution lock, where the head cannot move.
    private const int ReadTries = 3;

    /// <summary>Runs a native read beside block imports: only its admission takes the execution lock.</summary>
    /// <remarks>
    /// A block adopted while the read runs can take the store past the commit it was admitted at: it is then admitted
    /// again, over the new head.
    /// </remarks>
    /// <param name="admit">Gives the read to run, or null when there is none to run. Called under the execution lock, once per try.</param>
    /// <returns>What the read returned, or null when <paramref name="admit"/> gave none.</returns>
    internal byte[]? ReadStore(Func<StoreRead?> admit)
    {
        for (int tries = 1; ; tries++)
        {
            StoreRead? read;
            ulong handle, commit;
            lock (_lock)
            {
                // The store refused the head known here, so it is asked again.
                if (tries > 1) _storeHead = null;
                read = admit();
                if (read is null) return null;
                (handle, commit) = (_handle, StoreHead.Commit);
                if (tries == ReadTries) return read(handle, commit);
                _storeGate.EnterReadLock();
            }
            try
            {
                return read(handle, commit);
            }
            catch (ArkivNativeException e) when (e.Status == ArkivStatus.NotOnHead)
            {
                continue;
            }
            finally
            {
                _storeGate.ExitReadLock();
            }
        }
    }

    /// <summary>The open store's head commit and the block it holds, asked of the store once per change. Under the execution lock.</summary>
    private (ulong Commit, Hash256 Block) StoreHead
    {
        get
        {
            if (_storeHead is { } known) return known;
            byte[] head = ArkivNative.Head(_handle);
            (ulong, Hash256) read = (BinaryPrimitives.ReadUInt64LittleEndian(head), NativeHeadHash(head));
            _storeHead = read;
            return read;
        }
    }

    /// <summary>Reads Arkiv state only while the recorded head is the canonical tip (or its held parent) and no adoption is unrecorded.</summary>
    /// <remarks>
    /// An admitted read first runs the rebuild of an older database's entity history, if one is due. While a failed swap
    /// leaves the store closed, a read that needs the store tries its reopen before that
    /// (<see cref="ReopenAfterFailedRollback"/>) and is admitted again over the head the reopen left.
    /// </remarks>
    /// <param name="read">
    /// Gives the native read for the recorded height, or null when it answered from the arkiv database itself. Called
    /// under the execution lock, again when the head moves before the read ends.
    /// </param>
    /// <param name="pastBlock">The block <paramref name="read"/> answers from the arkiv database alone when it is below the recorded height.</param>
    /// <returns>Whether the read was admitted, the recorded height either way, and what the native read returned.</returns>
    internal (bool Available, ulong Committed, byte[]? Response) TryReadAtCanonical(Func<ulong, StoreRead?> read, ulong? pastBlock = null)
    {
        bool available = false;
        ulong committed = 0;
        byte[]? response = ReadStore(() =>
        {
            available = IsCanonicalView(out committed);
            if (available && _failedRollback is not null && !(pastBlock < committed))
            {
                ReopenAfterFailedRollback(paced: true);
                available = IsCanonicalView(out committed);
            }
            if (!available) return null;
            CheckUnstampedEntityHistory();
            return read(committed);
        });
        return (available, committed, response);
    }

    private bool IsCanonicalView(out ulong committedNumber)
    {
        (committedNumber, Hash256 committedHash) = Head;
        return IsCanonicalView(_blockTree.Value.Head, committedNumber, committedHash);
    }

    /// <summary>
    /// Whether the managed head is <paramref name="canonical"/>, the canonical tip the caller read, or the parent of that
    /// tip held over it, with no adoption pending. The caller holds the execution lock.
    /// </summary>
    private bool IsCanonicalView(Block? canonical, ulong committedNumber, Hash256 committedHash)
    {
        bool matchesCanonical = canonical?.Hash is { } canonicalHash &&
            ((canonical.Number == committedNumber && canonicalHash == committedHash) || IsHeldChild(canonical, committedNumber, committedHash));
        return matchesCanonical && !AdoptionUnrecorded();
    }

    /// <summary>
    /// Whether the native store may hold a block the arkiv database has not recorded yet: the marker is written before the
    /// native adoption and removed with its record, or by the recovery of one that failed between them. The caller holds
    /// the execution lock.
    /// </summary>
    private bool AdoptionUnrecorded() => _db.Get(PendingKey) is not null;

    private bool IsHeldChild(Block canonical, ulong committedNumber, Hash256 committedHash) =>
        _config.HoldHeadBlock && canonical.Number > committedNumber && canonical.Number - committedNumber == 1 && canonical.ParentHash == committedHash;

    /// <summary>A non-committing call at the store's head, or at the canonical child held over it.</summary>
    public JsonElement Call(BlockHeader header, object request)
    {
        byte[] response = ReadStore(() =>
        {
            Hash256? heldBlockHash = ValidateCallHead(header);
            if (_failedRollback is not null)
            {
                ReopenAfterFailedRollback(paced: true);
                heldBlockHash = ValidateCallHead(header);
            }
            Hash256 expectedNativeHead = Head.Hash;
            if (StoreHead.Block != expectedNativeHead) throw NativeHeadError(expectedNativeHead);
            if (heldBlockHash is not null) HoldAgain(heldBlockHash);
            return (handle, commit) => ArkivNative.Call(handle, commit, SerializeCallRequest(request, heldBlockHash));
        })!;
        return JsonDocument.Parse(response).RootElement.Clone();
    }

    private Hash256? ValidateCallHead(BlockHeader header)
    {
        (ulong committedNumber, Hash256 committedHash) = Head;
        BlockHeader? canonical = _blockTree.Value.Head?.Header;
        if (canonical is null)
        {
            if (header.Hash is not { } requestedHash || requestedHash != committedHash)
            {
                throw CallHeadError(header, committedNumber, committedHash);
            }
            return null;
        }

        if (canonical.Hash is not { } canonicalHash)
        {
            throw new ArkivNativeException(ArkivStatus.Internal, $"{CallHeadOnly}. The canonical head has no recorded hash.");
        }
        // Number is the call's execution-environment override; hash and parent identify the managed block state. A
        // changed number clears ParentHash in BlockOverride.ApplyTo because EIP-2935 would otherwise use the wrong slot.
        bool parentMatchesCanonical = header.ParentHash == canonical.ParentHash ||
            (header.Number != canonical.Number && header.ParentHash is null);
        if (header.Hash is not { } requestedCanonicalHash ||
            requestedCanonicalHash != canonicalHash ||
            !parentMatchesCanonical)
        {
            throw CallHeadError(header, canonical.Number, canonicalHash);
        }

        if (canonical.Number == committedNumber && canonicalHash == committedHash) return null;
        if (_config.HoldHeadBlock && canonical.Number == committedNumber + 1 && canonical.ParentHash == committedHash)
        {
            return canonicalHash;
        }
        throw CallHeadError(header, committedNumber, committedHash);
    }

    /// <summary>
    /// Holds the canonical child over the store's head again when the store no longer does: holds live in the native
    /// store's memory, so the first call after the store was opened again executes the child once more. The caller holds
    /// the execution lock and has checked that the block is the canonical tip right over the store's head.
    /// </summary>
    private void HoldAgain(Hash256 blockHash)
    {
        if (_held.ContainsKey(blockHash)) return;
        Block block = _blockTree.Value.FindBlock(blockHash, BlockTreeLookupOptions.None) is { } found && found.Hash == blockHash && found.ParentHash == Head.Hash
            ? found
            : throw new ArkivNativeException(ArkivStatus.Internal, $"{CallHeadOnly}. The held block {blockHash} is not in the block tree over the store's head {Head.Hash}.");
        HeldBlock held;
        try
        {
            held = HoldOnHead(block);
        }
        catch (InvalidBlockException e)
        {
            throw new ArkivNativeException(ArkivStatus.Internal, $"{CallHeadOnly}. The held block {block.ToString(Block.Format.Short)} did not execute again over its parent: {e.Message}");
        }
        // The canonical tip: its import was accepted before the store was opened again.
        held.Accepted = true;
        _db.PutSpan(Key(ResultPrefix, blockHash.Bytes), held.Encoded);
        if (_logger.IsInfo) _logger.Info($"Arkiv: block {block.ToString(Block.Format.Short)}, the canonical tip over the store's head, held again for a call after the store was opened again");
    }

    private static byte[] SerializeCallRequest(object request, Hash256? heldBlockHash)
    {
        if (heldBlockHash is null) return JsonSerializer.SerializeToUtf8Bytes(request);
        JsonObject requestJson = JsonSerializer.SerializeToNode(request)?.AsObject()
            ?? throw new InvalidOperationException("Arkiv call request must be a JSON object");
        requestJson["heldBlockHash"] = heldBlockHash.ToString();
        return JsonSerializer.SerializeToUtf8Bytes(requestJson);
    }

    private static ArkivNativeException CallHeadError(BlockHeader header, ulong number, Hash256 hash) =>
        new(ArkivStatus.BadInput, $"{CallHeadOnly}: requested {header.ToString(BlockHeader.Format.FullHashAndNumber)}, head {number} ({hash})");

    private static ArkivNativeException NativeHeadError(Hash256 expected) =>
        new(ArkivStatus.Internal, $"{CallHeadOnly}. The native store head does not match the expected state head {expected}.");

    private static ulong NativeCommit(ulong handle) => BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Head(handle));

    /// <summary>An account at the store's head, which can be one block past <see cref="Head"/> while an adoption is unrecorded.</summary>
    public (bool Exists, UInt256 Balance, ulong Nonce) Account(Address address)
    {
        byte[] bytes = ReadStore(() =>
        {
            ReopenAfterFailedRollback(paced: true);
            return (handle, commit) => ArkivNative.Account(handle, commit, address.Bytes);
        })!;
        return (bytes[0] != 0, new UInt256(bytes.AsSpan(1, 32), isBigEndian: true), BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(33)));
    }
}
