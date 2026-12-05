// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nevm;

/// <summary>
/// A state source that reads accounts, code and storage of a remote chain at a pinned block through its JSON-RPC API,
/// so that <see cref="NevmEngine"/> runs transactions against a fork of that chain.
/// </summary>
/// <remarks>
/// <para>
/// Reads an account with <c>eth_getBalance</c>, <c>eth_getTransactionCount</c> and <c>eth_getCode</c> sent together
/// as one JSON-RPC batch, so one round trip per account, and a storage slot with <c>eth_getStorageAt</c>. Each value
/// is requested at most once and then cached. These methods are served by every node that serves state at the block,
/// whereas many public endpoints serve <c>eth_getProof</c> only near the chain head, or not at all. Without the storage
/// root that <c>eth_getProof</c> would give, the source cannot tell an account with no storage from one with some, so
/// it reports storage roots as not authoritative and the world state reads every slot it needs.
/// </para>
/// <para>
/// Writes from <see cref="NevmEngine.Transact"/> go to a local overlay that later reads see; nothing is ever sent to
/// the remote chain. No roots are computed: the state root and every storage root read as the empty tree hash.
/// </para>
/// <para>
/// The node must serve state at the pinned block. Most public endpoints keep only recent state, so pin a recent block
/// or use an archive node. A failed request throws <see cref="HttpRequestException"/>, and a malformed response
/// <see cref="InvalidDataException"/>, out of <see cref="NevmEngine.Call"/> or <see cref="NevmEngine.Transact"/>.
/// </para>
/// <para>
/// Requests are synchronous, through <see cref="HttpClient.Send(HttpRequestMessage)"/>, so the client's handler must
/// support synchronous sends, as the default handler does. Not thread-safe; use it from the thread that runs the
/// engine over it.
/// </para>
/// </remarks>
public sealed class RpcForkDb : IWorldStateScopeProvider
{
    private const string AccountMethods = "eth_getBalance, eth_getTransactionCount and eth_getCode";

    private readonly HttpClient _httpClient;
    private readonly byte[] _blockParameter;
    private readonly ArrayBufferWriter<byte> _request = new(512);
    private readonly Dictionary<AddressAsKey, Account?> _accounts = [];
    private readonly Dictionary<AddressAsKey, Slots> _storage = [];
    private readonly Dictionary<ValueHash256, byte[]> _code = [];
    private readonly Scope _scope;
    private long _requestId;

    /// <summary>Creates a source over the state after block <paramref name="blockNumber"/>.</summary>
    /// <param name="httpClient">The client to send requests with; its <see cref="HttpClient.BaseAddress"/> is the JSON-RPC endpoint.</param>
    /// <param name="blockNumber">The block whose post-state is read; to replay a block's transactions, its parent.</param>
    /// <exception cref="ArgumentException"><paramref name="httpClient"/> has no <see cref="HttpClient.BaseAddress"/>.</exception>
    public RpcForkDb(HttpClient httpClient, ulong blockNumber)
        : this(httpClient, Encoding.UTF8.GetBytes($"\"0x{blockNumber:x}\""))
    {
    }

    /// <summary>Creates a source over the state after the block with hash <paramref name="blockHash"/>.</summary>
    /// <remarks>Requests name the block by hash as EIP-1898 specifies, so a reorg cannot move the state under the source.</remarks>
    /// <param name="httpClient">The client to send requests with; its <see cref="HttpClient.BaseAddress"/> is the JSON-RPC endpoint.</param>
    /// <param name="blockHash">The block whose post-state is read; to replay a block's transactions, its parent.</param>
    /// <exception cref="ArgumentException"><paramref name="httpClient"/> has no <see cref="HttpClient.BaseAddress"/>.</exception>
    public RpcForkDb(HttpClient httpClient, Hash256 blockHash)
        : this(httpClient, Encoding.UTF8.GetBytes($"{{\"blockHash\":\"{blockHash}\"}}"))
    {
    }

    private RpcForkDb(HttpClient httpClient, byte[] blockParameter)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (httpClient.BaseAddress is null)
            throw new ArgumentException($"Set the JSON-RPC endpoint as the {nameof(HttpClient.BaseAddress)} of the client.", nameof(httpClient));

        _httpClient = httpClient;
        _blockParameter = blockParameter;
        _scope = new Scope(this);
    }

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.HasRoot(BlockHeader? baseBlock) => true;

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.HasStateForTargetBlock(BlockHeader targetBlock) => true;

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = _scope;
        return true;
    }

    /// <inheritdoc/>
    bool IWorldStateScopeProvider.TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        scope = _scope;
        return true;
    }

    private Account? GetAccount(Address address)
    {
        if (!_accounts.TryGetValue(address, out Account? account))
            _accounts[address] = account = ReadAccount(address);

        return account;
    }

    private UInt256 GetStorage(Address address, in UInt256 index)
    {
        if (!_storage.TryGetValue(address, out Slots? slots))
            _storage[address] = slots = new Slots();
        else if (slots.Values.TryGetValue(index, out UInt256 value))
            return value;

        if (slots.Cleared)
            return UInt256.Zero;

        UInt256 remote = ReadStorage(address, index);
        slots.Values[index] = remote;
        return remote;
    }

    private Slots GetOrCreateSlots(Address address)
    {
        if (!_storage.TryGetValue(address, out Slots? slots))
            _storage[address] = slots = new Slots();

        return slots;
    }

    private Account? ReadAccount(Address address)
    {
        long firstId = _requestId + 1;
        using (Utf8JsonWriter writer = StartRequest())
        {
            writer.WriteStartArray();
            WriteCall(writer, "eth_getBalance", address);
            WriteCall(writer, "eth_getTransactionCount", address);
            WriteCall(writer, "eth_getCode", address);
            writer.WriteEndArray();
        }

        RpcResponse[] responses = Send(AccountMethods, RpcJsonContext.Default.RpcResponseArray);
        UInt256 balance = ParseUInt256(Result(responses, firstId, "eth_getBalance"), "balance");
        ulong nonce = ParseULong(Result(responses, firstId + 1, "eth_getTransactionCount"), "nonce");
        byte[] code = ParseBytes(Result(responses, firstId + 2, "eth_getCode"), "code");

        if (code.Length == 0)
        {
            // The methods cannot tell a missing account from an empty one; under EIP-161 an empty account does not exist.
            return nonce == 0 && balance.IsZero ? null : new Account(nonce, balance);
        }

        ValueHash256 codeHash = ValueKeccak.Compute(code);
        _code.TryAdd(codeHash, code);
        return new Account(nonce, balance, Keccak.EmptyTreeHash, new Hash256(codeHash));
    }

    private UInt256 ReadStorage(Address address, in UInt256 index)
    {
        Span<byte> key = stackalloc byte[32];
        index.ToBigEndian(key);
        using (Utf8JsonWriter writer = StartRequest())
            WriteCall(writer, "eth_getStorageAt", address, key);

        RpcResponse response = Send("eth_getStorageAt", RpcJsonContext.Default.RpcResponse);
        return ParseUInt256(Result(response, "eth_getStorageAt"), "storage value");
    }

    private Utf8JsonWriter StartRequest()
    {
        _request.ResetWrittenCount();
        return new Utf8JsonWriter(_request);
    }

    /// <summary>Writes a call whose parameters are <paramref name="address"/>, then <paramref name="slot"/> if not empty, then the pinned block.</summary>
    private void WriteCall(Utf8JsonWriter writer, string method, Address address, ReadOnlySpan<byte> slot = default)
    {
        writer.WriteStartObject();
        writer.WriteString("jsonrpc"u8, "2.0"u8);
        writer.WriteNumber("id"u8, ++_requestId);
        writer.WriteString("method"u8, method);
        writer.WriteStartArray("params"u8);
        WriteHex(writer, address.Bytes);
        if (!slot.IsEmpty)
            WriteHex(writer, slot);
        writer.WriteRawValue(_blockParameter, skipInputValidation: true);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private T Send<T>(string methods, JsonTypeInfo<T> typeInfo) where T : class
    {
        using ReadOnlyMemoryContent content = new(_request.WrittenMemory);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using HttpRequestMessage request = new(HttpMethod.Post, (Uri?)null) { Content = content };
        using HttpResponseMessage response = _httpClient.Send(request);

        // Some endpoints answer a JSON-RPC error with an HTTP error status; the error body says more than the status.
        if (!response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != "application/json")
            response.EnsureSuccessStatusCode();

        using MemoryStream body = new();
        using (Stream stream = response.Content.ReadAsStream())
            stream.CopyTo(body);

        ReadOnlySpan<byte> json = body.GetBuffer().AsSpan(0, (int)body.Length).TrimStart(" \t\r\n"u8);
        try
        {
            // An endpoint that rejects a batch, or fails it as a whole, answers with one response instead of an array.
            if (typeInfo.Kind == JsonTypeInfoKind.Enumerable && json is [(byte)'{', ..])
            {
                RpcResponse single = JsonSerializer.Deserialize(json, RpcJsonContext.Default.RpcResponse)!;
                throw Failure(methods, single.Error);
            }

            return JsonSerializer.Deserialize(json, typeInfo) ?? throw new InvalidDataException($"{methods} returned null.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{methods} returned a malformed response.", e);
        }
    }

    private static string Result(RpcResponse[] responses, long id, string method)
    {
        foreach (RpcResponse response in responses)
        {
            if (response.Id == id)
                return Result(response, method);
        }

        throw new InvalidDataException($"The batch response has no response to {method}.");
    }

    private static string Result(RpcResponse response, string method) =>
        response.Error is not null ? throw Failure(method, response.Error)
            : response.Result ?? throw new InvalidDataException($"{method} returned no result.");

    private static HttpRequestException Failure(string method, RpcError? error) =>
        new(error is null ? $"{method} failed." : $"{method} failed with JSON-RPC error {error.Code}: {error.Message}");

    private static void WriteHex(Utf8JsonWriter writer, ReadOnlySpan<byte> bytes)
    {
        Span<char> chars = stackalloc char[2 + 2 * 32];
        chars[0] = '0';
        chars[1] = 'x';
        Convert.TryToHexStringLower(bytes, chars[2..], out int written);
        writer.WriteStringValue(chars[..(2 + written)]);
    }

    private static string Hex(string hex, string field) =>
        hex.StartsWith("0x", StringComparison.Ordinal)
            ? hex
            : throw new InvalidDataException($"The {field} in the response is not a 0x-prefixed hex string.");

    private static ulong ParseULong(string hex, string field) =>
        ulong.TryParse(Hex(hex, field).AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value)
            ? value
            : throw new InvalidDataException($"The {field} in the response is not a 64-bit quantity.");

    private static UInt256 ParseUInt256(string hex, string field) =>
        Hex(hex, field).Length - 2 <= 2 * 32
            ? new UInt256(ParseBytes(hex, field), isBigEndian: true)
            : throw new InvalidDataException($"The {field} in the response is longer than 32 bytes.");

    private static byte[] ParseBytes(string hex, string field)
    {
        try
        {
            return Bytes.FromHexString(Hex(hex, field));
        }
        catch (FormatException e)
        {
            throw new InvalidDataException($"The {field} in the response is not valid hex.", e);
        }
    }

    /// <summary>The storage of one account: remote reads and local writes.</summary>
    private sealed class Slots
    {
        /// <summary>Cached remote values and local writes; a zero written locally is kept, since it hides the remote value.</summary>
        public Dictionary<UInt256, UInt256> Values { get; } = [];

        /// <summary>Whether the storage was cleared locally, so a slot missing from <see cref="Values"/> is zero rather than remote.</summary>
        public bool Cleared { get; private set; }

        public void Clear()
        {
            Values.Clear();
            Cleared = true;
        }
    }

    private sealed class Scope(RpcForkDb db) : IWorldStateScopeProvider.IScope, IWorldStateScopeProvider.ICodeDb
    {
        public Hash256 RootHash => Keccak.EmptyTreeHash;
        public bool StorageRootsAreAuthoritative => false;
        public void UpdateRootHash() { }
        public Account? Get(Address address) => db.GetAccount(address);
        public void HintGet(Address address, Account? account) { }
        public IWorldStateScopeProvider.ICodeDb CodeDb => this;
        public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address) => new StorageTree(db, address);
        public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) => new WriteBatch(db);
        public void Commit(ulong blockNumber) { }
        public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null) => Task.CompletedTask;
        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }

        /// <remarks>Every account read caches its code, so a hash that is not cached belongs to no account read.</remarks>
        public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) =>
            db._code.TryGetValue(codeHash, out byte[]? code) ? code
                : codeHash == Keccak.OfAnEmptyString.ValueHash256 ? Array.Empty<byte>()
                : default;

        public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => new CodeSetter(db);
        public bool ContainsCode(in ValueHash256 codeHash) => db._code.ContainsKey(codeHash);
    }

    private sealed class StorageTree(RpcForkDb db, Address address) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => Keccak.EmptyTreeHash;
        public void Get(in UInt256 index, out UInt256 value) => value = db.GetStorage(address, index);
        public void HintSet(in UInt256 index) { }
    }

    private sealed class WriteBatch(RpcForkDb db) : IWorldStateScopeProvider.IWorldStateWriteBatch
    {
        public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated { add { } remove { } }

        public void Set(Address key, Account? account)
        {
            db._accounts[key] = account;
            if (account is null)
                db.GetOrCreateSlots(key).Clear();
        }

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) =>
            new StorageWriteBatch(db.GetOrCreateSlots(key));

        public void Dispose() { }
    }

    private sealed class StorageWriteBatch(Slots slots) : IWorldStateScopeProvider.IStorageWriteBatch
    {
        public void Set(in UInt256 index, in UInt256 value) => slots.Values[index] = value;
        public void Clear() => slots.Clear();
        public void Dispose() { }
    }

    private sealed class CodeSetter(RpcForkDb db) : IWorldStateScopeProvider.ICodeSetter
    {
        public void Set(in ValueHash256 codeHash, ReadOnlySpan<byte> code) => db._code[codeHash] = code.ToArray();
        public void Dispose() { }
    }
}
