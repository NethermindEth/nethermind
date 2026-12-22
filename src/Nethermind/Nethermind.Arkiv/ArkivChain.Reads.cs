// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

namespace Nethermind.Arkiv;

public sealed partial class ArkivChain
{
    /// <summary>Reads Arkiv state only while the managed store head is the canonical tip (or its held parent).</summary>
    /// <remarks>
    /// The callback runs under the execution lock and receives the recorded managed height (an explicitly selected native
    /// store can hold another block), which is also returned, read or refused. When the canonical tip is a held block,
    /// that height is its direct parent, whose state the native store still serves. When the managed-head and
    /// pending-marker check admits the read, an armed rebuild of an older database's entity history (armed at opening,
    /// and kept armed by an adoption that fails before its record) runs first, synchronously, and the callback can still
    /// return an error; other callers that need the execution lock wait for it. A read that check refuses rebuilds
    /// nothing, so a block tree that is briefly behind cannot fix a cutoff in the archive. Imports and build
    /// preparations rebuild only right before a block's intent (a commit with holding off, a replayed block, a held
    /// block a child adopts), certifying only once the block is adopted and recorded, and right after a restored copy.
    /// A cached result, a read-only run, a preparation over the current head, and a preparation refused before any
    /// change (no known ancestry, no usable copy, no restored copy and no body for the first block to replay) rebuild
    /// nothing; an adoption that fails before its block is recorded certifies nothing.
    /// <para>
    /// While a failed swap leaves the store closed, an admitted read that needs the native store first tries the
    /// store's reopen again (<see cref="ReopenAfterFailedRollback"/>), before the rebuild, unless a read for a request
    /// or the serving worker failed its try less than <see cref="RollbackRetryInterval"/> before, when it throws that
    /// try's failure: while the reopen still fails, the read throws its error and runs no rebuild. The reopen itself
    /// can still write before a later step of it fails: the recovery of a restore's journal
    /// (<see cref="RecoverAndOpen"/>), the recovery of an unrecorded adoption, and the rewind to a genesis store found
    /// in the store directory, with its history-tracking stamp: a read that fails within the rewind writes none of it,
    /// and so does a write that fails on the production database, whose batch applies only when it is disposed; a batch
    /// that writes each change at once can keep part of it (<see cref="WriteGathered"/>).
    /// Once it reopens the store, the read is admitted again over the
    /// recorded head the reopen's recovery left, which can differ (a genesis store found in the store directory takes it
    /// back to genesis). A read answered from the arkiv database alone does not try the reopen, and runs the rebuild
    /// while the store is closed. A read the store is healthy for is admitted once.
    /// </para>
    /// </remarks>
    /// <param name="read">The read, given the recorded managed height.</param>
    /// <param name="needsStore">
    /// Whether the read uses the native store, unless it reads <paramref name="historicalBlock"/> below the recorded
    /// managed height; false for a read that never does.
    /// </param>
    /// <param name="historicalBlock">
    /// The block a read answers from the arkiv database's entity history alone when it is below the recorded managed
    /// height (a past entity); null for a read that has none.
    /// </param>
    internal (bool Available, ulong Committed, T Result) TryReadAtCanonical<T>(Func<ulong, T> read, bool needsStore = false, ulong? historicalBlock = null)
    {
        lock (_lock)
        {
            (ulong committedNumber, Hash256 committedHash) = Head;
            if (!IsCanonicalView(committedNumber, committedHash)) return (false, committedNumber, default!);
            if (_failedRollback is not null && needsStore && (historicalBlock is not { } past || past >= committedNumber))
            {
                ReopenAfterFailedRollback(paced: true);
                (committedNumber, committedHash) = Head;
                if (!IsCanonicalView(committedNumber, committedHash)) return (false, committedNumber, default!);
            }
            CheckUnstampedEntityHistory();
            return (true, committedNumber, read(committedNumber));
        }
    }

    /// <summary>
    /// Whether the managed head is the canonical tip, or the parent of a canonical tip that is held over it, with no
    /// adoption pending. The caller holds the execution lock.
    /// </summary>
    private bool IsCanonicalView(ulong committedNumber, Hash256 committedHash) => IsCanonicalView(_blockTree.Value.Head, committedNumber, committedHash);

    /// <summary>
    /// <see cref="IsCanonicalView(ulong, Hash256)"/> against <paramref name="canonical"/>, the canonical tip the caller read.
    /// </summary>
    private bool IsCanonicalView(Block? canonical, ulong committedNumber, Hash256 committedHash)
    {
        bool matchesCanonical = canonical?.Hash is { } canonicalHash &&
            ((canonical.Number == committedNumber && canonicalHash == committedHash) || IsHeldChild(canonical, committedNumber, committedHash));
        return matchesCanonical && !AdoptionUnrecorded();
    }

    /// <summary>
    /// Whether the native store may hold a block whose adoption the arkiv database has not recorded yet: native adoption
    /// can precede managed publication, and the marker is written before the native change, so it can also be there
    /// while the store still holds the managed head. Until recovery resolves the marker (it records the adoption the
    /// store took, or withdraws the intent the store never took) it blocks the registered <c>arkiv_*</c> state reads
    /// (<see cref="TryReadAtCanonical{T}"/>, after their parameters are checked), every <see cref="Rpc"/> call, and
    /// making a new served copy. Copies made earlier can still be served, and <c>arkiv_getBlockTiming</c> reads the
    /// canonical header. <see cref="Call"/> refuses on its own native head check. <see cref="Account"/> is not guarded:
    /// it names no block, and reads the native store under the execution lock. The caller holds the execution lock.
    /// </summary>
    private bool AdoptionUnrecorded() => _db.Get(PendingKey) is not null;

    private bool IsHeldChild(Block canonical, ulong committedNumber, Hash256 committedHash) =>
        _config.HoldHeadBlock && canonical.Number > committedNumber && canonical.Number - committedNumber == 1 && canonical.ParentHash == committedHash;

    /// <summary>An <c>arkiv_*</c> method answered natively at the store's head; the JSON holds <c>result</c> or <c>error</c>.</summary>
    /// <remarks>
    /// Reads and calls take the execution lock: a commit invalidates every view over the head it replaces, so a read
    /// racing one fails with <c>HandleInvalid</c> (and a call's speculative branch with it). A call at the exact
    /// canonical child held over the head carries that child's hash and still reads the preserved committed state.
    /// While an adoption is unrecorded the store may hold a block the managed head does not name, so every method is
    /// refused with <c>-32006</c> until recovery resolves the marker, recording the adoption or withdrawing the intent.
    /// For valid parameters of the registered state methods the error names the same requested and latest blocks as
    /// their refusal: the block the parameters ask for (the managed head when no supported block can be read from them)
    /// and the managed head as latest. Unlike the registered methods, it does not first reject invalid parameters, and
    /// it refuses <c>arkiv_getBlockTiming</c> too.
    /// </remarks>
    public JsonElement Rpc(string method, string parametersJson)
    {
        byte[] response;
        lock (_lock)
        {
            ReopenAfterFailedRollback(paced: true);
            ulong committed = Head.Number;
            if (AdoptionUnrecorded())
            {
                // Reported as the registered method reports it: the block the parameters ask for, the head when none.
                ulong requested = ArkivRpcModule.RequestedBlock(method, parametersJson) ?? committed;
                string message = $"block {requested} is unavailable: state for this block is not retained";
                return JsonSerializer.SerializeToElement(new { error = new { code = -32006, message, data = new { requested, latest = committed, message } } });
            }
            response = ArkivNative.Rpc(_handle, NativeCommit(_handle), method, parametersJson, committed);
        }
        return JsonDocument.Parse(response).RootElement.Clone();
    }

    /// <summary>A non-committing call at the native store's current head or its live held child.</summary>
    public JsonElement Call(BlockHeader header, object request)
    {
        Hash256? heldBlockHash;
        lock (_lock) heldBlockHash = ValidateCallHead(header);
        byte[] payload = SerializeCallRequest(request, heldBlockHash);

        byte[] response;
        lock (_lock)
        {
            ReopenAfterFailedRollback(paced: true);
            if (!Equals(heldBlockHash, ValidateCallHead(header)))
            {
                throw CallHeadError(header, Head.Number, Head.Hash);
            }
            Hash256 expectedNativeHead = Head.Hash;
            byte[] nativeHead = ArkivNative.Head(_handle);
            if (nativeHead.Length < sizeof(ulong) + Hash256.Size ||
                !nativeHead.AsSpan(sizeof(ulong), Hash256.Size).SequenceEqual(expectedNativeHead.Bytes))
            {
                throw NativeHeadError(expectedNativeHead);
            }
            if (heldBlockHash is not null) HoldAgain(heldBlockHash);
            response = ArkivNative.Call(_handle, NativeCommit(_handle), payload);
        }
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
    /// Holds the canonical child over the store's head again when the store no longer does: native holds live in
    /// memory, so after the store was opened again (a restart, a restore) the first call at that child executes it once
    /// more over its parent, in hold mode, whatever result is cached for it, and checks its hash, parent and root (the
    /// execution refuses another root). The caller holds the execution lock and has checked that the block is the
    /// canonical tip right over the recorded head, and that the store's head is its parent.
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

    /// <summary>An account at the store's head, as GolemDB holds it.</summary>
    /// <remarks>
    /// It names no block, so it is not refused while an adoption is unrecorded: it then answers from the block the store
    /// holds, which can be one past <see cref="Head"/>.
    /// </remarks>
    public (bool Exists, UInt256 Balance, ulong Nonce) Account(Address address)
    {
        byte[] bytes;
        lock (_lock)
        {
            ReopenAfterFailedRollback(paced: true);
            bytes = ArkivNative.Account(_handle, NativeCommit(_handle), address.Bytes);
        }
        return (bytes[0] != 0, new UInt256(bytes.AsSpan(1, 32), isBigEndian: true), BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(33)));
    }
}
