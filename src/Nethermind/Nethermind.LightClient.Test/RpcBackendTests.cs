// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Data;
using Nethermind.LightClient.Eez;
using Nethermind.LightClient.Rpc;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.Synchronization;
using NSubstitute;
using RpcTransport = Nethermind.JsonRpc.Modules.RpcEndpoint;
using static Nethermind.LightClient.Test.ExecutionProofFixtures;

namespace Nethermind.LightClient.Test;

[TestFixture]
public class RpcBackendTests
{
    private static readonly Address AccountAddress = new("0x1234567890123456789012345678901234567890");
    private static readonly Hash256 BlockHash = Keccak.Compute("verified block");
    private static readonly string[] EvmMethods = ["eth_call", "eth_estimateGas", "eth_createAccessList", "debug_traceCall", "eth_simulateV1"];

    [Test]
    public async Task Header_rpc_reuses_the_verified_header_without_fetching_a_body([Values] bool byHash)
    {
        using Provider provider = new(new Account(7, 123));
        string method = byHash ? "eth_getHeaderByHash" : "eth_getHeaderByNumber";
        string selector = byHash ? BlockHash.ToString() : "finalized";
        JsonElement header = (JsonElement)await provider.Rpc.InvokeAsync(method, Parameters(selector), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(header.GetProperty("hash").GetString(), Is.EqualTo(BlockHash.ToString()));
            Assert.That(header.GetProperty("stateRoot").GetString(), Is.EqualTo(provider.Head.StateRoot.ToString()));
            Assert.That(header.TryGetProperty("transactions", out _), Is.False);
            Assert.That(provider.BlockFetches, Is.Zero);
        }
    }

    [TestCase("eth_getHeaderByNumber")]
    [TestCase("eth_getBlockAccessList")]
    public async Task Header_and_access_list_queries_for_pending_return_null(string method)
    {
        using Provider provider = new(new Account(7, 123));
        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync(method, Parameters("pending"), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task Access_list_rpc_uses_the_header_commitment_and_rejects_pre_fork_blocks([Values] bool committed)
    {
        using Provider provider = new(new Account(7, 123));
        ReadOnlyBlockAccessList list = new([new(AccountAddress, [new(1, [new(1, 42)])], [], [], [], [])], 2);
        provider.EncodedAccessList = BlockAccessListDecoder.EncodeToBytes(list);
        provider.Header.BlockAccessListHash = committed ? Keccak.Compute(provider.EncodedAccessList) : null;
        if (!committed)
        {
            Assert.That(async () => await provider.Rpc.InvokeAsync("eth_getBlockAccessList", Parameters("finalized"), CancellationToken.None),
                Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32001));
            return;
        }
        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockAccessList", Parameters("finalized"), CancellationToken.None);
        JsonElement account = result[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.GetProperty("address").GetString(), Is.EqualTo(AccountAddress.ToString()));
            Assert.That(account.GetProperty("storageChanges")[0].GetProperty("changes")[0].GetProperty("value").GetString(),
                Is.EqualTo("0x" + new string('0', 62) + "2a"));
            Assert.That(provider.BlockFetches, Is.Zero);
        }
    }

    [Test]
    public async Task Balance_nonce_code_and_account_presence_use_one_authenticated_state([Values] bool exists)
    {
        byte[] code = [0x5b, 0x00];
        using Provider provider = new(new Account(7, 123, Keccak.EmptyTreeHash, Keccak.Compute(code)),
            code: exists ? code : []);
        string address = (exists ? AccountAddress : Address.Zero).ToString();
        JsonElement account = (JsonElement)await provider.Rpc.InvokeAsync("eth_getAccount", Parameters(address), CancellationToken.None);
        JsonElement info = (JsonElement)await provider.Rpc.InvokeAsync("eth_getAccountInfo", Parameters(address), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.ValueKind, Is.EqualTo(exists ? JsonValueKind.Object : JsonValueKind.Null));
            Assert.That(info.GetProperty("balance").GetString(), Is.EqualTo(exists ? "0x7b" : "0x0"));
            Assert.That(info.GetProperty("nonce").GetString(), Is.EqualTo(exists ? "0x7" : "0x0"));
            Assert.That(info.GetProperty("code").GetString(), Is.EqualTo(exists ? "0x5b00" : "0x"));
            Assert.That(provider.LastQueriedHead, Is.EqualTo(provider.LatestHead));
        }
    }

    [Test]
    public async Task Raw_transaction_rpc_returns_the_typed_envelope_for_each_lookup(
        [Values("eth_getRawTransactionByHash", "eth_getRawTransactionByBlockHashAndIndex", "eth_getRawTransactionByBlockNumberAndIndex")] string method)
    {
        using Provider provider = new(new Account(7, 123));
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction tx = new() { Type = TxType.EIP1559, ChainId = 1, GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, tx);
        tx.Hash = tx.CalculateHash();
        provider.Transactions = [tx];
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        JsonElement parameters = method switch
        {
            "eth_getRawTransactionByHash" => Parameters(tx.Hash.ToString()),
            "eth_getRawTransactionByBlockHashAndIndex" => Parameters(BlockHash.ToString(), "0x0"),
            _ => Parameters("finalized", "0x0"),
        };

        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None);
        string expected = "0x" + Convert.ToHexStringLower(TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetString(), Is.EqualTo(expected));
            Assert.That(result.GetString(), Does.StartWith("0x02"));
            Assert.That(provider.ReceiptFetches, Is.Zero);
        }
    }

    [Test]
    public async Task Capabilities_report_the_authenticated_head_and_omit_unknown_retention()
    {
        using Provider provider = new(new Account(7, 123), headNumber: 1000);
        provider.LatestHead = new(103, 1034, Keccak.Compute("latest capability head"), provider.Head.StateRoot);
        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync("eth_capabilities", Parameters(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("head").GetProperty("hash").GetString(), Is.EqualTo(provider.LatestHead.BlockHash.ToString()));
            foreach (string resource in new[] { "state", "stateproofs", "blocks", "tx", "receipts", "logs" })
            {
                JsonElement availability = result.GetProperty(resource);
                Assert.That(availability.GetProperty("disabled").GetBoolean(), Is.False, resource);
                Assert.That(availability.TryGetProperty("oldestBlock", out _), Is.False, resource);
                Assert.That(availability.TryGetProperty("deleteStrategy", out _), Is.False, resource);
            }
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task Batch_storage_preserves_slot_order_and_pins_every_read_to_one_root()
    {
        UInt256 key = 1;
        byte[] storageLeaf = Leaf(Keccak.Compute(key.ToBigEndian()), Rlp.Encode((UInt256)42));
        using Provider provider = new(new Account(7, 123, Keccak.Compute(storageLeaf), Keccak.OfAnEmptyString), storageLeaf);
        Dictionary<string, string[]> request = new()
        {
            [AccountAddress.ToString()] = ["0x2", "0x1", "0x01"],
            [Address.Zero.ToString()] = ["0x1"],
        };

        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync("eth_getStorageValues", Parameters(request, "finalized"), CancellationToken.None);
        string zero = "0x" + new string('0', 64);
        string value = "0x" + new string('0', 62) + "2a";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty(AccountAddress.ToString()).EnumerateArray().Select(slot => slot.GetString()), Is.EqualTo(new[] { zero, value, value }));
            Assert.That(result.GetProperty(Address.Zero.ToString())[0].GetString(), Is.EqualTo(zero));
            Assert.That(provider.Requests.Count(request => request.Kind == "account"), Is.EqualTo(2));
            Assert.That(provider.Requests.Select(request => request.BlockHash), Is.All.EqualTo(provider.Head.BlockHash));
        }
    }

    [TestCase("{}")]
    [TestCase("{\"0x1234567890123456789012345678901234567890\": []}")]
    [TestCase("{\"1234567890123456789012345678901234567890\": [\"0x1\"]}")]
    [TestCase("{\"0x1234567890123456789012345678901234567890\": [\"0xgg\"]}")]
    [TestCase("{\"0x1234567890123456789012345678901234567890\": \"0x1\"}")]
    public void Invalid_batch_storage_fails_before_requesting_peer_data(string requests)
    {
        using Provider provider = new(new Account(7, 123));
        using JsonDocument json = JsonDocument.Parse($"[{requests},\"finalized\"]");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await provider.Rpc.InvokeAsync("eth_getStorageValues", json.RootElement, CancellationToken.None),
                Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32602));
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [TestCase(12_964_998UL, null)]
    [TestCase(12_964_999UL, "0x3b9aca00")]
    public async Task Base_fee_reflects_the_next_block_at_the_london_boundary(ulong number, string? expected)
    {
        using Provider provider = new(new Account(7, 123), headNumber: number);
        object? result = await provider.Rpc.InvokeAsync("eth_baseFee", Parameters(), CancellationToken.None);
        if (expected is null)
            Assert.That(((JsonElement)result!).ValueKind, Is.EqualTo(JsonValueKind.Null));
        else
            Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public async Task Fork_config_is_tied_to_the_authenticated_header()
    {
        using Provider provider = new(new Account(7, 123), headNumber: 12_965_000);
        provider.Header.Timestamp = 1_628_166_822;
        ISyncServer syncServer = Substitute.For<ISyncServer>();
        BlockHeader genesis = Provider.CreateHeader(0, KnownHashes.MainnetGenesis, provider.Head.StateRoot);
        syncServer.Genesis.Returns(genesis);
        ForkInfo forkInfo = new(MainnetSpecProvider.Instance, syncServer);
        using RpcBackend rpc = provider.CreateRpc(forkInfo: forkInfo);

        JsonElement result = (JsonElement)await rpc.InvokeAsync("eth_config", Parameters(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("current").GetProperty("activationBlock").GetUInt64(), Is.EqualTo(provider.Header.Number));
            Assert.That(result.GetProperty("current").GetProperty("forkId").GetString(), Is.EqualTo("0xb715077d"));
            Assert.That(result.GetProperty("next").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(provider.Requests, Is.EqualTo(new[] { ("header", provider.Head.BlockHash) }));
        }
    }

    [Test]
    public async Task Optional_state_block_parameter_defaults_to_latest(
        [Values("eth_getBalance", "eth_getTransactionCount", "eth_getCode", "eth_getStorageAt", "eth_getProof")] string method)
    {
        using Provider provider = new(new Account(7, 123));
        JsonElement parameters = method switch
        {
            "eth_getStorageAt" => Parameters(AccountAddress.ToString(), "0x0"),
            "eth_getProof" => Parameters(AccountAddress.ToString(), Array.Empty<string>()),
            _ => Parameters(AccountAddress.ToString()),
        };

        object result = await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(provider.LastQueriedHead, Is.EqualTo(provider.LatestHead));
        }
    }

    [Test]
    public async Task Freshness_waits_do_not_hold_execution_data_admission([Values("eth_gasPrice", "eth_getProof")] string method)
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = 111 };
        TaskCompletionSource<VerifiedHead> recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using RpcBackend rpc = provider.CreateRpc(waitForLatestHead: token => recovered.Task.WaitAsync(token));
        using CancellationTokenSource stop = new();
        Task<object>[] waiting = Enumerable.Range(0, 4)
            .Select(_ => rpc.InvokeAsync(method, method == "eth_getProof" ? Parameters(AccountAddress.ToString(), Array.Empty<string>()) : Parameters(), stop.Token)).ToArray();
        try
        {
            foreach (string selector in new[] { "finalized", "0xa" })
            {
                JsonElement block = (JsonElement)await rpc.InvokeAsync("eth_getBlockByNumber", Parameters(selector, false), CancellationToken.None);
                Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(BlockHash.ToString()));
            }
            Assert.That(waiting, Has.All.Property(nameof(Task.IsCompleted)).False);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThatAsync(async () => await Task.WhenAll(waiting), Throws.InstanceOf<OperationCanceledException>());
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Queued_historical_proofs_leave_capacity_for_current_block_requests([Values] bool byHash, CancellationToken token)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Provider provider = new(new Account(7, 123), headNumber: 300) { HistoricalGate = release };
        provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("queued proof block"), provider.Head.StateRoot);
        object selector = byHash ? new { blockHash = provider.HistoricalHeader.Hash!.ToString(), requireCanonical = true } : "0x12b";
        Task<object>[] balances = Enumerable.Range(0, 2).Select(_ => provider.Rpc.InvokeAsync("eth_getBalance",
            Parameters(AccountAddress.ToString(), selector), token)).ToArray();
        Task<object>[] proofs = Enumerable.Range(0, 4).Select(_ => provider.Rpc.InvokeAsync("eth_getProof",
            Parameters(AccountAddress.ToString(), Array.Empty<string>(), selector), token)).ToArray();
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.HistoricalReads, Is.EqualTo(2));
                Assert.That(proofs, Has.All.Property(nameof(Task.IsCompleted)).False);
            }
            JsonElement block = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockByNumber",
                Parameters("finalized", false), token);
            Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(provider.Head.BlockHash.ToString()));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(balances.Concat(proofs));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Cancelled_queued_proofs_do_not_release_an_unacquired_slot([Values] bool byHash, CancellationToken token)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Provider provider = new(new Account(7, 123), headNumber: 300) { HistoricalHeaderGate = release };
        provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("held proof block"), provider.Head.StateRoot);
        object selector = byHash ? new { blockHash = provider.HistoricalHeader.Hash!.ToString(), requireCanonical = true } : "0x12b";
        JsonElement parameters = Parameters(AccountAddress.ToString(), Array.Empty<string>(), selector);
        Task<object>[] active = [provider.Rpc.InvokeAsync("eth_getProof", parameters, token),
            provider.Rpc.InvokeAsync("eth_getProof", parameters, token)];
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<object> queued = provider.Rpc.InvokeAsync("eth_getProof", parameters, caller.Token);
        Task<object>? replacement = null;
        try
        {
            Assert.That(queued.IsCompleted, Is.False);
            await caller.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            replacement = provider.Rpc.InvokeAsync("eth_getProof",
                Parameters(AccountAddress.ToString(), Array.Empty<string>(), "finalized"), token);
            Assert.That(replacement.IsCompleted, Is.False);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active);
            if (replacement is not null) Assert.That(await replacement, Is.InstanceOf<JsonElement>());
        }
    }

    [Test]
    public async Task Exhausted_data_admission_rejects_before_header_work(
        [Values("eth_getBlockByNumber", "eth_feeHistory", "eth_getProof")] string method)
    {
        using Provider provider = new(new Account(7, 123));
        provider.HistoricalHeader = Provider.CreateHeader(9, Keccak.Compute("historical admission block"), provider.Head.StateRoot);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.BlockGate = release;
        Task<object>[] requests = Enumerable.Range(0, 4).Select(_ => provider.Rpc.InvokeAsync("eth_getBlockByNumber",
            Parameters("finalized", false), CancellationToken.None)).ToArray();
        try
        {
            Assert.That(provider.BlockFetches, Is.EqualTo(4));
            int before = provider.Requests.Count + provider.HeaderByHashFetches + provider.CanonicalHeaderFetches;
            JsonElement parameters = method switch
            {
                "eth_feeHistory" => Parameters("0x1", "latest", Array.Empty<int>()),
                "eth_getProof" => Parameters(AccountAddress.ToString(), Array.Empty<string>(), "0x9"),
                _ => Parameters("latest", false),
            };

            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
                await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(error!.Code, Is.EqualTo(-32005));
                Assert.That(provider.Requests.Count + provider.HeaderByHashFetches + provider.CanonicalHeaderFetches, Is.EqualTo(before));
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(requests);
        }
    }

    [Test]
    public async Task Malformed_selectors_are_rejected_before_admission_or_freshness_waits(
        [Values("eth_getBlockByNumber", "eth_getBlockByHash", "eth_getBlockReceipts", "logs-from", "logs-to", "eth_feeHistory", "eth_getProof")] string method,
        [Values] bool saturated)
    {
        using Provider provider = new(new Account(7, 123));
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.BlockGate = release;
        Task<object>[] active = saturated ? Enumerable.Range(0, 4).Select(_ => provider.Rpc.InvokeAsync("eth_getBlockByNumber",
            Parameters("finalized", false), CancellationToken.None)).ToArray() : [];
        using RpcBackend rpc = provider.CreateRpc(waitForLatestHead: _ => throw new AssertionException("Malformed selector must not wait for a head."));
        provider.CurrentSlot = 111;
        int before = provider.Requests.Count + provider.HeaderByHashFetches + provider.CanonicalHeaderFetches;
        JsonElement parameters = method switch
        {
            "logs-from" => Parameters(new { fromBlock = "invalid", toBlock = "latest" }),
            "logs-to" => Parameters(new { fromBlock = "latest", toBlock = "invalid" }),
            "eth_feeHistory" => Parameters("0x1", "invalid", Array.Empty<int>()),
            "eth_getProof" => Parameters(AccountAddress.ToString(), Array.Empty<string>(), new { blockNumber = "invalid" }),
            "eth_getBlockReceipts" => Parameters(new { blockHash = "0xbroken", requireCanonical = true }),
            _ => Parameters("invalid", false),
        };
        try
        {
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync(
                method.StartsWith("logs-", StringComparison.Ordinal) ? "eth_getLogs" : method, parameters, CancellationToken.None));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error!.Code, Is.EqualTo(-32602));
                Assert.That(provider.Requests.Count + provider.HeaderByHashFetches + provider.CanonicalHeaderFetches, Is.EqualTo(before));
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active);
        }
    }

    [Test]
    public async Task An_explicit_wide_block_number_keeps_its_numeric_meaning(
        [Values("eth_getBalance", "eth_getBlockReceipts")] string method)
    {
        using Provider provider = new(new Account(7, 123));
        object selector = new { blockNumber = "0x" + new string('f', 64) };
        JsonElement parameters = method == "eth_getBalance" ? Parameters(AccountAddress.ToString(), selector) : Parameters(selector);

        if (method == "eth_getBalance")
        {
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
                await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None));
            Assert.That(error!.Code, Is.EqualTo(-32001));
        }
        else
        {
            JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None);
            Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.Null));
        }
        Assert.That(provider.HeaderByHashFetches, Is.Zero);
    }

    [Test]
    public async Task Authenticated_blocks_that_peers_withhold_are_unavailable_instead_of_missing(
        [Values("latest", "finalized", "number", "hash", "receipts-object")] string selector)
    {
        using Provider provider = new(new Account(7, 123)) { AuthenticatedHeaderUnavailable = true };
        string method = selector == "receipts-object" ? "eth_getBlockReceipts" : "eth_getBlockByNumber";
        object block = selector switch
        {
            "number" => "0xa",
            "hash" => BlockHash.ToString(),
            "receipts-object" => new { blockHash = BlockHash.ToString(), requireCanonical = true },
            _ => selector,
        };
        if (selector == "hash") method = "eth_getBlockByHash";
        JsonElement parameters = method == "eth_getBlockReceipts" ? Parameters(block) : Parameters(block, false);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None));

        Assert.That(error!.Code, Is.EqualTo(-32001));
    }

    [Test]
    public async Task Pruned_state_and_above_tip_fee_history_have_quiet_unavailability_errors(
        [Values("eth_getBalance", "eth_getStorageAt", "eth_getCode", "eth_getProof", "eth_call", "eth_estimateGas", "eth_feeHistory")] string method)
    {
        using Provider provider = new(new Account(7, 123)) { StateUnavailable = true };
        using EvmExecutor calls = new(provider, MainnetSpecProvider.Instance, LimboLogs.Instance);
        using RpcBackend rpc = provider.CreateRpc(calls);
        JsonElement parameters = method switch
        {
            "eth_getStorageAt" => Parameters(AccountAddress.ToString(), "0x0", "latest"),
            "eth_getProof" => Parameters(AccountAddress.ToString(), Array.Empty<string>(), "latest"),
            "eth_call" or "eth_estimateGas" => Parameters(new { to = AccountAddress.ToString() }, "latest"),
            "eth_feeHistory" => Parameters("0x1", "0xb", Array.Empty<int>()),
            _ => Parameters(AccountAddress.ToString(), "latest"),
        };
        JsonElement request = JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 7, method, @params = parameters });
        Microsoft.Extensions.Logging.ILogger logger = NSubstitute.Substitute.For<Microsoft.Extensions.Logging.ILogger>();

        object? raw = await RpcTestDriver.InvokeAsync(request, rpc.InvokeAsync, logger, CancellationToken.None);
        JsonElement response = JsonSerializer.SerializeToElement(raw);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32001));
            Assert.That(logger.ReceivedCalls().Any(call => call.GetMethodInfo().Name == "Log"
                && (Microsoft.Extensions.Logging.LogLevel)call.GetArguments()[0]! == Microsoft.Extensions.Logging.LogLevel.Warning), Is.False);
        }
    }

    [Test]
    public async Task Blocks_above_latest_return_null(
        [Values("eth_getBlockByNumber", "eth_getBlockTransactionCountByNumber", "eth_getTransactionByBlockNumberAndIndex", "eth_getBlockReceipts")] string method)
    {
        using Provider provider = new(new Account(7, 123));
        JsonElement parameters = method switch
        {
            "eth_getBlockByNumber" => Parameters("0xb", false),
            "eth_getTransactionByBlockNumberAndIndex" => Parameters("0xb", "0x0"),
            _ => Parameters("0xb"),
        };

        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task Block_parameters_are_validated_before_header_resolution(
        [Values("eth_getBlockByNumber", "eth_getBlockByHash", "eth_getTransactionByBlockNumberAndIndex", "eth_getTransactionByBlockHashAndIndex")] string method,
        [Values] bool missing, [Values("false", "0x", "0x00", null)] string? invalid)
    {
        using Provider provider = new(new Account(7, 123)) { HeaderUnavailable = missing };
        string selector = method.Contains("Hash", StringComparison.Ordinal) ? BlockHash.ToString() : missing ? "0xb" : "0xa";

        RpcException? exception = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync(
            method, Parameters(selector, invalid), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Code, Is.EqualTo(-32602));
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task Block_receipts_accept_an_EIP_1898_hash_object([Values] bool requireCanonical)
    {
        using Provider provider = new(new Account(7, 123));

        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockReceipts",
            Parameters(new { blockHash = BlockHash.ToString(), requireCanonical }), CancellationToken.None);

        Assert.That(result.GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task Unknown_block_hash_returns_null_for_block_data_and_not_found_for_state()
    {
        using Provider provider = new(new Account(7, 123)) { HeaderUnavailable = true };
        string hash = Keccak.Compute("unavailable block").ToString();

        JsonElement block = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockByHash", Parameters(hash, false), CancellationToken.None);
        RpcException? state = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync("eth_getBalance",
            Parameters(AccountAddress.ToString(), new { blockHash = hash }), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(state!.Code, Is.EqualTo(-32001));
        }
    }

    [Test]
    public async Task Known_orphan_hash_selectors_honor_explicit_canonicality(
        [Values("eth_getBalance", "eth_getBlockReceipts")] string method, [Values(null, false, true)] bool? requireCanonical)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 9);
        provider.HistoricalHeader = Provider.CreateHeader(10, Keccak.Compute("orphan block"), provider.Head.StateRoot);
        provider.OptimisticHeader = Provider.CreateHeader(11, Keccak.Compute("optimistic block"), provider.Head.StateRoot);
        string orphan = provider.HistoricalHeader.Hash!.ToString();
        provider.ReorgOptimisticAncestor();

        object selector = requireCanonical is null ? new { blockHash = orphan }
            : new { blockHash = orphan, requireCanonical = requireCanonical.Value };
        JsonElement parameters = method == "eth_getBalance" ? Parameters(AccountAddress.ToString(), selector) : Parameters(selector);
        if (method == "eth_getBlockReceipts" && requireCanonical != true)
        {
            JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None);
            Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.Null));
            return;
        }
        RpcException? exception = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None));

        Assert.That(exception!.Code, Is.EqualTo(requireCanonical == true ? -32000 : -32001));
    }

    [Test]
    public async Task Local_wallet_metadata_does_not_read_execution_state(
        [Values("net_version", "web3_clientVersion", "eth_accounts", "net_listening")] string method)
    {
        using Provider provider = new(new Account(7, 123));

        object result = await provider.Rpc.InvokeAsync(method, Parameters(), CancellationToken.None);

        switch (method)
        {
            case "net_version": Assert.That(result, Is.EqualTo("1")); break;
            case "web3_clientVersion": Assert.That(result, Is.EqualTo(ProductInfo.ClientId)); break;
            case "eth_accounts": Assert.That(((JsonElement)result).GetArrayLength(), Is.Zero); break;
            default: Assert.That(result, Is.EqualTo(true)); break;
        }
        Assert.That(provider.Requests, Is.Empty);
    }

    [Test]
    public async Task Blob_base_fee_requires_Cancun_even_when_blob_fields_are_present([Values] bool cancun)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 20_000_000);
        provider.Header.Timestamp = MainnetSpecProvider.CancunBlockTimestamp - (cancun ? 0UL : 1UL);
        provider.Header.ExcessBlobGas = 0;

        if (cancun) Assert.That(await provider.Rpc.InvokeAsync("eth_blobBaseFee", Parameters(), CancellationToken.None), Is.EqualTo("0x1"));
        else await AssertRpcErrorAsync(provider, "eth_blobBaseFee", Parameters(), -32001);
    }

    [Test]
    public async Task Fee_suggestions_keep_a_nonzero_minimum_without_historical_downloads(
        [Values("eth_maxPriorityFeePerGas", "eth_gasPrice")] string method)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 20_000_000);
        provider.Header.BaseFeePerGas = 100;

        object result = await provider.Rpc.InvokeAsync(method, Parameters(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(method == "eth_maxPriorityFeePerGas" ? "0x1" : "0x59"));
            Assert.That(provider.HeaderByHashFetches, Is.Zero);
            Assert.That(provider.CanonicalHeaderFetches, Is.Zero);
            Assert.That(provider.BlockFetches, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Blob_base_fee_comes_from_the_authenticated_header()
    {
        using Provider provider = new(new Account(7, 123), headNumber: 20_000_000);
        provider.Header.Timestamp = 1_800_000_000;
        provider.Header.ExcessBlobGas = 0;

        object result = await provider.Rpc.InvokeAsync("eth_blobBaseFee", Parameters(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo("0x1"));
            Assert.That(provider.Requests, Is.EqualTo(new[] { ("header", (Hash256?)BlockHash) }));
        }
    }

    [Test]
    public async Task Blob_base_fee_is_for_the_next_block()
    {
        using Provider provider = new(new Account(7, 123), headNumber: 20_000_000);
        provider.Header.Timestamp = MainnetSpecProvider.CancunBlockTimestamp;
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(provider.Header);
        provider.Header.ExcessBlobGas = spec.GasCosts.MaxBlobGasPerBlock * 42;
        provider.Header.BlobGasUsed = spec.GasCosts.MaxBlobGasPerBlock;
        BlobGasCalculator.TryCalculateFeePerBlobGas(provider.Header.ExcessBlobGas.Value, spec.BlobBaseFeeUpdateFraction, out UInt256 headFee);
        BlobGasCalculator.TryCalculateFeePerBlobGas(BlobGasCalculator.CalculateExcessBlobGas(provider.Header, spec)!.Value, spec.BlobBaseFeeUpdateFraction, out UInt256 nextFee);

        object result = await provider.Rpc.InvokeAsync("eth_blobBaseFee", Parameters(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(nextFee.ToHexString(true)));
            Assert.That(nextFee, Is.Not.EqualTo(headFee));
        }
    }

    [Test]
    public async Task Fee_history_clamps_requests_to_the_supported_range()
    {
        LogRangeSource source = new(0, 20);
        using RpcBackend rpc = new(source, () => source.Head(20), 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(20), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement result = (JsonElement)await rpc.InvokeAsync("eth_feeHistory", Parameters("0x20", "latest", Array.Empty<double>()), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("oldestBlock").GetString(), Is.EqualTo("0x5"));
            Assert.That(result.GetProperty("gasUsedRatio").GetArrayLength(), Is.EqualTo(16));
        }
    }

    [Test]
    public async Task Unrecoverable_transaction_signature_is_invalid_input()
    {
        using Provider provider = new(new Account(7, 1_000_000_000), headNumber: 20_000_000);
        Transaction transaction = new()
        {
            Nonce = 7,
            GasLimit = 21_000,
            GasPrice = 2,
            To = AccountAddress,
            Signature = new Signature((UInt256)5, UInt256.One, 37),
        };
        string raw = "0x" + Convert.ToHexString(Rlp.Encode(transaction, RlpBehaviors.SkipTypedWrapping));
        JsonElement request = JsonSerializer.SerializeToElement(new { jsonrpc = "2.0", id = 1, method = "eth_sendRawTransaction", @params = new[] { raw } });

        object? response = await RpcTestDriver.InvokeAsync(request, provider.Rpc.InvokeAsync,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        JsonElement result = JsonSerializer.SerializeToElement(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32003));
            Assert.That(provider.Broadcasts, Is.Empty);
        }
    }

    [TestCase("eth_getBalance", "0x7b")]
    [TestCase("eth_getTransactionCount", "0x7")]
    public async Task Account_values_are_derived_from_the_proof(string method, string expected)
    {
        using Provider provider = new(new Account(7, 123));
        object actual = await provider.Rpc.InvokeAsync(method, Parameters(AccountAddress.ToString(), "finalized"), CancellationToken.None);

        Assert.That(actual, Is.EqualTo(expected));
        AssertFinalizedRequest(provider.Requests[0], "account");
    }

    [Test]
    public async Task Storage_value_is_derived_from_proof_and_padded_to_32_bytes(
        [Values("0x1", "0x01", "0x0000000000000000000000000000000000000000000000000000000000000001")] string slotText)
    {
        UInt256 slot = 1;
        byte[] storageLeaf = Leaf(Keccak.Compute(slot.ToBigEndian()), Rlp.Encode((UInt256)42));
        using Provider provider = new(new Account(7, 123, Keccak.Compute(storageLeaf), Keccak.OfAnEmptyString), storageLeaf);

        object actual = await provider.Rpc.InvokeAsync("eth_getStorageAt", Parameters(AccountAddress.ToString(), slotText, "finalized"), CancellationToken.None);

        Assert.That(actual, Is.EqualTo("0x" + new string('0', 62) + "2a"));
        AssertFinalizedRequest(provider.Requests[1], "storage");
    }

    [Test]
    public async Task Absence_returns_authenticated_zero([Values("eth_getBalance", "eth_getTransactionCount", "eth_getCode", "eth_getStorageAt")] string method)
    {
        using Provider provider = new(new Account(123));
        object[] parameters = method == "eth_getStorageAt" ? [Address.Zero.ToString(), "0x1", "finalized"] : [Address.Zero.ToString(), "finalized"];

        object actual = await provider.Rpc.InvokeAsync(method, Parameters(parameters), CancellationToken.None);

        string expected = method switch
        {
            "eth_getCode" => "0x",
            "eth_getStorageAt" => "0x" + new string('0', 64),
            _ => "0x0"
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public async Task Code_must_match_authenticated_account([Values] bool tamper)
    {
        byte[] code = [0x60, 0x01, 0x00];
        using Provider provider = new(new Account(7, 123, Keccak.EmptyTreeHash, Keccak.Compute(code)), code: tamper ? [0x60, 0x02, 0x00] : code);

        if (tamper)
            await AssertRpcErrorAsync(provider, "eth_getCode", Parameters(AccountAddress.ToString(), "finalized"), -32000);
        else
            Assert.That(await provider.Rpc.InvokeAsync("eth_getCode", Parameters(AccountAddress.ToString(), "finalized"), CancellationToken.None), Is.EqualTo("0x600100"));
        Assert.That(provider.Requests[1].Kind, Is.EqualTo("code"));
    }

    [Test]
    public async Task Forged_account_proof_is_rejected([Values] bool omit)
    {
        using Provider provider = new(new Account(7, 123)) { OmitProof = omit, TamperProof = !omit };

        await AssertRpcErrorAsync(provider, "eth_getBalance", Parameters(AccountAddress.ToString(), "finalized"), -32000);
    }

    [Test]
    public async Task Storage_rejects_a_tampered_proof()
    {
        byte[] storageLeaf = Leaf(Keccak.Compute(((UInt256)1).ToBigEndian()), Rlp.Encode((UInt256)42));
        using Provider provider = new(new Account(7, 123, Keccak.Compute(storageLeaf), Keccak.OfAnEmptyString), storageLeaf)
        {
            TamperStorageProof = true
        };

        await AssertRpcErrorAsync(provider, "eth_getStorageAt", Parameters(AccountAddress.ToString(), "0x1", "finalized"), -32000);
    }

    [Test]
    public async Task Unverified_selectors_are_rejected_before_network([Values("pending", "earliest", "0x9", "0x0a")] string selector)
    {
        using Provider provider = new(new Account(7, 123));
        RpcException? exception = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), selector), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Code, Is.AnyOf(-32602, -32001));
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task Latest_uses_the_authenticated_optimistic_head()
    {
        using Provider provider = new(new Account(7, 123));
        provider.LatestHead = new VerifiedHead(101, 11, BlockHash, provider.Head.StateRoot);

        object blockNumber = await provider.Rpc.InvokeAsync("eth_blockNumber", Parameters(), CancellationToken.None);
        object balance = await provider.Rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "latest"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockNumber, Is.EqualTo("0xb"));
            Assert.That(balance, Is.EqualTo("0x7b"));
            Assert.That(provider.LastQueriedHead!.Number, Is.EqualTo(11));
        }
    }

    [Test]
    public async Task Safe_block_selector_uses_finalized([Values] bool hasLatest)
    {
        using Provider provider = new(new Account(7, 123));
        Hash256 optimisticHash = Keccak.Compute("optimistic block");
        provider.OptimisticHeader = Provider.CreateHeader(11, optimisticHash, provider.Head.StateRoot);
        provider.LatestHead = hasLatest ? new(101, 11, optimisticHash, provider.Head.StateRoot) : null;
        using RpcBackend rpc = new(provider, () => provider.Head, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => provider.LatestHead,
            waitForLatestHead: _ => throw new AssertionException("Safe must not wait for an optimistic head."), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement block = (JsonElement)await rpc.InvokeAsync("eth_getBlockByNumber", Parameters("safe", false), CancellationToken.None);
        string? blockHash = block.GetProperty("hash").GetString();
        object balance = await rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "safe"), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockHash, Is.EqualTo(provider.Head.BlockHash.ToString()));
            Assert.That(balance, Is.EqualTo("0x7b"));
            Assert.That(provider.LastQueriedHead, Is.EqualTo(provider.Head));
        }
    }

    [Test]
    public async Task Safe_evm_calls_use_finalized([Values("eth_call", "debug_traceCall")] string method)
    {
        using Provider provider = OptimisticProvider();
        using EvmExecutor calls = new(provider, MainnetSpecProvider.Instance, NullLogManager.Instance);
        using RpcBackend rpc = provider.CreateRpc(calls);
        object call = new { to = AccountAddress.ToString(), gas = "0x186a0" };

        await rpc.InvokeAsync(method, EvmParameters(method, call, "safe"), CancellationToken.None);

        Assert.That(provider.LastQueriedHead, Is.EqualTo(provider.Head));
    }

    [Test]
    public async Task Safe_log_bounds_select_finalized([Values] bool lowerBound)
    {
        LogRangeSource source = new(300, 310);
        using RpcBackend rpc = new(source, () => source.Head(305), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(310), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        ulong first = lowerBound ? 305UL : 304UL;
        ulong last = first + 1;

        JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = lowerBound ? "safe" : RpcBackend.Quantity(first),
            toBlock = lowerBound ? RpcBackend.Quantity(last) : "safe",
            address = AccountAddress.ToString(),
        }), CancellationToken.None);

        Assert.That(logs.EnumerateArray().Select(log => log.GetProperty("blockHash").GetString()), Is.EqualTo(new[]
        {
            source[first].Hash!.ToString(), source[first].Hash!.ToString(),
            source[last].Hash!.ToString(), source[last].Hash!.ToString(),
        }));
    }

    [Test]
    public async Task Safe_alias_preserves_invalid_selector_shapes_and_polling_bounds(
        [Values("eth_getBlockByHash", "eth_getBalance", "eth_newFilter")] string method)
    {
        using Provider provider = new(new Account(7, 123));
        using RpcBackend rpc = new(provider, () => provider.Head, 1, specProvider: MainnetSpecProvider.Instance, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = method switch
        {
            "eth_getBlockByHash" => Parameters("safe", false),
            "eth_getBalance" => Parameters(AccountAddress.ToString(), new { blockNumber = "safe" }),
            _ => Parameters(new { fromBlock = "safe", toBlock = "latest" }),
        };

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync(method, parameters, CancellationToken.None));
        Assert.That(error!.Code, Is.EqualTo(-32602));
        if (method == "eth_newFilter") Assert.That(error.Message, Is.EqualTo("Polling log filters accept latest or numbered block bounds."));
        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Pending_trace_is_rejected_before_execution_with_a_fresh_optimistic_head()
    {
        using Provider provider = OptimisticProvider();
        using EvmExecutor calls = new(provider, MainnetSpecProvider.Instance, NullLogManager.Instance);
        using RpcBackend rpc = provider.CreateRpc(calls);
        object call = new { to = AccountAddress.ToString(), gas = "0x186a0" };

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
            await rpc.InvokeAsync("debug_traceCall", EvmParameters("debug_traceCall", call, "pending"), CancellationToken.None));

        Assert.That(error!.Code, Is.EqualTo(-32001));
        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Latest_without_an_authenticated_optimistic_head_errors()
    {
        using Provider provider = new(new Account(7, 123));
        using RpcBackend rpc = new(provider, () => provider.Head, 1);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_blockNumber", Parameters(), CancellationToken.None));
        Assert.That(error!.Code, Is.EqualTo(-32001));
    }

    [Test]
    public async Task Syncing_reports_retained_head_freshness(
        [Values(99UL, 100UL, 110UL, 111UL, 4101UL)] ulong currentSlot, [Values] bool omittedParameters)
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = currentSlot };
        provider.LatestHead = provider.Head with { Number = 20 };

        object status = await provider.Rpc.InvokeAsync("eth_syncing", omittedParameters ? default : Parameters(), CancellationToken.None);

        if (currentSlot is >= 100 and <= 110)
            Assert.That(status, Is.EqualTo(false));
        else
            AssertSyncingStatus(status, "0xa", "0x14");
        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Syncing_reports_a_missing_head_without_network([Values] bool missingAtConstruction)
    {
        using Provider provider = new(new Account(7, 123));
        if (missingAtConstruction) provider.LatestHead = null;
        using RpcBackend rpc = provider.CreateRpc();
        provider.LatestHead = null;

        object status = await rpc.InvokeAsync("eth_syncing", Parameters(), CancellationToken.None);

        AssertSyncingStatus(status, missingAtConstruction ? "0x0" : "0xa", "0x0");
        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
            await rpc.InvokeAsync("eth_blockNumber", Parameters(), CancellationToken.None));
        Assert.That(error!.Code, Is.EqualTo(-32001));
        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Syncing_and_block_number_do_not_read_stale_finality()
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = 4101 };
        int finalizedReads = 0;
        using RpcBackend rpc = provider.CreateRpc(getHead: () =>
        {
            finalizedReads++;
            throw new RpcException(-32000, "Finality is stale.");
        });
        provider.LatestHead = provider.Head with { Number = 20 };

        object status = await rpc.InvokeAsync("eth_syncing", Parameters(), CancellationToken.None);
        object blockNumber = await rpc.InvokeAsync("eth_blockNumber", Parameters(), CancellationToken.None);

        AssertSyncingStatus(status, "0xa", "0x14");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockNumber, Is.EqualTo("0x14"));
            Assert.That(finalizedReads, Is.Zero);
        }
        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Syncing_rejects_invalid_parameters([Values("[1]", "{}", "null")] string json)
    {
        using Provider provider = new(new Account(7, 123));
        using JsonDocument parameters = JsonDocument.Parse(json);

        await AssertRpcErrorAsync(provider, "eth_syncing", parameters.RootElement, -32602);

        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Block_number_retains_a_stale_authenticated_height([Values(111UL, 4101UL)] ulong currentSlot)
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = currentSlot };
        provider.LatestHead = provider.Head with { Number = 20 };

        object number = await provider.Rpc.InvokeAsync("eth_blockNumber", Parameters(), CancellationToken.None);

        Assert.That(number, Is.EqualTo("0x14"));
        AssertNoExecutionRequests(provider);
    }

    [TestCaseSource(nameof(LatestAliasRequests))]
    public async Task Stale_latest_aliases_reject_before_execution(string method, JsonElement parameters)
    {
        using PrivateKey? key = method == "eth_sendRawTransaction"
            ? new("0x0000000000000000000000000000000000000000000000000000000000000001") : null;
        using Provider provider = new(new Account(7, 1_000_000_000),
            headNumber: key is null ? 10UL : 20_000_000UL, accountAddress: key?.Address)
        { CurrentSlot = 111 };
        using EvmExecutor? calls = EvmMethods.Contains(method)
            ? new(provider, MainnetSpecProvider.Instance, NullLogManager.Instance) : null;
        using RpcBackend rpc = provider.CreateRpc(calls);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
            await rpc.InvokeAsync(method, parameters, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo(-32001));
            Assert.That(error.Message, Does.StartWith("Authenticated optimistic execution head is stale"));
        }
        AssertNoExecutionRequests(provider);
    }

    [TestCaseSource(nameof(PinnedDataRequests))]
    public async Task Explicit_block_data_and_calls_remain_available_while_latest_is_stale(string method, JsonElement parameters)
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = 111 };
        using EvmExecutor? calls = method is "eth_call" or "eth_estimateGas"
            ? new(provider, MainnetSpecProvider.Instance, NullLogManager.Instance) : null;
        using RpcBackend rpc = provider.CreateRpc(calls);

        object result = await rpc.InvokeAsync(method, parameters, CancellationToken.None);

        switch (method)
        {
            case "eth_getBlockByNumber":
            case "eth_getBlockByHash":
                JsonElement block = (JsonElement)result;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(BlockHash.ToString()));
                    Assert.That(block.GetProperty("number").GetString(), Is.EqualTo("0xa"));
                }
                break;
            case "eth_getBlockTransactionCountByNumber":
            case "eth_getBlockTransactionCountByHash":
                Assert.That(((JsonElement)result).GetString(), Is.EqualTo("0x0"));
                break;
            case "eth_getTransactionByBlockNumberAndIndex":
            case "eth_getTransactionByBlockHashAndIndex":
                Assert.That(((JsonElement)result).ValueKind, Is.EqualTo(JsonValueKind.Null));
                break;
            case "eth_getBlockReceipts":
            case "eth_getLogs":
                Assert.That(((JsonElement)result).GetArrayLength(), Is.Zero);
                break;
            case "eth_feeHistory":
                Assert.That(((JsonElement)result).GetProperty("oldestBlock").GetString(), Is.EqualTo("0xa"));
                break;
            case "eth_call":
                Assert.That(result, Is.EqualTo("0x"));
                break;
            case "eth_estimateGas":
                Assert.That(result, Is.EqualTo("0x5208"));
                break;
            default:
                Assert.Fail($"Missing expected result for {method}.");
                break;
        }
    }

    [TestCaseSource(nameof(LatestAliasRequests))]
    [CancelAfter(15_000)]
    public async Task Latest_waits_for_verified_recovery_and_keeps_caller_cancellation_independent(
        string method, JsonElement parameters, CancellationToken token)
    {
        using PrivateKey? key = method == "eth_sendRawTransaction"
            ? new("0x0000000000000000000000000000000000000000000000000000000000000001") : null;
        using Provider provider = new(new Account(7, 1_000_000_000),
            headNumber: key is null ? 10UL : 20_000_000UL, accountAddress: key?.Address)
        { CurrentSlot = 111 };
        ISpecProvider specs = method == "eth_createAccessList"
            ? new SingleReleaseSpecProvider(Berlin.Instance, 1, 1) : MainnetSpecProvider.Instance;
        using EvmExecutor? calls = EvmMethods.Contains(method)
            ? new(provider, specs, NullLogManager.Instance) : null;
        TaskCompletionSource<VerifiedHead> recovery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int waiting = 0;
        using RpcBackend rpc = provider.CreateRpc(calls, waitForLatestHead: cancellation =>
        {
            Interlocked.Increment(ref waiting);
            return recovery.Task.WaitAsync(cancellation);
        });
        using CancellationTokenSource canceledCaller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<object> canceled = rpc.InvokeAsync(method, parameters, canceledCaller.Token);
        Task<object> survivor = rpc.InvokeAsync(method, parameters, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(waiting, Is.EqualTo(2));
            Assert.That(canceled.IsCompleted, Is.False);
            Assert.That(survivor.IsCompleted, Is.False);
        }
        AssertNoExecutionRequests(provider);
        Assert.That(await rpc.InvokeAsync("eth_chainId", Parameters(), token), Is.EqualTo("0x1"));
        if (key is null)
            Assert.That(await rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "0xa"), token), Is.EqualTo("0x3b9aca00"));
        await canceledCaller.CancelAsync();
        Assert.That(async () => await canceled, Throws.InstanceOf<OperationCanceledException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovery.Task.IsCompleted, Is.False);
            Assert.That(survivor.IsCompleted, Is.False);
        }
        VerifiedHead fresh = provider.Head with { Slot = 111 };
        provider.LatestHead = fresh;
        recovery.SetResult(fresh);

        object result = await survivor.WaitAsync(token);

        Assert.That(result, Is.Not.Null);
        if (calls is not null || method is "eth_getBalance" or "eth_getTransactionCount" or "eth_getCode" or "eth_getStorageAt"
            or "eth_getProof" or "eth_sendRawTransaction")
            Assert.That(provider.LastQueriedHead, Is.EqualTo(fresh));
        else
            Assert.That(provider.Requests, Does.Contain(("header", (Hash256?)fresh.BlockHash)));
    }

    [Test]
    public async Task A_recovery_callback_cannot_bypass_latest_freshness()
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = 111 };
        using RpcBackend rpc = provider.CreateRpc(waitForLatestHead: _ => Task.FromResult(provider.Head));

        Assert.That(async () => await rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "latest"), CancellationToken.None),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32001));

        AssertNoExecutionRequests(provider);
    }

    [Test]
    public async Task Latest_recovers_when_an_authenticated_slot_advances_at_the_same_execution_height()
    {
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = 111 };
        AssertSyncingStatus(await provider.Rpc.InvokeAsync("eth_syncing", Parameters(), CancellationToken.None), "0xa", "0xa");
        await AssertRpcErrorAsync(provider, "eth_getBalance", Parameters(AccountAddress.ToString(), "latest"), -32001);
        AssertNoExecutionRequests(provider);

        VerifiedHead recovered = provider.Head with { Slot = 111 };
        provider.LatestHead = recovered;

        object status = await provider.Rpc.InvokeAsync("eth_syncing", Parameters(), CancellationToken.None);
        object balance = await provider.Rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "latest"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(false));
            Assert.That(balance, Is.EqualTo("0x7b"));
            Assert.That(provider.LastQueriedHead, Is.EqualTo(recovered));
            Assert.That(recovered.Number, Is.EqualTo(provider.Head.Number));
            Assert.That(recovered.BlockHash, Is.EqualTo(provider.Head.BlockHash));
        }
    }

    private static IEnumerable<TestCaseData> LatestAliasRequests()
    {
        foreach (string method in new[] { "eth_getBalance", "eth_getTransactionCount", "eth_getCode" })
            yield return new(method, Parameters(AccountAddress.ToString(), "latest"));
        yield return new("eth_getStorageAt", Parameters(AccountAddress.ToString(), "0x0", "latest"));
        yield return new("eth_getProof", Parameters(AccountAddress.ToString(), Array.Empty<string>(), "latest"));
        yield return new("eth_gasPrice", Parameters());
        yield return new("eth_maxPriorityFeePerGas", Parameters());
        yield return new("eth_feeHistory", Parameters("0x1", "latest", Array.Empty<double>()));
        object call = new { from = AccountAddress.ToString(), to = Address.Zero.ToString(), gas = "0x186a0" };
        foreach (string method in new[] { "eth_call", "eth_estimateGas" })
        {
            yield return new(method, Parameters(call));
            yield return new(method, Parameters(call, "latest"));
        }
        foreach (string method in EvmMethods)
            yield return new(method, EvmParameters(method, call, method == "debug_traceCall" ? "latest" : "pending"));
        yield return new("eth_getBlockByNumber", Parameters("latest", false));
        yield return new("eth_getBlockTransactionCountByNumber", Parameters("latest"));
        yield return new("eth_getTransactionByBlockNumberAndIndex", Parameters("latest", "0x0"));
        yield return new("eth_getBlockReceipts", Parameters("latest"));
        foreach (object filter in new object[]
        {
            new { }, new { fromBlock = "latest" }, new { toBlock = "latest" },
            new { fromBlock = "latest", toBlock = "latest" },
            new { fromBlock = "latest", toBlock = "0xa" }, new { fromBlock = "0xa", toBlock = "latest" },
        })
            yield return new("eth_getLogs", Parameters(filter));
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { Nonce = 7, GasLimit = 21_000, GasPrice = 2, To = AccountAddress, Value = 3 };
        new EthereumEcdsa(1).Sign(key, transaction, true);
        byte[] encoded = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        yield return new("eth_sendRawTransaction", Parameters("0x" + Convert.ToHexString(encoded).ToLowerInvariant()));
    }

    private static JsonElement EvmParameters(string method, object call, string block) => method switch
    {
        "debug_traceCall" => Parameters(call, block, new { tracer = "callTracer" }),
        "eth_simulateV1" => Parameters(new { blockStateCalls = new[] { new { calls = new[] { call } } } }, block),
        _ => Parameters(call, block),
    };

    private static IEnumerable<TestCaseData> PinnedDataRequests()
    {
        yield return new("eth_getBlockByNumber", Parameters("0xa", false));
        yield return new("eth_getBlockByHash", Parameters(BlockHash.ToString(), false));
        yield return new("eth_getBlockTransactionCountByNumber", Parameters("0xa"));
        yield return new("eth_getBlockTransactionCountByHash", Parameters(BlockHash.ToString()));
        yield return new("eth_getTransactionByBlockNumberAndIndex", Parameters("0xa", "0x0"));
        yield return new("eth_getTransactionByBlockHashAndIndex", Parameters(BlockHash.ToString(), "0x0"));
        yield return new("eth_getBlockReceipts", Parameters("0xa"));
        yield return new("eth_getLogs", Parameters(new { fromBlock = "0xa", toBlock = "0xa" }));
        yield return new("eth_getLogs", Parameters(new { blockHash = BlockHash.ToString() }));
        yield return new("eth_feeHistory", Parameters("0x1", "0xa", Array.Empty<double>()));
        object call = new { from = AccountAddress.ToString(), to = Address.Zero.ToString(), gas = "0x186a0" };
        foreach (string method in new[] { "eth_call", "eth_estimateGas" })
            yield return new(method, Parameters(call, "0xa"));
    }

    private static void AssertSyncingStatus(object status, string startingBlock, string currentBlock)
    {
        JsonElement result = JsonSerializer.SerializeToElement(status);
        Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.Object));
        string[] propertyNames = result.EnumerateObject().Select(static property => property.Name).ToArray();
        Assert.That(propertyNames,
            Is.EquivalentTo(new[] { "startingBlock", "currentBlock", "highestBlock" }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("startingBlock").GetString(), Is.EqualTo(startingBlock));
            Assert.That(result.GetProperty("currentBlock").GetString(), Is.EqualTo(currentBlock));
            Assert.That(result.GetProperty("highestBlock").GetString(), Is.EqualTo(currentBlock));
        }
    }

    private static void AssertNoExecutionRequests(Provider provider)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Requests, Is.Empty);
            Assert.That(provider.LastQueriedHead, Is.Null);
            Assert.That(provider.HeaderByHashFetches, Is.Zero);
            Assert.That(provider.CanonicalHeaderFetches, Is.Zero);
            Assert.That(provider.BlockFetches, Is.Zero);
            Assert.That(provider.ReceiptFetches, Is.Zero);
            Assert.That(provider.Broadcasts, Is.Empty);
        }
    }

    [Test]
    public async Task Stale_finality_does_not_block_exact_authenticated_optimistic_reads()
    {
        using Provider provider = new(new Account(7, 123));
        int finalizedReads = 0;
        using RpcBackend rpc = new(provider, () =>
        {
            finalizedReads++;
            throw new RpcException(-32000, "Finality is stale.");
        }, 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => provider.Head, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        object[] selectors = ["latest", "0xa", BlockHash.ToString(),
            new { blockNumber = "0xa" }, new { blockHash = BlockHash.ToString(), requireCanonical = true }];
        foreach (object selector in selectors)
            Assert.That(await rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), selector), CancellationToken.None),
                Is.EqualTo("0x7b"), $"state selector {selector}");

        JsonElement byNumber = (JsonElement)await rpc.InvokeAsync("eth_getBlockByNumber", Parameters("0xa", false), CancellationToken.None);
        JsonElement byHash = (JsonElement)await rpc.InvokeAsync("eth_getBlockByHash", Parameters(BlockHash.ToString(), false), CancellationToken.None);
        object[] logFilters = [new { }, new { fromBlock = "0xa", toBlock = "0xa" },
            new { fromBlock = "latest", toBlock = "0xa" }, new { fromBlock = "0xa", toBlock = "latest" }];
        foreach (object filter in logFilters)
        {
            JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(filter), CancellationToken.None);
            Assert.That(logs.GetArrayLength(), Is.Zero, $"log filter {filter}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(byNumber.GetProperty("hash").GetString(), Is.EqualTo(BlockHash.ToString()));
            Assert.That(byHash.GetProperty("hash").GetString(), Is.EqualTo(BlockHash.ToString()));
            Assert.That(finalizedReads, Is.Zero);
        }
    }

    [Test]
    public async Task Stale_finality_rejects_explicit_finalized_aliases_before_execution(
        [Values("eth_getBalance", "eth_getBlockByNumber", "eth_getLogs", "eth_getProof", "eth_feeHistory")] string method,
        [Values("finalized", "safe")] string selector)
    {
        using Provider provider = new(new Account(7, 123));
        using RpcBackend rpc = new(provider, () => provider.Head, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => provider.Head, isFinalizedHeadFresh: _ => false, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = method switch
        {
            "eth_getBalance" => Parameters(AccountAddress.ToString(), selector),
            "eth_getBlockByNumber" => Parameters(selector, false),
            "eth_getLogs" => Parameters(new { fromBlock = selector, toBlock = "latest" }),
            "eth_getProof" => Parameters(AccountAddress.ToString(), Array.Empty<string>(), selector),
            _ => Parameters("0x1", selector, Array.Empty<int>()),
        };

        await AssertStaleFinalityAsync(parameters);
        if (method == "eth_getLogs")
            await AssertStaleFinalityAsync(Parameters(new { fromBlock = RpcBackend.Quantity(provider.Head.Number), toBlock = selector }));

        async Task AssertStaleFinalityAsync(JsonElement request)
        {
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync(method, request, CancellationToken.None));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(error!.Code, Is.EqualTo(-32001));
                Assert.That(error.Message, Does.Contain("Verified finality is more than one hour old"));
                AssertNoExecutionRequests(provider);
            }
        }
    }

    [Test]
    public async Task Stale_finality_keeps_authenticated_pinned_state_ancestors_available(
        [Values("eth_getBalance", "eth_getCode", "eth_getProof")] string method, [Values(0, 1, 2, 3)] int selectorKind,
        [Values] bool optimistic)
    {
        using Provider provider = optimistic ? OptimisticProvider() : new(new Account(7, 123), headNumber: 300);
        if (!optimistic)
            provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("retained finalized ancestor"), provider.Head.StateRoot);
        BlockHeader header = provider.HistoricalHeader!;
        object selector = selectorKind switch
        {
            0 => RpcBackend.Quantity(header.Number),
            1 => new { blockNumber = RpcBackend.Quantity(header.Number) },
            2 => header.Hash!.ToString(),
            _ => new { blockHash = header.Hash!.ToString(), requireCanonical = true },
        };
        using RpcBackend rpc = new(provider, () => provider.Head, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => provider.LatestHead, isFinalizedHeadFresh: _ => false, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = method == "eth_getProof"
            ? Parameters(AccountAddress.ToString(), Array.Empty<string>(), selector) : Parameters(AccountAddress.ToString(), selector);

        object result = await rpc.InvokeAsync(method, parameters, CancellationToken.None);

        if (method == "eth_getProof")
        {
            JsonElement proof = (JsonElement)result;
            byte[][] witness = proof.GetProperty("accountProof").EnumerateArray().Select(item => Convert.FromHexString(item.GetString()!.AsSpan(2))).ToArray();
            Assert.That(ExecutionProofVerifier.VerifyAccount(header.StateRoot!, AccountAddress, witness).Balance, Is.EqualTo((UInt256)123));
        }
        else Assert.That(result, Is.EqualTo(method == "eth_getBalance" ? "0x7b" : optimistic ? "0x602a00" : "0x"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.LastCanonicalAnchor, Is.EqualTo(optimistic ? provider.LatestHead : provider.Head));
            Assert.That(provider.LastQueriedHead!.BlockHash, Is.EqualTo(header.Hash));
        }
    }

    [Test]
    public async Task Stale_finality_keeps_authenticated_block_ancestors_available([Values] bool byHash, [Values] bool optimistic)
    {
        using Provider provider = optimistic ? OptimisticProvider() : new(new Account(7, 123), headNumber: 300);
        if (!optimistic)
            provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("retained finalized block"), provider.Head.StateRoot);
        BlockHeader header = provider.HistoricalHeader!;
        using RpcBackend rpc = new(provider, () => provider.Head, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => provider.LatestHead, isFinalizedHeadFresh: _ => false, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement block = (JsonElement)await rpc.InvokeAsync(byHash ? "eth_getBlockByHash" : "eth_getBlockByNumber",
            Parameters(byHash ? header.Hash!.ToString() : RpcBackend.Quantity(header.Number), false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(header.Hash!.ToString()));
            Assert.That(provider.LastCanonicalAnchor, Is.EqualTo(optimistic ? provider.LatestHead : provider.Head));
        }
    }

    [Test]
    public async Task Stale_finality_keeps_authenticated_log_ranges_available([Values] bool optimistic)
    {
        LogRangeSource source = new();
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), isFinalizedHeadFresh: _ => false, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        ulong last = optimistic ? 325UL : 320UL;

        JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs",
            Parameters(new { fromBlock = "0x13f", toBlock = RpcBackend.Quantity(last), address = AccountAddress.ToString() }), CancellationToken.None);

        AssertRangeLogs(logs, source, 319, last);
    }

    [Test]
    public async Task Stale_finality_keeps_finalized_transaction_search_available(
        [Values("eth_getTransactionByHash", "eth_getTransactionReceipt")] string method)
    {
        LogRangeSource source = new(first: 285, signTransactions: true);
        int finalizedReads = 0;
        using RpcBackend rpc = new(source, () => { finalizedReads++; return source.Head(300); }, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), isFinalizedHeadFresh: _ => false, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        string hash = source[300].Transactions[1].Hash!.ToString();

        JsonElement transaction = (JsonElement)await rpc.InvokeAsync(method, Parameters(hash), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transaction.GetProperty(method == "eth_getTransactionByHash" ? "hash" : "transactionHash").GetString(), Is.EqualTo(hash));
            Assert.That(transaction.GetProperty("blockHash").GetString(), Is.EqualTo(source.Head(300).BlockHash.ToString()));
            Assert.That(transaction.GetProperty("blockNumber").GetString(), Is.EqualTo(RpcBackend.Quantity(300)));
            Assert.That(finalizedReads, Is.EqualTo(1));
        }
    }

    [TestCase("finalized", 300UL, 320UL)]
    [TestCase("crossing", 320UL, 325UL)]
    [TestCase("numeric-latest", 319UL, 325UL)]
    [TestCase("optimistic", 321UL, 324UL)]
    [TestCase("omitted-to", 320UL, 325UL)]
    [TestCase("below-anchor", 300UL, 314UL)]
    public async Task Recent_log_ranges_follow_one_authenticated_chain(string scenario, ulong first, ulong last)
    {
        LogRangeSource source = new();
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        object filter = scenario switch
        {
            "finalized" => new { fromBlock = RpcBackend.Quantity(first), toBlock = "finalized", address = AccountAddress.ToString() },
            "crossing" => new { fromBlock = "finalized", toBlock = "latest", address = AccountAddress.ToString() },
            "numeric-latest" => new { fromBlock = RpcBackend.Quantity(first), toBlock = "latest", address = AccountAddress.ToString() },
            "omitted-to" => new { fromBlock = RpcBackend.Quantity(first), address = AccountAddress.ToString() },
            _ => new { fromBlock = RpcBackend.Quantity(first), toBlock = RpcBackend.Quantity(last), address = AccountAddress.ToString() },
        };

        JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(filter), CancellationToken.None);

        AssertRangeLogs(logs, source, first, last);
        Assert.That(source.Anchors.First().BlockHash, Is.EqualTo(source.Head(last > 320 ? 325UL : 320UL).BlockHash));
    }

    [Test]
    public async Task Log_range_width_is_bounded([Values] bool optimistic,
        [Values(512, 4_000, 4_095, 4_096, 4_097)] int width)
    {
        const ulong latest = 4_200;
        ulong first = latest + 1 - (ulong)width;
        bool IncludeLogs(ulong block) => block == first || block == latest - 10 || block == latest;
        LogRangeSource source = new(first, latest, includeLogs: IncludeLogs);
        using RpcBackend rpc = new(source, () => source.Head(optimistic ? latest - 10 : latest), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(latest), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = Parameters(new
        {
            fromBlock = RpcBackend.Quantity(first),
            toBlock = optimistic ? "latest" : "finalized",
            address = AccountAddress.ToString(),
        });

        if (width <= 4_096)
        {
            JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
            AssertRangeLogs(logs, source, first, latest, IncludeLogs);
        }
        else
        {
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None));
            using IDisposable assertions = Assert.EnterMultipleScope();
            Assert.That(error!.Code, Is.EqualTo(-32001));
            Assert.That(source.HeaderReads, Is.Zero);
            Assert.That(source.Anchors, Is.Empty);
        }
    }

    [Test]
    public async Task Historical_log_block_hash_does_not_expand_block_data_history([Values(256, 257, 499)] int depth)
    {
        LogRangeSource source = new(100, 605);
        ulong number = 600UL - (ulong)depth;
        using RpcBackend rpc = new(source, () => source.Head(600), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(605), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        string hash = source[number].Hash!.ToString();

        JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs",
            Parameters(new { blockHash = hash, address = AccountAddress.ToString() }), CancellationToken.None);

        AssertRangeLogs(logs, source, number, number);
        if (depth > 256)
        {
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
                await rpc.InvokeAsync("eth_getBlockByHash", Parameters(hash, false), CancellationToken.None));
            Assert.That(error!.Code, Is.EqualTo(-32001));
        }
    }

    [Test]
    public async Task Log_range_rejects_forged_headers_ancestry_finality_and_receipts(
        [Values("header-number", "header-hash", "parent", "finalized", "receipts", "ancestor-count", "ancestor-tail")] string forgery)
    {
        LogRangeSource source = new();
        VerifiedHead finalized = source.Head(320);
        if (forgery == "finalized") finalized = finalized with { BlockHash = Keccak.Compute("conflicting finality") };
        if (forgery == "receipts") source.TamperReceipts = true;
        source.TransformHeader = header =>
        {
            if (forgery == "parent" && header.Number == 311)
            {
                header = header.Clone();
                header.ParentHash = Keccak.Compute("forged parent");
            }
            if (header.Number == 310 && forgery is "header-number" or "header-hash")
            {
                header = header.Clone();
                if (forgery == "header-number") header.Number++;
                else header.Hash = Keccak.Compute("forged header hash");
            }
            return header;
        };
        source.TransformAncestors = hashes => forgery switch
        {
            "ancestor-count" => hashes[..^1],
            "ancestor-tail" => [.. hashes[..^1], Keccak.Compute("forged ancestor tail")],
            _ => hashes,
        };
        using RpcBackend rpc = new(source, () => finalized, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs",
            Parameters(new { fromBlock = RpcBackend.Quantity(310), toBlock = "latest" }), CancellationToken.None));

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(error!.Code, Is.EqualTo(-32000));
        Assert.That(source.ReceiptReads, Is.EqualTo(forgery == "receipts" ? 4 : 0));
    }

    [TestCase("0xAbCdEf0123456789abcdef0123456789abcdef01", true)]
    [TestCase("\\u0030\\u0078\\u0041bCdEf0123456789abcdef0123456789abcdef01", true)]
    [TestCase("0Xabcdef0123456789abcdef0123456789abcdef01", false)]
    [TestCase("abcdef0123456789abcdef0123456789abcdef01", false)]
    [TestCase("0xabcdef0123456789abcdef0123456789abcdef010", false)]
    [TestCase("0xgbcdef0123456789abcdef0123456789abcdef01", false)]
    [TestCase("0x\\u0067bcdef0123456789abcdef0123456789abcdef01", false)]
    public void Log_filter_addresses_require_exact_prefixed_hex_after_unescaping(string address, bool valid)
    {
        using JsonDocument document = JsonDocument.Parse($$"""{"address":"{{address}}"}""");
        if (valid)
            Assert.That(RpcBackend.ParseLogQuery(document.RootElement).Addresses,
                Is.EquivalentTo(new[] { new Address("0xabcdef0123456789abcdef0123456789abcdef01") }));
        else
            Assert.That(() => RpcBackend.ParseLogQuery(document.RootElement),
                Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32602));
    }

    [TestCase("0x191", "latest", -32602, "requested block range is in the future")]
    [TestCase("0x190", "0x191", -32602, "requested block range is in the future")]
    [TestCase("0x191", "0x191", -32602, "requested block range is in the future")]
    [TestCase("0x191", "0x190", -32602, "requested block range is in the future")]
    [TestCase("0x186", "0x185", -32602, "Invalid verified RPC parameters.")]
    [TestCase("0x10000000000000000", "latest", -32602)]
    [TestCase("pending", "latest", -32001)]
    [TestCase("earliest", "latest", -32001)]
    [TestCase("0x0190", "latest", -32602)]
    public async Task Log_range_rejects_unavailable_or_invalid_bounds_before_network(string from, string to, int code, string? message = null)
    {
        LogRangeSource source = new(300, 400);
        using RpcBackend rpc = new(source, () => source.Head(390), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(400), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs",
            Parameters(new { fromBlock = from, toBlock = to }), CancellationToken.None));

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(error!.Code, Is.EqualTo(code));
        if (message is not null) Assert.That(error.Message, Is.EqualTo(message));
        Assert.That(source.HeaderReads, Is.Zero);
        Assert.That(source.Anchors, Is.Empty);
    }

    [Test]
    public async Task Reversed_recent_log_range_is_invalid_without_network([Values] bool omittedFrom)
    {
        LogRangeSource source = new();
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        object filter = omittedFrom ? new { toBlock = RpcBackend.Quantity(324) }
            : new { fromBlock = "latest", toBlock = RpcBackend.Quantity(324) };
        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs",
            Parameters(filter), CancellationToken.None));

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(error!.Code, Is.EqualTo(-32602));
        Assert.That(source.HeaderReads, Is.Zero);
        Assert.That(source.Anchors, Is.Empty);
    }

    [Test]
    public async Task Log_range_without_latest_distinguishes_unavailable_latest_from_a_numeric_future([Values] bool semanticLatest)
    {
        LogRangeSource source = new();
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => null, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs",
            Parameters(new { fromBlock = "finalized", toBlock = semanticLatest ? "latest" : RpcBackend.Quantity(321) }), CancellationToken.None));

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(error!.Code, Is.EqualTo(semanticLatest ? -32001 : -32602));
        Assert.That(source.HeaderReads, Is.Zero);
        Assert.That(source.Anchors, Is.Empty);
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Log_range_pins_both_heads_during_a_concurrent_update(CancellationToken token)
    {
        LogRangeSource source = new(300, 327) { AncestorGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        VerifiedHead finalized = source.Head(320);
        VerifiedHead latest = source.Head(325);
        int finalizedReads = 0, latestReads = 0;
        using RpcBackend rpc = new(source, () => { finalizedReads++; return finalized; }, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => { latestReads++; return latest; }, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        latestReads = 0;

        Task<object> request = rpc.InvokeAsync("eth_getLogs",
            Parameters(new { fromBlock = "finalized", toBlock = "latest", address = AccountAddress.ToString() }), token);
        try
        {
            Task first = await Task.WhenAny(request, source.AncestorsStarted.Task).WaitAsync(token);
            Assert.That(first, Is.SameAs(source.AncestorsStarted.Task), "the range must enter ancestry verification");
            finalized = source.Head(321);
            latest = source.Head(327);
            source.AncestorGate.SetResult();
            JsonElement logs = (JsonElement)await request;

            AssertRangeLogs(logs, source, 320, 325);
            using IDisposable assertions = Assert.EnterMultipleScope();
            Assert.That(finalizedReads, Is.EqualTo(1));
            Assert.That(latestReads, Is.EqualTo(1));
            Assert.That(source.Anchors.Single().BlockHash, Is.EqualTo(source.Head(325).BlockHash));
        }
        finally
        {
            source.AncestorGate.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Log_range_cancellation_does_not_return_a_partial_result(CancellationToken token)
    {
        LogRangeSource source = new() { AncestorGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        Task<object> request = rpc.InvokeAsync("eth_getLogs",
            Parameters(new { fromBlock = "finalized", toBlock = "latest" }), caller.Token);
        try
        {
            Task first = await Task.WhenAny(request, source.AncestorsStarted.Task).WaitAsync(token);
            Assert.That(first, Is.SameAs(source.AncestorsStarted.Task), "the range must enter ancestry verification");
            caller.Cancel();

            await Assert.CatchAsync<OperationCanceledException>(async () => await request);
            Assert.That(source.ReceiptReads, Is.Zero);
        }
        finally
        {
            caller.Cancel();
            source.AncestorGate.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Finalized_log_results_reuse_equivalent_filters_across_finality_progress([Values] bool empty)
    {
        LogRangeSource source = new();
        VerifiedHead finalized = source.Head(320);
        string topic = Keccak.Compute("recent range log").ToString();
        string otherTopic = Keccak.Compute("another topic").ToString();
        string unusedAddress = "0xabcdefabcdefabcdefabcdefabcdefabcdefabcd";
        object?[] topics = empty ? [new[] { topic, otherTopic }, null] : [new[] { topic, otherTopic }];
        using RpcBackend rpc = new(source, () => finalized, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement first = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = "0x136",
            toBlock = "0x138",
            address = new[] { AccountAddress.ToString(), unusedAddress },
            topics,
        }), CancellationToken.None);
        int headerReads = source.HeaderReads;
        finalized = source.Head(325);
        object?[] equivalentTopics = empty ? [new[] { otherTopic, topic, topic }, null] : [new[] { otherTopic, topic, topic }];

        JsonElement repeated = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = "0x136",
            toBlock = "0x138",
            address = new[] { "0x" + unusedAddress[2..].ToUpperInvariant(), AccountAddress.ToString(), AccountAddress.ToString() },
            topics = equivalentTopics,
        }), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.GetArrayLength(), Is.EqualTo(empty ? 0 : 6));
            Assert.That(repeated.GetRawText(), Is.EqualTo(first.GetRawText()));
            Assert.That(source.BodyNumbers, Is.EqualTo(empty ? Array.Empty<ulong>() : new ulong[] { 310, 311, 312 }));
            Assert.That(source.ReceiptReads, Is.EqualTo(3));
            Assert.That(source.HeaderReads, Is.GreaterThan(headerReads), "cache hits still authenticate current canonical ancestry");
        }
        if (!empty) AssertRangeLogs(repeated, source, 310, 312);
    }

    [Test]
    public async Task Finalized_log_cache_separates_filters_and_ranges(
        [Values("address", "topic", "arity", "first", "last")] string change)
    {
        LogRangeSource source = new();
        string topic = Keccak.Compute("recent range log").ToString();
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement originalParameters = Parameters(new
        {
            fromBlock = "0x136",
            toBlock = "0x138",
            address = AccountAddress.ToString(),
            topics = new[] { topic },
        });
        JsonElement original = (JsonElement)await rpc.InvokeAsync("eth_getLogs", originalParameters, CancellationToken.None);
        object?[] topics = change == "arity" ? [topic, null] : [change == "topic" ? Keccak.Compute("absent").ToString() : topic];

        JsonElement different = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = change == "first" ? "0x137" : "0x136",
            toBlock = change == "last" ? "0x137" : "0x138",
            address = change == "address" ? Address.Zero.ToString() : AccountAddress.ToString(),
            topics,
        }), CancellationToken.None);
        int reads = source.ReceiptReads;
        JsonElement repeated = (JsonElement)await rpc.InvokeAsync("eth_getLogs", originalParameters, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(different.GetRawText(), Is.Not.EqualTo(original.GetRawText()));
            Assert.That(different.GetArrayLength(), Is.EqualTo(change is "topic" or "arity" ? 0 : change is "first" or "last" ? 4 : 6));
            Assert.That(repeated.GetRawText(), Is.EqualTo(original.GetRawText()));
            Assert.That(source.ReceiptReads, Is.EqualTo(reads));
        }
    }

    [Test]
    public async Task Cached_log_results_still_reject_invalid_or_expired_ancestry(
        [Values("header", "finality", "history-window")] string change)
    {
        LogRangeSource source = new();
        VerifiedHead finalized = source.Head(320);
        using RpcBackend rpc = new(source, () => finalized, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = Parameters(new { fromBlock = "0x136", toBlock = "0x138", address = AccountAddress.ToString() });
        await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
        if (change == "header")
            source.TransformHeader = header => { BlockHeader forged = header.Clone(); forged.Number++; return forged; };
        else if (change == "finality") finalized = finalized with { BlockHash = Keccak.Compute("conflicting finality") };
        else finalized = finalized with { Number = 310 + LogHeaderChain.HistoryCapacity };

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo(change == "history-window" ? -32001 : -32000));
            Assert.That(source.ReceiptReads, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Log_result_cache_is_bound_to_finalized_canonical_block_hashes()
    {
        LogRangeSource source = new();
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = Parameters(new { fromBlock = "0x136", toBlock = "0x138", address = AccountAddress.ToString() });
        JsonElement before = (JsonElement)await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
        source.ReorgFrom(310);

        JsonElement after = (JsonElement)await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);

        AssertRangeLogs(after, source, 310, 312);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.GetRawText(), Is.Not.EqualTo(before.GetRawText()));
            Assert.That(source.ReceiptReads, Is.EqualTo(6));
        }
    }

    [Test]
    public async Task Optimistic_log_ranges_are_cached_only_after_finalization()
    {
        LogRangeSource source = new();
        VerifiedHead finalized = source.Head(309);
        using RpcBackend rpc = new(source, () => finalized, 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = Parameters(new { fromBlock = "0x136", toBlock = "0x138", address = AccountAddress.ToString() });
        for (int repeat = 0; repeat < 2; repeat++) await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
        Assert.That(source.ReceiptReads, Is.EqualTo(6));
        finalized = source.Head(320);
        for (int repeat = 0; repeat < 2; repeat++) await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
        Assert.That(source.ReceiptReads, Is.EqualTo(9));
    }

    [Test]
    public async Task Failed_or_canceled_log_queries_do_not_cache_partial_results([Values] bool cancel)
    {
        using CancellationTokenSource caller = new();
        bool fail = true;
        LogRangeSource source = new()
        {
            BeforeReceiptRead = (number, token) =>
            {
                if (fail && number == 311)
                {
                    if (cancel) { caller.Cancel(); token.ThrowIfCancellationRequested(); }
                    throw new InvalidDataException("Invalid receipts after one verified block.");
                }
                return Task.CompletedTask;
            },
        };
        using RpcBackend rpc = new(source, () => source.Head(320), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement parameters = Parameters(new { fromBlock = "0x136", toBlock = "0x138", address = AccountAddress.ToString() });
        if (cancel)
            Assert.That(async () => await rpc.InvokeAsync("eth_getLogs", parameters, caller.Token), Throws.InstanceOf<OperationCanceledException>());
        else
        {
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_getLogs", parameters, caller.Token));
            Assert.That(error!.Code, Is.EqualTo(-32000));
        }
        fail = false;

        JsonElement recovered = (JsonElement)await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
        int reads = source.ReceiptReads;
        JsonElement repeated = (JsonElement)await rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);

        AssertRangeLogs(recovered, source, 310, 312);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repeated.GetRawText(), Is.EqualTo(recovered.GetRawText()));
            Assert.That(source.ReceiptReads, Is.EqualTo(reads));
        }
    }

    [Test]
    public async Task Receipt_window_fallback_keeps_synchronous_failures_in_their_owned_tasks()
    {
        using Provider provider = new(new Account(7, 123));
        IExecutionStateSource source = provider;
        BlockHeader invalid = provider.Header.Clone();
        invalid.ReceiptsRoot = Keccak.Compute("invalid fallback receipt root");
        Task<TxReceipt[]>[] receipts = source.GetReceiptsAsync([provider.Header, invalid, provider.Header], CancellationToken.None);
        try
        {
            Assert.That(receipts, Has.Length.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.ReceiptFetches, Is.EqualTo(3), "Every started fallback must remain represented for caller drain.");
                Assert.That(await receipts[0], Is.Empty);
                Assert.That(await receipts[2], Is.Empty);
            }
            Assert.That(async () => await receipts[1], Throws.TypeOf<InvalidDataException>());
        }
        finally { await ((Task)Task.WhenAll(receipts)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
    }

    [Test]
    public async Task Log_receipt_windows_batch_only_bloom_candidates_and_refill_completed_prefixes([Values] bool sparse)
    {
        ulong last = sparse ? 315UL : 307UL;
        bool Includes(ulong number) => !sparse || number % 2 == 0;
        LogRangeSource source = new(300, last, includeLogs: Includes);
        using RpcBackend rpc = new(source, () => source.Head(last), 1, specProvider: MainnetSpecProvider.Instance, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        JsonElement logs = (JsonElement)await rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = RpcBackend.Quantity(300),
            toBlock = "finalized",
            address = AccountAddress.ToString(),
        }), CancellationToken.None);
        ulong[] candidates = Enumerable.Range(300, checked((int)(last - 299)))
            .Select(number => (ulong)number).Where(Includes).ToArray();
        AssertRangeLogs(logs, source, 300, last, Includes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.ReceiptWindows.Select(window => window.Length), Is.EqualTo(new[] { 4, 4 }));
            Assert.That(source.ReceiptWindows.SelectMany(window => window), Is.EqualTo(candidates));
            Assert.That(source.BodyNumbers, Is.EquivalentTo(candidates));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Log_prefetch_refills_before_a_later_candidate_finishes(CancellationToken token)
    {
        Channel<ulong> started = Channel.CreateUnbounded<ulong>();
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource straggler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogRangeSource source = new(300, 304)
        {
            BeforeReceiptRead = async (number, requestToken) =>
            {
                started.Writer.TryWrite(number);
                if (number == 300) await first.Task.WaitAsync(requestToken);
                if (number == 303) await straggler.Task.WaitAsync(requestToken);
            },
        };
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using RpcBackend rpc = new(source, () => source.Head(304), 1, specProvider: MainnetSpecProvider.Instance, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        Task<object> request = rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = RpcBackend.Quantity(300),
            toBlock = "finalized",
            address = AccountAddress.ToString(),
        }), caller.Token);
        try
        {
            for (ulong number = 300; number < 304; number++)
                Assert.That(await started.Reader.ReadAsync(token), Is.EqualTo(number));
            first.SetResult();
            Assert.That(await started.Reader.ReadAsync(token), Is.EqualTo(304), "the fifth candidate must start while the fourth remains pending");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(straggler.Task.IsCompleted, Is.False);
                Assert.That(request.IsCompleted, Is.False);
            }
            straggler.SetResult();
            AssertRangeLogs((JsonElement)await request.WaitAsync(token), source, 300, 304);
        }
        finally
        {
            await caller.CancelAsync();
            first.TrySetResult();
            straggler.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Parallel_log_prefetch_keeps_canonical_coordinates_and_four_payload_limit(
        [Values] bool sparse, CancellationToken token)
    {
        ulong last = sparse ? 315UL : 307UL;
        bool Includes(ulong number) => !sparse || number % 2 == 0;
        ulong[] candidates = Enumerable.Range(300, checked((int)(last - 299))).Select(number => (ulong)number).Where(Includes).ToArray();
        Dictionary<ulong, TaskCompletionSource> gates = Enumerable.Range(300, checked((int)(last - 299)))
            .ToDictionary(number => (ulong)number, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Channel<(ulong Number, int Active)> started = Channel.CreateUnbounded<(ulong, int)>();
        ConcurrentQueue<int> concurrency = new();
        int active = 0;
        LogRangeSource source = new(300, last, includeLogs: Includes)
        {
            BeforeReceiptRead = async (number, requestToken) =>
            {
                int pending = Interlocked.Increment(ref active);
                concurrency.Enqueue(pending);
                started.Writer.TryWrite((number, pending));
                try { await gates[number].Task.WaitAsync(requestToken); }
                finally { Interlocked.Decrement(ref active); }
            },
        };
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using RpcBackend rpc = new(source, () => source.Head(last), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(last), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        Task<object> request = rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = RpcBackend.Quantity(300),
            toBlock = "finalized",
            address = AccountAddress.ToString(),
        }), caller.Token);
        try
        {
            for (int offset = 0; offset < candidates.Length; offset += 4)
            {
                List<ulong> batch = [];
                for (int i = 0; i < 4; i++)
                {
                    (ulong number, int pending) = await started.Reader.ReadAsync(token);
                    batch.Add(number);
                    Assert.That(pending, Is.InRange(1, 4));
                }
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(batch, Is.EqualTo(candidates.Skip(offset).Take(4)));
                    Assert.That(source.ReceiptReads, Is.EqualTo(offset + 4), "prefetch must not issue a fifth payload while four are pending");
                    Assert.That(request.IsCompleted, Is.False);
                }
                for (int i = batch.Count - 1; i >= 0; i--)
                {
                    gates[batch[i]].SetResult();
                    Assert.That(await source.ReceiptsCompleted.Reader.ReadAsync(token), Is.EqualTo(batch[i]));
                }
            }
            JsonElement logs = (JsonElement)await request.WaitAsync(token);
            AssertRangeLogs(logs, source, 300, last, Includes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(source.BodyNumbers, Is.EquivalentTo(candidates), "bloom-negative headers must never request block bodies");
                Assert.That(source.ReceiptReads, Is.EqualTo(candidates.Length));
                Assert.That(concurrency.Max(), Is.EqualTo(4));
                Assert.That(active, Is.Zero);
            }
        }
        finally
        {
            await caller.CancelAsync();
            foreach (TaskCompletionSource gate in gates.Values) gate.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Failed_or_canceled_log_prefetch_drains_siblings_without_partial_success(
        [Values] bool receipts, [Values] bool cancel, CancellationToken token)
    {
        Channel<ulong> started = Channel.CreateUnbounded<ulong>();
        TaskCompletionSource fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int canceling = 0;
        int drained = 0;
        async Task WaitForPayloadAsync(ulong number, CancellationToken requestToken)
        {
            started.Writer.TryWrite(number);
            if (number == 300) return;
            try
            {
                if (number == 302)
                {
                    await fail.Task.WaitAsync(requestToken);
                    throw new InvalidDataException("Invalid payload from a controlled peer.");
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, requestToken);
            }
            catch (OperationCanceledException) when (requestToken.IsCancellationRequested && number is 301 or 303)
            {
                if (Interlocked.Increment(ref canceling) == 2) canceled.TrySetResult();
                await release.Task;
                Interlocked.Increment(ref drained);
                throw;
            }
        }
        LogRangeSource source = new(300, 307)
        {
            BeforeBlockRead = receipts ? null : WaitForPayloadAsync,
            BeforeReceiptRead = receipts ? WaitForPayloadAsync : null,
        };
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using RpcBackend rpc = new(source, () => source.Head(307), 1,
            specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Head(307), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        Task<object> request = rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            fromBlock = RpcBackend.Quantity(300),
            toBlock = "finalized",
            address = AccountAddress.ToString(),
        }), caller.Token);
        try
        {
            for (ulong number = 300; number < 305; number++)
                Assert.That(await started.Reader.ReadAsync(token), Is.EqualTo(number));
            Assert.That(await source.ReceiptsCompleted.Reader.ReadAsync(token), Is.EqualTo(300), "one verified block is available before the later failure");
            if (cancel) await caller.CancelAsync();
            else fail.SetResult();
            await canceled.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.IsCompleted, Is.False, "the RPC must wait for both sibling requests to drain");
                Assert.That(drained, Is.Zero);
                Assert.That(receipts ? source.ReceiptReads : source.BodyNumbers.Count, Is.EqualTo(5));
            }
            release.SetResult();
            if (cancel)
                Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
            else
            {
                RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await request);
                Assert.That(error!.Code, Is.EqualTo(-32000));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(drained, Is.EqualTo(2));
                Assert.That(receipts ? source.ReceiptReads : source.BodyNumbers.Count, Is.EqualTo(5), "failed prefetch must not refill the remaining window");
            }
        }
        finally
        {
            await caller.CancelAsync();
            release.TrySetResult();
            fail.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static void AssertRangeLogs(JsonElement logs, LogRangeSource source, ulong first, ulong last,
        Func<ulong, bool>? includeBlock = null)
    {
        List<(string Number, string Hash, string Transaction, string TransactionIndex, string LogIndex, string Data)> expected = [];
        for (ulong number = first; number <= last; number++)
        {
            if (includeBlock is not null && !includeBlock(number)) continue;
            for (int transaction = 0; transaction < 2; transaction++)
                expected.Add((RpcBackend.Quantity(number), source[number].Hash!.ToString(), source[number].Transactions[transaction].Hash!.ToString(),
                    RpcBackend.Quantity((ulong)transaction), RpcBackend.Quantity((ulong)(2 * transaction + 1)), $"0x{number % 256:x2}{transaction:x2}"));
        }
        Assert.That(logs.EnumerateArray().Select(log => (
            log.GetProperty("blockNumber").GetString(), log.GetProperty("blockHash").GetString(), log.GetProperty("transactionHash").GetString(),
            log.GetProperty("transactionIndex").GetString(), log.GetProperty("logIndex").GetString(), log.GetProperty("data").GetString())), Is.EqualTo(expected));
    }

    [Test]
    public async Task Block_receipts_logs_and_transaction_index_use_verified_complete_lists()
    {
        using Provider provider = new(new Account(7, 123));

        JsonElement block = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockByNumber", Parameters("finalized", false), CancellationToken.None);
        JsonElement receipts = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockReceipts", Parameters("finalized"), CancellationToken.None);
        JsonElement logs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", Parameters(new { blockHash = BlockHash.ToString() }), CancellationToken.None);
        JsonElement tx = (JsonElement)await provider.Rpc.InvokeAsync("eth_getTransactionByBlockNumberAndIndex", Parameters("finalized", "0x0"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(BlockHash.ToString()));
            Assert.That(block.GetProperty("transactions").GetArrayLength(), Is.Zero);
            Assert.That(receipts.GetArrayLength(), Is.Zero);
            Assert.That(logs.GetArrayLength(), Is.Zero);
            Assert.That(tx.ValueKind, Is.EqualTo(JsonValueKind.Null));
        }
    }

    [Test]
    public async Task Receipt_rpc_blooms_follow_the_selected_fork_without_changing_verified_receipts(
        [Values(9UL, 10UL)] ulong number, [Values] bool single)
    {
        TestSpecProvider specs = new(new ReleaseSpec { IsEip658Enabled = true })
        {
            ForkOnBlockNumber = 10,
            NextForkSpec = new ReleaseSpec { IsEip658Enabled = true, IsEip7668Enabled = true },
        };
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction);
        transaction.Hash = transaction.CalculateHash();
        LogEntry[] logs = [new(AccountAddress, [0xab], [Keccak.Compute("receipt bloom topic")])];
        TxReceipt receipt = new() { StatusCode = 1, GasUsedTotal = 21_000, Logs = logs, Bloom = new Bloom(logs) };
        using Provider provider = new(new Account(7, 123), headNumber: number, specProvider: specs)
        {
            Transactions = [transaction],
            Receipts = [receipt],
        };
        BlockHeader header = provider.Header;
        IReleaseSpec spec = specs.GetSpec(header);
        header.Bloom = spec.IsEip7668Enabled ? Bloom.ZeroLength : receipt.Bloom;
        header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        header.ReceiptsRoot = ReceiptTrie.CalculateRoot(spec, [receipt], new ReceiptMessageDecoder());
        ExecutionPeerTransport.VerifyReceipts(header, [receipt], specs);
        Bloom authenticatedBloom = receipt.Bloom;
        using ExecutionData data = new(provider, specs, 1, RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement projected = single
            ? JsonElement.Parse((await data.FindTransactionAsync(header, transaction.Hash, ExecutionData.TransactionResult.Receipt, CancellationToken.None))!.Value.Utf8Json)
            : JsonElement.Parse((await data.GetBlockReceiptsAsync(header, CancellationToken.None)).Utf8Json)[0];
        TxReceipt fullNodeReceipt = new(receipt) { Bloom = spec.IsEip7668Enabled ? Bloom.ZeroLength : authenticatedBloom };
        JsonElement expected = BoundedJson.ToElement(new ReceiptForRpc(transaction.Hash, fullNodeReceipt, header.Timestamp,
            transaction.GetGasInfo(spec, header)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(projected.GetRawText(), Is.EqualTo(expected.GetRawText()));
            Assert.That(projected.GetProperty("logsBloom").GetString(), Is.EqualTo(spec.IsEip7668Enabled ? "0x" : "0x" + authenticatedBloom));
            Assert.That(receipt.Bloom, Is.EqualTo(authenticatedBloom));
            Assert.That(receipt.Bloom.Matches(AccountAddress.Bytes), Is.True);
        }
    }

    [Test]
    public async Task Warm_block_reads_reuse_the_transaction_index()
    {
        using Provider provider = ReceiptProjectionProvider();
        using ExecutionData data = new(provider, MainnetSpecProvider.Instance, 1, RpcTestExtensions.TestBlockForRpcFactory);
        BoundedMemoryCache index = TransactionIndex(data);
        object key = (provider.Header.Hash!, "transactions");
        Hash256 hash = provider.Transactions[1].Hash!;

        await data.GetBlockTransactionCountAsync(provider.Header, CancellationToken.None);
        bool indexedByCount = index.TryGetValue(key, out HashSet<Hash256>? _);
        await data.GetBlockAsync(provider.Header, false, CancellationToken.None);
        index.TryGetValue(key, out HashSet<Hash256>? first);
        await data.GetBlockAsync(provider.Header, false, CancellationToken.None);
        await data.FindTransactionAsync(provider.Header, hash, ExecutionData.TransactionResult.Transaction, CancellationToken.None);
        index.TryGetValue(key, out HashSet<Hash256>? reused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexedByCount, Is.False);
            Assert.That(first, Is.Not.Null);
            Assert.That(reused, Is.SameAs(first));
            Assert.That(data.TryLocateTransaction(hash, out BlockHeader? located), Is.True);
            Assert.That(located!.Hash, Is.EqualTo(provider.Header.Hash));
        }
    }

    private static BoundedMemoryCache TransactionIndex(ExecutionData data) =>
        (BoundedMemoryCache)typeof(ExecutionData).GetField("_transactionIndex", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(data)!;

    [Test]
    public async Task A_single_receipt_projects_only_its_sender_and_keeps_block_coordinates(
        [Values(0, 1, 2)] int index, [Values] bool warm)
    {
        using Provider provider = ReceiptProjectionProvider();
        using ExecutionData data = new(provider, MainnetSpecProvider.Instance, 1, RpcTestExtensions.TestBlockForRpcFactory);
        Hash256 hash = provider.Transactions[index].Hash!;
        if (warm) await data.FindTransactionAsync(provider.Header, hash, ExecutionData.TransactionResult.Receipt, CancellationToken.None);

        JsonElement receipt = JsonElement.Parse(
            (await data.FindTransactionAsync(provider.Header, hash, ExecutionData.TransactionResult.Receipt, CancellationToken.None))!.Value.Utf8Json);
        int[] offsets = [0, 2, 3];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Transactions[index].SenderAddress, Is.Not.Null);
            Assert.That(provider.Transactions.Where((_, i) => i != index).Select(transaction => transaction.SenderAddress), Is.All.Null);
            Assert.That(receipt.GetProperty("transactionHash").GetString(), Is.EqualTo(hash.ToString()));
            Assert.That(receipt.GetProperty("transactionIndex").GetString(), Is.EqualTo(RpcBackend.Quantity((ulong)index)));
            Assert.That(receipt.GetProperty("gasUsed").GetString(), Is.EqualTo("0x5208"));
            Assert.That(receipt.GetProperty("cumulativeGasUsed").GetString(), Is.EqualTo(RpcBackend.Quantity((ulong)((index + 1) * 21_000))));
            Assert.That(receipt.GetProperty("logs").EnumerateArray().Select(log => log.GetProperty("logIndex").GetString()),
                Is.EqualTo(provider.Receipts[index].Logs!.Select((_, i) => RpcBackend.Quantity((ulong)(offsets[index] + i)))));
        }

        JsonElement all = JsonElement.Parse((await data.GetBlockReceiptsAsync(provider.Header, CancellationToken.None)).Utf8Json);
        Assert.That(receipt.GetRawText(), Is.EqualTo(all[index].GetRawText()));
    }

    [Test]
    public async Task A_single_receipt_still_authenticates_and_checks_other_receipts(
        [Values("root", "type", "gas")] string invalid, [Values(0, 2)] int sibling)
    {
        using Provider provider = ReceiptProjectionProvider();
        if (invalid == "root") provider.Receipts[sibling].Logs![0].Data[0] ^= 1;
        else
        {
            if (invalid == "type") provider.Receipts[sibling].TxType = TxType.EIP1559;
            else provider.Receipts[sibling].GasUsedTotal = sibling == 0 ? 50_000UL : 10_000UL;
            provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header),
                provider.Receipts, new ReceiptMessageDecoder());
        }
        using ExecutionData data = new(provider, MainnetSpecProvider.Instance, 1, RpcTestExtensions.TestBlockForRpcFactory);

        Assert.That(async () => await data.FindTransactionAsync(provider.Header, provider.Transactions[1].Hash!,
            ExecutionData.TransactionResult.Receipt, CancellationToken.None), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public async Task A_single_receipt_rejects_a_verified_list_with_the_wrong_transaction_count()
    {
        using Provider provider = ReceiptProjectionProvider();
        provider.Receipts = provider.Receipts[..2];
        provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header),
            provider.Receipts, new ReceiptMessageDecoder());
        using ExecutionData data = new(provider, MainnetSpecProvider.Instance, 1, RpcTestExtensions.TestBlockForRpcFactory);

        Assert.That(async () => await data.FindTransactionAsync(provider.Header, provider.Transactions[1].Hash!,
            ExecutionData.TransactionResult.Receipt, CancellationToken.None), Throws.TypeOf<InvalidDataException>());
    }

    private static Provider ReceiptProjectionProvider() => LogsProvider(
        [new(AccountAddress, [1], []), new(AccountAddress, [2], [])],
        [new(AccountAddress, [3], [])],
        [new(AccountAddress, [4], []), new(AccountAddress, [5], []), new(AccountAddress, [6], [])]);

    [Test]
    public async Task Transaction_receipt_and_logs_are_derived_from_verified_roots([Values(-1, 0, 1)] int headerGasOffset)
    {
        using Provider provider = new(new Account(7, 123));
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new()
        {
            Nonce = 2,
            GasLimit = 50_000,
            GasPrice = 2,
            To = AccountAddress,
            Value = 3,
        };
        new EthereumEcdsa(1).Sign(key, transaction, isEip155Enabled: true);
        transaction.Hash = transaction.CalculateHash();
        Hash256 topic = Keccak.Compute("verified topic");
        TxReceipt receipt = new()
        {
            TxType = transaction.Type,
            StatusCode = 1,
            GasUsedTotal = 21_375,
            Logs = [new LogEntry(AccountAddress, [0xab, 0xcd], [topic])],
        };
        provider.Transactions = [transaction];
        provider.Receipts = [receipt];
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header),
            provider.Receipts, new ReceiptMessageDecoder());
        provider.Header.GasUsed = (ulong)((long)receipt.GasUsedTotal + headerGasOffset);
        provider.Header.Bloom = new Bloom(receipt.Logs);

        JsonElement tx = (JsonElement)await provider.Rpc.InvokeAsync("eth_getTransactionByBlockHashAndIndex",
            Parameters(BlockHash.ToString(), "0x0"), CancellationToken.None);
        JsonElement rpcReceipt = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockReceipts", Parameters("finalized"), CancellationToken.None);
        JsonElement logs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            blockHash = BlockHash.ToString(),
            address = AccountAddress.ToString(),
            topics = new[] { topic.ToString() }
        }), CancellationToken.None);
        JsonElement emptyFilterLogs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            blockHash = BlockHash.ToString(),
            address = Array.Empty<string>(),
            topics = new[] { Array.Empty<string>() }
        }), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.GetProperty("hash").GetString(), Is.EqualTo(transaction.Hash!.ToString()));
            Assert.That(tx.GetProperty("from").GetString(), Is.EqualTo(key.Address.ToString()));
            Assert.That(rpcReceipt[0].GetProperty("transactionHash").GetString(), Is.EqualTo(transaction.Hash.ToString()));
            Assert.That(rpcReceipt[0].GetProperty("gasUsed").GetString(), Is.EqualTo("0x537f"));
            Assert.That(logs.GetArrayLength(), Is.EqualTo(1));
            Assert.That(logs[0].GetProperty("data").GetString(), Is.EqualTo("0xabcd"));
            Assert.That(emptyFilterLogs.GetArrayLength(), Is.EqualTo(1), "empty address and topic lists are wildcards");
        }

        provider.Header.ReceiptsRoot = Keccak.Compute("forged receipts");
        await AssertRpcErrorAsync(provider, "eth_getBlockReceipts", Parameters("finalized"), -32000);
    }

    [Test]
    public async Task Filtered_logs_keep_block_coordinates_without_recovering_senders([Values] bool withoutBloom)
    {
        Hash256 topic = Keccak.Compute("matching log topic");
        Hash256 otherTopic = Keccak.Compute("other log topic");
        using Provider provider = LogsProvider(
            [new LogEntry(AccountAddress, [], [otherTopic]), new LogEntry(Address.Zero, [], [topic])],
            [new LogEntry(AccountAddress, [], []), new LogEntry(AccountAddress, [0xab], [otherTopic, topic])]);
        if (withoutBloom) provider.Header.Bloom = Bloom.ZeroLength;

        JsonElement logs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            blockHash = BlockHash.ToString(),
            address = AccountAddress.ToString(),
            topics = new object?[] { null, topic.ToString() },
        }), CancellationToken.None);

        Assert.That(logs.GetArrayLength(), Is.EqualTo(1));
        JsonElement log = logs[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.GetProperty("logIndex").GetString(), Is.EqualTo("0x3"));
            Assert.That(log.GetProperty("transactionIndex").GetString(), Is.EqualTo("0x1"));
            Assert.That(log.GetProperty("transactionHash").GetString(), Is.EqualTo(provider.Transactions[1].Hash!.ToString()));
            Assert.That(log.GetProperty("blockHash").GetString(), Is.EqualTo(BlockHash.ToString()));
            Assert.That(log.GetProperty("blockNumber").GetString(), Is.EqualTo("0xa"));
            Assert.That(log.GetProperty("blockTimestamp").GetString(), Is.EqualTo("0x6553f100"));
            Assert.That(log.GetProperty("removed").GetBoolean(), Is.False);
            Assert.That(log.GetProperty("address").GetString(), Is.EqualTo(AccountAddress.ToString()));
            Assert.That(log.GetProperty("data").GetString(), Is.EqualTo("0xab"));
            Assert.That(log.GetProperty("topics")[1].GetString(), Is.EqualTo(topic.ToString()));
            Assert.That(provider.Transactions.All(transaction => transaction.SenderAddress is null), Is.True);
            Assert.That(provider.BlockFetches, Is.EqualTo(1));
            Assert.That(provider.ReceiptFetches, Is.EqualTo(1));
        }

        JsonElement observedTransaction = (JsonElement)await provider.Rpc.InvokeAsync("eth_getTransactionByHash",
            Parameters(log.GetProperty("transactionHash").GetString()), CancellationToken.None);
        Assert.That(observedTransaction.GetProperty("hash").GetString(), Is.EqualTo(provider.Transactions[1].Hash!.ToString()));
    }

    [Test]
    public async Task Negative_authenticated_bloom_skips_execution_data(
        [Values] bool filterTopic, [Values("present", "missing", "omitted")] string bloom)
    {
        using Provider provider = LogsProvider([new LogEntry(AccountAddress, [], [Keccak.Compute("present topic")])]);
        provider.Header.Bloom = bloom switch
        {
            "missing" => null,
            "omitted" => Bloom.ZeroLength,
            _ => provider.Header.Bloom,
        };
        object filter = filterTopic
            ? new { blockHash = BlockHash.ToString(), topics = new[] { Keccak.Compute("absent topic").ToString() } }
            : new { blockHash = BlockHash.ToString(), address = Address.Zero.ToString() };

        JsonElement logs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", Parameters(filter), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs.GetArrayLength(), Is.Zero);
            Assert.That(provider.BlockFetches, Is.Zero);
            Assert.That(provider.ReceiptFetches, Is.EqualTo(bloom == "present" ? 0 : 1));
        }
    }

    [Test]
    public async Task Bloom_candidates_still_verify_and_filter_receipts([Values] bool tamper, [Values] bool typed)
    {
        Hash256 topic = Keccak.Compute("candidate topic");
        using Provider provider = LogsProvider(
            [new LogEntry(AccountAddress, [], [Keccak.Compute("other topic")]), new LogEntry(Address.Zero, [], [topic])]);
        if (typed)
        {
            provider.Transactions[0].Type = TxType.EIP1559;
            provider.Receipts[0].TxType = TxType.EIP1559;
            provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
            provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header), provider.Receipts, new ReceiptMessageDecoder());
        }
        if (tamper) provider.Header.ReceiptsRoot = Keccak.Compute("forged receipts");
        JsonElement parameters = Parameters(new
        {
            blockHash = BlockHash.ToString(),
            address = AccountAddress.ToString(),
            topics = new[] { topic.ToString() },
        });

        if (tamper)
            await AssertRpcErrorAsync(provider, "eth_getLogs", parameters, -32000);
        else
        {
            JsonElement logs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", parameters, CancellationToken.None);
            Assert.That(logs.GetArrayLength(), Is.Zero, "bloom membership does not establish a matching log");
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.BlockFetches, Is.Zero, "a verified negative filter needs no transaction hashes");
            Assert.That(provider.ReceiptFetches, Is.EqualTo(1));
            Assert.That(provider.Transactions[0].SenderAddress, Is.Null);
        }
    }

    [Test]
    public async Task Log_bloom_candidates_preserve_OR_groups_and_topic_positions(
        [Values("null", "empty", "nested null")] string wildcard)
    {
        Hash256 match = Keccak.Compute("matching topic");
        Hash256 other = Keccak.Compute("other topic");
        Hash256 absent = Keccak.Compute("absent alternative");
        using Provider provider = LogsProvider(
            [new LogEntry(AccountAddress, [1], [other, match]), new LogEntry(AccountAddress, [2], [match, other])],
            [new LogEntry(Address.Zero, [3], [other, match]), new LogEntry(AccountAddress, [4], [match])]);
        object? firstTopic = wildcard switch
        {
            "null" => null,
            "empty" => Array.Empty<string>(),
            _ => new string?[] { absent.ToString(), null },
        };
        JsonElement logs = (JsonElement)await provider.Rpc.InvokeAsync("eth_getLogs", Parameters(new
        {
            blockHash = BlockHash.ToString(),
            address = new[] { "0x1111111111111111111111111111111111111111", AccountAddress.ToString() },
            topics = new[] { firstTopic, new[] { absent.ToString(), match.ToString() } },
        }), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs.EnumerateArray().Select(log => log.GetProperty("data").GetString()), Is.EqualTo(new[] { "0x01" }));
            Assert.That(provider.ReceiptFetches, Is.EqualTo(1));
            Assert.That(provider.BlockFetches, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Matching_logs_still_reject_body_receipt_count_and_type_mismatches([Values] bool wrongCount)
    {
        using Provider provider = LogsProvider([new LogEntry(AccountAddress, [], [])]);
        if (wrongCount)
            provider.Transactions = [.. provider.Transactions, provider.Transactions[0]];
        else
            provider.Transactions[0].Type = TxType.EIP1559;
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);

        await AssertRpcErrorAsync(provider, "eth_getLogs", Parameters(new
        {
            blockHash = BlockHash.ToString(),
            address = AccountAddress.ToString(),
        }), -32000);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(provider.ReceiptFetches, Is.EqualTo(1));
        Assert.That(provider.BlockFetches, Is.EqualTo(1));
    }

    private static Provider LogsProvider(params LogEntry[][] logs)
    {
        Provider provider = new(new Account(7, 123));
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        provider.Transactions = new Transaction[logs.Length];
        provider.Receipts = new TxReceipt[logs.Length];
        for (int i = 0; i < logs.Length; i++)
        {
            Transaction transaction = new() { Nonce = (ulong)i, GasLimit = 50_000, GasPrice = 2, To = AccountAddress };
            new EthereumEcdsa(1).Sign(key, transaction, isEip155Enabled: true);
            transaction.Hash = transaction.CalculateHash();
            transaction.SenderAddress = null;
            provider.Transactions[i] = transaction;
            provider.Receipts[i] = new TxReceipt
            {
                TxType = transaction.Type,
                StatusCode = 1,
                GasUsedTotal = (ulong)((i + 1) * 21_000),
                Logs = logs[i],
            };
        }
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header),
            provider.Receipts, new ReceiptMessageDecoder());
        provider.Header.GasUsed = (ulong)(logs.Length * 21_000);
        provider.Header.Bloom = new Bloom(logs.SelectMany(entries => entries).ToArray());
        return provider;
    }

    [Test]
    public async Task Invalid_log_filters_reject_before_block_fetch()
    {
        using Provider provider = new(new Account(7, 123));

        await AssertRpcErrorAsync(provider, "eth_getLogs", Parameters(new { blockHash = BlockHash.ToString(), fromBlock = "finalized" }), -32602);
        await AssertRpcErrorAsync(provider, "eth_getLogs", Parameters(new { topics = new string[5] }), -32602);
        await AssertRpcErrorAsync(provider, "eth_getLogs", Parameters(new { address = "0x12" }), -32602);
        Assert.That(provider.BlockFetches, Is.Zero);
    }

    [Test]
    public async Task Authenticated_logs_are_bounded_across_blocks_before_hex_rendering()
    {
        using Provider provider = new(new Account(7, 123));
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { GasLimit = 60_000_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction, isEip155Enabled: true);
        transaction.Hash = transaction.CalculateHash();
        byte[] data = new byte[1024 * 1024];
        provider.Transactions = [transaction];
        provider.Receipts = [new TxReceipt
        {
            TxType = transaction.Type, StatusCode = 1, GasUsedTotal = 30_000_000,
            Logs = [new LogEntry(AccountAddress, data, []), new LogEntry(AccountAddress, data, []), new LogEntry(AccountAddress, data, [])],
        }];
        provider.Header.GasLimit = 60_000_000;
        provider.Header.GasUsed = 30_000_000;
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header), provider.Receipts, new ReceiptMessageDecoder());
        BlockHeader older = Provider.CreateHeader(provider.Header.Number - 1, Keccak.Compute("older authenticated logs"), provider.Head.StateRoot);
        older.TxRoot = provider.Header.TxRoot;
        older.ReceiptsRoot = provider.Header.ReceiptsRoot;
        older.GasLimit = provider.Header.GasLimit;
        older.GasUsed = provider.Header.GasUsed;
        using ExecutionData execution = new(provider, MainnetSpecProvider.Instance, 1, RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement one = JsonElement.Parse((await execution.GetLogsAsync([provider.Header], null, [], CancellationToken.None)).Utf8Json);
        Assert.That(one.GetArrayLength(), Is.EqualTo(3));
        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
            await execution.GetLogsAsync([older, provider.Header], null, [], CancellationToken.None));
        Assert.That(error!.Code, Is.EqualTo(-32005));
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(10_000)]
    public async Task Eight_log_queries_overlap_while_other_execution_requests_are_full([Values] bool byHash, CancellationToken token)
    {
        const int queryCount = 8;
        const ulong firstBlock = 300;
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource refilled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseLogs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseBlocks = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int enteredCount = 0;
        LogRangeSource source = new(includeLogs: number => number % 2 == 0)
        {
            BeforeReceiptRead = (_, cancellationToken) =>
            {
                int count = Interlocked.Increment(ref enteredCount);
                if (count == queryCount) entered.TrySetResult();
                else if (count == queryCount + 1) refilled.TrySetResult();
                return releaseLogs.Task.WaitAsync(cancellationToken);
            },
        };
        using RpcBackend rpc = new(source, () => source.Head(320), 1, specProvider: MainnetSpecProvider.Instance,
            getLatestHead: () => source.Head(325), blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        using Provider other = new(new Account(7, 123)) { BlockGate = releaseBlocks };
        using CancellationTokenSource cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(token);
        JsonElement blockParameters = Parameters("finalized", false);
        Task<object>[] blocks = Enumerable.Range(0, 4)
            .Select(_ => other.Rpc.InvokeAsync("eth_getBlockByNumber", blockParameters, token)).ToArray();
        Task<object>[] logs = [];
        Task? overflow = null;
        try
        {
            Assert.That(other.BlockFetches, Is.EqualTo(4));
            RpcException? rejection = await Assert.ThrowsAsync<RpcException>(async () =>
                await other.Rpc.InvokeAsync("eth_getBlockByNumber", blockParameters, token));
            Assert.That(rejection!.Code, Is.EqualTo(-32005));

            logs = Enumerable.Range(0, queryCount)
                .Select(index => ReadLogsAsync(index, index == 0 ? cancelFirst.Token : token)).ToArray();

            Task firstFinished = Task.WhenAny(logs);
            Task firstEvent = await Task.WhenAny(entered.Task, firstFinished).WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstEvent, Is.SameAs(entered.Task), "All eight queries must reach receipt work before any request finishes.");
                Assert.That(source.ReceiptWindows.SelectMany(window => window),
                    Is.EquivalentTo(Enumerable.Range(0, queryCount).Select(index => firstBlock + 2UL * (ulong)index)));
            }

            overflow = ReadLogsAsync(queryCount, token);
            Assert.That(await Task.WhenAny(refilled.Task, overflow).WaitAsync(token), Is.SameAs(overflow),
                "A ninth query must be rejected before starting receipt work.");
            RpcException? logLimit = await Assert.ThrowsAsync<RpcException>(async () => await overflow);
            Assert.That(logLimit!.Code, Is.EqualTo(ErrorCodes.LimitExceeded));

            await cancelFirst.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(async () => await logs[0]);
            Assert.That(logs.Skip(1), Has.All.Property(nameof(Task.IsCompleted)).False);
            logs[0] = ReadLogsAsync(0, token);
            Assert.That(await Task.WhenAny(refilled.Task, logs[0]).WaitAsync(token), Is.SameAs(refilled.Task));

            releaseLogs.TrySetResult();
            for (int i = 0; i < logs.Length; i++)
            {
                ulong first = firstBlock + 2UL * (ulong)i;
                AssertRangeLogs((JsonElement)await logs[i], source, first, first);
            }
        }
        finally
        {
            await cancelFirst.CancelAsync();
            releaseLogs.TrySetResult();
            releaseBlocks.TrySetResult();
            await ((Task)Task.WhenAll(blocks.Concat(logs))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (overflow is not null) await overflow.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Task<object> ReadLogsAsync(int index, CancellationToken cancellationToken)
        {
            ulong first = firstBlock + 2UL * (ulong)index;
            string address = AccountAddress.ToString();
            object filter = byHash
                ? new { blockHash = source[first].Hash!.ToString(), address }
                : new { fromBlock = RpcBackend.Quantity(first), toBlock = RpcBackend.Quantity(first + 1), address };
            return rpc.InvokeAsync("eth_getLogs", Parameters(filter), cancellationToken);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Log_query_admission_is_shared_until_responses_are_disposed()
    {
        using Provider provider = new(new Account(7, 123));
        using RpcService service = new(provider.Rpc, NullLogManager.Instance);
        JsonElement filter = Parameters(new { blockHash = provider.Head.BlockHash.ToString() });
        JsonElement filterId = Parameters(await service.InvokeAsync("eth_newFilter", filter, CancellationToken.None));
        const int logLimit = 8;
        List<JsonRpcResponse> responses = [];
        try
        {
            for (int i = 0; i < logLimit; i++)
            {
                bool direct = i % 2 == 0;
                JsonRpcRequest request = new()
                {
                    JsonRpc = "2.0",
                    Method = direct ? "eth_getLogs" : "eth_getFilterLogs",
                    Params = direct ? filter : filterId,
                    Id = new JsonRpcId(i + 1L),
                };
                JsonRpcResponse response = await service.Service.SendRequestAsync(request,
                    new JsonRpcContext(direct ? RpcTransport.Http : RpcTransport.Ws), CancellationToken.None);
                responses.Add(response);
                Assert.That(((IResultWrapper)response).Result.ResultType, Is.EqualTo(ResultType.Success));
            }

            RpcException? busy = await Assert.ThrowsAsync<RpcException>(async () =>
                await service.InvokeAsync("eth_getFilterLogs", filterId, CancellationToken.None));
            Assert.That(busy!.Code, Is.EqualTo(ErrorCodes.LimitExceeded));

            responses[^1].Dispose();
            responses.RemoveAt(responses.Count - 1);
            JsonElement result = (JsonElement)await service.InvokeAsync("eth_getLogs", filter, CancellationToken.None);
            Assert.That(result.ValueKind, Is.EqualTo(JsonValueKind.Array));
        }
        finally
        {
            foreach (JsonRpcResponse response in responses) response.Dispose();
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Execution_data_admission_is_prompt_and_released_after_failure([Values] bool cancel)
    {
        using Provider provider = new(new Account(7, 123)) { BlockGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using CancellationTokenSource cancellation = new();
        Task<object>[] active = Enumerable.Range(0, 4).Select(_ => provider.Rpc.InvokeAsync("eth_getBlockByNumber",
            Parameters("finalized", false), cancellation.Token)).ToArray();
        try
        {
            Assert.That(provider.BlockFetches, Is.EqualTo(4));
            RpcException? busy = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync("eth_getBlockByNumber",
                Parameters("finalized", false), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.That(busy!.Code, Is.EqualTo(-32005));
            if (cancel) cancellation.Cancel();
            else provider.BlockGate!.SetException(new InvalidDataException("Invalid authenticated peer body."));
            foreach (Task<object> task in active)
            {
                if (cancel) await Assert.CatchAsync<OperationCanceledException>(async () => await task);
                else Assert.That((await Assert.ThrowsAsync<RpcException>(async () => await task))!.Code, Is.EqualTo(-32000));
            }
            provider.BlockGate = null;
            JsonElement next = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockByNumber", Parameters("finalized", false), CancellationToken.None);
            Assert.That(next.GetProperty("transactions").GetArrayLength(), Is.Zero);
        }
        finally
        {
            cancellation.Cancel();
            await Task.WhenAll(active.Select(async task => { try { await task; } catch (Exception) { } }));
        }
    }

    [Test]
    public async Task Current_number_and_hash_selectors_are_accepted([Values(0, 1, 2, 3)] int selectorKind, [Values] bool staleLatest)
    {
        object selector = selectorKind switch
        {
            0 => "0xa",
            1 => new { blockNumber = "0xa" },
            2 => new { blockHash = BlockHash.ToString(), requireCanonical = true },
            _ => BlockHash.ToString()
        };
        using Provider provider = new(new Account(7, 123)) { CurrentSlot = staleLatest ? 111UL : null };

        Assert.That(await provider.Rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), selector), CancellationToken.None), Is.EqualTo("0x7b"));
    }

    [Test]
    public async Task Historical_state_selectors_use_tip_depth_and_finalized_ancestry(
        [Values(0, 1, 2, 3)] int selectorKind, [Values(128, 129)] int depth, [Values(0, 64)] int finalityLag)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 300);
        ulong tip = provider.Head.Number + (ulong)finalityLag;
        provider.LatestHead = finalityLag == 0 ? null : new(101, tip, Keccak.Compute("optimistic block"), provider.Head.StateRoot);
        ulong number = tip - (ulong)depth;
        provider.HistoricalHeader = Provider.CreateHeader(number, Keccak.Compute("historical block"), provider.Head.StateRoot);
        object selector = selectorKind switch
        {
            0 => $"0x{number:x}",
            1 => new { blockNumber = $"0x{number:x}" },
            2 => provider.HistoricalHeader.Hash!.ToString(),
            _ => new { blockHash = provider.HistoricalHeader.Hash!.ToString(), requireCanonical = true }
        };

        if (depth == 128)
            Assert.That(await provider.Rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), selector), CancellationToken.None), Is.EqualTo("0x7b"));
        else
            await AssertRpcErrorAsync(provider, "eth_getBalance", Parameters(AccountAddress.ToString(), selector), -32001);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Requests, Has.Count.EqualTo(depth == 128 ? 1 : 0));
            Assert.That(provider.CanonicalHeaderFetches, Is.EqualTo(depth == 128 ? 1 : 0));
            Assert.That(provider.LastCanonicalAnchor, Is.EqualTo(depth == 128 ? provider.Head : null));
        }
    }

    [Test]
    public async Task Pinned_optimistic_reads_survive_native_head_advancement_and_reject_reorgs(
        [Values("eth_getBalance", "eth_getCode", "eth_getProof")] string method, [Values(0, 1, 2, 3)] int selectorKind)
    {
        using Provider provider = OptimisticProvider();
        object selector = selectorKind switch
        {
            0 => $"0x{provider.HistoricalHeader!.Number:x}",
            1 => new { blockNumber = $"0x{provider.HistoricalHeader!.Number:x}" },
            2 => provider.HistoricalHeader!.Hash!.ToString(),
            _ => new { blockHash = provider.HistoricalHeader!.Hash!.ToString(), requireCanonical = true },
        };
        JsonElement ParametersFor(object selected) => method == "eth_getProof"
            ? Parameters(AccountAddress.ToString(), Array.Empty<string>(), selected) : Parameters(AccountAddress.ToString(), selected);

        object result = await provider.Rpc.InvokeAsync(method, ParametersFor(selector), CancellationToken.None);
        if (method == "eth_getProof")
        {
            JsonElement proof = (JsonElement)result;
            byte[][] witness = proof.GetProperty("accountProof").EnumerateArray().Select(item => Convert.FromHexString(item.GetString()!.AsSpan(2))).ToArray();
            Assert.That(ExecutionProofVerifier.VerifyAccount(provider.HistoricalHeader!.StateRoot!, AccountAddress, witness).Balance, Is.EqualTo((UInt256)123));
        }
        else Assert.That(result, Is.EqualTo(method == "eth_getBalance" ? "0x7b" : "0x602a00"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.LastCanonicalAnchor, Is.EqualTo(provider.LatestHead));
            Assert.That(provider.LastQueriedHead!.BlockHash, Is.EqualTo(provider.HistoricalHeader!.Hash));
        }

        provider.ReorgOptimisticAncestor();
        await AssertRpcErrorAsync(provider, method, ParametersFor(new { blockHash = provider.HistoricalHeader.Hash!.ToString(), requireCanonical = true }), -32000);
        Assert.That(await provider.Rpc.InvokeAsync(method, ParametersFor("latest"), CancellationToken.None), Is.Not.Null,
            "Rejecting an orphan must release the historical request admission slot.");
    }

    [Test]
    public async Task Pinned_optimistic_block_is_anchored_to_native_latest([Values] bool byHash)
    {
        using Provider provider = OptimisticProvider();
        Hash256 hash = provider.HistoricalHeader!.Hash!;
        JsonElement block = (JsonElement)await provider.Rpc.InvokeAsync(byHash ? "eth_getBlockByHash" : "eth_getBlockByNumber",
            Parameters(byHash ? hash.ToString() : $"0x{provider.HistoricalHeader.Number:x}", false), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(hash.ToString()));
            Assert.That(provider.LastCanonicalAnchor, Is.EqualTo(provider.LatestHead));
        }

        provider.ReorgOptimisticAncestor();
        JsonElement orphan = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockByHash", Parameters(hash.ToString(), false), CancellationToken.None);
        Assert.That(orphan.ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task Optimistic_state_history_serves_the_pinned_block_within_128_ancestors(
        [Values("eth_getBalance", "eth_call")] string method, [Values(53, 128, 129)] int depth)
    {
        using Provider provider = OptimisticProvider(400);
        provider.HistoricalHeader = Provider.CreateHeader(provider.LatestHead!.Number - (ulong)depth, Keccak.Compute("bounded optimistic history"), provider.Head.StateRoot);
        using EvmExecutor? calls = method == "eth_call" ? new(provider, MainnetSpecProvider.Instance, NullLogManager.Instance) : null;
        using RpcBackend rpc = provider.CreateRpc(calls);
        string selector = $"0x{provider.HistoricalHeader.Number:x}";
        JsonElement parameters = method == "eth_call"
            ? Parameters(new { to = AccountAddress.ToString(), gas = "0x186a0" }, selector)
            : Parameters(AccountAddress.ToString(), selector);
        if (depth <= 128)
        {
            object result = await rpc.InvokeAsync(method, parameters, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(method == "eth_call" ? "0x" : "0x7b"));
                Assert.That(provider.LastCanonicalAnchor, Is.EqualTo(provider.LatestHead));
                Assert.That(provider.LastQueriedHead, Has.Property(nameof(VerifiedHead.BlockHash)).EqualTo(provider.HistoricalHeader.Hash));
            }
        }
        else
            Assert.That(async () => await rpc.InvokeAsync(method, parameters, CancellationToken.None),
                Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32001));
        Assert.That(provider.CanonicalHeaderFetches, Is.EqualTo(depth <= 128 ? 1 : 0));
    }

    private static Provider OptimisticProvider(ulong number = 301)
    {
        byte[] code = [0x60, 0x2a, 0x00];
        Provider provider = new(new Account(7, 123, Keccak.EmptyTreeHash, Keccak.Compute(code)), code: code, headNumber: 236);
        provider.HistoricalHeader = Provider.CreateHeader(number - 1, Keccak.Zero, provider.Head.StateRoot);
        provider.HistoricalHeader.Hash = Keccak.Compute(Rlp.Encode(provider.HistoricalHeader));
        provider.OptimisticHeader = Provider.CreateHeader(number, Keccak.Zero, provider.Head.StateRoot);
        provider.OptimisticHeader.ParentHash = provider.HistoricalHeader.Hash;
        provider.OptimisticHeader.Hash = Keccak.Compute(Rlp.Encode(provider.OptimisticHeader));
        provider.LatestHead = new(101, number, provider.OptimisticHeader.Hash, provider.Head.StateRoot);
        return provider;
    }

    [Test]
    public async Task Historical_reads_leave_capacity_for_latest_state(
        [Values(false, true)] bool holdHeader, [Values(false, true)] bool byHash)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 300)
        {
            HistoricalGate = holdHeader ? null : new(TaskCreationOptions.RunContinuationsAsynchronously),
            HistoricalHeaderGate = holdHeader ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null,
        };
        provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("historical block"), provider.Head.StateRoot);
        JsonElement historical = Parameters(AccountAddress.ToString(),
            byHash ? provider.HistoricalHeader.Hash!.ToString() : "0x12b");
        Task<object>[] requests = Enumerable.Range(0, 8)
            .Select(_ => provider.Rpc.InvokeAsync("eth_getBalance", historical, CancellationToken.None)).ToArray();

        try
        {
            int admitted = holdHeader
                ? (byHash ? provider.HeaderByHashFetches : provider.CanonicalHeaderFetches)
                : provider.HistoricalReads;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(admitted, Is.EqualTo(2));
                Assert.That(requests.Skip(2).All(static request => !request.IsCompleted), Is.True);
            }
            object latest = await provider.Rpc.InvokeAsync("eth_getBalance",
                Parameters(AccountAddress.ToString(), "latest"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(latest, Is.EqualTo("0x7b"));
        }
        finally
        {
            provider.HistoricalGate?.TrySetResult();
            provider.HistoricalHeaderGate?.TrySetResult();
            object[] results = await Task.WhenAll(requests);
            Assert.That(results, Is.All.EqualTo("0x7b"));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Historical_wallet_bursts_complete_in_two_request_waves([Values] bool byHash, CancellationToken token)
    {
        TaskCompletionSource firstWave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondWave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<int> started = Channel.CreateUnbounded<int>();
        using Provider provider = new(new Account(7, 123), headNumber: 300)
        {
            HistoricalGate = firstWave,
            HistoricalReadStarts = started.Writer,
        };
        provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("historical wallet block"), provider.Head.StateRoot);
        JsonElement parameters = Parameters(AccountAddress.ToString(),
            byHash ? new { blockHash = provider.HistoricalHeader.Hash!.ToString(), requireCanonical = true } : "0x12b");
        Task<object>[] requests = Enumerable.Range(0, 4)
            .Select(_ => provider.Rpc.InvokeAsync("eth_getBalance", parameters, token)).ToArray();
        try
        {
            await started.Reader.ReadAsync(token);
            await started.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.HistoricalReads, Is.EqualTo(2));
                Assert.That(requests, Has.All.Property(nameof(Task.IsCompleted)).False);
            }

            provider.HistoricalGate = secondWave;
            firstWave.SetResult();
            await Task.WhenAll(requests.Take(2));
            await started.Reader.ReadAsync(token);
            await started.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.HistoricalReads, Is.EqualTo(4));
                Assert.That(requests.Skip(2), Has.All.Property(nameof(Task.IsCompleted)).False);
            }
        }
        finally
        {
            firstWave.TrySetResult();
            secondWave.TrySetResult();
            object[] results = await Task.WhenAll(requests);
            Assert.That(results, Is.All.EqualTo("0x7b"));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Cancelled_queued_historical_reads_do_not_release_an_unacquired_slot([Values] bool byHash, CancellationToken token)
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Provider provider = new(new Account(7, 123), headNumber: 300) { HistoricalGate = release };
        provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("queued historical wallet block"), provider.Head.StateRoot);
        JsonElement parameters = Parameters(AccountAddress.ToString(),
            byHash ? new { blockHash = provider.HistoricalHeader.Hash!.ToString(), requireCanonical = true } : "0x12b");
        Task<object>[] active = [provider.Rpc.InvokeAsync("eth_getBalance", parameters, token),
            provider.Rpc.InvokeAsync("eth_getBalance", parameters, token)];
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<object> queued = provider.Rpc.InvokeAsync("eth_getBalance", parameters, caller.Token);
        Task<object>? replacement = null;
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.HistoricalReads, Is.EqualTo(2));
                Assert.That(queued.IsCompleted, Is.False);
            }
            await caller.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            replacement = provider.Rpc.InvokeAsync("eth_getBalance", parameters, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(replacement.IsCompleted, Is.False);
                Assert.That(provider.HistoricalReads, Is.EqualTo(2));
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(active);
            if (replacement is not null) Assert.That(await replacement, Is.EqualTo("0x7b"));
        }
    }

    [Test]
    public async Task Cancelled_historical_header_lookup_releases_capacity([Values(false, true)] bool byHash)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 300)
        {
            HistoricalGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
            HistoricalHeaderGate = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        provider.HistoricalHeader = Provider.CreateHeader(299, Keccak.Compute("historical block"), provider.Head.StateRoot);
        JsonElement parameters = Parameters(AccountAddress.ToString(),
            byHash ? provider.HistoricalHeader.Hash!.ToString() : "0x12b");
        using CancellationTokenSource cancellation = new();

        Task<object> interrupted = provider.Rpc.InvokeAsync("eth_getBalance", parameters, cancellation.Token);
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await interrupted);
        provider.HistoricalHeaderGate.SetResult();

        Task<object>[] next = [provider.Rpc.InvokeAsync("eth_getBalance", parameters, CancellationToken.None),
            provider.Rpc.InvokeAsync("eth_getBalance", parameters, CancellationToken.None)];
        try { Assert.That(provider.HistoricalReads, Is.EqualTo(2)); }
        finally
        {
            provider.HistoricalGate.SetResult();
            await Task.WhenAll(next);
        }
    }

    [Test]
    public async Task Block_history_remains_available_at_256_ancestors([Values(false, true)] bool byHash)
    {
        using Provider provider = new(new Account(7, 123), headNumber: 300);
        provider.HistoricalHeader = Provider.CreateHeader(44, Keccak.Compute("historical block"), provider.Head.StateRoot);

        JsonElement block = (JsonElement)await provider.Rpc.InvokeAsync(byHash ? "eth_getBlockByHash" : "eth_getBlockByNumber",
            byHash ? Parameters(provider.HistoricalHeader.Hash!.ToString(), false) : Parameters("0x2c", false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(provider.HistoricalHeader.Hash!.ToString()));
            Assert.That(provider.BlockFetches, Is.EqualTo(1));
        }
    }

    [TestCase("eth_call", "[]", -32602)]
    [TestCase("eth_getBalance", "[]", -32602)]
    [TestCase("eth_getBalance", "[\"0x12\",\"finalized\"]", -32602)]
    [TestCase("eth_getStorageAt", "[\"0x1234567890123456789012345678901234567890\",\"0x10000000000000000000000000000000000000000000000000000000000000000\",\"finalized\"]", -32602)]
    [TestCase("eth_getBalance", "[\"0x1234567890123456789012345678901234567890\",{\"blockNumber\":\"0xa\",\"blockHash\":\"0x00\"}]", -32602)]
    public async Task Invalid_requests_do_not_reach_provider(string method, string json, int error)
    {
        using Provider provider = new(new Account(7, 123));
        using JsonDocument parameters = JsonDocument.Parse(json);

        await AssertRpcErrorAsync(provider, method, parameters.RootElement, error);
        Assert.That(provider.Requests, Is.Empty);
    }

    [TestCase("eth_chainId", "0x1")]
    [TestCase("eth_blockNumber", "0xa")]
    public async Task Local_metadata_does_not_reach_provider(string method, string expected)
    {
        using Provider provider = new(new Account(7, 123));

        object actual = await provider.Rpc.InvokeAsync(method, Parameters(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(provider.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task Snapshot_is_captured_once_before_fetch()
    {
        using Provider provider = new(new Account(7, 123));
        int reads = 0;
        using RpcBackend rpc = new(provider, () => ++reads == 1 ? provider.Head : throw new InvalidOperationException("Snapshot read twice."), 1);

        object balance = await rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "finalized"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(balance, Is.EqualTo("0x7b"));
            Assert.That(reads, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Cancellation_reaches_execution_fetch()
    {
        using Provider provider = new(new Account(7, 123)) { Cancel = true };
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(async () => await provider.Rpc.InvokeAsync("eth_getBalance", Parameters(AccountAddress.ToString(), "finalized"), cancellation.Token));
    }

    private static async Task AssertRpcErrorAsync(Provider provider, string method, JsonElement parameters, int code)
    {
        RpcException? exception = await Assert.ThrowsAsync<RpcException>(async () => await provider.Rpc.InvokeAsync(method, parameters, CancellationToken.None));
        Assert.That(exception!.Code, Is.EqualTo(code));
    }

    private static void AssertFinalizedRequest((string Kind, Hash256? BlockHash) request, string kind)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Kind, Is.EqualTo(kind));
            Assert.That(request.BlockHash, Is.EqualTo(BlockHash));
        }
    }

    private static JsonElement Parameters(params object?[] values) => JsonSerializer.SerializeToElement(values);

    [Test]
    public async Task Exported_proof_can_be_verified_against_the_authenticated_root([Values] bool tamper,
        [Values("0x01", "0x07081a045c3dbf2e63b62a407ef205e7586e2629d2e2b95ff093308ca0ff3727")] string keyText)
    {
        UInt256 key = new(Convert.FromHexString(keyText.AsSpan(2)), isBigEndian: true);
        byte[] leaf = Leaf(Keccak.Compute(key.ToBigEndian()), Rlp.Encode((UInt256)42));
        using Provider provider = new(new Account(7, 123, Keccak.Compute(leaf), Keccak.OfAnEmptyString), leaf) { TamperProof = tamper };
        JsonElement parameters = Parameters(AccountAddress.ToString(), new[] { keyText }, "finalized");
        if (tamper) { await AssertRpcErrorAsync(provider, "eth_getProof", parameters, -32000); return; }
        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync("eth_getProof", parameters, CancellationToken.None);
        byte[][] accountProof = result.GetProperty("accountProof").EnumerateArray()
            .Select(static item => Convert.FromHexString(item.GetString()!.AsSpan(2))).ToArray();
        byte[][] slotProof = result.GetProperty("storageProof")[0].GetProperty("proof").EnumerateArray()
            .Select(static item => Convert.FromHexString(item.GetString()!.AsSpan(2))).ToArray();
        Account account = ExecutionProofVerifier.VerifyAccount(provider.Head.StateRoot, AccountAddress, accountProof);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("balance").GetString(), Is.EqualTo("0x7b"));
            Assert.That(result.GetProperty("storageProof")[0].GetProperty("key").GetString(), Is.EqualTo("0x" + Convert.ToHexString(key.ToBigEndian()).ToLowerInvariant()));
            Assert.That(ExecutionProofVerifier.VerifyStorage(account.StorageRoot, key, slotProof), Is.EqualTo((UInt256)42));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Transaction_rpc_NativeHistory_RendersTheVerifiedEnvelope()
    {
        RollupXSchedule schedule = new(2, 6, new(1, 1, Keccak.Zero, 12, Keccak.Zero), 12);
        EezChainRules rules = EezChainRules.NativeRollupX(schedule, Address.FromNumber(1));
        EezExecutionRules.RegisterRpcTransactionTypes(rules);
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
        using Provider provider = new(new Account(7, 123));
        Hash256 historyHash = Keccak.Compute("history block");
        NativeHistoryTransaction transaction = new(NativeHistoryEnvelope.CreateBlocks(901, [new(32, historyHash.ValueHash256)]));
        Hash256 transactionHash = transaction.Hash = transaction.CalculateHash();
        provider.Transactions = [transaction];
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);

        JsonElement byHash = (JsonElement)await provider.Rpc.InvokeAsync("eth_getTransactionByHash",
            Parameters(transactionHash.ToString()), CancellationToken.None);
        JsonElement byIndex = (JsonElement)await provider.Rpc.InvokeAsync("eth_getTransactionByBlockNumberAndIndex",
            Parameters("finalized", "0x0"), CancellationToken.None);
        JsonElement block = (JsonElement)await provider.Rpc.InvokeAsync("eth_getBlockByNumber",
            Parameters("finalized", true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonElement.DeepEquals(byHash, byIndex), Is.True);
            Assert.That(JsonElement.DeepEquals(byHash, block.GetProperty("transactions")[0]), Is.True);
            Assert.That(byHash.GetProperty("type").GetString(), Is.EqualTo("0x46"));
            Assert.That(byHash.GetProperty("blockHash").GetString(), Is.EqualTo(BlockHash.ToString()));
            Assert.That(byHash.GetProperty("blocks")[0].GetProperty("blockHash").GetString(), Is.EqualTo(historyHash.ToString()));
        }
    }

    [Test]
    public async Task Hash_lookup_renders_only_authenticated_transactions_and_receipts([Values] bool receipt)
    {
        using Provider provider = new(new Account(7, 123));
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { Nonce = 2, GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction, true);
        transaction.Hash = transaction.CalculateHash();
        provider.Transactions = [transaction];
        provider.Receipts = [new TxReceipt { TxType = transaction.Type, StatusCode = 1, GasUsedTotal = 21_000, Logs = [] }];
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header), provider.Receipts, new ReceiptMessageDecoder());

        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync(receipt ? "eth_getTransactionReceipt" : "eth_getTransactionByHash",
            Parameters(transaction.Hash.ToString()), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty(receipt ? "transactionHash" : "hash").GetString(), Is.EqualTo(transaction.Hash.ToString()));
            Assert.That(result.GetProperty("blockHash").GetString(), Is.EqualTo(BlockHash.ToString()));
        }
    }

    [Test]
    public async Task Transaction_lookup_by_index_restores_an_evicted_hash_location([Values] bool receipt)
    {
        const ulong blockNumber = 20_000_010;
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction);
        Hash256 hash = transaction.Hash = transaction.CalculateHash();
        LookupSource source = new(transaction, blockNumber);
        using RpcBackend rpc = new(source, () => source.Finalized, 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Latest, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        ExecutionData data = (ExecutionData)typeof(RpcBackend).GetField("_data", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rpc)!;
        BoundedMemoryCache index = TransactionIndex(data);

        string blockSelector = RpcBackend.Quantity(blockNumber);
        JsonElement block = (JsonElement)await rpc.InvokeAsync("eth_getBlockByNumber", Parameters(blockSelector, false), CancellationToken.None);
        Assert.That(data.TryLocateTransaction(hash, out _), Is.True);
        string blockHash = block.GetProperty("hash").GetString()!;
        object blockIndexKey = (new Hash256(blockHash), "transactions");
        Assert.That(index.TryGetValue(blockIndexKey, out HashSet<Hash256>? _), Is.True);
        // Retain the later block membership entry (1,152 bytes) while evicting the older hash location.
        index.Set("pressure", 0, BoundedMemoryCache.Capacity - 1_152);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(data.TryLocateTransaction(hash, out _), Is.False);
            Assert.That(index.TryGetValue(blockIndexKey, out HashSet<Hash256>? _), Is.True);
        }

        JsonElement byIndex = (JsonElement)await rpc.InvokeAsync("eth_getTransactionByBlockNumberAndIndex",
            Parameters(blockSelector, "0x0"), CancellationToken.None);
        Assert.That(byIndex.GetProperty("hash").GetString(), Is.EqualTo(hash.ToString()));

        // The block is inside the authenticated history but older than the fallback hash scan.
        JsonElement byHash = (JsonElement)await rpc.InvokeAsync(receipt ? "eth_getTransactionReceipt" : "eth_getTransactionByHash",
            Parameters(hash.ToString()), CancellationToken.None);
        Assert.That(byHash.ValueKind, Is.EqualTo(JsonValueKind.Object));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(byHash.GetProperty(receipt ? "transactionHash" : "hash").GetString(), Is.EqualTo(hash.ToString()));
            Assert.That(byHash.GetProperty("blockHash").GetString(), Is.EqualTo(blockHash));
        }
    }

    [Test]
    public async Task Fee_history_rewards_seed_the_index_for_transactions_outside_the_recent_hash_scan([Values] bool receipt)
    {
        const ulong blockNumber = 20_000_010;
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction);
        Hash256 hash = transaction.Hash = transaction.CalculateHash();
        LookupSource source = new(transaction, blockNumber);
        using RpcBackend rpc = new(source, () => source.Finalized, 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Latest, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        string method = receipt ? "eth_getTransactionReceipt" : "eth_getTransactionByHash";
        JsonElement lookup = Parameters(hash.ToString());
        CancellationToken token = TestContext.CurrentContext.CancellationToken;

        JsonElement excluded = (JsonElement)await rpc.InvokeAsync(method, lookup, token);
        Assert.That(excluded.ValueKind, Is.EqualTo(JsonValueKind.Null));
        await rpc.InvokeAsync("eth_feeHistory", Parameters("0x1", RpcBackend.Quantity(blockNumber), new double[] { 50 }), token);
        JsonElement indexed = (JsonElement)await rpc.InvokeAsync(method, lookup, token);

        Assert.That(indexed.GetProperty("blockNumber").GetString(), Is.EqualTo(RpcBackend.Quantity(blockNumber)));
    }

    [Test]
    public async Task Polling_an_unincluded_transaction_skips_indexed_bodies([Values] bool receipt)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction);
        transaction.Hash = transaction.CalculateHash();
        LookupSource source = new(transaction);
        using RpcBackend rpc = new(source, () => source.Finalized, 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Latest, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        string method = receipt ? "eth_getTransactionReceipt" : "eth_getTransactionByHash";
        JsonElement parameters = Parameters(Keccak.Compute("not included yet").ToString());

        Assert.That(((JsonElement)await rpc.InvokeAsync(method, parameters, CancellationToken.None)).ValueKind, Is.EqualTo(JsonValueKind.Null));
        int reads = source.BlockReads;
        Assert.That(reads, Is.GreaterThan(0));
        await rpc.InvokeAsync(method, parameters, CancellationToken.None);
        Assert.That(source.BlockReads, Is.EqualTo(reads));
        source.AppendEmptyHead();
        await rpc.InvokeAsync(method, parameters, CancellationToken.None);
        Assert.That(source.BlockReads, Is.EqualTo(reads + 1));
        source.Reorg();
        await rpc.InvokeAsync(method, parameters, CancellationToken.None);
        Assert.That(source.BlockReads, Is.GreaterThan(reads + 1), "A reorganization changes the authenticated cache keys.");
    }

    [Test]
    public async Task Hash_lookup_finds_optimistic_ancestors_and_rejects_a_reorged_index_entry([Values] bool receipt,
        [Values(20_000_060UL, 20_000_099UL)] ulong transactionBlock)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction);
        transaction.Hash = transaction.CalculateHash();
        LookupSource source = new(transaction, transactionBlock, 20_000_050);
        using RpcBackend rpc = new(source, () => source.Finalized, 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => source.Latest, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        string method = receipt ? "eth_getTransactionReceipt" : "eth_getTransactionByHash";
        JsonElement parameters = Parameters(transaction.Hash.ToString());

        JsonElement before = (JsonElement)await rpc.InvokeAsync(method, parameters, CancellationToken.None);
        Assert.That(before.GetProperty("blockNumber").GetString(), Is.EqualTo(RpcBackend.Quantity(transactionBlock)));
        int priorReads = source.BlockReads;
        source.Reorg();
        JsonElement after = (JsonElement)await rpc.InvokeAsync(method, parameters, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(source.CanonicalReads, Is.GreaterThan(0));
            Assert.That(source.BlockReads - priorReads, Is.LessThanOrEqualTo(66));
        }
    }

    [Test]
    public async Task Fee_history_uses_receipt_gas_weighted_tips_and_shared_next_base_fee()
    {
        using Provider provider = new(new Account(7, 123), headNumber: 20_000_000);
        provider.Header.BaseFeePerGas = 100;
        provider.Header.GasUsed = 15_000_000;
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction first = new() { Nonce = 2, GasLimit = 21_000, GasPrice = 102, To = AccountAddress };
        Transaction second = new() { Nonce = 3, GasLimit = 63_000, GasPrice = 110, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, first, true);
        new EthereumEcdsa(1).Sign(key, second, true);
        first.Hash = first.CalculateHash();
        second.Hash = second.CalculateHash();
        provider.Transactions = [first, second];
        provider.Receipts = [new TxReceipt { TxType = first.Type, GasUsedTotal = 21_000, Logs = [] },
            new TxReceipt { TxType = second.Type, GasUsedTotal = 84_000, Logs = [] }];
        provider.Header.TxRoot = TxTrie.CalculateRoot(provider.Transactions);
        provider.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(provider.Header), provider.Receipts, new ReceiptMessageDecoder());

        JsonElement result = (JsonElement)await provider.Rpc.InvokeAsync("eth_feeHistory", Parameters("0x1", "finalized", new[] { 0, 25, 26, 100 }), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("baseFeePerGas").EnumerateArray().Select(static item => item.GetString()), Is.EqualTo(new[] { "0x64", "0x64" }));
            Assert.That(result.GetProperty("gasUsedRatio")[0].GetDouble(), Is.EqualTo(0.5));
            Assert.That(result.GetProperty("reward")[0].EnumerateArray().Select(static item => item.GetString()), Is.EqualTo(new[] { "0x2", "0x2", "0xa", "0xa" }));
            Assert.That(await provider.Rpc.InvokeAsync("eth_maxPriorityFeePerGas", Parameters(), CancellationToken.None), Is.EqualTo("0xa"));
            Assert.That(await provider.Rpc.InvokeAsync("eth_gasPrice", Parameters(), CancellationToken.None), Is.EqualTo("0x6e"));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Fee_history_overlaps_bodies_and_receipt_windows_in_block_order(CancellationToken token)
    {
        const ulong first = 20_000_000;
        const ulong last = first + 4;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LogRangeSource source = new(first, last, transactionGasPrice: number => number)
        {
            BeforeBlockRead = (_, requestToken) => release.Task.WaitAsync(requestToken),
        };
        using RpcBackend rpc = new(source, () => source.Head(last), 1, specProvider: MainnetSpecProvider.Instance, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        Task<JsonElement> request = rpc.GetFeeHistoryAsync(5, JsonSerializer.SerializeToElement("finalized"), [50], token);
        ulong[] initialWindow = [first, first + 1, first + 2, first + 3];
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(source.BodyNumbers, Is.EqualTo(initialWindow));
                Assert.That(source.ReceiptWindows.SingleOrDefault(), Is.EqualTo(initialWindow));
                Assert.That(source.ReceiptReads, Is.EqualTo(4));
                Assert.That(request.IsCompleted, Is.False);
            }
            release.SetResult();
            JsonElement result = await request.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.GetProperty("oldestBlock").GetString(), Is.EqualTo(RpcBackend.Quantity(first)));
                Assert.That(result.GetProperty("reward").EnumerateArray().Select(row => row[0].GetString()),
                    Is.EqualTo(new[] { first, first + 1, first + 2, first + 3, last }.Select(number => RpcBackend.Quantity(number))));
                Assert.That(source.ReceiptWindows.Last(), Is.EqualTo(new[] { last }));
                Assert.That(source.ReceiptReads, Is.EqualTo(5));
            }
        }
        finally
        {
            release.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Fee_history_stops_and_drains_all_payload_waits([Values("body", "receipts", "caller")] string failure, CancellationToken token)
    {
        const ulong first = 20_000_000;
        const ulong last = first + 4;
        TaskCompletionSource reject = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        LogRangeSource source = new(first, last)
        {
            BeforeBlockRead = (number, requestToken) => ReadAsync(number, "body", requestToken),
            BeforeReceiptRead = (number, requestToken) => ReadAsync(number, "receipts", requestToken),
        };
        using RpcBackend rpc = new(source, () => source.Head(last), 1, specProvider: MainnetSpecProvider.Instance, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<JsonElement> request = rpc.GetFeeHistoryAsync(5, JsonSerializer.SerializeToElement("finalized"), [50], caller.Token);
        try
        {
            Assert.That(Volatile.Read(ref active), Is.EqualTo(8));
            if (failure == "caller")
            {
                await caller.CancelAsync();
                await Assert.ThatAsync(async () => await request, Throws.InstanceOf<OperationCanceledException>());
            }
            else
            {
                reject.SetResult();
                await Assert.ThatAsync(async () => await request, Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("Invalid fixture payload."));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Volatile.Read(ref active), Is.Zero);
                Assert.That(source.BodyNumbers, Has.Count.EqualTo(4));
                Assert.That(source.ReceiptReads, Is.EqualTo(4));
            }
        }
        finally
        {
            await caller.CancelAsync();
            reject.TrySetResult();
            release.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task ReadAsync(ulong number, string kind, CancellationToken requestToken)
        {
            Interlocked.Increment(ref active);
            try
            {
                if (number == first && kind == failure)
                {
                    await reject.Task.WaitAsync(requestToken);
                    throw new InvalidDataException("Invalid fixture payload.");
                }
                await release.Task.WaitAsync(requestToken);
            }
            finally { Interlocked.Decrement(ref active); }
        }
    }

    [TestCase("0x0", new double[] { 50 })]
    [TestCase("0x1", new double[] { 51, 50 })]
    [TestCase("0x1", new double[] { -1 })]
    [TestCase("0x1", new double[] { 101 })]
    public async Task Invalid_fee_history_is_rejected_before_peer_requests(string count, double[] percentiles)
    {
        using Provider provider = new(new Account(7, 123));
        await AssertRpcErrorAsync(provider, "eth_feeHistory", Parameters(count, "finalized", percentiles), -32602);
        Assert.That(provider.BlockFetches, Is.Zero);
    }

    [Test]
    public async Task Signed_submission_is_validated_locally_before_relay([Values("valid", "wrong-chain", "nonce", "balance", "trailing")] string scenario)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        using Provider provider = new(new Account(7, (UInt256)(scenario == "balance" ? 0 : 1_000_000_000)), headNumber: 20_000_000, accountAddress: key.Address);
        Transaction transaction = new() { Nonce = scenario == "nonce" ? 6UL : 7UL, GasLimit = 21_000, GasPrice = 2, To = AccountAddress, Value = 3 };
        new EthereumEcdsa(scenario == "wrong-chain" ? 2UL : 1UL).Sign(key, transaction, true);
        transaction.Hash = transaction.CalculateHash();
        byte[] encoded = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        if (scenario == "trailing") encoded = [.. encoded, 0];
        JsonElement parameters = Parameters("0x" + Convert.ToHexString(encoded).ToLowerInvariant());
        if (scenario == "valid")
        {
            object submittedHash = await provider.Rpc.InvokeAsync("eth_sendRawTransaction", parameters, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(submittedHash, Is.EqualTo(transaction.Hash.ToString()));
                Assert.That(provider.Broadcasts.Single().SenderAddress, Is.EqualTo(key.Address));
            }
        }
        else
        {
            await AssertRpcErrorAsync(provider, "eth_sendRawTransaction", parameters, -32003);
            Assert.That(provider.Broadcasts, Is.Empty);
        }
    }

    [TestCase("timeout", 4)]
    [TestCase("after-pending", 4)]
    [TestCase("unready", 5)]
    [TestCase("pending-balance", 5)]
    [TestCase("gap", 6)]
    public async Task Synchronous_submission_reports_timeout_or_unreadiness_over_rpc(string outcome, int code)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        using BoundedTransactionRelay relay = new();
        using Provider provider = new(new Account(7, outcome == "unready" ? UInt256.Zero : 1_000_000), headNumber: 20_000_000, accountAddress: key.Address)
        {
            TransactionRelay = relay,
        };
        if (outcome is "after-pending" or "pending-balance")
        {
            // An announced local transaction at the state nonce, leaving 999_999 or 20_000 of the balance.
            Transaction pending = new() { Nonce = 7, Value = (UInt256)(outcome == "after-pending" ? 1 : 980_000), SenderAddress = key.Address, Hash = Keccak.Compute(outcome) };
            relay.AddVerified(pending);
            relay.TryMarkAnnounced(pending.Hash);
        }
        Transaction transaction = new() { Nonce = outcome == "timeout" || outcome == "unready" ? 7UL : 8UL, GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction, true);
        byte[] encoded = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);

        RpcException? error = await Assert.ThrowsAsync<RpcException>(async () =>
            await provider.Rpc.InvokeAsync("eth_sendRawTransactionSync", Parameters("0x" + Convert.ToHexString(encoded), 5), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Code, Is.EqualTo(code));
            Assert.That(error!.RevertData, Is.EqualTo(outcome == "gap" ? "0x7" : transaction.CalculateHash().ToString()));
            Assert.That(provider.Broadcasts, Has.Count.EqualTo(code == 4 ? 1 : 0));
        }
    }

    [CancelAfter(10_000)]
    [TestCase(120_000, 60_000)]
    [TestCase("0xea60", 60_000)]
    [TestCase("0x2a", 42)]
    [TestCase(0, 20_000)]
    [TestCase(null, 20_000)]
    public async Task Synchronous_submission_binds_and_caps_the_receipt_wait(object? requested, int expected, CancellationToken token)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        using Provider provider = new(new Account(7, 1_000_000), headNumber: 20_000_000, accountAddress: key.Address);
        Transaction transaction = new() { Nonce = 7, GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction, true);
        byte[] encoded = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        ConsensusTests.RepairClock clock = new();
        TaskCompletionSource nextHead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using RpcBackend rpc = new(provider, () => provider.Head, 1, specProvider: MainnetSpecProvider.Instance,
            getLatestHead: () => provider.Head, getNextHeadChange: () => nextHead.Task, timeProvider: clock, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        using CancellationTokenSource cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<object> request = rpc.InvokeAsync("eth_sendRawTransactionSync", Parameters("0x" + Convert.ToHexString(encoded), requested), cleanup.Token);

        try
        {
            await clock.WaitForTimersAsync(1).WaitAsync(token);
            bool early = clock.Advance(TimeSpan.FromMilliseconds(expected - 1));
            bool due = clock.Advance(TimeSpan.FromMilliseconds(1));
            RpcException? error = await Assert.ThrowsAsync<RpcException>(async () => await request.WaitAsync(token));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(early, Is.False);
                Assert.That(due, Is.True);
                Assert.That(error!.Code, Is.EqualTo(4));
                Assert.That(error.Message, Does.Contain($"within {expected}ms"));
            }
        }
        finally
        {
            cleanup.Cancel();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Synchronous_submission_finds_a_receipt_at_the_new_authenticated_head([Values] bool unavailableOnce)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        Transaction transaction = new() { Nonce = 7, GasLimit = 21_000, GasPrice = 2, To = AccountAddress };
        new EthereumEcdsa(1).Sign(key, transaction, true);
        transaction.Hash = transaction.CalculateHash();
        byte[] encoded = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        LogRangeSource headers = new(20_000_000, 20_000_001);
        VerifiedHead start = headers.Head(20_000_000);
        VerifiedHead next = headers.Head(20_000_001);
        VerifiedHead latest = start;
        BlockHeader newHeader = headers[20_000_001].Header.Clone();
        newHeader.GasUsed = 21_000;
        Block included = new(newHeader, new BlockBody([transaction], [], []));
        IExecutionStateSource source = Substitute.For<IExecutionStateSource>();
        CancellationToken token = CancellationToken.None;
        source.GetAccountAsync(start, key.Address, Arg.Any<CancellationToken>()).Returns(new Account(7, 1_000_000));
        source.GetPendingAccount(Arg.Any<Address>(), Arg.Any<Account>(), Arg.Any<ulong>()).Returns(call => call.ArgAt<Account>(1));
        source.GetHeaderAsync(start, Arg.Any<CancellationToken>()).Returns(headers[20_000_000].Header);
        source.GetHeaderAsync(next, Arg.Any<CancellationToken>()).Returns(newHeader);
        source.GetRecentHeadersAsync(newHeader, 2, Arg.Any<CancellationToken>()).Returns(new[] { headers[20_000_000].Header, newHeader });
        if (unavailableOnce)
            source.GetBlockAsync(newHeader, Arg.Any<CancellationToken>()).Returns(
                Task.FromException<Block>(new RpcException(-32000, "No execution peer supplied authenticated block data.")), Task.FromResult(included));
        else source.GetBlockAsync(newHeader, Arg.Any<CancellationToken>()).Returns(included);
        source.GetReceiptsAsync(newHeader, Arg.Any<CancellationToken>(), 1).Returns(new[] { new TxReceipt { StatusCode = 1, GasUsedTotal = 21_000, Logs = [] } });
        source.BroadcastTransactionAsync(Arg.Any<MempoolTransaction>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            latest = next;
            return Task.CompletedTask;
        });
        using RpcBackend rpc = new(source, () => start, 1, specProvider: MainnetSpecProvider.Instance, getLatestHead: () => latest, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement receipt = JsonElement.Parse((await rpc.SendRawTransactionSyncAsync(encoded, 2_000, token)).Utf8Json);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.GetProperty("transactionHash").GetString(), Is.EqualTo(transaction.Hash.ToString()));
            Assert.That(receipt.GetProperty("blockHash").GetString(), Is.EqualTo(next.BlockHash.ToString()));
            Assert.That(receipt.GetProperty("status").GetString(), Is.EqualTo("0x1"));
        }
    }

    [Test]
    public void Pending_nonce_advances_only_over_contiguous_local_unkeyed_submissions()
    {
        using BoundedTransactionRelay relay = new();
        Hash256 first = Keccak.Compute("pending first");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(relay.AddVerified(new Transaction { Nonce = 8, Value = 60, SenderAddress = AccountAddress, Hash = first }), Is.True);
            Assert.That(relay.AddVerified(new Transaction { Nonce = 8, Value = 60, SenderAddress = AccountAddress, Hash = first }), Is.False);
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 120)).Nonce, Is.EqualTo(7));
            Assert.That(relay.TryMarkAnnounced(first), Is.True);
            Assert.That(relay.TryMarkAnnounced(first), Is.False);
        }
        Hash256 preceding = Keccak.Compute("pending preceding");
        relay.AddVerified(new Transaction { Nonce = 7, Value = 60, SenderAddress = AccountAddress, Hash = preceding });
        relay.AddVerified(new Transaction { Nonce = 9, SenderAddress = Address.Zero, Hash = Keccak.Compute("pending other") });
        relay.AddVerified(new Transaction { Nonce = 9, SenderAddress = AccountAddress, Hash = Keccak.Compute("pending keyed"), NonceKeys = [1] });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 120)).Nonce, Is.EqualTo(7));
            Assert.That(relay.TryMarkAnnounced(preceding), Is.True);
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 120)).Nonce, Is.EqualTo(9));
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 119)).Nonce, Is.EqualTo(8));
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(9, 120)).Nonce, Is.EqualTo(9));
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(10, 120)).Nonce, Is.EqualTo(10));
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 120)).Balance, Is.EqualTo((UInt256)0));
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 120), nonceLimit: 8).Nonce, Is.EqualTo(8));
            Assert.That(relay.GetPendingAccount(AccountAddress, new Account(7, 120), nonceLimit: 8).Balance, Is.EqualTo((UInt256)60));
        }
    }

    [Test]
    public async Task Signed_submission_follows_send_policy_rules_before_relay([Values("none", "listed", "unlisted", "over-value")] string rules)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        using Provider provider = new(new Account(7, (UInt256)1_000_000_000), headNumber: 20_000_000, accountAddress: key.Address);
        string rulesPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.rules");
        await File.WriteAllTextAsync(rulesPath, rules switch
        {
            "listed" => $"from {key.Address}\nto {AccountAddress} 3\n",
            "over-value" => $"from {key.Address}\nto {AccountAddress} 2\n",
            _ => $"from {key.Address}\n",
        });
        try
        {
            using RpcBackend rpc = provider.CreateRpc(sendPolicy: rules == "none" ? null : new SendPolicyRelay(rulesPath, 1, LimboLogs.Instance));
            Transaction transaction = new() { Nonce = 7, GasLimit = 21_000, GasPrice = 2, To = AccountAddress, Value = 3 };
            new EthereumEcdsa(1).Sign(key, transaction, true);
            transaction.Hash = transaction.CalculateHash();
            JsonElement parameters = Parameters("0x" + Convert.ToHexString(TxDecoder.Instance.Encode(transaction,
                RlpBehaviors.SkipTypedWrapping)).ToLowerInvariant());
            if (rules is "none" or "listed")
            {
                object submittedHash = await rpc.InvokeAsync("eth_sendRawTransaction", parameters, CancellationToken.None);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(submittedHash, Is.EqualTo(transaction.Hash.ToString()));
                    Assert.That(provider.Broadcasts.Single().SenderAddress, Is.EqualTo(key.Address));
                }
            }
            else
            {
                RpcException? exception = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_sendRawTransaction", parameters, CancellationToken.None));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(exception!.Code, Is.EqualTo(-32003));
                    Assert.That(exception.Message, Does.Contain("send policy"));
                    Assert.That(provider.Broadcasts, Is.Empty);
                }
            }
        }
        finally { File.Delete(rulesPath); }
    }

    [Test]
    public async Task Failed_relay_releases_the_send_policy_cap_reservation([Values] bool relayFails)
    {
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        using Provider provider = new(new Account(7, (UInt256)1_000_000_000), headNumber: 20_000_000, accountAddress: key.Address);
        string rulesPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.rules");
        await File.WriteAllTextAsync(rulesPath, $"from {key.Address}\nto {AccountAddress} 3\ncap 42003 3600\n");
        try
        {
            using RpcBackend rpc = provider.CreateRpc(sendPolicy: new SendPolicyRelay(rulesPath, 1, LimboLogs.Instance));
            JsonElement Submit(ulong nonce)
            {
                Transaction transaction = new() { Nonce = nonce, GasLimit = 21_000, GasPrice = 2, To = AccountAddress, Value = 3 };
                new EthereumEcdsa(1).Sign(key, transaction, true);
                return Parameters("0x" + Convert.ToHexString(TxDecoder.Instance.Encode(transaction,
                    RlpBehaviors.SkipTypedWrapping)).ToLowerInvariant());
            }

            if (relayFails)
            {
                provider.BroadcastFailure = new RpcException(-32000, "No peers.");
                RpcException? failure = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_sendRawTransaction", Submit(7), CancellationToken.None));
                Assert.That(failure!.Code, Is.EqualTo(-32000));
                provider.BroadcastFailure = null;
            }
            else await rpc.InvokeAsync("eth_sendRawTransaction", Submit(7), CancellationToken.None);

            if (relayFails)
            {
                await rpc.InvokeAsync("eth_sendRawTransaction", Submit(8), CancellationToken.None);
                Assert.That(provider.Broadcasts.Single().Nonce, Is.EqualTo(8));
            }
            else
            {
                RpcException? refused = await Assert.ThrowsAsync<RpcException>(async () => await rpc.InvokeAsync("eth_sendRawTransaction", Submit(8), CancellationToken.None));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(refused!.Message, Does.Contain("over 'cap 42003 3600'"));
                    Assert.That(provider.Broadcasts.Single().Nonce, Is.EqualTo(7));
                }
            }
        }
        finally
        {
            File.Delete(rulesPath);
            File.Delete(rulesPath + ".journal");
        }
    }

    [Test]
    public async Task Blob_submission_validates_kzg_sidecar_before_relay([Values] bool tamper)
    {
        await KzgPolynomialCommitments.InitializeAsync(Nethermind.Logging.LimboLogs.Instance.GetClassLogger<RpcBackendTests>());
        IBlobProofsManager proofs = IBlobProofsManager.For(ProofVersion.V1);
        ShardBlobNetworkWrapper wrapper = proofs.AllocateWrapper(new byte[131_072]);
        proofs.ComputeProofsAndCommitments(wrapper);
        byte[][] hashes = proofs.ComputeHashes(wrapper);
        if (tamper) wrapper.Proofs[0] ^= 1;
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        using Provider provider = new(new Account(7, (UInt256)1_000_000_000), headNumber: 20_000_000, accountAddress: key.Address);
        provider.Header.Timestamp = 1_800_000_000;
        provider.Header.ExcessBlobGas = 0;
        provider.Header.BlobGasUsed = 0;
        Transaction transaction = new()
        {
            Type = TxType.Blob,
            ChainId = 1,
            Nonce = 7,
            GasLimit = 21_000,
            DecodedMaxFeePerGas = 10,
            GasPrice = 2,
            MaxFeePerBlobGas = 2,
            To = Address.Zero,
            BlobVersionedHashes = hashes,
        };
        new EthereumEcdsa(1).Sign(key, transaction);
        transaction.Hash = transaction.CalculateHash();
        byte[] encoded = MempoolTxDecoder.Instance.Encode(new MempoolTransaction(transaction, wrapper), RlpBehaviors.SkipTypedWrapping);
        JsonElement parameters = Parameters("0x" + Convert.ToHexString(encoded).ToLowerInvariant());
        if (tamper)
        {
            await AssertRpcErrorAsync(provider, "eth_sendRawTransaction", parameters, -32003);
            Assert.That(provider.Broadcasts, Is.Empty);
        }
        else
        {
            object submittedHash = await provider.Rpc.InvokeAsync("eth_sendRawTransaction", parameters, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(submittedHash, Is.EqualTo(transaction.Hash.ToString()));
                Assert.That(provider.Broadcasts.Single().NetworkWrapper, Is.TypeOf<ShardBlobNetworkWrapper>());
            }
        }
    }

    private sealed class LogRangeSource : IExecutionStateSource
    {
        private readonly Dictionary<ulong, Block> _blocks = [];
        private readonly Dictionary<Hash256, Block> _byHash = [];
        private readonly Dictionary<Hash256, TxReceipt[]> _receipts = [];
        private static readonly Hash256 Topic = Keccak.Compute("recent range log");
        internal readonly ConcurrentQueue<VerifiedHead> Anchors = new();
        internal readonly TaskCompletionSource AncestorsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? AncestorGate { get; init; }
        internal Func<BlockHeader, BlockHeader>? TransformHeader { get; set; }
        internal Func<Hash256[], Hash256[]>? TransformAncestors { get; set; }
        internal Func<ulong, CancellationToken, Task>? BeforeBlockRead { get; init; }
        internal Func<ulong, CancellationToken, Task>? BeforeReceiptRead { get; init; }
        internal readonly ConcurrentQueue<ulong> BodyNumbers = new();
        internal readonly Channel<ulong> ReceiptsCompleted = Channel.CreateUnbounded<ulong>();
        internal readonly ConcurrentQueue<ulong[]> ReceiptWindows = new();
        internal bool TamperReceipts { get; set; }
        internal int HeaderReads => Volatile.Read(ref _headerReads);
        private int _headerReads;
        private int _receiptReads;
        internal int ReceiptReads => Volatile.Read(ref _receiptReads);
        internal Block this[ulong number] => _blocks[number];

        internal LogRangeSource(ulong first = 300, ulong last = 325, bool signTransactions = false,
            Func<ulong, bool>? includeLogs = null, Func<ulong, UInt256>? transactionGasPrice = null)
        {
            using PrivateKey? key = signTransactions ? new("0x0000000000000000000000000000000000000000000000000000000000000001") : null;
            EthereumEcdsa signer = new(1);
            Hash256 parent = Keccak.Zero;
            for (ulong number = first; number <= last; number++)
            {
                Transaction[] transactions = new Transaction[2];
                TxReceipt[] receipts = new TxReceipt[2];
                for (int index = 0; index < 2; index++)
                {
                    Transaction transaction = new()
                    {
                        Nonce = (ulong)index,
                        To = AccountAddress,
                        Value = number,
                        GasLimit = 21_000,
                        GasPrice = transactionGasPrice?.Invoke(number) ?? UInt256.One,
                    };
                    if (key is not null) signer.Sign(key, transaction, true);
                    transaction.Hash = transaction.CalculateHash();
                    transactions[index] = transaction;
                    receipts[index] = new TxReceipt
                    {
                        TxType = transaction.Type,
                        StatusCode = 1,
                        GasUsedTotal = (ulong)((index + 1) * 21_000),
                        Logs = includeLogs is not null && !includeLogs(number) ? []
                            : [new LogEntry(Address.Zero, [0xfe], [Topic]), new LogEntry(AccountAddress, [(byte)(number % 256), (byte)index], [Topic])],
                    };
                }
                BlockHeader header = Provider.CreateHeader(number, Keccak.Zero, Keccak.Compute("range state"));
                header.ParentHash = parent;
                header.TxRoot = TxTrie.CalculateRoot(transactions);
                header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(header), receipts, new ReceiptMessageDecoder());
                header.GasUsed = 42_000;
                header.Bloom = new Bloom(receipts.SelectMany(receipt => receipt.Logs!).ToArray());
                header.Hash = parent = Keccak.Compute(Rlp.Encode(header));
                Block block = new(header, new BlockBody(transactions, [], []));
                _blocks.Add(number, block);
                _byHash.Add(header.Hash!, block);
                _receipts.Add(header.Hash!, receipts);
            }
        }

        internal VerifiedHead Head(ulong number) => new(100, number, _blocks[number].Hash!, _blocks[number].StateRoot!);

        internal void ReorgFrom(ulong first)
        {
            foreach (ulong number in _blocks.Keys.Where(number => number >= first).Order().ToArray())
            {
                Block before = _blocks[number];
                BlockHeader header = before.Header.Clone();
                if (number > first) header.ParentHash = _blocks[number - 1].Hash!;
                header.ExtraData = [1];
                Hash256 hash = Keccak.Compute(Rlp.Encode(header));
                header.Hash = hash;
                Block block = new(header, before.Body);
                _blocks[number] = block;
                _byHash.Add(hash, block);
                _receipts.Add(hash, _receipts[before.Hash!]);
            }
        }

        public Task<BlockHeader> GetHeaderAsync(VerifiedHead head, CancellationToken cancellationToken)
        {
            if (_blocks[head.Number].Hash != head.BlockHash) throw new InvalidDataException("Unknown authenticated head.");
            return GetHeaderByHashAsync(head.BlockHash, cancellationToken);
        }

        public Task<BlockHeader> GetHeaderByHashAsync(Hash256 hash, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _headerReads);
            BlockHeader header = _byHash[hash].Header;
            return Task.FromResult(TransformHeader?.Invoke(header) ?? header);
        }

        public async Task<Hash256[]> GetAncestorHashesAsync(VerifiedHead head, ulong firstNumber, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Anchors.Enqueue(head);
            AncestorsStarted.TrySetResult();
            if (AncestorGate is not null) await AncestorGate.Task.WaitAsync(cancellationToken);
            if (head.Number - firstNumber > 256 || _blocks[head.Number].Hash != head.BlockHash)
                throw new InvalidDataException("Ancestry must be bounded and anchored to the pinned head.");
            Hash256[] hashes = new Hash256[checked((int)(head.Number - firstNumber + 1))];
            for (int index = 0; index < hashes.Length; index++)
            {
                BlockHeader header = _blocks[firstNumber + (ulong)index].Header;
                if (index > 0 && header.ParentHash != hashes[index - 1]) throw new InvalidDataException("Broken fixture ancestry.");
                hashes[index] = header.Hash!;
            }
            return TransformAncestors?.Invoke(hashes) ?? hashes;
        }

        public async Task<Block> GetBlockAsync(BlockHeader header, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BodyNumbers.Enqueue(header.Number);
            if (BeforeBlockRead is not null) await BeforeBlockRead(header.Number, cancellationToken);
            Block block = _byHash[header.Hash!];
            ExecutionPeerTransport.VerifyBlockBody(header, block.Body);
            return block;
        }

        public Task<TxReceipt[]>[] GetReceiptsAsync(BlockHeader[] headers, CancellationToken cancellationToken)
        {
            ReceiptWindows.Enqueue(headers.Select(header => header.Number).ToArray());
            return headers.Select(header => GetReceiptsAsync(header, cancellationToken)).ToArray();
        }

        public async Task<TxReceipt[]> GetReceiptsAsync(BlockHeader header, CancellationToken cancellationToken, int? transactionCount = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _receiptReads);
            if (BeforeReceiptRead is not null) await BeforeReceiptRead(header.Number, cancellationToken);
            TxReceipt[] receipts = _receipts[header.Hash!];
            if (TamperReceipts)
            {
                receipts = [new TxReceipt(receipts[0]) { Logs = [new LogEntry(AccountAddress, [0xff], [Topic])] }, receipts[1]];
            }
            ExecutionPeerTransport.VerifyReceipts(header, receipts, MainnetSpecProvider.Instance);
            ReceiptsCompleted.Writer.TryWrite(header.Number);
            return receipts;
        }

        public Task<Account> GetAccountAsync(VerifiedHead head, Address address, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UInt256> GetStorageAsync(VerifiedHead head, Address address, Account account, UInt256 key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<byte[]> GetCodeAsync(Account account, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Provider : IExecutionStateSource, IDisposable
    {
        private readonly byte[] _accountLeaf;
        private readonly byte[] _storageLeaf;
        private readonly byte[] _code;
        private readonly ISpecProvider _specProvider;
        private readonly SemaphoreSlim _snapSlots = new(8);
        private readonly Lock _requestsLock = new();
        private int _historicalReads;

        public Provider(Account account, byte[]? storageLeaf = null, byte[]? code = null, ulong headNumber = 10,
            Address? accountAddress = null, ISpecProvider? specProvider = null)
        {
            _specProvider = specProvider ?? MainnetSpecProvider.Instance;
            _accountLeaf = Leaf(Keccak.Compute((accountAddress ?? AccountAddress).Bytes), AccountDecoder.Instance.Encode(account));
            _storageLeaf = storageLeaf ?? [];
            _code = code ?? [];
            Head = new VerifiedHead(100, headNumber, BlockHash, Keccak.Compute(_accountLeaf));
            LatestHead = Head;
            Header = new BlockHeader(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, UInt256.Zero,
                Head.Number, 30_000_000, 1_700_000_000, [])
            {
                Hash = BlockHash,
                StateRoot = Head.StateRoot,
                TxRoot = Keccak.EmptyTreeHash,
                ReceiptsRoot = Keccak.EmptyTreeHash,
                WithdrawalsRoot = Keccak.EmptyTreeHash,
            };
            Rpc = CreateRpc();
        }

        public RpcBackend Rpc { get; }
        public VerifiedHead Head { get; }
        public VerifiedHead? LatestHead { get; set; }
        public BoundedTransactionRelay? TransactionRelay { get; init; }
        public Account GetPendingAccount(Address address, Account account, ulong nonceLimit = ulong.MaxValue) =>
            TransactionRelay?.GetPendingAccount(address, account, nonceLimit) ?? account;
        public ulong? CurrentSlot { get; set; }
        public RpcBackend CreateRpc(EvmExecutor? calls = null, Func<VerifiedHead>? getHead = null,
            Func<CancellationToken, Task<VerifiedHead>>? waitForLatestHead = null, SendPolicyRelay? sendPolicy = null, IForkInfo? forkInfo = null) => new(this, getHead ?? (() => Head), 1,
            calls, _specProvider, () => LatestHead, head => head.IsFresh(CurrentSlot ?? head.Slot, 10),
            waitForLatestHead: waitForLatestHead, sendPolicy: sendPolicy, forkInfo: forkInfo, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);
        public BlockHeader Header { get; }
        public BlockHeader? HistoricalHeader { get; set; }
        public BlockHeader? OptimisticHeader { get; set; }
        public BlockHeader? CanonicalHistoricalHeader { get; private set; }
        public VerifiedHead? LastCanonicalAnchor { get; private set; }
        public TaskCompletionSource? HistoricalGate { get; set; }
        public ChannelWriter<int>? HistoricalReadStarts { get; init; }
        public TaskCompletionSource? HistoricalHeaderGate { get; init; }
        public int HistoricalReads => Volatile.Read(ref _historicalReads);
        public int HeaderByHashFetches { get; private set; }
        public int CanonicalHeaderFetches { get; private set; }
        public Transaction[] Transactions { get; set; } = [];
        public TxReceipt[] Receipts { get; set; } = [];
        public byte[] EncodedAccessList { get; set; } = [];
        public int BlockFetches { get; private set; }
        public int ReceiptFetches { get; private set; }
        public TaskCompletionSource? BlockGate { get; set; }
        public VerifiedHead? LastQueriedHead { get; private set; }
        public List<(string Kind, Hash256? BlockHash)> Requests { get; } = [];
        public List<MempoolTransaction> Broadcasts { get; } = [];
        public Exception? BroadcastFailure { get; set; }
        public bool OmitProof { get; init; }
        public bool TamperProof { get; init; }
        public bool TamperStorageProof { get; init; }
        public bool Cancel { get; init; }
        public bool HeaderUnavailable { get; init; }
        public bool AuthenticatedHeaderUnavailable { get; init; }
        public bool StateUnavailable { get; init; }

        public async Task<Account> GetAccountAsync(VerifiedHead head, Address address, CancellationToken cancellationToken)
        {
            if (HistoricalGate is not null) await _snapSlots.WaitAsync(cancellationToken);
            try
            {
                if (HistoricalGate is not null && head.Number < Head.Number)
                {
                    TaskCompletionSource gate = HistoricalGate;
                    int started = Interlocked.Increment(ref _historicalReads);
                    HistoricalReadStarts?.TryWrite(started);
                    await gate.Task.WaitAsync(cancellationToken);
                }
                LastQueriedHead = head;
                Record("account", head.BlockHash, cancellationToken);
                if (StateUnavailable) throw new ExecutionDataUnavailableException("Pinned account state was pruned.");
                return ExecutionProofVerifier.VerifyAccount(head.StateRoot, address, OmitProof ? [] : [Served(_accountLeaf, TamperProof)]);
            }
            finally
            {
                if (HistoricalGate is not null) _snapSlots.Release();
            }
        }

        public Task<UInt256> GetStorageAsync(VerifiedHead head, Address address, Account account, UInt256 key, CancellationToken cancellationToken)
        {
            Record("storage", head.BlockHash, cancellationToken);
            byte[][] proof = _storageLeaf.Length == 0 ? [] : [Served(_storageLeaf, TamperStorageProof)];
            return Task.FromResult(ExecutionProofVerifier.VerifyStorage(account.StorageRoot, key, proof));
        }

        public Task<byte[]> GetCodeAsync(Account account, CancellationToken cancellationToken)
        {
            Record("code", null, cancellationToken);
            ExecutionProofVerifier.VerifyCode(account.CodeHash, _code);
            return Task.FromResult(_code);
        }

        public Task BroadcastTransactionAsync(MempoolTransaction transaction, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BroadcastFailure is not null) throw BroadcastFailure;
            Broadcasts.Add(transaction);
            return Task.CompletedTask;
        }

        public Task<ExecutionAccountProof> GetProofAsync(VerifiedHead head, Address address, UInt256[] storageKeys, CancellationToken cancellationToken)
        {
            Record("proof", head.BlockHash, cancellationToken);
            if (StateUnavailable) throw new ExecutionDataUnavailableException("Pinned proof state was pruned.");
            LastQueriedHead = head;
            Account account = ExecutionProofVerifier.VerifyAccount(head.StateRoot, address, [_accountLeaf]);
            ExecutionStorageProof[] slots = new ExecutionStorageProof[storageKeys.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                byte[][] witness = _storageLeaf.Length == 0 ? [] : [_storageLeaf];
                slots[i] = new(storageKeys[i], ExecutionProofVerifier.VerifyStorage(account.StorageRoot, storageKeys[i], witness), witness);
            }
            return Task.FromResult(new ExecutionAccountProof(account, [Served(_accountLeaf, TamperProof)], slots));
        }

        public Task<BlockHeader> GetHeaderAsync(VerifiedHead head, CancellationToken cancellationToken)
        {
            Record("header", head.BlockHash, cancellationToken);
            if (AuthenticatedHeaderUnavailable) throw new ExecutionDataUnavailableException("Authenticated header was not delivered.");
            if (HistoricalHeader is { } historical && historical.Hash == head.BlockHash) return Task.FromResult(historical);
            if (OptimisticHeader is { } latest && latest.Hash == head.BlockHash) return Task.FromResult(latest);
            return Task.FromResult(Header);
        }
        public async Task<BlockHeader> GetHeaderByHashAsync(Hash256 hash, CancellationToken cancellationToken)
        {
            HeaderByHashFetches++;
            if (HeaderUnavailable) throw new ExecutionDataUnavailableException("Unknown test block.");
            if (HistoricalHeaderGate is not null) await HistoricalHeaderGate.Task.WaitAsync(cancellationToken);
            return HistoricalHeader?.Hash == hash ? HistoricalHeader : throw new NotSupportedException();
        }
        public async Task<BlockHeader> GetCanonicalHeaderAsync(VerifiedHead head, ulong number, CancellationToken cancellationToken)
        {
            CanonicalHeaderFetches++;
            if (AuthenticatedHeaderUnavailable) throw new ExecutionDataUnavailableException("Authenticated ancestor was not delivered.");
            LastCanonicalAnchor = head;
            if (HistoricalHeaderGate is not null) await HistoricalHeaderGate.Task.WaitAsync(cancellationToken);
            BlockHeader? header = CanonicalHistoricalHeader ?? HistoricalHeader;
            if (OptimisticHeader is not null && head.Number > Head.Number
                && (head.BlockHash != OptimisticHeader.Hash || head.Number == number + 1 && OptimisticHeader.ParentHash != header?.Hash))
                throw new InvalidDataException("Optimistic ancestry was not anchored to the selected head.");
            return header?.Number == number ? header : throw new NotSupportedException();
        }
        public void ReorgOptimisticAncestor()
        {
            CanonicalHistoricalHeader = HistoricalHeader!.Clone();
            CanonicalHistoricalHeader.ExtraData = [1];
            CanonicalHistoricalHeader.Hash = Keccak.Compute(Rlp.Encode(CanonicalHistoricalHeader));
            OptimisticHeader!.ParentHash = CanonicalHistoricalHeader.Hash;
            OptimisticHeader.Hash = Keccak.Compute(Rlp.Encode(OptimisticHeader));
            LatestHead = new(102, OptimisticHeader.Number, OptimisticHeader.Hash, OptimisticHeader.StateRoot!);
        }
        public Task<Hash256[]> GetAncestorHashesAsync(VerifiedHead head, ulong firstNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ReadOnlyBlockAccessList> GetBlockAccessListAsync(BlockHeader header, CancellationToken cancellationToken) =>
            Task.FromResult(ExecutionPeerTransport.VerifyBlockAccessList(header, EncodedAccessList, systemItemAllowance: false));
        public async Task<Block> GetBlockAsync(BlockHeader header, CancellationToken cancellationToken)
        {
            BlockFetches++;
            if (BlockGate is not null) await BlockGate.Task.WaitAsync(cancellationToken);
            BlockBody body = new(Transactions, [], []);
            ExecutionPeerTransport.VerifyBlockBody(header, body);
            return new Block(header, body);
        }
        public Task<TxReceipt[]> GetReceiptsAsync(BlockHeader header, CancellationToken cancellationToken, int? transactionCount = null)
        {
            ReceiptFetches++;
            ExecutionPeerTransport.VerifyReceipts(header, Receipts, _specProvider);
            return Task.FromResult(Receipts);
        }

        public static BlockHeader CreateHeader(ulong number, Hash256 hash, Hash256 stateRoot) => new(
            Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, UInt256.Zero, number, 30_000_000, 1_700_000_000, [])
        {
            Hash = hash,
            StateRoot = stateRoot,
            TxRoot = Keccak.EmptyTreeHash,
            ReceiptsRoot = Keccak.EmptyTreeHash,
            WithdrawalsRoot = Keccak.EmptyTreeHash,
        };

        private void Record(string kind, Hash256? blockHash, CancellationToken cancellationToken)
        {
            if (Cancel) cancellationToken.ThrowIfCancellationRequested();
            lock (_requestsLock) Requests.Add((kind, blockHash));
        }

        private static byte[] Served(byte[] node, bool tamper)
        {
            byte[] copy = (byte[])node.Clone();
            if (tamper) copy[^1] ^= 1;
            return copy;
        }

        public void Dispose()
        {
            Rpc.Dispose();
            _snapSlots.Dispose();
        }
    }

    private sealed class LookupSource : IExecutionStateSource
    {
        private readonly Transaction _transaction;
        private Dictionary<ulong, Block> _chain = [];
        public int BlockReads { get; private set; }
        public int CanonicalReads { get; private set; }
        private readonly ulong _finalizedNumber;
        public VerifiedHead Finalized => Head(_finalizedNumber);
        private ulong _latest = 20_000_100;
        public VerifiedHead Latest => Head(_latest);
        private readonly ulong _transactionBlock;
        public LookupSource(Transaction transaction, ulong transactionBlock = 20_000_099, ulong finalizedNumber = 20_000_090)
        {
            _transaction = transaction;
            _transactionBlock = transactionBlock;
            _finalizedNumber = finalizedNumber;
            BuildChain(includeTransaction: true);
        }
        public void Reorg() => BuildChain(includeTransaction: false);
        public void AppendEmptyHead()
        {
            BlockHeader header = Provider.CreateHeader(_latest + 1, Keccak.Zero, Keccak.EmptyTreeHash);
            header.ParentHash = _chain[_latest].Hash!;
            header.Hash = Keccak.Compute(Rlp.Encode(header));
            _chain[++_latest] = new(header, new BlockBody([], [], []));
        }
        private VerifiedHead Head(ulong number)
        {
            BlockHeader header = _chain[number].Header;
            return new(0, number, header.Hash!, header.StateRoot!);
        }
        private void BuildChain(bool includeTransaction)
        {
            Dictionary<ulong, Block> chain = [];
            Hash256 parent = Keccak.Zero;
            for (ulong number = 20_000_000; number <= _latest; number++)
            {
                Transaction[] transactions = includeTransaction && number == _transactionBlock ? [_transaction] : [];
                TxReceipt[] receipts = transactions.Length == 0 ? [] : [Receipt()];
                BlockHeader header = Provider.CreateHeader(number, Keccak.Zero, Keccak.EmptyTreeHash);
                header.ParentHash = parent;
                header.TxRoot = TxTrie.CalculateRoot(transactions);
                header.ReceiptsRoot = ReceiptTrie.CalculateRoot(MainnetSpecProvider.Instance.GetSpec(header), receipts, new ReceiptMessageDecoder());
                header.GasUsed = transactions.Length == 0 ? 0UL : 21_000;
                header.Hash = parent = Keccak.Compute(Rlp.Encode(header));
                chain[number] = new(header, new BlockBody(transactions, [], []));
            }
            _chain = chain;
        }
        private TxReceipt Receipt() => new() { TxType = _transaction.Type, StatusCode = 1, GasUsedTotal = 21_000, Logs = [] };
        public Task<BlockHeader> GetHeaderAsync(VerifiedHead head, CancellationToken cancellationToken) => Task.FromResult(_chain[head.Number].Header);
        public Task<BlockHeader> GetHeaderByHashAsync(Hash256 hash, CancellationToken cancellationToken) => Task.FromResult(_chain.Values.Single(block => block.Hash == hash).Header);
        public Task<BlockHeader> GetCanonicalHeaderAsync(VerifiedHead head, ulong number, CancellationToken cancellationToken)
        {
            CanonicalReads++;
            if (_chain[head.Number].Hash != head.BlockHash) throw new InvalidDataException("Requested ancestor anchor changed.");
            return Task.FromResult(_chain[number].Header);
        }
        public Task<Hash256[]> GetAncestorHashesAsync(VerifiedHead head, ulong firstNumber, CancellationToken cancellationToken)
        {
            if (_chain[head.Number].Hash != head.BlockHash) throw new InvalidDataException("Requested ancestor anchor changed.");
            Hash256[] result = new Hash256[checked((int)(head.Number - firstNumber + 1))];
            for (int i = 0; i < result.Length; i++) result[i] = _chain[firstNumber + (ulong)i].Hash!;
            return Task.FromResult(result);
        }
        public Task<Block> GetBlockAsync(BlockHeader header, CancellationToken cancellationToken)
        {
            BlockReads++;
            Block block = _chain[header.Number];
            ExecutionPeerTransport.VerifyBlockBody(header, block.Body);
            return Task.FromResult(block);
        }
        public Task<TxReceipt[]> GetReceiptsAsync(BlockHeader header, CancellationToken cancellationToken, int? transactionCount = null)
        {
            Block block = _chain[header.Number];
            TxReceipt[] receipts = block.Transactions.Length == 0 ? [] : [Receipt()];
            ExecutionPeerTransport.VerifyReceipts(header, receipts, MainnetSpecProvider.Instance);
            return Task.FromResult(receipts);
        }
        public Task<Account> GetAccountAsync(VerifiedHead head, Address address, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UInt256> GetStorageAsync(VerifiedHead head, Address address, Account account, UInt256 key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<byte[]> GetCodeAsync(Account account, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
