// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Filters.Topics;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Json;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.TxPool;
using Nethermind.Wallet;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;
using Nethermind.Db;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Repositories;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

[Parallelizable(ParallelScope.Self)]
public partial class EthRpcModuleTests
{
    private const string BatTokenAddress = "0x0d8775f648430679a709e98d2b0cb6250d2887ef";
    private const string TestAccountAddress = "0x0001020304050607080910111213141516171819";
    private const string SecondaryTestAddress = "0x32e4e4c7c5d1cea5db5f9202a9e4d99e56c91a24";
    private const string BalanceOfCallData = "0x70a082310000000000000000000000006c1f09f6271fbe133db38db9c9280307f5d22160";
    private const string CreateAccessListSender = "0x7f554713be84160fdf0178cc8df86f5aabd33397";
    private const string ExpectedHeadTxRawAtIndex1 = "0xf85f020182520894942921b14f1b1c385cd7e0cc2ef7abe5598c8358018025a0e7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bda0575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb";
    private const string ExpectedFilterLogResponse = """{"jsonrpc":"2.0","result":[{"address":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","blockHash":"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760","blockNumber":"0x1","blockTimestamp":"0x1","data":"0x010203","logIndex":"0x1","removed":false,"topics":["0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72","0x6c3fd336b49dcb1c57dd4fbeaf5f898320b0da06a5ef64e798c6497600bb79f2"],"transactionHash":"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111","transactionIndex":"0x1"}],"id":67}""";
    private const int LogsStreamEnvelopeEndReserveBytes = 128;

    private static readonly Address TestAccount = new(TestAccountAddress);

    private static readonly byte[] InfiniteLoopCode = Prepare.EvmCode
        .Op(Instruction.JUMPDEST)
        .PushData(0)
        .Op(Instruction.JUMP)
        .Done;

    private static readonly byte[] BaseFeeReturnCode = Prepare.EvmCode
        .Op(Instruction.BASEFEE)
        .PushData(0)
        .Op(Instruction.MSTORE)
        .PushData("0x20")
        .PushData("0x0")
        .Op(Instruction.RETURN)
        .Done;

    private static readonly byte[] CoinbaseReturnCode = Prepare.EvmCode
        .Op(Instruction.COINBASE)
        .PushData(0)
        .Op(Instruction.MSTORE)
        .PushData("0x20")
        .PushData("0x0")
        .Op(Instruction.RETURN)
        .Done;

    // Head block (number 3) access list in the execution-apis wire format.
    private const string ExpectedHeadBlockAccessList = "[{\"address\":\"0x00000961ef480eb55e80d19ad83579a64c007002\",\"storageChanges\":[],\"storageReads\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\"],\"balanceChanges\":[],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0x000064d678505ad48f8ccb093bc65613800e8282\",\"storageChanges\":[],\"storageReads\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\"],\"balanceChanges\":[],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0x0000bbddc7ce488642fb579f8b00f3a590007251\",\"storageChanges\":[],\"storageReads\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\"],\"balanceChanges\":[],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0x0000bff46984e3725691fa540a8c7589300d8282\",\"storageChanges\":[],\"storageReads\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\"],\"balanceChanges\":[],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0x0000f90827f1c53a10cb7a02335b175320002935\",\"storageChanges\":[{\"key\":\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"changes\":[{\"index\":\"0x0\",\"value\":\"0x7cf126ed165da77cf9d11d9cbbd2f1704c6aa3b977f7039e047de1e7d7599978\"}]}],\"storageReads\":[],\"balanceChanges\":[],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"storageChanges\":[],\"storageReads\":[],\"balanceChanges\":[{\"index\":\"0x1\",\"value\":\"0xa410\"},{\"index\":\"0x2\",\"value\":\"0xf618\"}],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"storageChanges\":[],\"storageReads\":[],\"balanceChanges\":[{\"index\":\"0x1\",\"value\":\"0x3635c9adc5dea00002\"},{\"index\":\"0x2\",\"value\":\"0x3635c9adc5dea00003\"}],\"nonceChanges\":[],\"codeChanges\":[]},{\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"storageChanges\":[],\"storageReads\":[],\"balanceChanges\":[{\"index\":\"0x1\",\"value\":\"0x3635c9adc5de9f5bee\"},{\"index\":\"0x2\",\"value\":\"0x3635c9adc5de9f09e5\"}],\"nonceChanges\":[{\"index\":\"0x1\",\"value\":\"0x2\"},{\"index\":\"0x2\",\"value\":\"0x3\"}],\"codeChanges\":[]}]";

    private static string ExpectedFilterLogStreamResponse(string status) =>
        ExpectedFilterLogResponse.Replace(",\"id\":67}", $",\"_streamStatus\":\"{status}\",\"id\":67}}");

    private static FilterLog CreateTestFilterLog() =>
        new(1, 1, 1, TestItem.KeccakA, 1, TestItem.KeccakB, TestItem.AddressA, [1, 2, 3], [TestItem.KeccakC, TestItem.KeccakD]);

    /// <summary>Creates a bridge that returns <paramref name="logs"/> for any resolved range.</summary>
    private static IBlockchainBridge CreateLogsBridge(IEnumerable<FilterLog> logs)
    {
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(logs);
        return bridge;
    }

    /// <summary>Installs log filter 1 over the latest block.</summary>
    private static void InstallLogFilter(TestRpcBlockchain chain) =>
        chain.Container.Resolve<FilterStore>().TrySaveFilter(
            new LogFilter(1, BlockParameter.Latest, BlockParameter.Latest, AddressFilter.AnyAddress, SequenceTopicsFilter.AnyTopic));

    private static void AssertAccountDoesNotExist(Context ctx, Address account) => Assert.That(ctx.Test.ReadOnlyState.AccountExists(account), Is.False);

    private sealed class NoRecoveryEthereumEcdsa(IEthereumEcdsa signer) : IEthereumEcdsa
    {
        public ulong ChainId => signer.ChainId;

        public Signature Sign(PrivateKey privateKey, in ValueHash256 message) => signer.Sign(privateKey, in message);

        public PublicKey? RecoverPublicKey(Signature signature, in ValueHash256 message) => signer.RecoverPublicKey(signature, in message);

        public CompressedPublicKey? RecoverCompressedPublicKey(Signature signature, in ValueHash256 message) =>
            signer.RecoverCompressedPublicKey(signature, in message);

        public Address? RecoverAddress(Signature signature, in ValueHash256 message) => null;
    }

    [TestCase("earliest", "0x3635c9adc5dea00000")]
    [TestCase("latest", "0x3635c9adc5de9f09e5")]
    [TestCase("pending", "0x3635c9adc5de9f09e5")]
    [TestCase("0x0", "0x3635c9adc5dea00000")]
    public async Task Eth_get_balance(string blockParameter, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBalance", TestItem.AddressA.Bytes.ToHexString(true), blockParameter);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expectedResult}\",\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_balance_default_block()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBalance", TestItem.AddressA.Bytes.ToHexString(true));
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x3635c9adc5de9f09e5\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_config_does_not_include_debug_fields()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_config");
        JToken result = JToken.Parse(serialized)["result"]!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["current"], Is.Not.Null);
            Assert.That(result.SelectTokens("$..active"), Is.Empty);
        }
    }

    [Test]
    public async Task Eth_get_eth_feeHistory()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_feeHistory", "0x1", "latest", "[20,50,90]");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"baseFeePerGas\":[\"0x0\",\"0x0\"],\"baseFeePerBlobGas\":[\"0x0\",\"0x0\"],\"gasUsedRatio\":[0.0105],\"blobGasUsedRatio\":[0],\"oldestBlock\":\"0x3\",\"reward\":[[\"0x1\",\"0x1\",\"0x1\"]]},\"id\":67}"));
    }

    [Test]
    public async Task EthFeeHistory_WhenRewardPercentilesIsMissing_ReturnsInvalidParams()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_feeHistory", "0x1", "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"missing value for required argument 2\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_transaction_by_block_hash_and_index()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByBlockHashAndIndex", ctx.Test.BlockTree.FindHeadBlock()!.Hash!.ToString(), "1");
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse("""{"jsonrpc":"2.0","result":{"hash":"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b","nonce":"0x2","blockHash":"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3","blockNumber":"0x3","blockTimestamp":"0x5e47e919","transactionIndex":"0x1","from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","value":"0x1","gasPrice":"0x1","gas":"0x5208","input":"0x","chainId":"0x1","type":"0x0","v":"0x25","s":"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb","r":"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd"},"id":67}""")).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_get_transaction_by_hash()
    {
        using Context ctx = await Context.Create();
        Hash256 transactionHash = ctx.Test.BlockTree.FindHeadBlock()!.Transactions.Last().Hash!;
        using ResultWrapper<TransactionForRpc?> directResult = ctx.Test.EthRpcModule.eth_getTransactionByHash(transactionHash);
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByHash", transactionHash.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(directResult, Is.TypeOf<DirectTransactionResult>());
            Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse("""{"jsonrpc":"2.0","result":{"hash":"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b","nonce":"0x2","blockHash":"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3","blockNumber":"0x3","blockTimestamp":"0x5e47e919","transactionIndex":"0x1","from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","value":"0x1","gasPrice":"0x1","gas":"0x5208","input":"0x","chainId":"0x1","type":"0x0","v":"0x25","s":"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb","r":"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd"},"id":67}""")).Using(JToken.EqualityComparer));
        }
    }

    [Test]
    public async Task Eth_get_raw_transaction_by_hash()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getRawTransactionByHash", ctx.Test.BlockTree.FindHeadBlock()!.Transactions.Last().Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0xf85f020182520894942921b14f1b1c385cd7e0cc2ef7abe5598c8358018025a0e7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bda0575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"id\":67}"), serialized.Replace("\"", "\\\""));
    }


    [Test]
    public async Task Eth_get_raw_transaction_by_hash_for_typed_transaction()
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        await ctx.Test.AddBlock(Build.A.Transaction.WithMaxPriorityFeePerGas(6.GWei).WithMaxFeePerGas(11.GWei).WithType(TxType.EIP1559).SignedAndResolved(TestItem.PrivateKeyC).TestObject);
        string serialized = await ctx.Test.TestEthRpc("eth_getRawTransactionByHash", ctx.Test.BlockTree.FindHeadBlock()!.Transactions.Last().Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x02f86c0180850165a0bc0085028fa6ae008252089400000000000000000000000000000000000000000180c080a063b08cc0a06c88fb1dd79f273736b3463af12c6754f9df764aa222d2693a5d43a0606b869eab1c9d01ff462f887826cb8f349ea8f1b59d0635ae77155b3b84ad86\",\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [TestCaseSource(typeof(DebugModuleTests), nameof(DebugModuleTests.MinedTransactionCases))]
    public async Task Eth_get_raw_transaction_by_hash_for_mined_transaction(Transaction transaction)
    {
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.TryGetTransaction(transaction.Hash!, out Arg.Any<TransactionLookupResult?>(), Arg.Any<bool>()).Returns(call =>
        {
            call[1] = new TransactionLookupResult(transaction, default, null);
            return true;
        });
        using Context ctx = await Context.Create();
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(bridge).Build();

        string serialized = await ctx.Test.TestEthRpc("eth_getRawTransactionByHash", transaction.Hash!.ToString());

        string expected = TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping).ToHexString(true);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expected}\",\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_raw_transaction_by_hash_from_pool()
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        MempoolTransaction sent = Build.A.Transaction.WithShardBlobTxTypeAndFields().WithMaxPriorityFeePerGas(6.GWei).WithMaxFeePerGas(11.GWei).SignedAndResolved(TestItem.PrivateKeyC).MempoolTestObject;
        ctx.Test.TxPool.SubmitTx(sent, TxHandlingOptions.None);

        string serialized = await ctx.Test.TestEthRpc("eth_getRawTransactionByHash", sent.Hash);
        JsonRpcResponse<byte[]> response = new EthereumJsonSerializer().Deserialize<JsonRpcResponse<byte[]>>(serialized)
            ?? throw new InvalidOperationException("Expected a JSON-RPC response.");
        byte[] txBytes = response.Result
            ?? throw new InvalidOperationException("Expected raw transaction bytes.");
        RlpReader context = new(txBytes);
        MempoolTransaction tx = MempoolTxDecoder.Instance.DecodeGuardNotNull(ref context, RlpBehaviors.SkipTypedWrapping);
        Assert.That(tx.NetworkWrapper, Is.Not.Null);
    }

    [TestCaseSource(nameof(EthGetRawTransactionByBlockAndIndexCases))]
    public async Task EthGetRawTransactionByBlockAndIndex(string method, string? blockOverride, string index, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string blockArg = blockOverride ?? ctx.Test.BlockTree.FindHeadBlock()!.Hash!.ToString();
        string serialized = await ctx.Test.TestEthRpc(method, blockArg, index);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{expectedResult},\"id\":67}}"));
    }

    private static IEnumerable<TestCaseData> EthGetRawTransactionByBlockAndIndexCases()
    {
        string raw = $"\"{ExpectedHeadTxRawAtIndex1}\"";
        yield return new TestCaseData("eth_getRawTransactionByBlockHashAndIndex", (string?)null, "1", raw)
            .SetName("ByHashValidIndex");
        yield return new TestCaseData("eth_getRawTransactionByBlockNumberAndIndex", "latest", "1", raw)
            .SetName("ByNumberValidIndex");
        yield return new TestCaseData("eth_getRawTransactionByBlockHashAndIndex", (string?)null, "99", "null")
            .SetName("IndexOutOfRange");
        yield return new TestCaseData("eth_getRawTransactionByBlockNumberAndIndex", "0x9999999", "0", "null")
            .SetName("BlockUnknown");
    }


    [Test]
    public async Task eth_maxPriorityFeePerGas_test()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_maxPriorityFeePerGas");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x1\",\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_pending_transactions()
    {
        using Context ctx = await Context.Create();
        ctx.Test.AddTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyD).TestObject);
        string serialized = await ctx.Test.TestEthRpc("eth_pendingTransactions");
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse("""{"jsonrpc":"2.0","result":[{"hash":"0x190d9a78dbc61b1856162ab909976a1b28ba4a41ee041341576ea69686cd3b29","nonce":"0x0","blockHash":"0x0000000000000000000000000000000000000000000000000000000000000000","blockNumber":null,"blockTimestamp":null,"transactionIndex":null,"from":"0x475674cb523a0a2736b7f7534390288fce16982c","to":"0x0000000000000000000000000000000000000000","value":"0x1","gasPrice":"0x1","gas":"0x5208","input":"0x","chainId":"0x1","type":"0x0","v":"0x26","s":"0x2d04e55699fa32e6b65a22189f7571f5030d636d7d44a8b53fe016a2c3ecde24","r":"0xda3978c3a1430bd902cf5bbca73c5a1eca019b3f003c95ee16657fd0bb89534c"}],"id":67}""")).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_pending_transactions_reports_a_frame_transaction_gas_at_the_next_block_spec()
    {
        Transaction frameTx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.SelfVerify(100_000), FrameTxTestFrames.Pay(100_000));
        frameTx.GasLimit = 200_000;
        frameTx.Hash = TestItem.KeccakA;
        ITxPool txPool = Substitute.For<ITxPool>();
        txPool.GetPendingTransactions().Returns([frameTx]);
        ISpecProvider specProvider = new CustomSpecProvider(((ForkActivation)0, Prague.Instance), ((ForkActivation)1, Eip8141Prototype.Instance));
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithEthRpcModule(@this => new EthRpcModule(
                @this.RpcConfig,
                @this.Bridge,
                @this.Container.Resolve<FilterStore>(),
                @this.Container.Resolve<FilterManager>(),
                @this.BlockFinder,
                @this.ReceiptFinder,
                @this.StateReader,
                txPool,
                @this.TxSender,
                @this.TestWallet,
                LimboLogs.Instance,
                @this.SpecProvider,
                @this.GasPriceOracle,
                Substitute.For<IEthSyncingInfo>(),
                Substitute.For<IFeeHistoryOracle>(),
                @this.ProtocolsManager,
                @this.ForkInfo,
                12,
                @this.HeadBlockSignal,
                Substitute.For<IEthCapabilitiesProvider>(),
                new BlockForRpcFactory(@this.BlockTree, NullBlockTimestampMsProvider.Instance),
                NullBlockTimestampMsProvider.Instance))
            .Build(specProvider);
        ulong includedGas = TransactionForRpc.FromTransaction(frameTx, new TransactionForRpcContext(
            specProvider.ChainId, TestItem.KeccakB, 1, 0, 12, 1, Eip8141Prototype.Instance)).Gas!.Value;

        string serialized = await chain.TestEthRpc("eth_pendingTransactions");

        using JsonDocument document = JsonDocument.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(includedGas, Is.Not.EqualTo(frameTx.GasLimit), "the included gas must differ from the summed limits for the check to tell them apart");
            Assert.That(document.RootElement.GetProperty("result")[0].GetProperty("gas").GetString(), Is.EqualTo($"0x{includedGas:x}"));
        }
    }

    [Test]
    public async Task Eth_pending_transactions_1559_tx()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        ctx.Test.AddTransactions(Build.A.Transaction.WithMaxPriorityFeePerGas(6.GWei).WithMaxFeePerGas(11.GWei).WithType(TxType.EIP1559).SignedAndResolved(TestItem.PrivateKeyC).TestObject);
        string serialized = await ctx.Test.TestEthRpc("eth_pendingTransactions");
        Assert.That(JToken.Parse(serialized), Does.ContainSubtree("""{"result": [{"hash":"0x7544f95c68426cb8a8a5a54889c60849ed96ff317835beb63b4d745cbc078cec","nonce":"0x0","blockHash":"0x0000000000000000000000000000000000000000000000000000000000000000","blockNumber":null,"transactionIndex":null,"from":"0x76e68a8696537e4141926f3e528733af9e237d69","to":"0x0000000000000000000000000000000000000000","value":"0x1","gasPrice":"0x28fa6ae00","maxPriorityFeePerGas":"0x165a0bc00","maxFeePerGas":"0x28fa6ae00","gas":"0x5208","input":"0x","chainId":"0x1","type":"0x2","accessList":[],"v":"0x0","s":"0x606b869eab1c9d01ff462f887826cb8f349ea8f1b59d0635ae77155b3b84ad86","r":"0x63b08cc0a06c88fb1dd79f273736b3463af12c6754f9df764aa222d2693a5d43","yParity":"0x0"}]}"""));
    }

    [Test]
    public async Task Eth_pending_transactions_2930_tx()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        ctx.Test.AddTransactions(Build.A.Transaction.WithMaxPriorityFeePerGas(6.GWei).WithMaxFeePerGas(11.GWei).WithType(TxType.AccessList).SignedAndResolved(TestItem.PrivateKeyC).TestObject);
        string serialized = await ctx.Test.TestEthRpc("eth_pendingTransactions");
        Assert.That(JToken.Parse(serialized), Does.ContainSubtree("""{"result": [{"hash":"0x4eabe360dc515aadc8e35f75b23803bb86e7186ebf2e58412555b3d0c7750dcc","nonce":"0x0","blockHash":"0x0000000000000000000000000000000000000000000000000000000000000000","blockNumber":null,"transactionIndex":null,"from":"0x76e68a8696537e4141926f3e528733af9e237d69","to":"0x0000000000000000000000000000000000000000","value":"0x1","gasPrice":"0x165a0bc00","gas":"0x5208","input":"0x","chainId":"0x1","type":"0x1","accessList":[],"v":"0x0","s":"0x27e3dde7b07d6d6b50e0d11b29085036e9c8adc12dea52f6f07dd7a0551ff22a","r":"0x619cb31fd4aa1c38ae36b31c5d8310f74d9f8ddd94389db91a68deb26737f2dc","yParity":"0x0"}]}"""));
    }

    [Test]
    public async Task Eth_getBlockReceipts()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockReceipts", "latest");
        string expectedResult = "{\"jsonrpc\":\"2.0\",\"result\":[{\"transactionHash\":\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"transactionIndex\":\"0x0\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"cumulativeGasUsed\":\"0x5208\",\"gasUsed\":\"0x5208\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"contractAddress\":null,\"logs\":[],\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x1\",\"type\":\"0x0\"},{\"transactionHash\":\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\",\"transactionIndex\":\"0x1\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"cumulativeGasUsed\":\"0xa410\",\"gasUsed\":\"0x5208\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"contractAddress\":null,\"logs\":[],\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x1\",\"type\":\"0x0\"}],\"id\":67}";
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse(expectedResult)).Using(JToken.EqualityComparer));
    }

    [TestCase("latest", ErrorCodes.PrunedHistoryUnavailable)]
    [TestCase("head hash", ErrorCodes.PrunedHistoryUnavailable)]
    [TestCase("unprocessed side-chain hash", ErrorCodes.ResourceNotFound)]
    public async Task Eth_getBlockReceipts_fails_when_the_receipts_of_a_block_with_transactions_are_missing(string selector, int expectedCode)
    {
        using Context ctx = await Context.Create();
        TestRpcBlockchain test = ctx.Test;
        Block head = test.BlockTree.Head!;
        Block sideChain = Build.A.Block.WithParent(test.BlockTree.FindBlock(head.ParentHash!)!)
            .WithTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyC).TestObject)
            .WithExtraData([1])
            .TestObject;
        test.BlockTree.SuggestBlock(sideChain, BlockTreeSuggestOptions.ForceDontSetAsMain);
        test.ReceiptStorage.RemoveReceipts(head);
        Block block = selector == "unprocessed side-chain hash" ? sideChain : head;
        Assert.That(block.Transactions, Is.Not.Empty, "precondition: the block has transactions");

        string serialized = await test.TestEthRpc("eth_getBlockReceipts", selector == "latest" ? "latest" : block.Hash!.ToString());

        Assert.That(JToken.Parse(serialized)["error"]?["code"]?.Value<int>(), Is.EqualTo(expectedCode), serialized);
    }

    [Test]
    public async Task Eth_config_includes_builder_request_contracts()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        string serialized = await ctx.Test.TestEthRpc("eth_config");
        JToken result = JToken.Parse(serialized);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SelectToken("result.current.systemContracts.BUILDER_DEPOSIT_CONTRACT_ADDRESS")?.Value<string>(),
                Is.EqualTo("0x0000bff46984e3725691fa540a8c7589300d8282"));
            Assert.That(result.SelectToken("result.current.systemContracts.BUILDER_EXIT_CONTRACT_ADDRESS")?.Value<string>(),
                Is.EqualTo("0x000064d678505ad48f8ccb093bc65613800e8282"));
        }
    }

    [Test]
    public async Task Eth_config_includes_pq_registration_request_contracts()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(new OverridableReleaseSpec(Bogota.Instance)));
        JToken result = JToken.Parse(await ctx.Test.TestEthRpc("eth_config"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SelectToken("result.current.systemContracts.VALIDATOR_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS")?.Value<string>(),
                Is.EqualTo(Eip8483Constants.PqValidatorRegistrationRequestPredeployAddress.ToString()));
            Assert.That(result.SelectToken("result.current.systemContracts.BUILDER_PQ_REGISTRATION_REQUEST_PREDEPLOY_ADDRESS")?.Value<string>(),
                Is.EqualTo(Eip8483Constants.PqBuilderRegistrationRequestPredeployAddress.ToString()));
        }
    }

    [TestCase(0ul, (ulong)long.MaxValue + 1, "activationTime", "activationBlock")]
    [TestCase((ulong)long.MaxValue + 1, null, "activationBlock", "activationTime")]
    public async Task Eth_config_reports_activation_beyond_int_range(ulong blockNumber, ulong? timestamp, string property, string absentProperty)
    {
        TestSpecProvider specProvider = new(Cancun.Instance) { TransitionActivations = [(ForkActivation)0, new ForkActivation(blockNumber, timestamp)] };
        using Context ctx = await Context.Create(specProvider);

        JToken? next = JToken.Parse(await ctx.Test.TestEthRpc("eth_config")).SelectToken("result.next");
        JToken? activation = next?[property];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activation?.Type, Is.EqualTo(JTokenType.Integer));
            Assert.That(activation?.ToString(), Is.EqualTo((timestamp ?? blockNumber).ToString()));
            Assert.That(next?[absentProperty], Is.Null);
        }
    }

    [Test]
    public async Task Eth_get_transaction_by_block_number_and_index()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByBlockNumberAndIndex", ctx.Test.BlockTree.FindHeadBlock()!.Number.ToHexString(true), "1");
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse("""{"jsonrpc":"2.0","result":{"hash":"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b","nonce":"0x2","blockHash":"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3","blockNumber":"0x3","blockTimestamp":"0x5e47e919","transactionIndex":"0x1","from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","value":"0x1","gasPrice":"0x1","gas":"0x5208","input":"0x","chainId":"0x1","type":"0x0","v":"0x25","s":"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb","r":"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd"},"id":67}""")).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_get_transaction_by_block_number_and_index_out_of_bounds()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByBlockNumberAndIndex", ctx.Test.BlockTree.FindHeadBlock()!.Number.ToHexString(true), "100");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [Test]
    public async Task Eth_getTransactionBySenderAndNonce_finds_mined_transaction([Values(0UL, 1UL, 2UL)] ulong nonce)
    {
        using Context ctx = await Context.Create();
        Transaction expected = FindMinedTransaction(ctx.Test, TestItem.AddressA, nonce);

        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionBySenderAndNonce", TestItem.AddressA, nonce.ToHexString(true));

        string byHash = await ctx.Test.TestEthRpc("eth_getTransactionByHash", expected.Hash);
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse(byHash)).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_getTransactionBySenderAndNonce_finds_pending_transaction([Values] bool blob)
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        TransactionBuilder<Transaction> builder = Build.A.Transaction.To(TestItem.AddressB).WithNonce(3).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(10.GWei);
        builder = blob ? builder.WithShardBlobTxTypeAndFields() : builder.WithType(TxType.EIP1559);
        MempoolTransaction transaction = builder.SignedAndResolved(TestItem.PrivateKeyA).MempoolTestObject;
        Assert.That(ctx.Test.TxPool.SubmitTx(transaction, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

        using ResultWrapper<TransactionForRpc?> result = ctx.Test.EthRpcModule.eth_getTransactionBySenderAndNonce(TestItem.AddressA, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data?.Hash, Is.EqualTo(transaction.Hash));
            Assert.That(result.Data?.BlockHash, Is.Null);
        }
    }

    [Test]
    public async Task Eth_getTransactionBySenderAndNonce_returns_null_without_a_matching_transaction()
    {
        using Context ctx = await Context.Create();
        Transaction deployment = Build.A.Transaction.WithCode([]).WithNonce(3).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await ctx.Test.AddBlock(deployment);
        Address contract = ContractAddress.From(TestItem.AddressA, 3);
        ctx.Test.StateReader.TryGetAccount(ctx.Test.BlockTree.Head!.Header, contract, out AccountStruct account);
        Assert.That(account.Nonce, Is.EqualTo(1UL), "the creation used the contract's nonce 0");

        using (Assert.EnterMultipleScope())
        {
            foreach ((Address sender, ulong nonce) in new[] { (TestItem.AddressA, 4UL), (TestItem.AddressF, 0UL), (contract, 0UL) })
            {
                using ResultWrapper<TransactionForRpc?> result = ctx.Test.EthRpcModule.eth_getTransactionBySenderAndNonce(sender, nonce);
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), $"{sender} {nonce}");
                Assert.That(result.Data, Is.Null, $"{sender} {nonce}");
            }
        }
    }

    [Test]
    public async Task Eth_getTransactionBySenderAndNonce_finds_transaction_included_during_the_lookup()
    {
        TestRpcBlockchain? chain = null;
        using Context ctx = await CreateWithAccountReadHook(afterRead: _ => chain!.AddBlock(TestBlockchainUtil.AddBlockFlags.MayHaveExtraTx).GetAwaiter().GetResult());
        chain = ctx.Test;
        Transaction transaction = Build.A.Transaction.To(TestItem.AddressB).WithNonce(3).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Assert.That(chain.TxPool.SubmitTx(transaction, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        ((AccountReadHookStateReader)chain.StateReader).HookedBlock = chain.BlockTree.Head!.Number;

        using ResultWrapper<TransactionForRpc?> result = chain.EthRpcModule.eth_getTransactionBySenderAndNonce(TestItem.AddressA, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindMinedTransaction(chain, TestItem.AddressA, 3).Hash, Is.EqualTo(transaction.Hash), "precondition: included during the lookup");
            Assert.That(chain.TxPool.GetPendingTransactionsCount(), Is.Zero, "precondition: no longer in the pool");
            Assert.That(result.Data?.Hash, Is.EqualTo(transaction.Hash));
        }
    }

    /// <remarks>
    /// Both branches hold the transaction: the old one in block 4 of 5, the new one in block 5. Account reads are hooked at
    /// block 2, just before the search reads block 4, and at block 4, just after it.
    /// </remarks>
    [TestCase(2UL, false, TestName = "Reorg before the block with the transaction is read")]
    [TestCase(2UL, true, TestName = "Reorg that has moved only the lower of the two blocks so far")]
    [TestCase(4UL, false, TestName = "Reorg after the block with the transaction is read")]
    public async Task Eth_getTransactionBySenderAndNonce_fails_when_the_chain_reorganizes(ulong hookedBlock, bool partial)
    {
        Action? reorganize = null;
        using Context ctx = await CreateWithAccountReadHook(afterRead: _ => reorganize!());
        TestRpcBlockchain chain = ctx.Test;
        BlockHeader parent = chain.BlockTree.Head!.Header;
        Transaction transaction = Build.A.Transaction.To(TestItem.AddressB).WithNonce(3).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block oldLower = await chain.AddBlock(transaction);
        Block oldHead = await chain.AddBlock();
        // The new branch reuses the states of the old one: nonce 3 is unused in its lower block and used in its upper one.
        Block newLower = Build.A.Block.WithParent(parent).WithStateRoot(parent.StateRoot!).WithExtraData([1]).TestObject;
        Block newHead = Build.A.Block.WithParent(newLower).WithStateRoot(oldLower.StateRoot!).WithTransactions(transaction).TestObject;
        chain.BlockTree.SuggestBlock(newLower, BlockTreeSuggestOptions.ForceDontSetAsMain);
        chain.BlockTree.SuggestBlock(newHead, BlockTreeSuggestOptions.ForceDontSetAsMain);
        reorganize = () =>
        {
            if (partial)
            {
                IChainLevelInfoRepository levels = chain.Container.Resolve<IChainLevelInfoRepository>();
                ChainLevelInfo level = levels.LoadLevel(newLower.Number)!;
                level.SwapToMain(level.FindIndex(newLower.Hash!)!.Value);
                levels.PersistLevel(newLower.Number, level);
            }
            else
            {
                chain.BlockTree.TryUpdateMainChain(newHead.Header, wereProcessed: true, forceUpdateHeadBlock: true, newLower, newHead);
            }
        };
        ((AccountReadHookStateReader)chain.StateReader).HookedBlock = hookedBlock;

        using ResultWrapper<TransactionForRpc?> result = chain.EthRpcModule.eth_getTransactionBySenderAndNonce(TestItem.AddressA, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.IsMainChain(newLower.Header), Is.True, "precondition: reorganized during the lookup");
            Assert.That(chain.BlockTree.IsMainChain(oldHead.Header), Is.EqualTo(partial), "precondition: the old head");
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ResourceUnavailable));
            Assert.That(result.IsTemporary, Is.True);
        }
    }

    public enum MissingState { Root, NotRetainedForAccount, TrieNode }

    /// <remarks>The senders are not cached, and a recovery from the receipts fails as their regeneration does without the parent state.</remarks>
    [Test]
    public async Task Eth_getTransactionBySenderAndNonce_with_pruned_state(
        [ValueSource(nameof(PrunedStateCases))] (ulong Nonce, ulong OldestStateBlock, bool Found) testCase,
        [Values] MissingState missingState)
    {
        (ulong nonce, ulong oldestStateBlock, bool found) = testCase;
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(call => missingState != MissingState.Root || call.Arg<BlockHeader>().Number >= oldestStateBlock);
        bridge.When(b => b.RecoverTxSenders(Arg.Any<Block>())).Throw(new StateNotRetainedException("The parent state is not retained"));
        bridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(TestItem.AddressA);
        using Context ctx = await CreateWithAccountReadHook(bridge, afterRead: header =>
        {
            if (missingState == MissingState.Root || header.Number >= oldestStateBlock) return;
            throw new MissingTrieNodeException("unavailable", null, TreePath.Empty, Keccak.EmptyTreeHash,
                missingState == MissingState.NotRetainedForAccount ? new StateNotRetainedException("not retained for the account") : null);
        });
        Hash256? expected = found ? FindMinedTransaction(ctx.Test, TestItem.AddressA, nonce).Hash : null;
        ClearSenders(ctx.Test);
        ((AccountReadHookStateReader)ctx.Test.StateReader).HookedBlock = AccountReadHookStateReader.EveryBlock;

        using ResultWrapper<TransactionForRpc?> result = ctx.Test.EthRpcModule.eth_getTransactionBySenderAndNonce(TestItem.AddressA, nonce);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(found ? ErrorCodes.None : ErrorCodes.ResourceUnavailable));
            Assert.That(result.Data?.Hash, Is.EqualTo(expected));
        }
    }

    private static IEnumerable<(ulong Nonce, ulong OldestStateBlock, bool Found)> PrunedStateCases()
    {
        yield return (1, 3, true); // in the oldest block with state
        yield return (0, 2, true); // in the oldest block with state, below the head
        yield return (0, 3, false); // below the oldest block with state
        yield return (2, 4, false); // no state for the head
    }

    [Test]
    public async Task Eth_getTransactionBySenderAndNonce_returns_the_signer_of_a_transaction_for_another_chain()
    {
        // No stored receipts, so the sender comes from the signature.
        using Context ctx = await Context.Create(new TestSpecProvider(new OverridableReleaseSpec(Berlin.Instance) { ValidateChainId = false }),
            configurer: static builder => builder.AddSingleton<IReceiptFinder>(NullReceiptStorage.Instance), useFlatDb: false);
        Transaction transaction = Build.A.Transaction.To(TestItem.AddressB).WithNonce(3)
            .SignedAndResolved(new EthereumEcdsa(TestBlockchainIds.ChainId + 1), TestItem.PrivateKeyA).TestObject;
        await ctx.Test.AddBlock(transaction);
        // Reading a block this far below the head does not cache it, so each read decodes the transaction anew.
        for (int i = 0; i <= BlockStore.CacheSize; i++) await ctx.Test.AddBlock();
        EvictBlocks(ctx.Test);

        using ResultWrapper<TransactionForRpc?> result = ctx.Test.EthRpcModule.eth_getTransactionBySenderAndNonce(TestItem.AddressA, 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data?.Hash, Is.EqualTo(transaction.Hash));
            Assert.That((result.Data as LegacyTransactionForRpc)?.From, Is.EqualTo(TestItem.AddressA));
        }
    }

    private static Task<Context> CreateWithAccountReadHook(IBlockchainBridge? bridge = null, Action<BlockHeader>? afterRead = null) =>
        Context.Create(blockchainBridge: bridge, useFlatDb: false, configurer: builder =>
            builder.AddDecorator<IStateReader>((_, inner) => new AccountReadHookStateReader(inner, afterRead!)));

    private static void ClearSenders(TestRpcBlockchain chain)
    {
        for (Block? block = chain.BlockTree.Head; block is not null; block = chain.BlockTree.FindParent(block, BlockTreeLookupOptions.None))
        {
            foreach (Transaction transaction in block.Transactions) transaction.SenderAddress = null;
        }
    }

    /// <summary>Runs an action after an account read at <see cref="HookedBlock"/>, once unless every block is hooked.</summary>
    private sealed class AccountReadHookStateReader(IStateReader inner, Action<BlockHeader> afterRead) : ForwardingStateReader(inner)
    {
        public const ulong EveryBlock = ulong.MaxValue;

        public ulong? HookedBlock { get; set; }

        public override bool TryGetAccount(BlockHeader? baseBlock, Address address, out AccountStruct account)
        {
            bool found = base.TryGetAccount(baseBlock, address, out account);
            if (baseBlock is not null && (HookedBlock == EveryBlock || HookedBlock == baseBlock.Number))
            {
                if (HookedBlock != EveryBlock) HookedBlock = null;
                afterRead(baseBlock);
            }

            return found;
        }
    }

    private static Transaction FindMinedTransaction(TestRpcBlockchain chain, Address sender, ulong nonce)
    {
        for (Block? block = chain.BlockTree.Head; block is not null; block = chain.BlockTree.FindParent(block, BlockTreeLookupOptions.None))
        {
            if (block.Transactions.FirstOrDefault(tx => tx.SenderAddress == sender && tx.Nonce == nonce) is { } transaction) return transaction;
        }

        throw new InvalidOperationException($"No transaction of {sender} with nonce {nonce}.");
    }

    [TestCase(false, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0xa2a9f03b9493046696099d27b2612b99497aa1f392ec966716ab393c715a5bb6\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0xa2a9f03b9493046696099d27b2612b99497aa1f392ec966716ab393c715a5bb6\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x0\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    public async Task Eth_get_uncle_by_block_number_and_index(bool eip1559, string expectedJson)
    {
        ISpecProvider? specProvider = null;
        if (eip1559)
        {
            specProvider = Substitute.For<ISpecProvider>();
            ReleaseSpec releaseSpec = new() { IsEip1559Enabled = true, Eip1559TransitionBlock = 0 };
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        }
        using Context ctx = await Context.Create();
        Block block = Build.A.Block.WithUncles(Build.A.BlockHeader.TestObject, Build.A.BlockHeader.TestObject).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindBlock((BlockParameter?)null).ReturnsForAnyArgs(block);
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).Build(specProvider);
        string serialized = await ctx.Test!.TestEthRpc("eth_getUncleByBlockNumberAndIndex", ctx.Test.BlockTree.FindHeadBlock()!.Number.ToHexString(true), "1");
        Assert.That(serialized, Is.EqualTo(expectedJson), serialized?.Replace("\"", "\\\""));
    }

    [TestCase(false, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0xa2a9f03b9493046696099d27b2612b99497aa1f392ec966716ab393c715a5bb6\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0xa2a9f03b9493046696099d27b2612b99497aa1f392ec966716ab393c715a5bb6\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x0\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    public async Task Eth_get_uncle_by_block_hash_and_index(bool eip1559, string expectedJson)
    {
        ISpecProvider? specProvider = null;
        if (eip1559)
        {
            specProvider = Substitute.For<ISpecProvider>();
            ReleaseSpec releaseSpec = new() { IsEip1559Enabled = true, Eip1559TransitionBlock = 0 };
            specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        }

        using Context ctx = await Context.Create();
        Block block = Build.A.Block.WithUncles(Build.A.BlockHeader.WithNumber(2).TestObject, Build.A.BlockHeader.TestObject).WithNumber(3).TestObject;
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.FindBlock((BlockParameter?)null).ReturnsForAnyArgs(block);
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).Build(specProvider);
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleByBlockHashAndIndex", ctx.Test.BlockTree.FindHeadBlock()!.Hash!.ToString(), "1");
        Assert.That(serialized, Is.EqualTo(expectedJson), serialized.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_get_uncle_count_by_block_hash()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleCountByBlockHash", ctx.Test.BlockTree.FindHeadBlock()!.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_get_uncle_count_by_block_number()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleCountByBlockNumber", ctx.Test.BlockTree.FindHeadBlock()!.Number.ToHexString(true));
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [TestCase("earliest", "0x0")]
    [TestCase("latest", "0x3")]
    [TestCase("pending", "0x4")]
    [TestCase("0x0", "0x0")]
    public async Task Eth_get_tx_count(string blockParameter, string expectedResult)
    {
        using Context ctx = await Context.Create();

        // Add two transactions, one with the next nonce (nonce=3) and the second one with a gap in nonce (nonce=5, skipping nonce=4)
        Transaction txWithNextNonce = Build.A.Transaction.To(TestItem.AddressB)
            .WithValue(0.Ether).WithNonce(3).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction txWithFutureNonce = Build.A.Transaction.To(TestItem.AddressB)
            .WithValue(0.Ether).WithNonce(5).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        ValueTask<(Hash256? Hash, AcceptTxResult? AddTxResult)> resultNextNonce =
            ctx.Test.TxSender.SendTransaction(txWithNextNonce, TxHandlingOptions.None)!;
        ValueTask<(Hash256? Hash, AcceptTxResult? AddTxResult)> resultFutureNonce =
            ctx.Test.TxSender.SendTransaction(txWithFutureNonce, TxHandlingOptions.None)!;
        Assert.That(AcceptTxResult.Accepted, Is.EqualTo(resultNextNonce.Result.AddTxResult));
        Assert.That(AcceptTxResult.Accepted, Is.EqualTo(resultFutureNonce.Result.AddTxResult));

        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionCount", TestItem.AddressA.Bytes.ToHexString(true), blockParameter);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expectedResult}\",\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_tx_count_default_block()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionCount", TestItem.AddressA.Bytes.ToHexString(true));
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x3\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_tx_count_pending_block()
    {
        using Context ctx = await Context.Create();
        string serializedPendingBefore = await ctx.Test.TestEthRpc("eth_getTransactionCount", TestItem.AddressB.Bytes.ToHexString(true), "pending");
        Assert.That(serializedPendingBefore, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"));
        Transaction txWithNextNonce = Build.A.Transaction.To(TestItem.AddressA)
            .WithValue(0.Ether).WithNonce(0).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        ValueTask<(Hash256? Hash, AcceptTxResult? AddTxResult)> resultNextNonce =
            ctx.Test.TxSender.SendTransaction(txWithNextNonce, TxHandlingOptions.None)!;
        Assert.That(AcceptTxResult.Accepted, Is.EqualTo(resultNextNonce.Result.AddTxResult));
        string serializedLatestAfter = await ctx.Test.TestEthRpc("eth_getTransactionCount", TestItem.AddressB.Bytes.ToHexString(true));
        Assert.That(serializedLatestAfter, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"));
        string serializedPendingAfter = await ctx.Test.TestEthRpc("eth_getTransactionCount", TestItem.AddressB.Bytes.ToHexString(true), "pending");
        Assert.That(serializedPendingAfter, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x1\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_filter_changes_empty()
    {
        using Context ctx = await Context.Create();
        string filterId = await NewFilter(ctx.Test, "eth_newBlockFilter");
        string serialized2 = await ctx.Test.TestEthRpc("eth_getFilterChanges", filterId);
        Assert.That(serialized2, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[],\"id\":67}"));
    }

    [Test]
    public async Task Eth_uninstall_filter()
    {
        using Context ctx = await Context.Create();
        string filterId = await NewFilter(ctx.Test, "eth_newBlockFilter");
        string serialized2 = await ctx.Test.TestEthRpc("eth_uninstallFilter", filterId);
        Assert.That(serialized2, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":true,\"id\":67}"));
    }

    [Test]
    public async Task Eth_uninstall_filter_returns_false_for_unknown_id([Values] bool uninstalledBefore)
    {
        using Context ctx = await Context.Create();
        string filterId = "0x0";
        if (uninstalledBefore)
        {
            filterId = await NewFilter(ctx.Test, "eth_newBlockFilter");
            _ = await ctx.Test.TestEthRpc("eth_uninstallFilter", filterId);
        }

        string serialized = await ctx.Test.TestEthRpc("eth_uninstallFilter", filterId);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":false,\"id\":67}"));
    }

    [Test]
    public async Task Eth_new_filter_over_client_limit_returns_limit_exceeded_only_to_that_client(
        [Values("eth_newFilter", "eth_newBlockFilter", "eth_newPendingTransactionFilter")] string method)
    {
        using Context ctx = await Context.Create(configurer: builder => builder.AddDecorator<IJsonRpcConfig>((_, config) =>
        {
            config.MaxFiltersPerClient = 1;
            return config;
        }));
        JsonRpcContext client = new(RpcEndpoint.Http) { RemoteAddress = IPAddress.Parse("10.0.0.1") };
        JsonRpcContext otherClient = new(RpcEndpoint.Http) { RemoteAddress = IPAddress.Parse("10.0.0.2") };

        object[] parameters = method == "eth_newFilter" ? [new { fromBlock = "latest" }] : [];

        string first = await RpcTest.TestSerializedRequest(ctx.Test.EthRpcModule, client, method, parameters);
        string overLimit = await RpcTest.TestSerializedRequest(ctx.Test.EthRpcModule, client, method, parameters);
        string other = await RpcTest.TestSerializedRequest(ctx.Test.EthRpcModule, otherClient, method, parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Does.Contain("\"result\""));
            Assert.That(overLimit, Does.Contain($"\"code\":{ErrorCodes.LimitExceeded}"));
            Assert.That(other, Does.Contain("\"result\""));
        }
    }

    [Test]
    public async Task Eth_new_filter_ids_cannot_be_guessed_from_each_other(
        [Values("eth_newFilter", "eth_newBlockFilter", "eth_newPendingTransactionFilter")] string method)
    {
        using Context ctx = await Context.Create();
        UInt256 first = await NewFilterId(ctx.Test, method);
        UInt256 second = await NewFilterId(ctx.Test, method);
        UInt256 neighbour = second - 1;

        string changes = await ctx.Test.TestEthRpc("eth_getFilterChanges", neighbour.ToHexString(true));
        string uninstall = await ctx.Test.TestEthRpc("eth_uninstallFilter", neighbour.ToHexString(true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.Not.EqualTo(first + 1), "ids are not sequential");
            Assert.That(changes, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"filter not found\"},\"id\":67}"));
            Assert.That(uninstall, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":false,\"id\":67}"));
            Assert.That(await ctx.Test.TestEthRpc("eth_getFilterChanges", first.ToHexString(true)), Does.Contain("\"result\""), "the first filter is still installed");
        }
    }

    private static async Task<string> NewFilter(TestRpcBlockchain chain, string method) =>
        (await NewFilterId(chain, method)).ToHexString(true);

    private static async Task<UInt256> NewFilterId(TestRpcBlockchain chain, string method)
    {
        object[] parameters = method == "eth_newFilter" ? [new { fromBlock = "latest" }] : [];
        using JsonRpcResponse response = await RpcTest.TestRequest(chain.EthRpcModule, method, parameters);
        return RpcTest.AssertSuccess<UInt256?>(response)!.Value;
    }

    [Test]
    public async Task Eth_uninstall_filter_returns_false_for_id_above_int_range()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_uninstallFilter", "0xd003d345df");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":false,\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_filter_changes_with_block()
    {
        using Context ctx = await Context.Create();
        string filterId = await NewFilter(ctx.Test, "eth_newBlockFilter");
        await ctx.Test.AddBlock();
        string serialized2 = await ctx.Test.TestEthRpc("eth_getFilterChanges", filterId);

        Assert.That(serialized2, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[\"0x166781de9c5f3328b7fc59c32e1dd1ec892021d95578258004ee221863a817a0\"],\"id\":67}"), serialized2.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_get_filter_changes_with_log_filter()
    {
        byte[] logCreateCode = Prepare.EvmCode
                .PushData(32)
                .PushData(0)
                .Op(Instruction.LOG0)
                .Done;

        Transaction createCodeTx = Build.A.Transaction
            .SignedAndResolved(TestItem.PrivateKeyA).WithChainId(TestBlockchainIds.ChainId).WithGasPrice(2)
            .WithCode(logCreateCode)
            .WithNonce(3).WithGasLimit(210200).WithGasPrice(20.GWei).TestObject;

        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(initialValues: 2.Ether);

        Hash256? blockHash = Keccak.Zero;
        void handleNewBlock(object? sender, BlockEventArgs e)
        {
            blockHash = e.Block.Hash;
            test.BlockTree.NewHeadBlock -= handleNewBlock;
        }
        test.BlockTree.NewHeadBlock += handleNewBlock;

        using JsonRpcResponse newFilterResp = await RpcTest.TestRequest(test.EthRpcModule, "eth_newFilter", new { fromBlock = "latest" });
        UInt256? filterId = RpcTest.AssertSuccess<UInt256?>(newFilterResp);
        string filterIdParameter = filterId?.ToString() ?? "0x0";
        string getFilterLogsSerialized1 = await test.TestEthRpc("eth_getFilterChanges", filterIdParameter);

        //expect empty - no changes so far
        Assert.That(getFilterLogsSerialized1, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[],\"id\":67}"));

        await test.AddBlock(createCodeTx);

        //expect new transaction logs
        string getFilterLogsSerialized2 = await test.TestEthRpc("eth_getFilterChanges", filterIdParameter);
        Assert.That(getFilterLogsSerialized2, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[{\"address\":\"0x0ffd3e46594919c04bcfd4e146203c8255670828\",\"blockHash\":\"0xf9fc52a47b7da4e8227cd60e9c368fa7d44df7f3226d5163005eec015588d64b\",\"blockNumber\":\"0x4\",\"blockTimestamp\":\"0x5e47e91a\",\"data\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"logIndex\":\"0x0\",\"removed\":false,\"topics\":[],\"transactionHash\":\"0x8c9c109bff7969c8aed8e51ab4ea35c6f835a0c3266bc5c5721821a38cbf5445\",\"transactionIndex\":\"0x0\"}],\"id\":67}"));

        //expect empty - previous call cleans logs
        string getFilterLogsSerialized3 = await test.TestEthRpc("eth_getFilterChanges", filterIdParameter);
        Assert.That(getFilterLogsSerialized3, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[],\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_filter_changes_with_tx()
    {
        using Context ctx = await Context.Create();
        string filterId = await NewFilter(ctx.Test, "eth_newPendingTransactionFilter");
        ctx.Test.AddTransactions(Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyD).TestObject);
        string serialized2 = await ctx.Test.TestEthRpc("eth_getFilterChanges", filterId);

        Assert.That(serialized2, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[\"0x190d9a78dbc61b1856162ab909976a1b28ba4a41ee041341576ea69686cd3b29\"],\"id\":67}"), serialized2.Replace("\"", "\\\""));
    }

    [TestCase("earliest", "0x0000000000000000000000000000000000000000000000000000000000abcdef")]
    [TestCase("latest", "0x0000000000000000000000000000000000000000000000000000000000abcdef")]
    [TestCase("pending", "0x0000000000000000000000000000000000000000000000000000000000abcdef")]
    [TestCase("0x0", "0x0000000000000000000000000000000000000000000000000000000000abcdef")]
    public async Task Eth_get_storage_at(string blockParameter, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageAt", TestItem.AddressA.Bytes.ToHexString(true), "0x1", blockParameter);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expectedResult}\",\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_storage_at_default_block()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageAt", TestItem.AddressA.Bytes.ToHexString(true), "0x1");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0000000000000000000000000000000000000000000000000000000000abcdef\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_storage_at_accepts_leading_zero_key()
    {
        // The zero-padded form of slot 1 must resolve to the same slot as "0x1".
        using Context ctx = await Context.Create();
        string paddedKey = "0x0000000000000000000000000000000000000000000000000000000000000001";
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageAt", TestItem.AddressA.Bytes.ToHexString(true), paddedKey, "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0000000000000000000000000000000000000000000000000000000000abcdef\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_storage_at_no_state_reports_state_unavailable_like_sibling_methods()
    {
        // A block with no state must fail with -32002 "No state available", matching eth_getBalance/getCode/
        // getTransactionCount/call — not surface a backend exception through the generic -32603 handler.
        using Context ctx = await Context.Create(useFlatDb: false);
        await Task.Delay(100); // Wait a bit for pruning
        ctx.Test.WorldStateManager.FlushCache(CancellationToken.None);
        ctx.Test.StateDb.Clear();
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageAt", TestItem.AddressA.Bytes.ToHexString(true), "0x1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Does.Contain("\"code\":-32002"));
            Assert.That(serialized, Does.Contain("No state available for block"));
        }
    }

    // HasStateForBlock passes but the read finds the node gone: state this node does not hold (a still-syncing flat
    // node, #13603) is -32002, while a genuinely missing trie node keeps the Geth-parity -32000.
    [TestCase(true, ErrorCodes.ResourceUnavailable, "No state available for block")]
    [TestCase(false, ErrorCodes.ResourceNotFound, "missing trie node")]
    public async Task Eth_get_storage_at_missing_trie_node_maps_by_cause(bool stateNotRetained, int expectedCode, string expectedMessage)
    {
        using Context ctx = await Context.Create(configurer: builder =>
            builder.AddDecorator<IStateReader>((_, inner) => new MissingStorageStateReader(inner, stateNotRetained)));

        string serialized = await ctx.Test.TestEthRpc("eth_getStorageAt", TestItem.AddressA.Bytes.ToHexString(true), "0x1");

        Assert.That(serialized, Does.Contain($"\"code\":{expectedCode}"));
        Assert.That(serialized, Does.Contain(expectedMessage));
    }

    private sealed class MissingStorageStateReader(IStateReader inner, bool stateNotRetained) : ForwardingStateReader(inner)
    {
        public override void GetStorage(BlockHeader? baseBlock, Address address, in UInt256 index, out UInt256 value) =>
            throw new MissingTrieNodeException($"State for block {baseBlock?.Number} is unavailable", null, TreePath.Empty, Keccak.EmptyTreeHash,
                stateNotRetained ? new StateNotRetainedException($"No state available for block {baseBlock?.Number}") : null);
    }

    private abstract class ForwardingStateReader(IStateReader inner) : IStateReader
    {
        public virtual bool TryGetAccount(BlockHeader? baseBlock, Address address, out AccountStruct account) => inner.TryGetAccount(baseBlock, address, out account);
        public virtual void GetStorage(BlockHeader? baseBlock, Address address, in UInt256 index, out UInt256 value) => inner.GetStorage(baseBlock, address, in index, out value);
        public byte[]? GetCode(Hash256 codeHash) => inner.GetCode(codeHash);
        public byte[]? GetCode(in ValueHash256 codeHash) => inner.GetCode(in codeHash);
        public void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions = null, VisitingStats? diagnostics = null) where TCtx : struct, INodeContext<TCtx> =>
            inner.RunTreeVisitor(treeVisitor, baseBlock, visitingOptions, diagnostics);
        public void RunTreeVisitor<TCtx>(INodeRecordVisitor<TCtx> visitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions, VisitingStats? diagnostics) where TCtx : struct, INodeContext<TCtx> =>
            inner.RunTreeVisitor(visitor, baseBlock, visitingOptions, diagnostics);
        public bool HasStateForBlock(BlockHeader? baseBlock) => inner.HasStateForBlock(baseBlock);
    }

    private static IEnumerable<TestCaseData> EthGetStorageValuesCases()
    {
        string addressA = TestItem.AddressA.Bytes.ToHexString(true);
        string addressB = TestItem.AddressB.Bytes.ToHexString(true);
        string zero = "0x0000000000000000000000000000000000000000000000000000000000000000";
        string abcdef = "0x0000000000000000000000000000000000000000000000000000000000abcdef";

        yield return new TestCaseData(
                new Dictionary<Address, UInt256[]> { [TestItem.AddressA] = [UInt256.One] },
                $"{{\"jsonrpc\":\"2.0\",\"result\":{{\"{addressA}\":[\"{abcdef}\"]}},\"id\":67}}")
            .SetName("Eth_get_storage_values_WhenSingleSlotRequested_ReturnsPaddedStorageValue");

        yield return new TestCaseData(
                new Dictionary<Address, UInt256[]> { [TestItem.AddressA] = [UInt256.One, UInt256.Zero] },
                $"{{\"jsonrpc\":\"2.0\",\"result\":{{\"{addressA}\":[\"{abcdef}\",\"{zero}\"]}},\"id\":67}}")
            .SetName("Eth_get_storage_values_WhenMultipleSlotsRequested_ReturnsValuesInRequestOrder");

        yield return new TestCaseData(
                new Dictionary<Address, UInt256[]> { [TestItem.AddressB] = [UInt256.Zero] },
                $"{{\"jsonrpc\":\"2.0\",\"result\":{{\"{addressB}\":[\"{zero}\"]}},\"id\":67}}")
            .SetName("Eth_get_storage_values_WhenAccountHasNoStorage_ReturnsZeros");

        yield return new TestCaseData(
                new Dictionary<Address, UInt256[]>(),
                "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"empty request\"},\"id\":67}")
            .SetName("Eth_get_storage_values_WhenRequestDictionaryIsEmpty_ReturnsInvalidParams");

        yield return new TestCaseData(
                new Dictionary<Address, UInt256[]> { [TestItem.AddressA] = [] },
                "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"empty request\"},\"id\":67}")
            .SetName("Eth_get_storage_values_WhenAllSlotArraysAreEmpty_ReturnsInvalidParams");

        yield return new TestCaseData(
                new Dictionary<Address, UInt256[]> { [TestItem.AddressA] = Enumerable.Range(0, EthRpcModule.MaxGetStorageSlots + 1).Select(i => (UInt256)i).ToArray() },
                $"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32602,\"message\":\"too many slots (max {EthRpcModule.MaxGetStorageSlots})\"}},\"id\":67}}")
            .SetName("Eth_get_storage_values_WhenSlotCountExceedsLimit_ReturnsInvalidParams");
    }

    [TestCaseSource(nameof(EthGetStorageValuesCases))]
    public async Task Eth_get_storage_values(Dictionary<Address, UInt256[]> requests, string expected)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageValues", requests, "latest");
        Assert.That(serialized, Is.EqualTo(expected));
    }

    [Test]
    public async Task Eth_get_storage_values_match_the_per_slot_reads([Values] bool useFlatDb)
    {
        using Context ctx = await Context.Create(useFlatDb: useFlatDb);
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        Dictionary<Address, UInt256[]> requests = new()
        {
            [TestItem.AddressA] = [UInt256.One, 2, UInt256.One],
            [TestItem.AddressF] = [UInt256.One, 3],
        };

        string serialized = await ctx.Test.TestEthRpc("eth_getStorageValues", requests, "latest");

        string expected = string.Join(",", requests.Select(entry =>
            $"\"{entry.Key.Bytes.ToHexString(true)}\":[" + string.Join(",", entry.Value.Select(slot =>
            {
                ctx.Test.StateReader.GetStorage(head, entry.Key, in slot, out UInt256 value);
                return $"\"{value.ToBigEndian().ToHexString(true)}\"";
            })) + "]"));
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{" + expected + "},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_storage_values_accepts_leading_zero_key()
    {
        using Context ctx = await Context.Create();
        string addressA = TestItem.AddressA.Bytes.ToHexString(true);
        Dictionary<Address, string[]> request = new() { [TestItem.AddressA] = ["0x0000000000000000000000000000000000000000000000000000000000000001"] };
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageValues", request, "latest");
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{{\"{addressA}\":[\"0x0000000000000000000000000000000000000000000000000000000000abcdef\"]}},\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_proof_accepts_leading_zero_key([Values(2, 5)] int keyCount)
    {
        // Both encodings name slot 1: same proof and value, but each entry echoes its own encoding.
        // 5 keys reach the batched hashing path on AVX2-only hosts too.
        using Context ctx = await Context.Create();
        string padded = "0x0000000000000000000000000000000000000000000000000000000000000001";
        string[] keys = [.. Enumerable.Range(0, keyCount).Select(i => i % 2 == 0 ? "0x1" : padded)];
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), keys, "latest");

        JArray storageProof = (JArray)JToken.Parse(serialized)["result"]!["storageProof"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storageProof.Select(static p => (string?)p["key"]), Is.EqualTo(keys));
            Assert.That(storageProof.Select(static p => (string?)p["value"]), Is.All.EqualTo("0xabcdef"));
            Assert.That(storageProof.Select(static p => p["proof"]!.ToString()), Is.All.EqualTo(storageProof[0]["proof"]!.ToString()));
        }
    }

    [TestCase("0x1", "0x1")]
    [TestCase("0x01", "0x1")]
    [TestCase("0x0", "0x0")]
    [TestCase("0x", "0x0")]
    [TestCase("0x000000000000000000000000000000000000000000000000000000000000001", "0x0000000000000000000000000000000000000000000000000000000000000001")]
    [TestCase("0x0000000000000000000000000000000000000000000000000000000000000001", "0x0000000000000000000000000000000000000000000000000000000000000001")]
    [TestCase("0x00000000000000000000000000000000000000000000000000000000000001", "0x1")]
    [TestCase("0x0000000000000000000000000000000000000000000000000000000000ABCDEF", "0x0000000000000000000000000000000000000000000000000000000000abcdef")]
    [TestCase("0xABCDEF", "0xabcdef")]
    public async Task Eth_get_proof_echoes_storage_key(string key, string expectedKey)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), new[] { key }, "latest");

        JArray storageProof = (JArray)JToken.Parse(serialized)["result"]!["storageProof"]!;
        Assert.That(storageProof.Select(static p => (string?)p["key"]), Is.EqualTo(new[] { expectedKey }), serialized);
    }

    [Test]
    public async Task Eth_get_proof_returns_one_entry_per_key_in_request_order()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), new[] { "0x2", "0x1", "0x1" }, "latest");

        JArray storageProof = (JArray)JToken.Parse(serialized)["result"]!["storageProof"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storageProof.Select(static p => (string?)p["key"]), Is.EqualTo(new[] { "0x2", "0x1", "0x1" }));
            Assert.That(storageProof.Select(static p => (string?)p["value"]), Is.EqualTo(new[] { "0x0", "0xabcdef", "0xabcdef" }));
            Assert.That(storageProof[2]["proof"]!.ToString(), Is.EqualTo(storageProof[1]["proof"]!.ToString()));
        }
    }

    [TestCase("\"0xzz\"")]
    [TestCase("\"0x10000000000000000000000000000000000000000000000000000000000000000\"")]
    [TestCase("\"1\"")]
    [TestCase("1")]
    public async Task Eth_get_proof_rejects_invalid_storage_key(string key)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), $"[{key}]", "latest");
        Assert.That(serialized, Does.Contain($"\"code\":{ErrorCodes.InvalidParams}"), serialized);
    }

    // Retained state is answered; state the node no longer keeps is 4444, but a node still syncing state keeps -32002.
    [TestCase(SyncMode.Full, ErrorCodes.PrunedHistoryUnavailable)]
    [TestCase(SyncMode.StateNodes, ErrorCodes.ResourceUnavailable)]
    public async Task Eth_get_proof_no_state_maps_by_sync_mode(SyncMode syncMode, int expectedCode)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithSyncMode(syncMode)
            .WithFlatDb(false)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build();
        chain.WorldStateManager.FlushCache(CancellationToken.None);
        chain.StateDb.Clear();

        string serialized = await chain.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), new[] { "0x1" }, "latest");
        Assert.That(serialized, Does.Contain($"\"code\":{expectedCode}"), serialized);
    }

    [Test]
    public async Task Eth_get_proof_unprocessed_block_is_not_reported_as_pruned([Values] bool aheadOfHead)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithSyncMode(SyncMode.Full)
            .WithConfig(new JsonRpcConfig { Timeout = -1 })
            .Build();
        Block head = chain.BlockTree.Head!;
        Block parent = aheadOfHead ? head : chain.BlockTree.FindBlock(head.ParentHash!)!;
        Block unprocessed = Build.A.Block.WithParent(parent).WithStateRoot(TestItem.KeccakA).WithExtraData([1]).TestObject;
        chain.BlockTree.SuggestBlock(unprocessed, BlockTreeSuggestOptions.ForceDontSetAsMain);

        string serialized = await chain.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), new[] { "0x1" }, new BlockParameter(unprocessed.Hash!));
        Assert.That(serialized, Does.Contain($"\"code\":{ErrorCodes.ResourceUnavailable}"), serialized);
    }

    [TestCase("earliest", TestName = "Eth_get_storage_values_WhenEarliestBlock_ReturnsStorageValue")]
    [TestCase("latest", TestName = "Eth_get_storage_values_WhenLatestBlock_ReturnsStorageValue")]
    [TestCase("pending", TestName = "Eth_get_storage_values_WhenPendingBlock_ReturnsStorageValue")]
    [TestCase("0x0", TestName = "Eth_get_storage_values_WhenBlockByNumber_ReturnsStorageValue")]
    public async Task Eth_get_storage_values_WhenBlockParameterProvided_ReturnsStorageValue(string blockParameter)
    {
        using Context ctx = await Context.Create();
        string addressA = TestItem.AddressA.Bytes.ToHexString(true);
        BlockHeader? latestHeader = ctx.Test.BlockFinder.FindHeader(new BlockParameter(BlockParameterType.Latest));
        Assert.That(latestHeader, Is.Not.Null, "precondition: blockchain must have a latest block with initialized state");
        Dictionary<Address, UInt256[]> requests = new() { [TestItem.AddressA] = [UInt256.One] };
        string serialized = await ctx.Test.TestEthRpc("eth_getStorageValues", requests, blockParameter);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{{\"{addressA}\":[\"0x0000000000000000000000000000000000000000000000000000000000abcdef\"]}},\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_block_number()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_blockNumber");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x3\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_balance_internal_error()
    {
        using Context ctx = await Context.Create();
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Head.Returns((Block?)null);

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getBalance", TestItem.AddressA.Bytes.ToHexString(true), "0x1");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32603,\"message\":\"Incorrect head block\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_balance_incorrect_parameters()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBalance", TestItem.KeccakA.Bytes.ToHexString(true), "0x1");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"invalid argument 0: hex string has length 64, want 40 for common.Address\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_balance_future_block_returns_header_not_found([Values("0xFFFFFFFFF", "0x99999999999999")] string blockParameter)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBalance", TestItem.AddressA.Bytes.ToHexString(true), blockParameter);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"header not found\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_syncing_true()
    {
        using Context ctx = await Context.Create();

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int i = 0; i < 897; ++i)
        {
            await ctx.Test.AddBlock();
        }

        BlockHeader header = ctx.Test.BlockTree.Genesis!;
        for (int i = 0; i < 1000; i++)
        {
            BlockHeader newHeader = Build.A.BlockHeader.WithParent(header).TestObject;
            ctx.Test.BlockTree.Insert(newHeader);
            header = newHeader;
        }

        string serialized = await ctx.Test.TestEthRpc("eth_syncing");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"startingBlock\":\"0x3\",\"currentBlock\":\"0x384\",\"highestBlock\":\"0x3e8\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_syncing_false()
    {
        using Context ctx = await Context.Create();

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int i = 0; i < 897; ++i)
        {
            await ctx.Test.AddBlock();
        }

        BlockHeader header = ctx.Test.BlockTree.Genesis!;
        for (int i = 0; i < 901; i++)
        {
            BlockHeader newHeader = Build.A.BlockHeader.WithParent(header).TestObject;
            ctx.Test.BlockTree.Insert(newHeader);
            header = newHeader;
        }

        string serialized = await ctx.Test.TestEthRpc("eth_syncing");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":false,\"id\":67}"));
    }

    private static TestRpcBlockchain.Builder<TestRpcBlockchain> CreateLogsTestBlockchainBuilder(bool enableLogsStreamMode)
        => TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableLogsStreamMode = enableLogsStreamMode });

    private static async Task<string> WriteLogsStreamableResponseAsync(LogsStreamableResult result, CancellationToken cancellationToken = default)
    {
        using JsonRpcSuccessResponse response = new() { Id = new JsonRpcId(67L), Result = result };

        return await WriteJsonRpcResponseAsync(response, cancellationToken);
    }

    private static LogsStreamableResult CreateLogsStreamableResult(
        IEnumerable<FilterLog> logs,
        long? maxLogsResponseBodySize = null,
        long? maxBatchResponseBodySize = null,
        CancellationTokenSource? timeout = null) =>
        new(logs, 0, enforceMaxLogs: false, maxLogsResponseBodySize, maxBatchResponseBodySize, timeout ?? new CancellationTokenSource(), default);

    private static IEnumerable<TestCaseData> LogsStreamStatusCases()
    {
        yield return new TestCaseData(
            "Truncated",
            """{"jsonrpc":"2.0","result":[],"_streamStatus":"truncated","id":67}""")
            .SetName($"{nameof(Eth_get_logs_stream_mode_writes_status)}_Truncated");
        yield return new TestCaseData(
            "Timeout",
            """{"jsonrpc":"2.0","result":[],"_streamStatus":"timeout","id":67}""")
            .SetName($"{nameof(Eth_get_logs_stream_mode_writes_status)}_Timeout");
        yield return new TestCaseData(
            "Failed",
            ExpectedFilterLogStreamResponse("failed"))
            .SetName($"{nameof(Eth_get_logs_stream_mode_writes_status)}_Failed");
    }

    private static async Task<string> WriteJsonRpcResponseAsync(JsonRpcResponse response, CancellationToken cancellationToken = default)
    {
        Pipe pipe = new();
        CountingPipeWriter writer = new(pipe.Writer);

        await JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, cancellationToken);
        await writer.CompleteAsync();

        System.IO.Pipelines.ReadResult read = await pipe.Reader.ReadAsync(cancellationToken);
        string serialized = Encoding.UTF8.GetString(read.Buffer.ToArray());
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await pipe.Reader.CompleteAsync();
        return serialized;
    }

    [Test]
    public async Task Eth_get_filter_logs([Values] bool enableLogsStreamMode)
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = CreateLogsBridge([CreateTestFilterLog()]);

        ctx.Test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode).WithBlockchainBridge(bridge).Build();
        InstallLogFilter(ctx.Test);
        string serialized = await ctx.Test.TestEthRpc("eth_getFilterLogs", "0x1");

        string expected = enableLogsStreamMode ? ExpectedFilterLogStreamResponse("complete") : ExpectedFilterLogResponse;
        Assert.That(serialized, Is.EqualTo(expected));
    }

    [TestCase(2, 1, false)]
    [TestCase(2, 1, true)]
    [TestCase(0, 20_000, false)]
    [TestCase(40, 0, false)]
    [TestCase(40, 40, false)]
    [TestCase(41, 40, false)]
    [TestCase(41, 40, true)]
    [TestCase(2, int.MaxValue, false)]
    public async Task Eth_get_filter_logs_respects_max_logs_per_response(int logCount, int maxLogsPerResponse, bool authenticated)
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = CreateLogsBridge(Enumerable.Range(0, logCount).Select(static _ => CreateTestFilterLog()).ToArray());

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge)
            .WithConfig(new JsonRpcConfig { EnableLogsStreamMode = false, MaxLogsPerResponse = maxLogsPerResponse })
            .Build();
        InstallLogFilter(ctx.Test);

        JsonRpcContext context = new(authenticated ? RpcEndpoint.IPC : RpcEndpoint.Http);
        string serialized = await RpcTest.TestSerializedRequest(ctx.Test.EthRpcModule, context, "eth_getFilterLogs", "0x1");

        if (!authenticated && maxLogsPerResponse != 0 && logCount > maxLogsPerResponse)
        {
            Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32005,\"message\":\"Too many logs requested. Max logs per response is {maxLogsPerResponse}.\"}},\"id\":67}}"));
        }
        else
        {
            using JsonDocument document = JsonDocument.Parse(serialized);
            Assert.That(document.RootElement.GetProperty("result").GetArrayLength(), Is.EqualTo(logCount));
        }
    }

    [Test]
    public async Task Eth_get_filter_logs_stream_mode_stops_before_reading_past_max_logs()
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = CreateLogsBridge(GetLogs());

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge)
            .WithConfig(new JsonRpcConfig { EnableLogsStreamMode = true, MaxLogsPerResponse = 1 })
            .Build();
        InstallLogFilter(ctx.Test);

        string serialized = await ctx.Test.TestEthRpc("eth_getFilterLogs", "0x1");

        Assert.That(serialized, Is.EqualTo(ExpectedFilterLogStreamResponse("truncated")));

        static IEnumerable<FilterLog> GetLogs()
        {
            yield return CreateTestFilterLog();
            throw new InvalidOperationException("Stream mode read past MaxLogsPerResponse.");
        }
    }

    [Test]
    public async Task Unknown_filter_id_returns_filter_not_found([Values("eth_getFilterLogs", "eth_getFilterChanges")] string method, [Values] bool overflowingId)
    {
        using Context ctx = await Context.Create();
        string filterId = overflowingId ? (int.MaxValue + (UInt256)10).ToHexString(true) : "0x5";

        string serialized = await ctx.Test.TestEthRpc(method, filterId);

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"filter not found\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_logs_get_filter_logs_same_result([Values] bool enableLogsStreamMode)
    {
        byte[] logCreateCode = Prepare.EvmCode
                .PushData(32)
                .PushData(0)
                .Op(Instruction.LOG0)
                .Done;

        Transaction createCodeTx = Build.A.Transaction
            .SignedAndResolved(TestItem.PrivateKeyA).WithChainId(TestBlockchainIds.ChainId).WithGasPrice(2)
            .WithCode(logCreateCode)
            .WithNonce(3).WithGasLimit(210200).WithGasPrice(20.GWei).TestObject;

        using TestRpcBlockchain test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode).Build(initialValues: 2.Ether);

        Hash256? blockHash = Keccak.Zero;

        void HandleNewBlock(object? sender, BlockReplacementEventArgs e)
        {
            blockHash = e.Block.Hash;
            test.BlockTree.BlockAddedToMain -= HandleNewBlock;
        }
        test.BlockTree.BlockAddedToMain += HandleNewBlock;

        await test.AddBlock(createCodeTx);

        string getLogsSerialized = await test.TestEthRpc("eth_getLogs", $"{{\"blockHash\":\"{blockHash}\"}}");

        using JsonRpcResponse newFilterResp = await RpcTest.TestRequest(test.EthRpcModule, "eth_newFilter", new { blockHash = blockHash });
        UInt256? filterId = RpcTest.AssertSuccess<UInt256?>(newFilterResp);
        string getFilterLogsSerialized = await test.TestEthRpc("eth_getFilterLogs", filterId?.ToString() ?? "0x0");

        Assert.That(getFilterLogsSerialized, Is.EqualTo(getLogsSerialized));
    }

    [Test]
    public async Task Eth_get_logs_writes_each_log_as_its_filter_log([Values] bool enableLogsStreamMode)
    {
        byte[] data = new byte[64];
        data[^1] = 0x42;
        byte[] logCreateCode = Prepare.EvmCode
            .Log(0, 0)
            .StoreDataInMemory(0, data)
            .Log(64, 0, [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD])
            .Log(1, 63, [TestItem.KeccakA])
            .Done;

        using TestRpcBlockchain test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode).Build(initialValues: 2.Ether);
        ulong nonce = 3;
        for (int block = 0; block < 2; block++)
        {
            await test.AddBlock(CreateLogTx(nonce++), CreateLogTx(nonce++));
        }

        string serialized = await test.TestEthRpc("eth_getLogs", """{"fromBlock":"earliest","toBlock":"latest"}""");

        FilterLog[] logs = test.Bridge.GetLogs(BlockParameter.Earliest, BlockParameter.Latest).ToArray();
        EthereumJsonSerializer serializer = new();
        string expected = $"[{string.Join(",", logs.Select(log => serializer.Serialize(log)))}]";
        using JsonDocument response = JsonDocument.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs, Has.Length.EqualTo(12));
            Assert.That(response.RootElement.GetProperty("result").GetRawText(), Is.EqualTo(expected));
        }

        Transaction CreateLogTx(ulong txNonce) => Build.A.Transaction
            .WithCode(logCreateCode).WithNonce(txNonce).WithGasLimit(210200).WithGasPrice(20.GWei)
            .WithChainId(TestBlockchainIds.ChainId).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
    }

    private static IEnumerable<TestCaseData> EthGetLogsCases()
    {
        foreach ((string name, string parameter, string expected) in EthGetLogsCaseParameters())
        {
            yield return new TestCaseData(parameter, expected, false)
                .SetName($"{nameof(Eth_get_logs)}_{name}_Buffered");
            yield return new TestCaseData(parameter, expected, true)
                .SetName($"{nameof(Eth_get_logs)}_{name}_Stream");
        }
    }

    private static IEnumerable<(string Name, string Parameter, string Expected)> EthGetLogsCaseParameters()
    {
        yield return ("EmptyFilter", "{}", ExpectedFilterLogResponse);
        yield return (
            "ExplicitRangeAddressAndTopic",
            """{"fromBlock":"0x2","toBlock":"latest","address":"0x0000000000000000000000000000000000000001","topics":["0x0000000000000000000000000000000000000000000000000000000000000001"]}""",
            ExpectedFilterLogResponse);
        yield return (
            "EarliestToPendingAddressArray",
            """{"fromBlock":"earliest","toBlock":"pending","address":["0x0000000000000000000000000000000000000001", "0x0000000000000000000000000000000000000001"],"topics":["0x0000000000000000000000000000000000000000000000000000000000000001", "0x0000000000000000000000000000000000000000000000000000000000000002"]}""",
            ExpectedFilterLogResponse);
        yield return (
            "NestedTopics",
            """{"topics":[null, ["0x0000000000000000000000000000000000000000000000000000000000000001", "0x0000000000000000000000000000000000000000000000000000000000000002"]]}""",
            ExpectedFilterLogResponse);
        yield return (
            "FutureFromBlock",
            """{"fromBlock":"0x10","toBlock":"latest","address":"0x0000000000000000000000000000000000000001","topics":["0x0000000000000000000000000000000000000000000000000000000000000001"]}""",
            """{"jsonrpc":"2.0","error":{"code":-32602,"message":"requested block range is in the future"},"id":67}""");
        yield return (
            "ExplicitBlockRange",
            """{"fromBlock":"0x2","toBlock":"0x3","address":"0x0000000000000000000000000000000000000001","topics":["0x0000000000000000000000000000000000000000000000000000000000000001"]}""",
            ExpectedFilterLogResponse);
        yield return (
            "InvalidBlockRange",
            """{"fromBlock":"0x2","toBlock":"0x1","address":"0x0000000000000000000000000000000000000001","topics":["0x0000000000000000000000000000000000000000000000000000000000000001"]}""",
            """{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid block range params"},"id":67}""");
        yield return (
            "FutureBlockRange",
            """{"fromBlock":"0x11","toBlock":"0x12","address":"0x0000000000000000000000000000000000000001","topics":["0x0000000000000000000000000000000000000000000000000000000000000001"]}""",
            """{"jsonrpc":"2.0","error":{"code":-32602,"message":"requested block range is in the future"},"id":67}""");
        yield return ("NumberFilter", "0", """{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 0: expected a filter object"},"id":67}""");
        yield return ("ArrayFilter", "[]", """{"jsonrpc":"2.0","error":{"code":-32602,"message":"invalid argument 0: expected a filter object"},"id":67}""");
    }

    [TestCaseSource(nameof(EthGetLogsCases))]
    public async Task Eth_get_logs(string parameter, string expected, bool enableLogsStreamMode)
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns([CreateTestFilterLog()]);

        ctx.Test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode).WithBlockchainBridge(bridge).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getLogs", parameter);

        string expectedResponse = enableLogsStreamMode && expected == ExpectedFilterLogResponse
            ? ExpectedFilterLogStreamResponse("complete")
            : expected;
        Assert.That(serialized, Is.EqualTo(expectedResponse));
    }

    private static async Task<string> CallLogsMethod(Context ctx, string method, string filter)
    {
        string parameter = filter;

        if (method == "eth_getFilterLogs")
        {
            using JsonRpcResponse newFilterResponse = await RpcTest.TestRequest(ctx.Test.EthRpcModule, "eth_newFilter", filter);
            parameter = RpcTest.AssertSuccess<UInt256?>(newFilterResponse)?.ToString() ?? "0x0";
        }

        return await ctx.Test.TestEthRpc(method, parameter);
    }

    private static IEnumerable<TestCaseData> MaxBlockDepthCases()
    {
        foreach ((string name, int maxBlockDepth, string filter, bool shouldReject) in Cases())
        {
            yield return new TestCaseData("eth_getLogs", maxBlockDepth, filter, shouldReject).SetName($"{{m}}_getLogs_{name}");
            yield return new TestCaseData("eth_getFilterLogs", maxBlockDepth, filter, shouldReject).SetName($"{{m}}_getFilterLogs_{name}");
        }

        static IEnumerable<(string Name, int MaxBlockDepth, string Filter, bool ShouldReject)> Cases()
        {
            const int range = TestBlockchain.HeadNumber + 1;
            const int tooLow = range - 1;

            string head = $"0x{TestBlockchain.HeadNumber:x}";
            string wholeChain = $$"""{"fromBlock":"0x0","toBlock":"{{head}}"}""";
            string fromOmitted = $$"""{"toBlock":"{{head}}"}""", toOmitted = """{"fromBlock":"0x0"}""";

            yield return ($"range {range} exceeds limit {tooLow} -> rejected", tooLow, wholeChain, true);
            yield return ($"range {range} within limit {range} -> allowed", range, wholeChain, false);
            yield return ("limit disabled -> allowed", 0, wholeChain, false);
            yield return ("fromBlock omitted -> Latest, range 1 within limit 1 -> allowed", 1, fromOmitted, false);
            yield return ($"toBlock omitted -> Latest, range {range} exceeds limit {tooLow} -> rejected", tooLow, toOmitted, true);
            yield return ($"toBlock omitted -> Latest, range {range} within limit {range} -> allowed", range, toOmitted, false);
        }
    }

    [TestCaseSource(nameof(MaxBlockDepthCases))]
    public async Task Eth_logs_enforce_max_block_depth(string method, int maxBlockDepth, string filter, bool shouldReject)
    {
        using Context ctx = await Context.Create();

        ctx.Test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode: false)
            .WithReceiptConfig(new ReceiptConfig { MaxBlockDepth = maxBlockDepth })
            .Build();

        string serialized = await CallLogsMethod(ctx, method, filter);

        if (shouldReject)
        {
            Assert.That(serialized, Does.Contain($"\"code\":{ErrorCodes.InvalidParams}"));
            Assert.That(serialized, Does.Contain(nameof(IReceiptConfig.MaxBlockDepth)));
        }
        else
        {
            Assert.That(serialized, Does.Not.Contain("\"error\""));
        }
    }

    private static IEnumerable<TestCaseData> ReversedRangeEndingAtBlockZeroCases()
    {
        foreach ((string name, string filter, ulong expectedFromBlock) in Cases())
        {
            yield return new TestCaseData("eth_getLogs", filter, expectedFromBlock, false).SetName($"{{m}}_getLogs_{name}_Buffered");
            yield return new TestCaseData("eth_getLogs", filter, expectedFromBlock, true).SetName($"{{m}}_getLogs_{name}_Stream");
            yield return new TestCaseData("eth_getFilterLogs", filter, expectedFromBlock, false).SetName($"{{m}}_getFilterLogs_{name}_Buffered");
            yield return new TestCaseData("eth_getFilterLogs", filter, expectedFromBlock, true).SetName($"{{m}}_getFilterLogs_{name}_Stream");
        }

        static IEnumerable<(string Name, string Filter, ulong ExpectedFromBlock)> Cases()
        {
            yield return ("latest_to_earliest", """{"fromBlock":"latest","toBlock":"earliest"}""", TestBlockchain.HeadNumber);
            yield return ("latest_to_block_zero", """{"fromBlock":"latest","toBlock":"0x0"}""", TestBlockchain.HeadNumber);
            yield return ("explicit_from_to_earliest", """{"fromBlock":"0x2","toBlock":"earliest"}""", 2UL);
        }
    }

    [TestCaseSource(nameof(ReversedRangeEndingAtBlockZeroCases))]
    public async Task Eth_logs_reject_reversed_range_ending_at_block_zero(string method, string filter, ulong expectedFromBlock, bool enableLogsStreamMode)
    {
        using Context ctx = await Context.Create();

        ctx.Test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode).Build();

        string serialized = await CallLogsMethod(ctx, method, filter);

        string message = $"From block {expectedFromBlock} is later than to block 0.";
        Assert.That(serialized, Is.EqualTo(
            $$"""{"jsonrpc":"2.0","error":{"code":-32602,"message":"{{message}}"},"id":67}"""));
    }

    [TestCase("""{"fromBlock":"0x1","toBlock":"0x64"}""", ErrorCodes.InvalidParams)]
    [TestCase("""{"fromBlock":"0x64"}""", ErrorCodes.InvalidParams)]
    [TestCase("""{"fromBlock":"0x2","toBlock":"0x1"}""", ErrorCodes.InvalidParams)]
    [TestCase("""{"fromBlock":"safe"}""", ErrorCodes.ResourceNotFound)]
    [TestCase("""{"blockHash":"0x00000000000000000000000000000000000000000000000000000000000000ff"}""", ErrorCodes.ResourceNotFound)]
    public async Task Eth_getFilterLogs_reports_unresolvable_range_like_eth_getLogs(string filter, int expectedErrorCode)
    {
        using Context ctx = await Context.Create();
        ctx.Test = await CreateLogsTestBlockchainBuilder(enableLogsStreamMode: false).Build();

        string getLogs = await CallLogsMethod(ctx, "eth_getLogs", filter);
        string getFilterLogs = await CallLogsMethod(ctx, "eth_getFilterLogs", filter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(getLogs, Does.Contain($"\"code\":{expectedErrorCode},"));
            Assert.That(getFilterLogs, Is.EqualTo(getLogs));
        }
    }

    [TestCase("eth_getLogs", "{}")]
    [TestCase("eth_getFilterLogs", "0x1")]
    public async Task Eth_logs_ignore_max_logs_response_body_size_when_stream_mode_disabled(string method, string parameter)
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = CreateLogsBridge([CreateTestFilterLog()]);

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge)
            .WithConfig(new JsonRpcConfig { EnableLogsStreamMode = false, MaxLogsResponseBodySize = 64 })
            .Build();
        InstallLogFilter(ctx.Test);

        string serialized = await ctx.Test.TestEthRpc(method, parameter);

        Assert.That(serialized, Is.EqualTo(ExpectedFilterLogResponse));
    }

    [Test]
    public async Task Eth_get_logs_stream_mode_stops_before_reading_past_max_logs()
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(static _ => GetLogs());

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge)
            .WithConfig(new JsonRpcConfig { EnableLogsStreamMode = true, MaxLogsPerResponse = 1 })
            .Build();

        string serialized = await ctx.Test.TestEthRpc("eth_getLogs", "{}");

        Assert.That(serialized, Is.EqualTo(ExpectedFilterLogStreamResponse("truncated")));

        static IEnumerable<FilterLog> GetLogs()
        {
            yield return CreateTestFilterLog();
            throw new InvalidOperationException("Stream mode read past MaxLogsPerResponse.");
        }
    }

    [Test]
    public async Task Eth_get_logs_stream_mode_stops_before_response_body_limit()
    {
        using LogsStreamableResult result = CreateLogsStreamableResult([CreateTestFilterLog()], maxLogsResponseBodySize: 64);
        using MemoryStream stream = new();
        CountingPipeWriter writer = new(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)));

        await result.WriteToAsync(writer, CancellationToken.None);
        await writer.FlushAsync();
        await writer.CompleteAsync();

        Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo("[]"));
    }

    [Test]
    public async Task Eth_get_logs_envelope_preserves_body_limit([Values] bool isBatch, [Values(1, 100)] int allowedLogs, [Values] bool observed)
    {
        string logJson = JsonSerializer.Serialize(CreateTestFilterLog(), EthereumJsonSerializer.JsonOptions);
        int logBytes = Encoding.UTF8.GetByteCount(logJson);
        long priorBytes = isBatch ? 1000 : 0;
        long limit = priorBytes + 26 + allowedLogs * (logBytes + 1) + LogsStreamEnvelopeEndReserveBytes;
        using LogsStreamableResult result = CreateLogsStreamableResult(
            Enumerable.Repeat(CreateTestFilterLog(), allowedLogs + 1),
            maxLogsResponseBodySize: isBatch ? long.MaxValue : limit,
            maxBatchResponseBodySize: isBatch ? limit : null);
        using JsonRpcSuccessResponse response = new() { Id = new JsonRpcId(67L), Result = result };
        JsonRpcResponseWriterStreamingIdTests.RecordingObserver observer = new();
        if (observed) response.ObserveStreamedResult(observer, NullLogger.Instance);
        using MemoryStream stream = new();
        CountingPipeWriter writer = new(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), priorBytes);

        await JsonRpcResponseWriter.WriteAsync(writer, response, EthereumJsonSerializer.JsonOptions, isBatch, CancellationToken.None);
        await writer.CompleteAsync();
        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("result").GetArrayLength(), Is.EqualTo(allowedLogs));
            Assert.That(document.RootElement.GetProperty("_streamStatus").GetString(), Is.EqualTo("truncated"));
            if (observed) Assert.That(observer.Succeeded, Is.False);
        }
    }

    [TestCaseSource(nameof(LogsStreamStatusCases))]
    public async Task Eth_get_logs_stream_mode_writes_status(string statusCase, string expected)
    {
        string serialized = await WriteLogsStreamableResponseAsync(CreateLogsStreamableStatusResult(statusCase));

        Assert.That(serialized, Is.EqualTo(expected));

        static LogsStreamableResult CreateLogsStreamableStatusResult(string statusCase) =>
            statusCase switch
            {
                "Truncated" => CreateLogsStreamableResult([CreateTestFilterLog()], maxLogsResponseBodySize: 64),
                "Timeout" => CreateTimeoutResult(),
                "Failed" => CreateLogsStreamableResult(GetLogs()),
                _ => throw new ArgumentOutOfRangeException(nameof(statusCase), statusCase, null)
            };

        static LogsStreamableResult CreateTimeoutResult()
        {
            CancellationTokenSource timeout = new();
            timeout.Cancel();
            return CreateLogsStreamableResult([CreateTestFilterLog()], timeout: timeout);
        }

        static IEnumerable<FilterLog> GetLogs()
        {
            yield return CreateTestFilterLog();
            throw new InvalidOperationException("Stream mode failed after a complete log item.");
        }
    }

    [Test]
    public async Task Eth_get_logs_stream_mode_estimates_next_log_before_reading_it()
    {
        string logJson = JsonSerializer.Serialize(CreateTestFilterLog(), EthereumJsonSerializer.JsonOptions);
        long maxLogsResponseBodySize = 1 + Encoding.UTF8.GetByteCount(logJson) + LogsStreamEnvelopeEndReserveBytes;
        using LogsStreamableResult result = CreateLogsStreamableResult(GetLogs(), maxLogsResponseBodySize);
        using MemoryStream stream = new();
        CountingPipeWriter writer = new(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)));

        await result.WriteToAsync(writer, CancellationToken.None);
        await writer.FlushAsync();
        await writer.CompleteAsync();

        Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo($"[{logJson}]"));

        static IEnumerable<FilterLog> GetLogs()
        {
            yield return CreateTestFilterLog();
            throw new InvalidOperationException("Stream mode read the next log after the prior-size estimate exceeded MaxLogsResponseBodySize.");
        }
    }

    [Test]
    public async Task Eth_get_logs_stream_mode_uses_batch_remaining_limit_for_batch_items()
    {
        string logJson = JsonSerializer.Serialize(CreateTestFilterLog(), EthereumJsonSerializer.JsonOptions);
        int logBytes = Encoding.UTF8.GetByteCount(logJson);
        long alreadyWrittenBatchBytes = 32;
        long maxBatchResponseBodySize = alreadyWrittenBatchBytes + 1 + logBytes + LogsStreamEnvelopeEndReserveBytes;
        using LogsStreamableResult result = CreateLogsStreamableResult(GetLogs(), maxLogsResponseBodySize: long.MaxValue, maxBatchResponseBodySize);
        using MemoryStream stream = new();
        CountingPipeWriter writer = new(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), alreadyWrittenBatchBytes);

        await result.WriteToAsync(writer, isBatch: true, cancellationToken: CancellationToken.None);
        await writer.FlushAsync();
        await writer.CompleteAsync();

        Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo($"[{logJson}]"));

        static IEnumerable<FilterLog> GetLogs()
        {
            yield return CreateTestFilterLog();
            throw new InvalidOperationException("Stream mode did not use remaining MaxBatchResponseBodySize before reading the next batch item log.");
        }
    }

    [Test]
    public async Task Eth_get_logs_stream_mode_uses_batch_limit_when_logs_body_limit_is_not_specified()
    {
        Assert.That(new JsonRpcConfig().MaxLogsResponseBodySize, Is.Null);

        using LogsStreamableResult result = CreateLogsStreamableResult([CreateTestFilterLog()], maxBatchResponseBodySize: 64);
        using MemoryStream stream = new();
        CountingPipeWriter writer = new(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)));

        await result.WriteToAsync(writer, CancellationToken.None);
        await writer.FlushAsync();
        await writer.CompleteAsync();

        Assert.That(Encoding.UTF8.GetString(stream.ToArray()), Is.EqualTo("[]"));
    }

    [Test]
    public void Json_rpc_config_disables_logs_stream_mode_by_default() =>
        Assert.That(new JsonRpcConfig().EnableLogsStreamMode, Is.False);

    [Test]
    public async Task Eth_get_logs_cancellation()
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Returns(static c =>
            {
                return GetLogs(c.ArgAt<CancellationToken>(3));

                [DoesNotReturn]
                static IEnumerable<FilterLog> GetLogs(CancellationToken ct)
                {
                    while (true)
                    {
                        Thread.Sleep(10);
                        ct.ThrowIfCancellationRequested();
                    }
                }
            });

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(bridge).WithConfig(new JsonRpcConfig() { Timeout = 50 }).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getLogs", "{}");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32016,\"message\":\"eth_getLogs request was canceled due to enabled timeout.\"},\"id\":67}"));
    }

    [TestCase("{\"fromBlock\":\"earliest\",\"toBlock\":\"latest\"}", "{\"jsonrpc\":\"2.0\",\"error\":{\"code\":4444,\"message\":\"Pruned history unavailable\"},\"id\":67}")]
    public async Task Eth_get_logs_with_resourceNotFound(string parameter, string expected)
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
            .Throws(new ResourceNotFoundException("resource not found message"));

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(bridge).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getLogs", parameter);

        Assert.That(serialized, Is.EqualTo(expected));
    }

    [Test]
    public async Task Eth_get_logs_unprocessed_block_is_not_reported_as_pruned([Values] bool aheadOfHead, [Values] bool viaFilter, [Values] bool bloomMatches, [Values] bool range)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithSyncMode(SyncMode.Full).Build();
        Block unprocessed = SuggestUnprocessedBlock(chain, aheadOfHead);
        string blocks = range ? $"\"fromBlock\":\"0x1\",\"toBlock\":\"{unprocessed.Hash}\"" : $"\"blockHash\":\"{unprocessed.Hash}\"";
        // An empty header bloom matches only a filter that does not name an address.
        string filter = bloomMatches ? $"{{{blocks}}}" : $"{{{blocks},\"address\":\"{TestItem.AddressA}\"}}";

        string serialized = viaFilter
            ? await chain.TestEthRpc("eth_getFilterLogs", JsonDocument.Parse(await chain.TestEthRpc("eth_newFilter", filter)).RootElement.GetProperty("result").GetString()!)
            : await chain.TestEthRpc("eth_getLogs", filter);

        // A range cannot be served until its end block is processed, whatever the bloom.
        Assert.That(serialized, Is.EqualTo(bloomMatches || range
            ? $"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":{ErrorCodes.ResourceNotFound},\"message\":\"failed to get logs for block #{unprocessed.Number}\"}},\"id\":67}}"
            : """{"jsonrpc":"2.0","result":[],"id":67}"""));
    }

    [Test]
    public async Task Eth_get_logs_unprocessed_block_while_receipts_sync_is_reported_as_not_synced()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithSyncMode(SyncMode.FastReceipts).Build();
        Block unprocessed = SuggestUnprocessedBlock(chain, aheadOfHead: true);

        string serialized = await chain.TestEthRpc("eth_getLogs", $"{{\"blockHash\":\"{unprocessed.Hash}\"}}");

        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable"},"id":67}"""));
    }

    [Test]
    public async Task Millisecond_timestamps_are_reported_only_when_the_provider_supplies_them([Values] bool withProvider, [Values] bool logsStreamMode)
    {
        IBlockTimestampMsProvider provider = Substitute.For<IBlockTimestampMsProvider>();
        provider.GetTimestampMs(Arg.Any<BlockHeader>()).Returns(static call => TimestampMsOf(call.Arg<BlockHeader>().Number));
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { EnableLogsStreamMode = logsStreamMode })
            .Build(builder =>
            {
                builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Bogota.Instance));
                if (withProvider) builder.AddSingleton(provider);
            });

        string filterId = (await RpcResult(chain, "eth_newFilter", new { fromBlock = "latest" })).GetString()!;
        Block block = await AddLogsBlock(chain);
        string number = block.Number.ToHexString(true);
        string hash = block.Hash!.ToString();
        string txHash = block.Transactions[0].Hash!.ToString();

        JsonElement fullBlock = await RpcResult(chain, "eth_getBlockByNumber", number, true);
        List<(string Surface, JsonElement Element, string Property)> fields =
        [
            ("eth_getBlockByNumber", fullBlock, "timestampMs"),
            .. fullBlock.GetProperty("transactions").EnumerateArray().Select(static tx => ("eth_getBlockByNumber transaction", tx, "blockTimestampMs")),
            ("eth_getBlockByHash", await RpcResult(chain, "eth_getBlockByHash", hash, false), "timestampMs"),
            ("eth_getHeaderByNumber", await RpcResult(chain, "eth_getHeaderByNumber", number), "timestampMs"),
            ("eth_getHeaderByHash", await RpcResult(chain, "eth_getHeaderByHash", hash), "timestampMs"),
            ("eth_getTransactionByHash", await RpcResult(chain, "eth_getTransactionByHash", txHash), "blockTimestampMs"),
            ("eth_getTransactionByBlockNumberAndIndex", await RpcResult(chain, "eth_getTransactionByBlockNumberAndIndex", number, "0x0"), "blockTimestampMs"),
            ("eth_getTransactionByBlockHashAndIndex", await RpcResult(chain, "eth_getTransactionByBlockHashAndIndex", hash, "0x0"), "blockTimestampMs"),
        ];

        Dictionary<string, JsonElement[]> logs = new()
        {
            ["eth_getTransactionReceipt"] = [.. (await RpcResult(chain, "eth_getTransactionReceipt", txHash)).GetProperty("logs").EnumerateArray()],
            ["eth_getBlockReceipts"] = [.. (await RpcResult(chain, "eth_getBlockReceipts", number)).EnumerateArray().SelectMany(static receipt => receipt.GetProperty("logs").EnumerateArray())],
            ["eth_getLogs"] = [.. (await RpcResult(chain, "eth_getLogs", new { fromBlock = number, toBlock = number })).EnumerateArray()],
            ["eth_getFilterChanges"] = [.. (await RpcResult(chain, "eth_getFilterChanges", filterId)).EnumerateArray()],
            ["eth_getFilterLogs"] = [.. (await RpcResult(chain, "eth_getFilterLogs", filterId)).EnumerateArray()],
        };
        foreach ((string surface, JsonElement[] surfaceLogs) in logs)
        {
            fields.AddRange(surfaceLogs.Select(log => (surface, log, "blockTimestampMs")));
        }

        JsonElement simulated = (await RpcResult(chain, "eth_simulateV1",
            new { blockStateCalls = new[] { new { calls = new[] { new { from = TestItem.AddressA, to = TestItem.AddressB } } } }, returnFullTransactions = true },
            "latest"))[0];

        string? expected = withProvider ? $"\"{TimestampMsOf(block.Number).ToHexString(true)}\"" : null;
        using (Assert.EnterMultipleScope())
        {
            foreach ((string surface, JsonElement[] surfaceLogs) in logs)
            {
                Assert.That(surfaceLogs, Has.Length.EqualTo(surface == "eth_getTransactionReceipt" ? Eip8116LogsPerTx : Eip8116TxsPerBlock * Eip8116LogsPerTx), $"{surface} log count");
            }

            foreach ((string surface, JsonElement element, string property) in fields)
            {
                Assert.That(element.TryGetProperty(property, out JsonElement value) ? value.GetRawText() : null, Is.EqualTo(expected), surface);
            }

            Assert.That(simulated.TryGetProperty("timestampMs", out _), Is.False, "eth_simulateV1");
            Assert.That(simulated.GetProperty("transactions")[0].TryGetProperty("blockTimestampMs", out _), Is.False, "eth_simulateV1 transaction");
        }

        static ulong TimestampMsOf(ulong blockNumber) => blockNumber * 1_000 + 600;
    }

    private static async Task<JsonElement> RpcResult(TestRpcBlockchain chain, string method, params object[] parameters)
    {
        using JsonDocument response = JsonDocument.Parse(await chain.TestEthRpc(method, parameters));
        return response.RootElement.GetProperty("result").Clone();
    }

    private static Block SuggestUnprocessedBlock(TestRpcBlockchain chain, bool aheadOfHead)
    {
        Block head = chain.BlockTree.Head!;
        Block parent = aheadOfHead ? head : chain.BlockTree.FindBlock(head.ParentHash!)!;
        Block unprocessed = Build.A.Block.WithParent(parent).WithReceiptsRoot(TestItem.KeccakA).WithExtraData([1]).TestObject;
        chain.BlockTree.SuggestBlock(unprocessed, BlockTreeSuggestOptions.ForceDontSetAsMain);
        return unprocessed;
    }

    [Test]
    public async Task Eth_get_filter_logs_with_resourceNotFound()
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge bridge = CreateLogsBridge(ThrowsOnIteration());

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(bridge).Build();
        InstallLogFilter(ctx.Test);
        string serialized = await ctx.Test.TestEthRpc("eth_getFilterLogs", "0x1");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":4444,\"message\":\"Pruned history unavailable\"},\"id\":67}"));

        static IEnumerable<FilterLog> ThrowsOnIteration()
        {
            yield return Throw();
            static FilterLog Throw() => throw new ResourceNotFoundException("resource not found");
        }
    }

    [Test]
    public async Task Eth_tx_count_by_hash()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockTransactionCountByHash", ctx.Test.BlockTree.Genesis!.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_uncle_count_by_hash()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleCountByBlockHash", ctx.Test.BlockTree.Genesis!.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0\",\"id\":67}"));
    }

    [TestCase("earliest", "\"0x0\"")]
    [TestCase("latest", "\"0x0\"")]
    [TestCase("pending", "\"0x0\"")]
    [TestCase("0x0", "\"0x0\"")]
    [TestCase("0xFFFFFFFF", "null")]
    public async Task Eth_uncle_count_by_number(string blockParameter, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleCountByBlockNumber", blockParameter);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{expectedResult},\"id\":67}}"));
    }

    [TestCase("earliest", "\"0x0\"")]
    [TestCase("latest", "\"0x2\"")]
    [TestCase("pending", "\"0x2\"")]
    [TestCase("0x0", "\"0x0\"")]
    [TestCase("0xFFFFFFFF", "null")]
    public async Task Eth_tx_count_by_number(string blockParameter, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockTransactionCountByNumber", blockParameter);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":{expectedResult},\"id\":67}}"));
    }

    [TestCase(false, false, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, false, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x16af125b31ba6f33725bffd77d8778121c8b24c3c29a9821d2fc15049a5bdcb6\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"nonce\":null,\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"signature\":\"0x0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"size\":\"0x21b\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"step\":0,\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(false, true, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x0\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, true, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x16af125b31ba6f33725bffd77d8778121c8b24c3c29a9821d2fc15049a5bdcb6\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"nonce\":null,\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"signature\":\"0x0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"size\":\"0x21b\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"step\":0,\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x0\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    public async Task Eth_get_block_by_hash(bool aura, bool eip1559, string expected)
    {
        using Context ctx = eip1559 ? await Context.CreateWithLondonEnabled() : await Context.Create();
        TestRpcBlockchain testBlockchain = (aura ? ctx.AuraTest : ctx.Test);
        string serialized = await testBlockchain.TestEthRpc("eth_getBlockByHash", testBlockchain.BlockTree.Genesis!.Hash!.ToString(), "true");
        Assert.That(serialized, Is.EqualTo(expected));
    }

    [Test]
    public async Task Eth_get_block_by_hash_null()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByHash", Keccak.Zero.ToString(), "true");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [TestCase("0x71eac5e72c3b64431c246173352a8c625c8434d944eb5f3f58204fec3ec36b54", false, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0xa410\",\"hash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x0000000000000000\",\"number\":\"0x3\",\"parentHash\":\"0x49e7d7466be0927347ff2f654c014a768b5a5fcd8c483635210466dd0d6d204c\",\"receiptsRoot\":\"0xd95b673818fa493deec414e01e610d97ee287c9421c8eff4102b1647c1a184e4\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x2cb\",\"stateRoot\":\"0x4e786afc8bed76b7299973ca70022b367cbb94c14ec30e9e7273b31b6b968de9\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"transactions\":[\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\"],\"transactionsRoot\":\"0x2e6e6deb19d24bd48eda6071ab38b1bae64c15ef1998c96f0d153711d3a3efc7\",\"uncles\":[]},\"id\":67}")]
    [TestCase("0x71eac5e72c3b64431c246173352a8c625c8434d944eb5f3f58204fec3ec36b54", true, "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0xa410\",\"hash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x0000000000000000\",\"number\":\"0x3\",\"parentHash\":\"0x49e7d7466be0927347ff2f654c014a768b5a5fcd8c483635210466dd0d6d204c\",\"receiptsRoot\":\"0xd95b673818fa493deec414e01e610d97ee287c9421c8eff4102b1647c1a184e4\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x2cb\",\"stateRoot\":\"0x4e786afc8bed76b7299973ca70022b367cbb94c14ec30e9e7273b31b6b968de9\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"transactions\":[{\"hash\":\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"nonce\":\"0x1\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"blockTimestamp\":\"0x5e47e919\",\"transactionIndex\":\"0x0\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"chainId\":\"0x1\",\"type\":\"0x0\",\"v\":\"0x25\",\"s\":\"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"r\":\"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd\"},{\"hash\":\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\",\"nonce\":\"0x2\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"blockTimestamp\":\"0x5e47e919\",\"transactionIndex\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"chainId\":\"0x1\",\"type\":\"0x0\",\"v\":\"0x25\",\"s\":\"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"r\":\"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd\"}],\"transactionsRoot\":\"0x2e6e6deb19d24bd48eda6071ab38b1bae64c15ef1998c96f0d153711d3a3efc7\",\"uncles\":[]},\"id\":67}")]
    public async Task Eth_get_block_by_hash_with_tx(string blockParameter, bool withTxData, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByHash", ctx.Test.BlockTree.Head!.Hash!.ToString(), withTxData.ToString());
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse(expectedResult)).Using(JToken.EqualityComparer));
    }

    [TestCase(false, "earliest", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(false, "latest", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0xa410\",\"hash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x0000000000000000\",\"number\":\"0x3\",\"parentHash\":\"0x49e7d7466be0927347ff2f654c014a768b5a5fcd8c483635210466dd0d6d204c\",\"receiptsRoot\":\"0xd95b673818fa493deec414e01e610d97ee287c9421c8eff4102b1647c1a184e4\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x2cb\",\"stateRoot\":\"0x4e786afc8bed76b7299973ca70022b367cbb94c14ec30e9e7273b31b6b968de9\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"transactions\":[{\"hash\":\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"nonce\":\"0x1\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"blockTimestamp\":\"0x5e47e919\",\"transactionIndex\":\"0x0\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"chainId\":\"0x1\",\"type\":\"0x0\",\"v\":\"0x25\",\"s\":\"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"r\":\"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd\"},{\"hash\":\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\",\"nonce\":\"0x2\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"blockTimestamp\":\"0x5e47e919\",\"transactionIndex\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"chainId\":\"0x1\",\"type\":\"0x0\",\"v\":\"0x25\",\"s\":\"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"r\":\"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd\"}],\"transactionsRoot\":\"0x2e6e6deb19d24bd48eda6071ab38b1bae64c15ef1998c96f0d153711d3a3efc7\",\"uncles\":[]},\"id\":67}")]
    [TestCase(false, "pending", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0xa410\",\"hash\":null,\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":null,\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":null,\"number\":\"0x3\",\"parentHash\":\"0x49e7d7466be0927347ff2f654c014a768b5a5fcd8c483635210466dd0d6d204c\",\"receiptsRoot\":\"0xd95b673818fa493deec414e01e610d97ee287c9421c8eff4102b1647c1a184e4\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x2cb\",\"stateRoot\":\"0x4e786afc8bed76b7299973ca70022b367cbb94c14ec30e9e7273b31b6b968de9\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"transactions\":[{\"hash\":\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"nonce\":\"0x1\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"blockTimestamp\":\"0x5e47e919\",\"transactionIndex\":\"0x0\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"chainId\":\"0x1\",\"type\":\"0x0\",\"v\":\"0x25\",\"s\":\"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"r\":\"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd\"},{\"hash\":\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\",\"nonce\":\"0x2\",\"blockHash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"blockNumber\":\"0x3\",\"blockTimestamp\":\"0x5e47e919\",\"transactionIndex\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gasPrice\":\"0x1\",\"gas\":\"0x5208\",\"input\":\"0x\",\"chainId\":\"0x1\",\"type\":\"0x0\",\"v\":\"0x25\",\"s\":\"0x575361bb330bf38b9a89dd8279d42a20d34edeaeede9739a7c2bdcbe3242d7bb\",\"r\":\"0xe7c5ff3cba254c4fe8f9f12c3f202150bb9a0aebeee349ff2f4acb23585f56bd\"}],\"transactionsRoot\":\"0x2e6e6deb19d24bd48eda6071ab38b1bae64c15ef1998c96f0d153711d3a3efc7\",\"uncles\":[]},\"id\":67}")]
    [TestCase(false, "0x0", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, "earliest", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x0\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, "latest", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x7a1200\",\"gasUsed\":\"0x0\",\"hash\":\"0x16b111d85efa64c1c8e27f1e59c8ccd6bb6643b1999628ac37294c31158e2245\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x0000000000000000\",\"number\":\"0x3\",\"parentHash\":\"0x761cfe357802c8a2a68e37ad8325607920e72ce19b5b0d3e1ba01840f7e905ec\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x20b\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"baseFeePerGas\":\"0x2da282a8\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(true, "0x0", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"baseFeePerGas\":\"0x0\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase(false, "0x20", "{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}")]
    public async Task Eth_get_block_by_number(bool eip1559, string blockParameter, string expectedResult)
    {
        using Context ctx = eip1559 ? await Context.CreateWithLondonEnabled() : await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", blockParameter, "true");
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse(expectedResult)).Using(JToken.EqualityComparer));
    }

    [TestCase("earliest", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase("latest", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0xa410\",\"hash\":\"0x29f141925d2d8e357ae5b6040c97aa12d7ac6dfcbe2b20e7b616d8907ac8e1f3\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x0000000000000000\",\"number\":\"0x3\",\"parentHash\":\"0x49e7d7466be0927347ff2f654c014a768b5a5fcd8c483635210466dd0d6d204c\",\"receiptsRoot\":\"0xd95b673818fa493deec414e01e610d97ee287c9421c8eff4102b1647c1a184e4\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x2cb\",\"stateRoot\":\"0x4e786afc8bed76b7299973ca70022b367cbb94c14ec30e9e7273b31b6b968de9\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"transactions\":[\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\"],\"transactionsRoot\":\"0x2e6e6deb19d24bd48eda6071ab38b1bae64c15ef1998c96f0d153711d3a3efc7\",\"uncles\":[]},\"id\":67}")]
    [TestCase("pending", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0x1\",\"extraData\":\"0x4e65746865726d696e64\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0xa410\",\"hash\":null,\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":null,\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":null,\"number\":\"0x3\",\"parentHash\":\"0x49e7d7466be0927347ff2f654c014a768b5a5fcd8c483635210466dd0d6d204c\",\"receiptsRoot\":\"0xd95b673818fa493deec414e01e610d97ee287c9421c8eff4102b1647c1a184e4\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x2cb\",\"stateRoot\":\"0x4e786afc8bed76b7299973ca70022b367cbb94c14ec30e9e7273b31b6b968de9\",\"totalDifficulty\":\"0xf4243\",\"timestamp\":\"0x5e47e919\",\"transactions\":[\"0x681c2b6f99e37fd6fe6046db8b51ec3460d699cacd6a376143fd5842ac50621f\",\"0x7126cf20a0ad8bd51634837d9049615c34c1bff5e1a54e5663f7e23109bff48b\"],\"transactionsRoot\":\"0x2e6e6deb19d24bd48eda6071ab38b1bae64c15ef1998c96f0d153711d3a3efc7\",\"uncles\":[]},\"id\":67}")]
    [TestCase("0x0", "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"size\":\"0x201\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"totalDifficulty\":\"0xf4240\",\"timestamp\":\"0xf4240\",\"transactions\":[],\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"uncles\":[]},\"id\":67}")]
    [TestCase("0x20", "{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}")]
    public async Task Eth_get_block_by_number_no_details(string blockParameter, string expectedResult)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", blockParameter, "false");
        Assert.That(serialized, Is.EqualTo(expectedResult), serialized.Replace("\"", "\\\""));

        string serialized2 = await ctx.Test.TestEthRpc("eth_getBlockByNumber", blockParameter);
        Assert.That(serialized2, Is.EqualTo(expectedResult), serialized2);
    }

    [Test]
    public async Task Earliest_resolves_to_the_lowest_served_block_when_history_is_pruned(
        [Values("eth_getBlockByNumber", "eth_getHeaderByNumber", "eth_getBlockReceipts", "eth_getBlockTransactionCountByNumber",
            "eth_getTransactionByBlockNumberAndIndex", "eth_feeHistory")] string method)
    {
        using Context ctx = await Context.Create();
        ctx.Test.BlockTree.NewOldestBlock(2);

        string earliest = await ctx.Test.TestEthRpc(method, EarliestTestParameters(method, "earliest"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(earliest, Is.EqualTo(await ctx.Test.TestEthRpc(method, EarliestTestParameters(method, "0x2"))));
            Assert.That(earliest, Is.Not.EqualTo(await ctx.Test.TestEthRpc(method, EarliestTestParameters(method, "0x0"))));
        }
    }

    private static object?[] EarliestTestParameters(string method, string block) => method switch
    {
        "eth_getBlockByNumber" => [block, true],
        "eth_getTransactionByBlockNumberAndIndex" => [block, "0x0"],
        "eth_feeHistory" => ["0x1", block, Array.Empty<double>()],
        _ => [block],
    };

    [Test]
    public async Task Eth_getBlockByNumber_pending_fields_should_be_null([Values("hash", "nonce", "miner")] string field)
    {
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", "pending", "true");
        JToken json = JToken.Parse(serialized);

        Assert.That(json["result"]![field]!.Type, Is.EqualTo(JTokenType.Null));
    }

    [TestCase("0x0")]
    public async Task Eth_get_block_by_number_should_not_recover_tx_senders_for_request_without_tx_details(string blockParameter)
    {
        IBlockchainBridge? blockchainBridge = Substitute.For<IBlockchainBridge>();
        using TestRpcBlockchain ctx = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(blockchainBridge).Build(MainnetSpecProvider.Instance);
        await ctx.TestEthRpc("eth_getBlockByNumber", blockParameter, "false");
        blockchainBridge.Received(0).RecoverTxSenders(Arg.Any<Block>());
    }


    [Test]
    public async Task Eth_get_block_by_number_null()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", 1000000.ToHexString(), "false");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [TestCase(true, TestName = "ByHashGenesis")]
    [TestCase(false, TestName = "ByNumberLatest")]
    public async Task EthGetHeaderByX_WhenBlockExists_OmitsBodyFields(bool byHash)
    {
        using Context ctx = await Context.Create();
        string method = byHash ? "eth_getHeaderByHash" : "eth_getHeaderByNumber";
        string param = byHash ? ctx.Test.BlockTree.Genesis!.Hash!.ToString() : "latest";
        string serialized = await ctx.Test.TestEthRpc(method, param);
        JObject result = (JObject)JToken.Parse(serialized)["result"]!;

        // Body-level fields must NOT appear in header response (Geth's RPCMarshalHeader excludes them).
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ContainsKey("size"), Is.False);
            Assert.That(result.ContainsKey("transactions"), Is.False);
            Assert.That(result.ContainsKey("uncles"), Is.False);
            Assert.That(result.ContainsKey("totalDifficulty"), Is.False);
        }

        // Core header fields must be present.
        foreach (string field in new[] { "number", "hash", "parentHash", "nonce", "stateRoot", "transactionsRoot", "receiptsRoot", "logsBloom" })
        {
            Assert.That(result.ContainsKey(field), Is.True, $"header response must include '{field}'");
        }
    }

    [TestCase("eth_getHeaderByHash", "0x0000000000000000000000000000000000000000000000000000000000000000", TestName = "UnknownHash")]
    [TestCase("eth_getHeaderByNumber", "0x9999999", TestName = "UnknownNumber")]
    [TestCase("eth_getHeaderByNumber", "finalized", TestName = "FinalizedAbsent")]
    [TestCase("eth_getHeaderByNumber", "safe", TestName = "SafeAbsent")]
    [TestCase("eth_getHeaderByNumber", "pending", TestName = "Pending")]
    public async Task EthGetHeaderByX_WhenBlockUnknownOrPending_ReturnsNull(string method, string blockParam)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc(method, blockParam);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [Test]
    public async Task EthGetHeaderByHash_WhenPendingHash_ReturnsHeader()
    {
        using Context ctx = await Context.Create();
        // PendingHash resolves to the head hash, so a hash lookup of it must still return a full header.
        Assert.That(ctx.Test.BlockTree.PendingHash, Is.EqualTo(ctx.Test.BlockTree.Head!.Hash));
        string serialized = await ctx.Test.TestEthRpc("eth_getHeaderByHash", ctx.Test.BlockTree.Head!.Hash!.ToString());
        JObject result = (JObject)JToken.Parse(serialized)["result"]!;
        Assert.That(result["hash"]!.Value<string>(), Is.EqualTo(ctx.Test.BlockTree.Head!.Hash!.ToString()));
    }

    [Test]
    public async Task EthGetHeaderByHash_WhenAuraBlock_EmitsAuraFields()
    {
        using Context ctx = await Context.Create();
        TestRpcBlockchain aura = ctx.AuraTest;
        string serialized = await aura.TestEthRpc("eth_getHeaderByHash", aura.BlockTree.Genesis!.Hash!.ToString());
        JObject result = (JObject)JToken.Parse(serialized)["result"]!;

        // AuRa-specific fields must be present (proves the AuRa branch fired).
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ContainsKey("signature"), Is.True);
            Assert.That(result.ContainsKey("step"), Is.True);

            // PoW nonce is declared with [JsonIgnoreCondition.Never] so it serializes as null on AuRa headers.
            Assert.That(result["nonce"]!.Type, Is.EqualTo(JTokenType.Null));
        }

        // PoW mixHash uses default null-omit semantics — absent or null, not a non-null value.
        JToken? mixHashToken = result["mixHash"];
        Assert.That((mixHashToken is null || mixHashToken.Type == JTokenType.Null), Is.True);
    }

    [Test]
    public async Task EthGetHeaderByNumber_WhenEarliest_MatchesExpectedJson()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getHeaderByNumber", "earliest");
        // Same value set as the genesis row in Eth_get_block_by_number "earliest", minus
        // size/totalDifficulty/transactions/uncles (header endpoint excludes body-level fields).
        const string expected = "{\"jsonrpc\":\"2.0\",\"result\":{\"difficulty\":\"0xf4240\",\"extraData\":\"0x010203\",\"gasLimit\":\"0x3d0900\",\"gasUsed\":\"0x0\",\"hash\":\"0x2167088a0f0de66028d2b728235af6d467108c1750c3e11a8f6e6cd60fddb0e4\",\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"miner\":\"0x0000000000000000000000000000000000000000\",\"mixHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"nonce\":\"0x00000000000003e8\",\"number\":\"0x0\",\"parentHash\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"receiptsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"sha3Uncles\":\"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347\",\"stateRoot\":\"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f\",\"timestamp\":\"0xf4240\",\"transactionsRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\"},\"id\":67}";
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse(expected)).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_protocol_version()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_protocolVersion");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x44\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_code()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getCode", TestItem.AddressA.ToString(), "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0xabcd\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_code_default()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getCode", TestItem.AddressA.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0xabcd\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_accounts()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_accounts");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":[\"0x7e5f4552091a69125d5dfcb7b8c2659029395bdf\",\"0x2b5ad5c4795c026514f8317c7a215e218dccd6cf\",\"0x6813eb9362372eef6200f3b1dbc3f819671cba69\",\"0x1eff47bc3a10a45d4b230b5d10e37751fe6aa718\",\"0xe1ab8145f7e55dc933d51a18c793f901a3a0b276\",\"0xe57bfe9f44b819898f47bf37e5af72a0783e1141\",\"0xd41c057fd1c78805aac12b0a94a405c0461a6fbb\",\"0xf1f6619b38a98d6de0800f1defc0a6399eb6d30c\",\"0xf7edc8fa1ecc32967f827c9043fcae6ba73afa5c\",\"0x4cceba2d7d2b4fdce4304d3e09a1fea9fbeb1528\",\"0x3da8d322cb2435da26e9c9fee670f9fb7fe74e49\",\"0xdbc23ae43a150ff8884b02cea117b22d1c3b9796\",\"0x68e527780872cda0216ba0d8fbd58b67a5d5e351\",\"0x5a83529ff76ac5723a87008c4d9b436ad4ca7d28\",\"0x8735015837bd10e05d9cf5ea43a2486bf4be156f\",\"0xfae394561e33e242c551d15d4625309ea4c0b97f\",\"0x252dae0a4b9d9b80f504f6418acd2d364c0c59cd\",\"0x79196b90d1e952c5a43d4847caa08d50b967c34a\",\"0x4bd1280852cadb002734647305afc1db7ddd6acb\",\"0x811da72aca31e56f770fc33df0e45fd08720e157\",\"0x157bfbecd023fd6384dad2bded5dad7e27bf92e4\",\"0x37da28c050e3c0a1c0ac3be97913ec038783da4c\",\"0x3bc8287f1d872df4217283b7920d363f13cf39d8\",\"0xf4e2b0fcbd0dc4b326d8a52b718a7bb43bdbd072\",\"0x9a5279029e9a2d6e787c5a09cb068ab3d45e209d\",\"0xc39677f5f47d5fe65ab24e66750e8fca127c15be\",\"0x1dc728786e09f862e39be1f39dd218ee37feb68d\",\"0x636cc65783084b9f370789c90f733dbbeb88925d\",\"0x4a7a7c2e09209dbe44a582cd92b0edd7129e74be\",\"0xa56160a359f2eaa66f5c9df5245542b07339a9a6\",\"0x6b09d6433a379752157fd1a9e537c5cae5fa3168\",\"0x32e77de0d74a5c7af861aaed324c6a4c488142a8\",\"0x093d49d617a10f26915553255ec3fee532d2c12f\",\"0x138854708d8b603c9b7d4d6e55b6d32d40557f4d\",\"0x7dc0a40d64d72bb4590652b8f5c687bf7f26400c\",\"0x9358a525cc25aa571af0bcb5b98fbeab045a5e36\",\"0xd8e8ea89d71de89214fa39ba13ba9fcddc0d9467\",\"0xb56ed8f48979e1a948ad129199a600d0562cac51\",\"0xf65ac7003e905d72c666bfec1dc0960ecc9d0d6e\",\"0xd817d23c981472d703be36da777ffdb1abefd972\",\"0xf2adb90aa27a3c61a95c50063b20919d811e1476\",\"0xae3dffee97f92db0201d11cb8877c89738353bce\",\"0xeb3025e7ac2764040384316b33476e048961a71f\",\"0x9e3289708dc5709926a542fcf260fd4b210461f0\",\"0x6c23face014f20b3ebb65ae96d0d7ff32ab94c17\",\"0xb83b6241f966b1685c8b2ffce3956e21f35b4dcb\",\"0x6350872d7465864689def650443026f2f73a08da\",\"0x673c638147fe91e4277646d86d5ae82f775eea5c\",\"0xf472086186382fca55cd182de196520abd76f69d\",\"0x5ae58d2bc5145bff0c1bec0f32bfc2d079bc66ed\",\"0x2b29bea668b044b2b355c370f85b729bcb43ec40\",\"0x3797126345fb5fb6a37629db55ec692173cfb458\",\"0xe6869cc98283ab53e8a1a5312857ef0be9d189fe\",\"0xa5dfe354b3fc30c5c3a8ffefc8f9470d9177c334\",\"0xa1a625ae13b80a9c48b7c0331c83bc4541ac137f\",\"0xa33c9d26e1e33b84247defca631c1d30ffc76f5d\",\"0xf9807a8719ae154e74591cb2d452797707fadf73\",\"0xa1ba6fc3ea0e89f0e79f89d9aa0081d010571e4a\",\"0x366c20b40048556e5682e360997537c3715aca0e\",\"0xeb0e56f32246d043228fac8b63a71687d5199af1\",\"0xdb3ed822b78f0641623a12166607b5fa4df862ad\",\"0xb88c19426f03c6981d1a4281c7414d842b97619a\",\"0x32e04b012ac811c91d36a355a6d2859a0071a965\",\"0xe0dd44773f7657b11019062879d65f3d9862460c\",\"0x756be12856a8f44ab22fdbcbd42b70b843377d09\",\"0x6f4c950442e1af093bcff730381e63ae9171b87a\",\"0x4d1bf28514a4451249908e611366ec967c3d1558\",\"0xb0142d883494197b02c6ece84f571d81bd831124\",\"0x1326324f5a9fb193409e10006e4ea41b970df321\",\"0xf9a2c330a19e2fbfeb50fe7a7195b973bb0a3be9\",\"0x7a601ffa997cede6435aeabf4fa2091f09e149ec\",\"0xa92f4b5c4fddcc37e5139873ac28a4a0a42d68df\",\"0x850cc185d6cae4a7fdfb3dd81f977dd1df7d6503\",\"0xb1b7c87e8a0bf2e7fd1a1c582bd353e4c4529341\",\"0xff844fdb49e00776ad538db9ea2f9fa98ec0caf7\",\"0x1ac6f9601f2f616badcea8a0a307e1a3c14767a4\",\"0xc2aa6271409c10dee630e79df90c968989ccf2b7\",\"0x883d01eae6eaac077e126ddb32cd53550966ed76\",\"0x127688bbc070dd69a4db8c3ba5d43909e13d8f77\",\"0x0b54a50c0409dab2e63c3566324268ed53ec019a\",\"0xafd46e3549cc63d7a240d6177d056857679e6f99\",\"0x752481f35bb1d44d786c7b4dbe40db4a4266f96f\",\"0xac32def421e36b43629f785fd04523260e7f2b28\",\"0xfe6032a0810e90d025a3a39dd29844f964ee102c\",\"0x5cb6f3e6499d1f068b33351d0cae4b68cdf501bf\",\"0x84b743441b7bdf65cb4293126db4c1b709d7d95e\",\"0x8530a26f6c062f55597bd30c1a44e248decb0027\",\"0x5ce162cfa6208d7c50a7cb3525ac126155e7bce4\",\"0x2853dc9ca40d012969e25360cce0d9d326b24a86\",\"0x802271c02f76701929e1ea772e72783d28e4b60f\",\"0x7bd2aa0726ac3b9e752b120de8568e90b0423ae4\",\"0xb540c05d9b2516da9596a5ee75d750717a4be035\",\"0xa72392cd4be285ab6681da1bf1c45f0b370cb7b4\",\"0xcf484269182ac2388a4bfe6d19fb0687e3534b7f\",\"0x994907cb80bfd175f9b0b32672cfde0091368e2e\",\"0x36eab6ce7fededc098ef98c41e83548a89147131\",\"0x440db3ab842910d2a39f4e1be9e017c6823fb658\",\"0x25ac70ea6f44c4531a7117ea3620fa29cdaaca48\",\"0x24d881139ee639c2a774b4b1851cb7a9d0fce122\",\"0xd9a284367b6d3e25a91c91b5a430af2593886eb9\",\"0xe6b3367318c5e11a6eed3cd0d850ec06a02e9b90\",\"0x88c0e901bd1fd1a77bda342f0d2210fdc71cef6b\",\"0x7231c364597f3bfdb72cf52b197cc59111e71794\",\"0x043aed06383f290ee28fa02794ec7215ca099683\",\"0x0c95931d95694b3ef74071241827c09f25d40620\",\"0x417f3b59ef57c641283c2300fae0f27fe98d518c\",\"0xd6b931d8d441b1ec98f55f8ec8adb532dc140c78\",\"0x9220625b1a30680387d542e6b5f753786ca5530e\",\"0x997cf669860a1dcc76344866534d8679a7b562e2\",\"0xb961768b578514debf079017ff78c47b0a6adbf6\",\"0x052b91ad9732d1bce0ddae15a4545e5c65d02443\",\"0x8df64de79608f0ae9e72ecae3a400582aed8101c\",\"0x0e7b23cd1fdb7ea3ccc80320ab43843a2f193c36\",\"0xfbbc41289f834a76e4320ac238512035560467ee\",\"0x61e1da6c7b8b211e6e5dd921efe27e73ad226dac\",\"0x87fcbe64187317c59a944be5b9c5c830b9373730\",\"0x2acf0d6fdac920081a446868b2f09a8dac797448\",\"0x1715eb68afba4d516ef1e068b55f5093bb4a2f59\",\"0x58bab2f728dc4fc227a4c38cab2ec93b73b4e828\",\"0x25346934b4faa00dee0190c2069156bde6010c18\",\"0xa01cca6367a84304b6607b76676c66c360b74741\",\"0x872917cec8992487651ee633dba73bd3a9dca309\",\"0x6c1a01c2ab554930a937b0a2e8105fb47946c679\",\"0x13c0e7c715fdea35c7f9663c719e4d36601275b9\",\"0xe8c5025c803f3279d94ea55598e147f601929bf4\",\"0x639acdbd838b81cea8d6a970136812783fa5bf5e\",\"0xb3087f34edab33a8182ba29adea4d739d9831a94\",\"0xc6a210606f2ee6e64afb9584db054f3476a5cc66\",\"0xd01c9d93efc83c00b30f768f832182beff65696f\",\"0x00edf2d16afbc028fb1e879559b07997af79539f\",\"0xf5d722030d17ca01f2813af9e7be158d7a037997\",\"0xae3d43ab6fdcd35386db427099ff11aa670ee0f4\",\"0x0dc8b8ef8457b1e45ac277d65ac5987b547ba775\",\"0xde521346f9327a4314a18b2cda96b2a33603177a\",\"0x69842e12d6f36f9f93f06086b70795bfc7e02745\",\"0x9b7bdf6ad17d5fc9a168acaa24495e52a65f3b79\",\"0xa2d47d2c42009520075cb15f5855052008d0c44d\",\"0xb0c249f6f92fb2491fc9750a5299d856ba2ea3c6\",\"0x839d96957f21e82fbcca0d42a1f12ef6e1cf82e9\",\"0x2a0d6b92b042497013e5549d6579202608ce0c80\",\"0xa4f8c598927eab2f1898f8f2d6f8121578de2344\",\"0xdb21655b672dacc8da6f538c899f9d6969604117\",\"0x21289cd01f9f58fc44962b6e213a0fbbd015beb6\",\"0x0b62d63c314d94dfa85b11a9c652ffe438382d6c\",\"0x9383e3096133f464d516b518b12851fd10d891f4\",\"0x64e582c17ab7c3b90e171795b504ca3c04108501\",\"0x848406919d014b1e5c27a82f951caff840fd63ef\",\"0x5fe015779fb36006b01f9c5a5dbcaa6ffa56f0c0\",\"0x28b6e15f86025b8ea8beaa6855a81069bfb6ab1e\",\"0x271d65af9a5a7b4cd7af264f251184c2a4b9e7a3\",\"0xddf44e34ed40c40624c7b9f20a1030b505a4fac0\",\"0xe5854075272ca5ef71663d5b87e0cd5ac53b2f36\",\"0x2798ba84d7830c5f60d750f37f87d93277106905\",\"0x7e9961fa09dd52f945f8143844785cf0e51bb4ce\",\"0xf33d2f7d96f92d912ca8418f9d62eb54c1a9889f\",\"0xeec566c793a89f388bbabfc0225183a6a95c4263\",\"0x2001f8cdcdeef1bbcc188ca59cf04fb44133d55a\",\"0x3bf958fa0626e898f548a8f95cf9ab3a4db65169\",\"0xb0d744fde06bbcb6655eb55288ec94fa6a0b2a52\",\"0x18eb36d090eeadf82f3454a6da690fc398d3eba1\",\"0xd2431ca38735c2fd438e2caa23f094191d89675b\",\"0x612b7be154a64292aae070aaa86fcd66ba218071\",\"0x681ce2f439fdc80e70c1eea8b8a085dfb976d32a\",\"0x2174ca3ee9ace7dd8c946c97054c72f2b384c4c2\",\"0x1d694d5ad94f32132ff5c14c901d3ddbee90a550\",\"0x0b6fe046e6fd8d7a7a36d5ad1ffb82d2e3e5c3bb\",\"0x258f4ed0560e290a95066d9dee3628f2f179302b\",\"0xe2a09565167d4e3f826adec6bef82b97e0a4383f\",\"0x9af70704e9ec5f505cdba564ff4dec03503ddaa2\",\"0xeb9afe072c781401bf364224c75a036e4d832f52\",\"0x07748403082b29a45abd6c124a37e6b14e6b1803\",\"0x63486b70d804464766cfd096bba5552c4bcdac30\",\"0x5181be40152caaba8e123a55b7762755d4e8e416\",\"0x9481da7766c043eefeecc9589ee7ade61316b0ff\",\"0x42aba3530dd1ccb1dda27bfaa7c6a832cfdb4446\",\"0x05650444ace15a01762bd97ee8fdeb495b3c2436\",\"0xd83d18a2eae2440e272a53f86e617cd9f33c8d68\",\"0x4a35a802dbd623561040dd50f6293842d0901731\",\"0x4dbaf6c348d8cd1f174a7a6155f80ea8d4a8baf8\",\"0x9efc4e49be8ff70d596ac20efec9b7842e1ea963\",\"0x68efde0cdd917c6da6dab02c23f69e7c9cff51a9\",\"0x99b52813933a46d95bd4265ea2f674e58827da97\",\"0x7b35461cc5adbdc415c1f9562ccc342adbf09bd4\",\"0x8ee8813fb9d41cc58ef87d28b36e948b1234e71d\",\"0x69c1bc7883a7bb7696c7726d025867cd16564c9c\",\"0x31eb18dd6f5a8064ab750eabb281cf162f43ccd0\",\"0xf5d122e123d9d7998d2bea685d11b10fec3e4508\",\"0xf762854586a40a93d1fdcde32c062829f3754de9\",\"0x1e3f8fb9f840325983d6e5c68b6b846ff66a20ac\",\"0x3c1638a25ad7e8c2a84b53b661dd1bd048407e8f\",\"0x2eedf8a799b73bc02e4664183eb72422c377153b\",\"0xcdef6f23a26f960b53468f497967ce74c026af52\",\"0x0a2035683fe5587b0b09db0e757306ad729fe6c1\",\"0x158cc083cfbcffb2f983a3aa8b027eb0711c9831\",\"0x691cb1645a4f21d879973b3a3b98a714fc1970d6\",\"0x754164c0cb85dda1b5b18e5b62adbb4d60c3efbf\",\"0x556330e8d92912ccf133851ba03abd2db70da404\",\"0x1745ceba112b0a41638e235ec59b35adf37b70ab\",\"0xa24c85b16a440587793f82e358fa6b204468735b\",\"0x5304fb08724d73f2bb5e04c582407c33cde6c8d3\",\"0x256a11785fc43141324cf61efb5f491378c10c85\",\"0xa9f161a2badd44f3fe45b91a044a9484b72f1dc4\",\"0xd5cc10c45fc0f9f956acd7559f61edbfec9f6c3d\",\"0x381c7a71035bdb42fb5d77523df2ff00d9f9df1b\",\"0x45cdbeea730d8212f451a6a8d0eb5998b04cccca\",\"0x6367283f25a32be0c28623d787c319e237c3b7bd\",\"0x598e94eb5e050045272d8417f6ab363bd874d568\",\"0x379ff6375f4a44f458683629ef05141d73fae55a\",\"0x18df8ba2ef19083ddff68f8b33976cf22e8419c6\",\"0xffceebc37a7351d5df9aa3b077ed39cc3b5192ff\",\"0x1cd21f00b58894260f7abed65ad23dce3cea0226\",\"0x26324733d604abb6176cf18e4f4a0624ceeddc09\",\"0x4102d394d723ff141b82ef9a6053fb89f90c67f4\",\"0x269c370cb95b63f9b6a7cad47998167f160a2689\",\"0x3bb9557113fbb052dae3008a2801a072c432c018\",\"0x3f588a72d94d0d0986b112c671c2343320a19386\",\"0x7cfa9eee1d752da599211bc8a68d0687708dabfc\",\"0x7bc23966c419eadcb8a2fc5f83e635c4d4ad0c2f\",\"0xc4ad60337b04fc721912531a52a5d77878293fb9\",\"0xfc5ba3041f750f9b6820ce066c153eb396aac1ff\",\"0x32480c2d857941d2fff4e34f0910b20c0f9c23bc\",\"0x8041c9a96585053db2d7214b5de56828645b8e62\",\"0x444ca66b3ceb4187840cb1a205566a1413d5fecb\",\"0xf084bbaabee1a700a8faa404027db620a5aa0059\",\"0x602d562b4ef2544f851587619b56f77a9d965d45\",\"0x216faec139a61329ef8b31d982de427d9c007a9e\",\"0x11eb17b20113ae923d72e52870d40bf59a08b40d\",\"0xe69017fcc36bbc7fb167b9585bdd47a950ba1992\",\"0xe5549f429a72bfa618cf5c1afdac22a730df6a1a\",\"0x161c2e10407e2a87959c0bae1f342c80eaea28f3\",\"0x4161220db043a7d682e0ad123a3f8fea165711aa\",\"0xb33609811fb3d9fc8955dc6e9e086f1f08fc3a65\",\"0x4148555ea4c00e14f81ef399bbe67ef2fd9811b1\",\"0x4f81e991f76276a17ca92a1321f37189b1727f77\",\"0xba95e317ead06b55c8b70276fc63904b3339dfa1\",\"0xf6203c4fb14da640d11fbd9573e3958d017e6745\",\"0x73377d6228266393747efa710017872d6dd5b9a6\",\"0xf7862d105fc6ee69604decc30aa89472ad405961\",\"0xfa1205e19719c248323563bd55cd8bfd08b0cbc6\",\"0x4f46630115b446f8f7cebe1e5961ef7858c25204\",\"0x7492ebbc1e7f2838fc7191edc031581d5712978a\",\"0xc0af3981f9c0dfcb8955fea07a3e4f23806fab51\",\"0x8621dd642245df371b584b48c081e8863313a70d\",\"0xc328de035c91b39efa07d2fe620813253c9b4ec2\",\"0xa11308e3b741227d41973ddb17534ceb27b8206f\",\"0xc4ff1b4565ee203fa12636e100fe9c89cd18acb7\",\"0x63a36aea8570219476ef835f09024acdedfee95a\",\"0xf7205066c153f7c88dc3653ebc72b438884ae109\",\"0xa8ce5c40c4aa9278ddeaa418e775985549960e7a\",\"0x81f58f2194b0413806bf2ce8e1654bc855dc65a1\",\"0xf0218008120201e66b65fce4df9035007e811228\",\"0x90f022e3ca8453f5e5765cd3054003b544526eec\",\"0x1d1f873ba1ddf7915e6e26f93f5624b40efaefe2\",\"0x0311afd3bc2ae250d5f9f2706bae2ef4164d6912\",\"0x5044a80bd3eff58302e638018534bbda8896c48a\"],\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_get_block_by_number_with_number_bad_number()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", "'0x1234567890123456789012345678901234567890123456789012345678901234567890'", "true");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"invalid argument 0\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_proof()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestBlockchain.AccountA.ToString(), "[]", "0x2");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"accountProof\":[\"0xf8718080808080a0fc8311b2cabe1a1b33ea04f1865132a44aa0c17c567acd233422f9cfb516877480808080a0be8ea164b2fb1567e2505295dae6d8a9fe5f09e9c5ac854a7da23b2bc5f8523ca053692ab7cdc9bb02a28b1f45afe7be86cb27041ea98586e6ff05d98c9b0667138080808080\",\"0xf8518080808080a00dd1727b2abb59c0a6ac75c01176a9d1a276b0049d5fe32da3e1551096549e258080808080808080a038ca33d3070331da1ccf804819da57fcfc83358cadbef1d8bde89e1a346de5098080\",\"0xf872a020227dead52ea912e013e7641ccd6b3b174498e55066b0c174a09c8c3cc4bf5eb84ff84d01893635c9adc5de9fadf7a0475ae75f323761db271e75cbdae41aede237e48bc04127fb6611f0f33298f72ba0dbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322\"],\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"balance\":\"0x3635c9adc5de9fadf7\",\"codeHash\":\"0xdbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322\",\"nonce\":\"0x1\",\"storageHash\":\"0x475ae75f323761db271e75cbdae41aede237e48bc04127fb6611f0f33298f72b\",\"storageProof\":[]},\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_get_proof_and_transaction_count_show_the_eip8253_bump_from_the_fork_block()
    {
        Address target = Eip8253TestData.MainnetAccounts[0];
        TestSpecProvider specProvider = new(Bogota.Instance)
        {
            NextForkSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8253Enabled = true, Eip8253Accounts = [target] },
            ForkOnBlockNumber = ulong.MaxValue,
            ChainId = BlockchainIds.Mainnet,
            AllowTestChainOverride = false,
        };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);
        string preFork = chain.BlockTree.Head!.Number.ToHexString(true);
        specProvider.ForkOnBlockNumber = chain.BlockTree.Head!.Number + 1;
        await chain.AddBlock();

        string proof = await chain.TestEthRpc("eth_getProof", target.ToString(), "[]", "latest");
        string count = await chain.TestEthRpc("eth_getTransactionCount", target.ToString(), "latest");
        string preForkCount = await chain.TestEthRpc("eth_getTransactionCount", target.ToString(), preFork);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proof, Does.Contain("\"nonce\":\"0x1\""));
            Assert.That(count, Does.Contain("\"result\":\"0x1\""));
            Assert.That(preForkCount, Does.Contain("\"result\":\"0x0\""));
        }
    }

    [Test]
    public async Task Eth_get_proof_withTrimmedAndDuplicatedStorageKey()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestBlockchain.AccountA.ToString(), "[\"0x1\"]", "0x2");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"accountProof\":[\"0xf8718080808080a0fc8311b2cabe1a1b33ea04f1865132a44aa0c17c567acd233422f9cfb516877480808080a0be8ea164b2fb1567e2505295dae6d8a9fe5f09e9c5ac854a7da23b2bc5f8523ca053692ab7cdc9bb02a28b1f45afe7be86cb27041ea98586e6ff05d98c9b0667138080808080\",\"0xf8518080808080a00dd1727b2abb59c0a6ac75c01176a9d1a276b0049d5fe32da3e1551096549e258080808080808080a038ca33d3070331da1ccf804819da57fcfc83358cadbef1d8bde89e1a346de5098080\",\"0xf872a020227dead52ea912e013e7641ccd6b3b174498e55066b0c174a09c8c3cc4bf5eb84ff84d01893635c9adc5de9fadf7a0475ae75f323761db271e75cbdae41aede237e48bc04127fb6611f0f33298f72ba0dbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322\"],\"address\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"balance\":\"0x3635c9adc5de9fadf7\",\"codeHash\":\"0xdbe576b4818846aa77e82f4ed5fa78f92766b141f282d36703886d196df39322\",\"nonce\":\"0x1\",\"storageHash\":\"0x475ae75f323761db271e75cbdae41aede237e48bc04127fb6611f0f33298f72b\",\"storageProof\":[{\"key\":\"0x1\",\"proof\":[\"0xe7a120b10e2d527612073b26eecdfd717e6a320cf44b4afac2b0732d9fcbe2b7fa0cf68483abcdef\"],\"value\":\"0xabcdef\"}]},\"id\":67}"), serialized.Replace("\"", "\\\""));
    }

    [Test]
    public async Task Eth_get_proof_withTooManyKeys([Values] bool duplicates)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestBlockchain.AccountA.ToString(), StorageKeysJson(1025, duplicates), "0x2");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32602,\"message\":\"storageKeys: 1025 is over the query limit 1024.\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_proof_accepts_1024_keys([Values] bool duplicates)
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestBlockchain.AccountA.ToString(), StorageKeysJson(1024, duplicates), "0x2");
        Assert.That(((JArray)JToken.Parse(serialized)["result"]!["storageProof"]!).Count, Is.EqualTo(1024), serialized);
    }

    private static string StorageKeysJson(int count, bool duplicates) =>
        $"[{string.Join(", ", Enumerable.Range(1, count).Select(i => "\"" + (duplicates ? 1 : i).ToHexString() + "\""))}]";

    [Test]
    public async Task Eth_get_proof_for_non_existent_account_returns_zero_hashes()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getProof", "0x000000000000000000000000000000000000dead", "[]", "0x2");

        JObject result = (JObject)JToken.Parse(serialized)["result"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)result["address"], Is.EqualTo("0x000000000000000000000000000000000000dead"));
            Assert.That((string?)result["balance"], Is.EqualTo("0x0"));
            Assert.That((string?)result["nonce"], Is.EqualTo("0x0"));
            Assert.That((string?)result["codeHash"], Is.EqualTo(Hash256.Zero.ToString()));
            Assert.That((string?)result["storageHash"], Is.EqualTo(Hash256.Zero.ToString()));
        }
    }

    // Zero values under a cut proof are the answer for an account or slot that does not exist, so a lost node must fail.
    [Test]
    public async Task Eth_get_proof_fails_on_a_missing_trie_node([Values(FlatDbColumns.StateTopNodes, FlatDbColumns.StorageNodes)] FlatDbColumns lostColumn)
    {
        using Context ctx = await Context.Create(useFlatDb: true);
        ctx.Test.WorldStateManager.FlushCache(CancellationToken.None);
        ctx.Test.Container.Resolve<IColumnsDb<FlatDbColumns>>().GetColumnDb(lostColumn).Clear();

        string serialized = await ctx.Test.TestEthRpc("eth_getProof", TestItem.AddressA.Bytes.ToHexString(true), new[] { "0x1" }, "latest");

        JToken? error = JToken.Parse(serialized)["error"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)error?["code"], Is.EqualTo(ErrorCodes.ResourceNotFound), serialized);
            Assert.That((string?)error?["message"], Does.StartWith("missing trie node"));
        }
    }

    [Test]
    public async Task Eth_get_block_by_number_empty_param()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", "", "true");
        Assert.That(serialized.StartsWith("{\"jsonrpc\":\"2.0\",\"error\""), Is.True);
    }

    [Test]
    public async Task Eth_get_block_by_number_returns_null_when_block_for_rpc_factory_returns_null()
    {
        IBlockForRpcFactory blockForRpcFactory = Substitute.For<IBlockForRpcFactory>();
        blockForRpcFactory
            .Create(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<ISpecProvider>(), Arg.Any<bool>())
            .Returns((BlockForRpc)null!);

        using Context ctx = await Context.Create(configurer: builder => builder.AddSingleton(blockForRpcFactory));
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", "latest", "true");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_account_notfound()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getAccount", "0x000000000000000000000000000000000000dead", "latest");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_account_found()
    {
        using Context ctx = await Context.Create();
        string account_address = TestBlockchain.AccountC.ToString();

        string serialized = await ctx.Test.TestEthRpc("eth_getAccount", account_address, "latest");
        string expected = "{\"jsonrpc\":\"2.0\",\"result\":{\"codeHash\":\"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470\",\"storageRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"balance\":\"0x3635c9adc5dea00000\",\"nonce\":\"0x0\"},\"id\":67}";

        Assert.That(serialized, Is.EqualTo(expected));
    }

    [Test]
    public async Task Eth_get_account_incorrect_block()
    {
        using Context ctx = await Context.Create();
        string account_address = TestBlockchain.AccountC.ToString();

        string serialized = await ctx.Test.TestEthRpc("eth_getAccount", account_address, "0xffff");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"header not found\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_account_no_block_argument()
    {
        using Context ctx = await Context.Create();
        string account_address = TestBlockchain.AccountC.ToString();

        string serialized = await ctx.Test.TestEthRpc("eth_getAccount", account_address);
        string expected = "{\"jsonrpc\":\"2.0\",\"result\":{\"codeHash\":\"0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470\",\"storageRoot\":\"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421\",\"balance\":\"0x3635c9adc5dea00000\",\"nonce\":\"0x0\"},\"id\":67}";

        Assert.That(serialized, Is.EqualTo(expected));
    }

    [Test]
    public async Task Eth_get_account_info_notfound()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getAccountInfo", "0x000000000000000000000000000000000000dead", "latest");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"code\":\"0x\",\"balance\":\"0x0\",\"nonce\":\"0x0\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_account_info_found()
    {
        using Context ctx = await Context.Create();
        string account_address = TestBlockchain.AccountC.ToString();

        string serialized = await ctx.Test.TestEthRpc("eth_getAccountInfo", account_address, "latest");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"code\":\"0x\",\"balance\":\"0x3635c9adc5dea00000\",\"nonce\":\"0x0\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_account_info_incorrect_block()
    {
        using Context ctx = await Context.Create();
        string account_address = TestBlockchain.AccountC.ToString();

        string serialized = await ctx.Test.TestEthRpc("eth_getAccountInfo", account_address, "0xffff");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"header not found\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_account_info_no_block_argument()
    {
        using Context ctx = await Context.Create();
        string account_address = TestBlockchain.AccountC.ToString();

        string serialized = await ctx.Test.TestEthRpc("eth_getAccountInfo", account_address);

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"code\":\"0x\",\"balance\":\"0x3635c9adc5dea00000\",\"nonce\":\"0x0\"},\"id\":67}"));
    }


    [Test]
    public async Task Eth_get_block_by_number_with_recovering_sender_from_receipts()
    {
        using Context ctx = await Context.Create();
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        PersistentReceiptStorage receiptFinder = TestPersistentReceiptStorage.Create();

        Block block = Build.A.Block.WithNumber(1)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .WithTransactions(Build.A.Transaction.TestObject)
            .TestObject;

        LogEntry[] entries = {
            Build.A.LogEntry.TestObject,
            Build.A.LogEntry.TestObject
        };

        TxReceipt receipt = Build.A.Receipt.WithBloom(new Bloom(entries, new Bloom())).WithAllFieldsFilled
            .WithSender(TestItem.AddressE)
            .WithLogs(entries).TestObject;
        TxReceipt[] receiptsTab = { receipt };
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        receiptFinder.Insert(block, receiptsTab);

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockFinder).WithReceiptFinder(receiptFinder).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", TestItem.KeccakA.ToString(), "true");

        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse("""{"jsonrpc":"2.0","result":{"difficulty":"0xf4240","extraData":"0x010203","gasLimit":"0x3d0900","gasUsed":"0x0","hash":"0xe3026a6708b90d5cb25557ac38ddc3f5ef550af10f31e1cf771524da8553fa1c","logsBloom":"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000","miner":"0x0000000000000000000000000000000000000000","mixHash":"0x2ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e2","nonce":"0x00000000000003e8","number":"0x1","parentHash":"0xff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09c","receiptsRoot":"0x56e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421","sha3Uncles":"0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347","size":"0x221","stateRoot":"0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f","timestamp":"0xf4240","transactions":[{"nonce":"0x0","blockHash":"0xe3026a6708b90d5cb25557ac38ddc3f5ef550af10f31e1cf771524da8553fa1c","blockNumber":"0x1","blockTimestamp":"0xf4240","transactionIndex":"0x0","from":"0x2d36e6c27c34ea22620e7b7c45de774599406cf3","to":"0x0000000000000000000000000000000000000000","value":"0x1","gasPrice":"0x1","gas":"0x5208","input":"0x","type":"0x0","v":"0x0","r":"0x0","s":"0x0","hash":"0x4bf0a64c7b74a0694138293d9d15015d75c68bcd6a3862e19c7eff3ffab68695"}],"transactionsRoot":"0x29cc403075ed3d1d6af940d577125cc378ee5a26f7746cbaf87f1cf4a38258b5","uncles":[]},"id":67}""")).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_get_transaction_receipt([Values] bool postEip4844)
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge blockchainBridge = Substitute.For<IBlockchainBridge>();
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();

        Block block = Build.A.Block.WithNumber(1)
            .WithTimestamp(10)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .TestObject;

        LogEntry[] entries = new[]
        {
            Build.A.LogEntry.TestObject,
            Build.A.LogEntry.TestObject
        };

        TxReceipt receipt = Build.A.Receipt.WithBloom(new Bloom(entries, new Bloom())).WithAllFieldsFilled
            .WithLogs(entries).TestObject;
        TxReceipt[] receiptsTab = { receipt };


        blockchainBridge.GetTxReceiptInfo(Arg.Any<Hash256>())
            .Returns((receipt, 10, postEip4844 ? new(UInt256.One, 2, 3) : new(UInt256.One), 0, null));
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        receiptFinder.Get(Arg.Any<Block>()).Returns(receiptsTab);
        receiptFinder.Get(Arg.Any<Hash256>()).Returns(receiptsTab);

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockFinder).WithReceiptFinder(receiptFinder).WithBlockchainBridge(blockchainBridge).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionReceipt", TestItem.KeccakA.ToString());

        if (postEip4844)
            Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"transactionIndex\":\"0x2\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"cumulativeGasUsed\":\"0x3e8\",\"gasUsed\":\"0x64\",\"blobGasUsed\":\"0x3\",\"blobGasPrice\":\"0x2\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x0\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]},{\"removed\":false,\"logIndex\":\"0x1\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"root\":\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\",\"type\":\"0x0\"},\"id\":67}"));
        else
            Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"transactionIndex\":\"0x2\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"cumulativeGasUsed\":\"0x3e8\",\"gasUsed\":\"0x64\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x0\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]},{\"removed\":false,\"logIndex\":\"0x1\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"root\":\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\",\"type\":\"0x0\"},\"id\":67}"));
    }


    /// <summary>The block-level gas breakdown is diagnostic and outside execution-apis, so a receipt carrying it
    /// must still serialize to the standard shape in the eth_ namespace.</summary>
    [Test]
    public async Task Eth_receipts_omit_the_block_gas_breakdown()
    {
        using Context ctx = await Context.Create();
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        IBlockchainBridge blockchainBridge = Substitute.For<IBlockchainBridge>();

        Block block = Build.A.Block.WithNumber(1).WithTimestamp(10)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject)
            .TestObject;

        TxReceipt receipt = Build.A.Receipt.WithAllFieldsFilled.WithLogs([]).TestObject;
        receipt.BlockGasUsed = 10;
        receipt.ExecutionGasUsed = 11;
        receipt.StorageGasUsed = 12;

        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        receiptFinder.Get(Arg.Any<Block>()).Returns([receipt]);
        receiptFinder.Get(Arg.Any<Hash256>()).Returns([receipt]);
        blockchainBridge.GetTxReceiptInfo(Arg.Any<Hash256>()).Returns((receipt, 10UL, new(UInt256.One), 0, null));

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockFinder(blockFinder).WithReceiptFinder(receiptFinder).WithBlockchainBridge(blockchainBridge).Build();

        using JsonDocument single = JsonDocument.Parse(await ctx.Test.TestEthRpc("eth_getTransactionReceipt", TestItem.KeccakA.ToString()));
        using JsonDocument batch = JsonDocument.Parse(await ctx.Test.TestEthRpc("eth_getBlockReceipts", "latest"));

        JsonElement[] receipts = [single.RootElement.GetProperty("result"), batch.RootElement.GetProperty("result")[0]];
        using (Assert.EnterMultipleScope())
        {
            foreach (JsonElement element in receipts)
            {
                Assert.That(element.GetProperty("gasUsed").GetString(), Is.EqualTo("0x64"), "the standard field still reports the receipt's own gas");
                Assert.That(element.TryGetProperty("blockGasUsed", out _), Is.False);
                Assert.That(element.TryGetProperty("executionGasUsed", out _), Is.False);
                Assert.That(element.TryGetProperty("storageGasUsed", out _), Is.False);
            }
        }
    }

    [Test]
    public async Task Eth_get_transaction_receipt_when_block_has_few_receipts()
    {
        using Context ctx = await Context.Create();
        IBlockchainBridge blockchainBridge = Substitute.For<IBlockchainBridge>();
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();

        ulong blockNumber = 1;
        ulong timestamp = 10;
        Block genesis = Build.A.Block.Genesis
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .TestObject;
        Block previousBlock = genesis;
        Block block = Build.A.Block.WithNumber(blockNumber).WithParent(previousBlock).WithTimestamp(timestamp)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .TestObject;

        LogEntry[] logEntries = new[] { Build.A.LogEntry.TestObject, Build.A.LogEntry.TestObject };

        TxReceipt receipt1 = new()
        {
            Bloom = new Bloom(logEntries),
            Index = 1,
            Recipient = TestItem.AddressA,
            Sender = TestItem.AddressB,
            BlockHash = TestItem.KeccakA,
            BlockNumber = blockNumber,
            ContractAddress = TestItem.AddressC,
            GasUsed = 1000,
            TxHash = TestItem.KeccakA,
            StatusCode = 0,
            GasUsedTotal = 2000,
            Logs = logEntries
        };

        TxReceipt receipt2 = new()
        {
            Bloom = new Bloom(logEntries),
            Index = 2,
            Recipient = TestItem.AddressC,
            Sender = TestItem.AddressD,
            BlockHash = TestItem.KeccakA,
            BlockNumber = blockNumber,
            ContractAddress = TestItem.AddressC,
            GasUsed = 1000,
            TxHash = TestItem.KeccakB,
            StatusCode = 0,
            GasUsedTotal = 2000,
            Logs = logEntries
        };

        blockchainBridge.GetTxReceiptInfo(Arg.Any<Hash256>()).Returns((receipt2, timestamp, new(UInt256.One), 2, null));

        TxReceipt[] receipts = { receipt1, receipt2 };

        blockFinder.FindBestSuggestedHeader().Returns(Build.A.BlockHeader.WithNumber(blockNumber).TestObject);
        blockFinder.Head.Returns(Build.A.Block.WithHeader(Build.A.BlockHeader.WithNumber(blockNumber).TestObject).TestObject);
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        receiptFinder.Get(Arg.Any<Block>()).Returns(receipts);
        receiptFinder.Get(Arg.Any<Hash256>()).Returns(receipts);

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockFinder).WithBlockchainBridge(blockchainBridge).WithReceiptFinder(receiptFinder).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionReceipt", TestItem.KeccakA.ToString());

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"transactionIndex\":\"0x2\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"cumulativeGasUsed\":\"0x7d0\",\"gasUsed\":\"0x3e8\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0x475674cb523a0a2736b7f7534390288fce16982c\",\"to\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x2\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]},{\"removed\":false,\"logIndex\":\"0x3\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\",\"blockHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockNumber\":\"0x1\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x0\",\"type\":\"0x0\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_getTransactionReceipt_return_info_about_mined_tx()
    {
        using Context ctx = await Context.Create();
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        IReceiptFinder receiptFinder = Substitute.For<IReceiptFinder>();
        IBlockchainBridge blockchainBridge = Substitute.For<IBlockchainBridge>();

        await ctx.Test.AddFunds(new Address("0x723847c97bc651c7e8c013dbbe65a70712f02ad3"), 1.Ether);
        Transaction tx = Build.A.Transaction.WithData(new byte[] { 0, 1 })
            .SignedAndResolved().WithChainId(TestBlockchainIds.ChainId).WithGasPrice(0).WithValue(0).WithGasLimit(210200).WithGasPrice(20.GWei).TestObject;

        ulong timestamp = 10;
        Block block = Build.A.Block.WithNumber(1).WithTimestamp(timestamp)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .WithTransactions(tx)
            .TestObject;

        await ctx.Test.AddBlock(tx);

        LogEntry[] entries = new[]
        {
            Build.A.LogEntry.TestObject,
        };

        TxReceipt receipt = Build.A.Receipt.WithBloom(new Bloom(entries, new Bloom())).WithAllFieldsFilled
            .WithLogs(entries).TestObject;
        TxReceipt[] receiptsTab = { receipt };

        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        receiptFinder.Get(Arg.Any<Block>()).Returns(receiptsTab);
        receiptFinder.Get(Arg.Any<Hash256>()).Returns(receiptsTab);
        blockchainBridge.GetTxReceiptInfo(Arg.Any<Hash256>()).Returns((receipt, timestamp, new(UInt256.One), 0, null));

        using TestRpcBlockchain replaced = ctx.Test;
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockFinder).WithReceiptFinder(receiptFinder).WithBlockchainBridge(blockchainBridge).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionReceipt", tx.Hash!.ToString());

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"transactionHash\":\"0xda6b4df2595675cbee0d4889f41c3d0790204e8ed1b8ad4cadaa45a7d50dace5\",\"transactionIndex\":\"0x2\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"cumulativeGasUsed\":\"0x3e8\",\"gasUsed\":\"0x64\",\"effectiveGasPrice\":\"0x1\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"contractAddress\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"logs\":[{\"removed\":false,\"logIndex\":\"0x0\",\"transactionIndex\":\"0x2\",\"transactionHash\":\"0x03783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b760\",\"blockHash\":\"0x017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72\",\"blockNumber\":\"0x2\",\"blockTimestamp\":\"0xa\",\"address\":\"0x0000000000000000000000000000000000000000\",\"data\":\"0x\",\"topics\":[\"0x0000000000000000000000000000000000000000000000000000000000000000\"]}],\"logsBloom\":\"0x00000000000000000080000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000800000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000000000\",\"root\":\"0x1f675bff07515f5df96737194ea945c36c41e7b4fcef307b7cd4d0e602a69111\",\"type\":\"0x0\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_getTransactionReceipt_return_info_about_mined_1559tx()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        await ctx.Test.AddFundsAfterLondon((new Address("0x723847c97bc651c7e8c013dbbe65a70712f02ad3"), 1.Ether));
        Transaction tx = Build.A.Transaction.WithData(new byte[] { 0, 1 })
            .WithChainId(TestBlockchainIds.ChainId).WithGasPrice(0).WithValue(0).WithGasLimit(210200)
            .WithType(TxType.EIP1559).WithMaxFeePerGas(20.GWei).WithMaxPriorityFeePerGas(1.GWei).SignedAndResolved().TestObject;
        await ctx.Test.AddBlock(tx);
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionReceipt", tx.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"transactionHash\":\"0x3510e08b1e94ed3cfcc61815da7c918a7ed7a2be29ca86651714aeae9ad61d2c\",\"transactionIndex\":\"0x0\",\"blockHash\":\"0xc8000121abe3bfd88ff1d2a3b2923bc4872fb844a1ee6d11016b6e132268efd6\",\"blockNumber\":\"0x5\",\"cumulativeGasUsed\":\"0x521c\",\"gasUsed\":\"0x521c\",\"effectiveGasPrice\":\"0x5e91eb5d\",\"from\":\"0x723847c97bc651c7e8c013dbbe65a70712f02ad3\",\"to\":\"0x0000000000000000000000000000000000000000\",\"contractAddress\":null,\"logs\":[],\"logsBloom\":\"0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000\",\"status\":\"0x1\",\"type\":\"0x2\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_getTransactionByHash_return_info_about_mined_1559tx()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        await ctx.Test.AddFundsAfterLondon((new Address("0x723847c97bc651c7e8c013dbbe65a70712f02ad3"), 1.Ether));
        Transaction tx = Build.A.Transaction.WithData(new byte[] { 0, 1 })
            .WithChainId(TestBlockchainIds.ChainId).WithGasPrice(0).WithValue(0).WithGasLimit(210200)
            .WithType(TxType.EIP1559).WithMaxFeePerGas(20.GWei).WithMaxPriorityFeePerGas(1.GWei).SignedAndResolved().TestObject;
        await ctx.Test.AddBlock(tx);
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByHash", tx.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":{\"type\":\"0x2\",\"maxPriorityFeePerGas\":\"0x3b9aca00\",\"maxFeePerGas\":\"0x4a817c800\",\"accessList\":[],\"yParity\":\"0x0\",\"chainId\":\"0x1\",\"nonce\":\"0x0\",\"to\":\"0x0000000000000000000000000000000000000000\",\"from\":\"0x723847c97bc651c7e8c013dbbe65a70712f02ad3\",\"value\":\"0x0\",\"input\":\"0x0001\",\"gasPrice\":\"0x5e91eb5d\",\"v\":\"0x0\",\"r\":\"0x8636a1a062367b573f6796c706e09cc378f340a65e4113a58259aa4cb54acd25\",\"s\":\"0x2ae988cac47de673980d6fcdb8200e5bc154325ce273d571b4e503aadda48997\",\"hash\":\"0x3510e08b1e94ed3cfcc61815da7c918a7ed7a2be29ca86651714aeae9ad61d2c\",\"transactionIndex\":\"0x0\",\"blockHash\":\"0xc8000121abe3bfd88ff1d2a3b2923bc4872fb844a1ee6d11016b6e132268efd6\",\"blockNumber\":\"0x5\",\"blockTimestamp\":\"0x5e47e91b\",\"gas\":\"0x33518\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_chain_id()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_chainId");
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"0x{TestBlockchainIds.ChainId:X}\",\"id\":67}}"));
    }

    [Test]
    public async Task Eth_chain_id_caches_success_response_and_keeps_request_id_dynamic()
    {
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetChainId().Returns(TestBlockchainIds.ChainId);
        using Context ctx = await Context.Create(blockchainBridge: bridge);
        _ = ctx.Test;
        bridge.ClearReceivedCalls();

        string firstSerialized = await ctx.Test.TestEthRpc("eth_chainId");
        using JsonRpcResponse secondResponse = ctx.Test.EthRpcModule.eth_chainId().WithResponseContext("client-id", null);
        string secondSerialized = RpcTest.SerializeResponse(secondResponse);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstSerialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"0x{TestBlockchainIds.ChainId:X}\",\"id\":67}}"));
            Assert.That(secondSerialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"0x{TestBlockchainIds.ChainId:X}\",\"id\":\"client-id\"}}"));
        }
        bridge.Received(1).GetChainId();
    }

    [Test]
    public async Task Eth_chain_id_failure_has_no_error_data()
    {
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        using Context ctx = await Context.Create(blockchainBridge: bridge);
        _ = ctx.Test;
        bridge.GetChainId().Throws(new InvalidOperationException("chain id unavailable"));

        string serialized = await ctx.Test.TestEthRpc("eth_chainId");

        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32603,"message":"chain id unavailable"},"id":67}"""));
    }

    [Test]
    public async Task Eth_call_revert_without_output_reports_empty_hex_data()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        string code = Prepare.EvmCode.Revert(0, 0).Done.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $$"""{"from": "{{SecondaryTestAddress}}", "type": "0x2", "data": "{{code}}", "gas": 1000000}""")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":3,"message":"execution reverted","data":"0x"},"id":67}"""));
    }

    [Test]
    public async Task Send_transaction_with_signature_will_not_try_to_sign()
    {
        using Context ctx = await Context.Create();
        ITxSender txSender = Substitute.For<ITxSender>();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        txSender.SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.PersistentBroadcast).Returns((TestItem.KeccakA, AcceptTxResult.Accepted));

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(bridge).WithTxSender(txSender).Build();
        Transaction tx = Build.A.Transaction.Signed(new EthereumEcdsa(TestBlockchainIds.ChainId), TestItem.PrivateKeyA).TestObject;
        string serialized = await ctx.Test.TestEthRpc("eth_sendRawTransaction", Rlp.Encode(tx, RlpBehaviors.None).ToHexString());

        await txSender.Received().SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.PersistentBroadcast);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{TestItem.KeccakA.Bytes.ToHexString(true)}\",\"id\":67}}"));
    }

    [TestCase("f865808506fc23ac00830124f8940000000000000000000000000000000000000316018032a044b25a8b9b247d01586b3d59c71728ff49c9b84928d9e7fa3377ead3b5570b5da03ceac696601ff7ee6f5fe8864e2998db9babdf5eeba1a0cd5b4d44b3fcbd181b")]
    public async Task Send_raw_transaction_will_send_transaction(string rawTransaction)
    {
        using Context ctx = await Context.Create();
        ITxSender txSender = Substitute.ForPartsOf<TxPoolSender>(ctx.Test.TxPool, ctx.Test.TxSealer,
            ctx.Test.NonceManager, ctx.Test.EthereumEcdsa, ctx.Test.ChainHeadInfoProvider.SpecProvider, ctx.Test.Timestamper);
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        using TestRpcBlockchain replaced = ctx.Test;
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockchainBridge(bridge).WithTxSender(txSender).Build();
        string serialized = await ctx.Test.TestEthRpc("eth_sendRawTransaction", rawTransaction);
        Transaction tx = Rlp.Decode<Transaction>(Bytes.FromHexString(rawTransaction))
            ?? throw new InvalidOperationException("Expected a decoded transaction.");
        await txSender.Received().SendTransaction(tx, TxHandlingOptions.PersistentBroadcast);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"transaction invalid, InvalidTxSignature: Signature is invalid.\"},\"id\":67}"));
    }

    [Test]
    public async Task Send_raw_transaction_returns_invalid_rlp_for_empty_list()
    {
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc("eth_sendRawTransaction", "c0");

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"Invalid RLP.\"},\"id\":67}"));
    }

    [TestCase("eth_sendRawTransaction", true, nameof(AcceptTxResult.AlreadyKnown), true)]
    [TestCase("eth_sendRawTransaction", false, nameof(AcceptTxResult.AlreadyKnown), true)]
    [TestCase("eth_sendRawTransactionSync", true, nameof(AcceptTxResult.AlreadyKnown), true)]
    [TestCase("eth_sendRawTransactionSync", false, nameof(AcceptTxResult.AlreadyKnown), true)]
    [TestCase("eth_sendRawTransaction", false, nameof(AcceptTxResult.Syncing), false, TestName = "Syncing node is not a request error")]
    [TestCase("eth_sendRawTransaction", false, nameof(AcceptTxResult.FrameSimulationDeferred), false, TestName = "Deferred frame simulation is not a request error")]
    public async Task Send_raw_transaction_rejection_is_a_request_error(string method, bool invalidRlp, string rejection, bool expectRequestError)
    {
        AcceptTxResult result = (AcceptTxResult)typeof(AcceptTxResult).GetField(rejection)!.GetValue(null)!;
        ITxSender sender = Substitute.For<ITxSender>();
        sender.SendTransaction(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>())
            .Returns(new ValueTask<(Hash256 Hash, AcceptTxResult? AddTxResult)>((TestItem.KeccakA, result)));
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new JsonRpcConfig()))
            .AddSingleton(sender)
            .Build();
        IJsonRpcService service = container.Resolve<IJsonRpcService>();
        Transaction tx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        string raw = invalidRlp ? "0xc0" : TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping).ToHexString(true);

        using JsonRpcResponse response = await service.SendRequestAsync(RpcTest.BuildJsonRequest(method, raw), new JsonRpcContext(RpcEndpoint.Http));

        Error error = RpcTest.AssertError(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.Code, Is.EqualTo(ErrorCodes.TransactionRejected));
            Assert.That(error.RequestError, Is.EqualTo(expectRequestError));
            Assert.That(error.SuppressWarning, Is.False, "the rejection must stay visible at Debug");
        }
    }

    [Test]
    public async Task Send_raw_transaction_returns_failed_to_recover_sender_when_sender_recovery_fails()
    {
        IEthereumEcdsa signingEcdsa = new EthereumEcdsa(TestBlockchainIds.ChainId);
        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(builder => builder.AddSingleton<IEthereumEcdsa>(new NoRecoveryEthereumEcdsa(signingEcdsa)));
        // A fresh signer, so the process-wide sender cache cannot recover the sender in place of the failing ecdsa.
        Transaction tx = Build.A.Transaction.Signed(signingEcdsa, Build.A.PrivateKey.TestObject).TestObject;

        string serialized = await test.TestEthRpc("eth_sendRawTransaction", Rlp.Encode(tx, RlpBehaviors.None).ToHexString());

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"failed to recover sender\"},\"id\":67}"));
    }

    [TestCaseSource(nameof(SendRawTransactionSyncFailureCases))]
    public async Task EthSendRawTransactionSync_WhenSubmitFailsOrTimesOut_ReturnsExpectedError(
        string rawTxHex, string? timeoutMs, int expectedCode, string expectedMessageFragment)
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.RpcTxSyncMaxConcurrentRequests = 1;
        string serialized = timeoutMs is null
            ? await ctx.Test.TestEthRpc("eth_sendRawTransactionSync", rawTxHex)
            : await ctx.Test.TestEthRpc("eth_sendRawTransactionSync", rawTxHex, timeoutMs);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Does.Contain($"\"code\":{expectedCode}"));
            Assert.That(serialized, Does.Contain(expectedMessageFragment));
        }

        string retry = await ctx.Test.TestEthRpc("eth_sendRawTransactionSync", "c0");
        Assert.That(retry, Does.Contain("Invalid RLP"));
    }

    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    public async Task EthSendRawTransactionSync_UsesSeparateLimitFromExclusiveCalls(int limit, bool submissionAccepted)
    {
        JsonRpcConfig config = new()
        {
            EthModuleConcurrentInstances = 1,
            // Exclusive rentals fail at once instead of queueing, so eth_newBlockFilter below fails
            // if a pending sync call holds the only exclusive instance.
            Timeout = 0,
            RpcTxSyncMaxConcurrentRequests = limit
        };
        TaskCompletionSource<(Hash256 Hash, AcceptTxResult? AddTxResult)> submission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ITxSender sender = Substitute.For<ITxSender>();
        sender.SendTransaction(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>())
            .Returns(_ => new ValueTask<(Hash256 Hash, AcceptTxResult? AddTxResult)>(submission.Task));
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetTxReceiptInfo(Arg.Any<Hash256>()).Throws(new InvalidOperationException("Receipt lookup failed."));
        IBlockchainBridgeFactory bridgeFactory = Substitute.For<IBlockchainBridgeFactory>();
        bridgeFactory.CreateBlockchainBridge().Returns(bridge);
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(config))
            .AddSingleton(sender)
            .AddSingleton(bridgeFactory)
            .Build();
        IJsonRpcService service = container.Resolve<IJsonRpcService>();
        JsonRpcContext context = new(RpcEndpoint.Http);
        Transaction tx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        string raw = TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping).ToHexString(true);
        int pendingCount = limit == 0 ? 3 : limit;
        List<Task<JsonRpcResponse>> pending = [];
        try
        {
            for (int i = 0; i < pendingCount; i++)
            {
                Task<JsonRpcResponse> request = service.SendRequestAsync(
                    RpcTest.BuildJsonRequest("eth_sendRawTransactionSync", raw), context).AsTask();
                pending.Add(request);
                Assert.That(request.IsCompleted, Is.False);
            }

            using JsonRpcResponse filterResponse = await service.SendRequestAsync(
                RpcTest.BuildJsonRequest("eth_newBlockFilter"), context);
            RpcTest.AssertSuccess(filterResponse);

            if (limit > 0)
            {
                // A refusal completes synchronously. A call let through would wait forever on the submission,
                // which only the finally releases, so leave it to the finally instead of awaiting it here.
                Task<JsonRpcResponse> refusedTask = service.SendRequestAsync(
                    RpcTest.BuildJsonRequest("eth_sendRawTransactionSync", raw), context).AsTask();
                if (!refusedTask.IsCompleted) pending.Add(refusedTask);
                Assert.That(refusedTask.IsCompleted, Is.True);

                using JsonRpcResponse refused = await refusedTask;
                Error error = RpcTest.AssertError(refused);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(error.Code, Is.EqualTo(ErrorCodes.LimitExceeded));
                    Assert.That(error.SuppressWarning, Is.True, "refusal must be counted in JsonRpcOverloadRejections");
                }
            }
            Assert.That(sender.ReceivedCalls().Count(), Is.EqualTo(pendingCount));
        }
        finally
        {
            submission.TrySetResult((tx.Hash!, submissionAccepted ? AcceptTxResult.Accepted : AcceptTxResult.Invalid));
            foreach (JsonRpcResponse response in await Task.WhenAll(pending)) response.Dispose();
        }

        using JsonRpcResponse retry = await service.SendRequestAsync(
            RpcTest.BuildJsonRequest("eth_sendRawTransactionSync", raw), context);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RpcTest.AssertError(retry).Code,
                Is.EqualTo(submissionAccepted ? ErrorCodes.InternalError : ErrorCodes.TransactionRejected));
            Assert.That(sender.ReceivedCalls().Count(), Is.EqualTo(pendingCount + 1));
            bridge.Received(submissionAccepted ? pendingCount + 1 : 0).GetTxReceiptInfo(tx.Hash!);
        }
    }

    private static IEnumerable<TestCaseData> SendRawTransactionSyncFailureCases()
    {
        yield return new TestCaseData("c0", null, ErrorCodes.TransactionRejected, "Invalid RLP")
            .SetName("InvalidRlp");

        Transaction tx = Build.A.Transaction
            .WithNonce(3)
            .WithGasLimit(21_000)
            .WithGasPrice(20.GWei)
            .To(TestItem.AddressB)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        string raw = TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping).ToHexString(true);
        yield return new TestCaseData(raw, "100", ErrorCodes.TxSyncTimeout, "not included within 100ms")
            .SetName("Timeout");
        yield return new TestCaseData(raw, "100", ErrorCodes.TxSyncTimeout, $"\"data\":\"{tx.Hash}\"")
            .SetName("TimeoutCarriesTransactionHash");
    }

    [Test]
    public async Task EthSendRawTransactionSync_WhenAlreadyMined_FastPathReturnsReceipt()
    {
        (Hash256 txHash, string raw, TxReceipt receipt, ITxSender txSender) = CreateAcceptedSyncTransaction();

        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetTxReceiptInfo(txHash)
            .Returns((receipt, 0UL, new TxGasInfo(20.GWei, null, null), 0, null));

        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithConfig(new JsonRpcConfig { RpcTxSyncMaxConcurrentRequests = 1 })
            .WithBlockchainBridge(bridge).WithTxSender(txSender).Build();

        for (int i = 0; i < 2; i++)
        {
            string serialized = await test.TestEthRpc("eth_sendRawTransactionSync", raw);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Does.Contain($"\"transactionHash\":\"{txHash}\""));
                Assert.That(serialized, Does.Not.Contain("\"error\":"));
            }
        }
    }

    [Test]
    public async Task EthSendRawTransactionSync_WhenWokenBeforeTxIndexIsPublished_ReturnsReceiptOfSameBlock()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        (Hash256 txHash, string raw, TxReceipt receipt, ITxSender txSender) = CreateAcceptedSyncTransaction();

        bool txIndexPublished = false;
        using SemaphoreSlim receiptLookups = new(0);
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        bridge.GetTxReceiptInfo(txHash).Returns(_ =>
        {
            bool published = Volatile.Read(ref txIndexPublished);
            receiptLookups.Release();
            if (published) return (receipt, 0UL, new TxGasInfo(20.GWei, null, null), 0, null);
            return (null, 0UL, null, 0, null);
        });

        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge).WithTxSender(txSender).Build();

        Task<string> syncCall = test.TestEthRpc("eth_sendRawTransactionSync", raw, "5000");
        Assert.That(await receiptLookups.WaitAsync(timeout), Is.True, "initial receipt lookup");
        Task waiterSignal = test.HeadBlockSignal.NextHeadTask;

        // Stands in for the receipt storage, which publishes the tx index in BlockAddedToMain. Worst-case
        // scheduling: a waiter the signal has already released finishes its lookup before the index lands.
        test.BlockTree.BlockAddedToMain += (_, _) =>
        {
            if (waiterSignal.IsCompleted) receiptLookups.Wait(timeout);
            Volatile.Write(ref txIndexPublished, true);
        };

        await test.AddBlock();
        string serialized = await syncCall;

        Assert.That(serialized, Does.Contain($"\"transactionHash\":\"{txHash}\""));
        Assert.That(serialized, Does.Not.Contain("\"error\":"));
    }

    private static (Hash256 TxHash, string RawTx, TxReceipt Receipt, ITxSender TxSender) CreateAcceptedSyncTransaction()
    {
        Transaction tx = Build.A.Transaction
            .WithNonce(3)
            .WithGasLimit(21_000)
            .WithGasPrice(20.GWei)
            .To(TestItem.AddressB)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Hash256 txHash = tx.Hash!;
        TxReceipt receipt = Build.A.Receipt
            .WithBlockNumber(1)
            .WithBlockHash(TestItem.KeccakA)
            .WithTransactionHash(txHash)
            .WithLogs([])
            .TestObject;

        ITxSender txSender = Substitute.For<ITxSender>();
        txSender.SendTransaction(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>())
            .Returns((txHash, AcceptTxResult.Accepted));

        string raw = TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping).ToHexString(true);
        return (txHash, raw, receipt, txSender);
    }

    [Test]
    public async Task Send_transaction_without_signature_will_not_set_nonce_when_zero_and_not_null()
    {
        using Context ctx = await Context.Create();
        ITxSender txSender = Substitute.For<ITxSender>();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        txSender.SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.PersistentBroadcast)
            .Returns((TestItem.KeccakA, AcceptTxResult.Accepted));

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge).WithTxSender(txSender).Build();
        Transaction tx = Build.A.Transaction.WithNonce(0).TestObject;
        TransactionForRpc rpcTx = TransactionForRpc.FromTransaction(tx);
        string serialized = await ctx.Test.TestEthRpc("eth_sendTransaction", rpcTx);
        // TODO: actual test missing now
        await txSender.Received().SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.PersistentBroadcast);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{TestItem.KeccakA.Bytes.ToHexString(true)}\",\"id\":67}}"));
    }

    [Test]
    public async Task Send_transaction_without_signature_will_manage_nonce_when_null()
    {
        using Context ctx = await Context.Create();
        ITxSender txSender = Substitute.For<ITxSender>();
        IBlockchainBridge bridge = Substitute.For<IBlockchainBridge>();
        txSender.SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.PersistentBroadcast | TxHandlingOptions.ManagedNonce)
            .Returns((TestItem.KeccakA, AcceptTxResult.Accepted));

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .WithBlockchainBridge(bridge).WithTxSender(txSender).Build();
        Transaction tx = Build.A.Transaction.TestObject;
        LegacyTransactionForRpc rpcTx = (LegacyTransactionForRpc)TransactionForRpc.FromTransaction(tx);
        rpcTx.Nonce = null;
        string serialized = await ctx.Test.TestEthRpc("eth_sendTransaction", rpcTx);

        await txSender.Received().SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.PersistentBroadcast | TxHandlingOptions.ManagedNonce);
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{TestItem.KeccakA.Bytes.ToHexString(true)}\",\"id\":67}}"));
    }

    // A frame transaction sent priced per gas buys max_gas at those prices, which includes intrinsic gas.
    [Test]
    public async Task Send_frame_transaction_priced_per_gas_buys_its_max_gas()
    {
        using Context ctx = await Context.Create();
        ITxSender txSender = Substitute.For<ITxSender>();
        Transaction? sent = null;
        txSender.SendTransaction(Arg.Do<MempoolTransaction>(tx => sent = tx.Transaction), Arg.Any<TxHandlingOptions>())
            .Returns((TestItem.KeccakA, AcceptTxResult.Accepted));
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithTxSender(txSender).Build(new TestSpecProvider(Eip8141Prototype.Instance));
        FrameTransactionForRpc request = new()
        {
            From = TestItem.AddressC,
            Gas = 100_000,
            Nonce = 0,
            MaxFeePerGas = 3,
            MaxPriorityFeePerGas = 1,
            Frames =
            [
                new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = 50_000, StateGas = 0 },
                new FrameForRpc { Mode = (byte)FrameMode.Sender, Target = TestItem.AddressB, ExecutionGas = 50_000, StateGas = 0 },
            ],
        };

        string serialized = await ctx.Test.TestEthRpc("eth_sendTransaction", request);

#pragma warning disable NUnit2045 // The sent transaction must exist before calculating its gas budget.
        Assert.That(sent, Is.Not.Null, serialized);
#pragma warning restore NUnit2045
        Assert.That(FrameTxValidation.TryCalculateGasBudget(sent!, Eip8141Prototype.Instance, out _, out _, out ulong maxGas), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(maxGas, Is.GreaterThan(sent!.GasLimit), "the frame gas sum leaves out intrinsic gas");
            Assert.That(sent.MaxFee, Is.EqualTo((UInt256)maxGas * 3));
        }
    }

    [Test]
    public async Task Send_transaction_should_return_ErrorCode_if_tx_not_added()
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction.WithValue(10000).SignedAndResolved(new PrivateKey("0x0000000000000000000000000000000000000000000000000000000000000001")).WithNonce(0).TestObject;
        TransactionForRpc txForRpc = TransactionForRpc.FromTransaction(tx);

        string serialized = await ctx.Test.TestEthRpc("eth_sendTransaction", txForRpc);

        Assert.That(serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":-32000,"message":"{{TxErrorMessages.InsufficientFundsForGas}}, Balance is zero, cannot pay gas"},"id":67}"""));
    }

    public enum AccessListProvided
    {
        None,
        Partial,
        Full
    }

    [TestCase(AccessListProvided.None, false, 2, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0xf71b\"},\"id\":67}")]
    [TestCase(AccessListProvided.Full, false, 2, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]},{\"address\":\"0xfffffffffffffffffffffffffffffffffffffffe\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0x10f53\"},\"id\":67}")]
    [TestCase(AccessListProvided.Partial, false, 2, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0xf71b\"},\"id\":67}")]

    [TestCase(AccessListProvided.None, true, 2, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0xf71b\"},\"id\":67}")]
    [TestCase(AccessListProvided.Full, true, 2, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]},{\"address\":\"0xfffffffffffffffffffffffffffffffffffffffe\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0x10f53\"},\"id\":67}")]
    [TestCase(AccessListProvided.Partial, true, 2, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0xf71b\"},\"id\":67}")]

    [TestCase(AccessListProvided.None, true, 12, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\",\"0x0000000000000000000000000000000000000000000000000000000000000004\",\"0x0000000000000000000000000000000000000000000000000000000000000005\",\"0x0000000000000000000000000000000000000000000000000000000000000006\",\"0x0000000000000000000000000000000000000000000000000000000000000007\",\"0x0000000000000000000000000000000000000000000000000000000000000008\",\"0x0000000000000000000000000000000000000000000000000000000000000009\",\"0x000000000000000000000000000000000000000000000000000000000000000a\",\"0x000000000000000000000000000000000000000000000000000000000000000b\",\"0x000000000000000000000000000000000000000000000000000000000000000c\"]}],\"gasUsed\":\"0x14739\"},\"id\":67}")]
    [TestCase(AccessListProvided.Full, true, 12, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\",\"0x0000000000000000000000000000000000000000000000000000000000000004\",\"0x0000000000000000000000000000000000000000000000000000000000000005\",\"0x0000000000000000000000000000000000000000000000000000000000000006\",\"0x0000000000000000000000000000000000000000000000000000000000000007\",\"0x0000000000000000000000000000000000000000000000000000000000000008\",\"0x0000000000000000000000000000000000000000000000000000000000000009\",\"0x000000000000000000000000000000000000000000000000000000000000000a\",\"0x000000000000000000000000000000000000000000000000000000000000000b\",\"0x000000000000000000000000000000000000000000000000000000000000000c\"]},{\"address\":\"0xfffffffffffffffffffffffffffffffffffffffe\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0x15f71\"},\"id\":67}")]
    [TestCase(AccessListProvided.Partial, true, 12, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\",\"0x0000000000000000000000000000000000000000000000000000000000000004\",\"0x0000000000000000000000000000000000000000000000000000000000000005\",\"0x0000000000000000000000000000000000000000000000000000000000000006\",\"0x0000000000000000000000000000000000000000000000000000000000000007\",\"0x0000000000000000000000000000000000000000000000000000000000000008\",\"0x0000000000000000000000000000000000000000000000000000000000000009\",\"0x000000000000000000000000000000000000000000000000000000000000000a\",\"0x000000000000000000000000000000000000000000000000000000000000000b\",\"0x000000000000000000000000000000000000000000000000000000000000000c\"]}],\"gasUsed\":\"0x14739\"},\"id\":67}")]

    [TestCase(AccessListProvided.None, true, 17, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\",\"0x0000000000000000000000000000000000000000000000000000000000000004\",\"0x0000000000000000000000000000000000000000000000000000000000000005\",\"0x0000000000000000000000000000000000000000000000000000000000000006\",\"0x0000000000000000000000000000000000000000000000000000000000000007\",\"0x0000000000000000000000000000000000000000000000000000000000000008\",\"0x0000000000000000000000000000000000000000000000000000000000000009\",\"0x000000000000000000000000000000000000000000000000000000000000000a\",\"0x000000000000000000000000000000000000000000000000000000000000000b\",\"0x000000000000000000000000000000000000000000000000000000000000000c\",\"0x000000000000000000000000000000000000000000000000000000000000000d\",\"0x000000000000000000000000000000000000000000000000000000000000000e\",\"0x000000000000000000000000000000000000000000000000000000000000000f\",\"0x0000000000000000000000000000000000000000000000000000000000000010\",\"0x0000000000000000000000000000000000000000000000000000000000000011\"]}],\"gasUsed\":\"0x16f48\"},\"id\":67}")]
    [TestCase(AccessListProvided.Full, true, 17, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\",\"0x0000000000000000000000000000000000000000000000000000000000000004\",\"0x0000000000000000000000000000000000000000000000000000000000000005\",\"0x0000000000000000000000000000000000000000000000000000000000000006\",\"0x0000000000000000000000000000000000000000000000000000000000000007\",\"0x0000000000000000000000000000000000000000000000000000000000000008\",\"0x0000000000000000000000000000000000000000000000000000000000000009\",\"0x000000000000000000000000000000000000000000000000000000000000000a\",\"0x000000000000000000000000000000000000000000000000000000000000000b\",\"0x000000000000000000000000000000000000000000000000000000000000000c\",\"0x000000000000000000000000000000000000000000000000000000000000000d\",\"0x000000000000000000000000000000000000000000000000000000000000000e\",\"0x000000000000000000000000000000000000000000000000000000000000000f\",\"0x0000000000000000000000000000000000000000000000000000000000000010\",\"0x0000000000000000000000000000000000000000000000000000000000000011\"]},{\"address\":\"0xfffffffffffffffffffffffffffffffffffffffe\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\"]}],\"gasUsed\":\"0x18780\"},\"id\":67}")]
    [TestCase(AccessListProvided.Partial, true, 17, "{\"jsonrpc\":\"2.0\",\"result\":{\"accessList\":[{\"address\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"storageKeys\":[]},{\"address\":\"0xbd770416a3345f91e4b34576cb804a576fa48eb1\",\"storageKeys\":[\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"0x0000000000000000000000000000000000000000000000000000000000000002\",\"0x0000000000000000000000000000000000000000000000000000000000000003\",\"0x0000000000000000000000000000000000000000000000000000000000000004\",\"0x0000000000000000000000000000000000000000000000000000000000000005\",\"0x0000000000000000000000000000000000000000000000000000000000000006\",\"0x0000000000000000000000000000000000000000000000000000000000000007\",\"0x0000000000000000000000000000000000000000000000000000000000000008\",\"0x0000000000000000000000000000000000000000000000000000000000000009\",\"0x000000000000000000000000000000000000000000000000000000000000000a\",\"0x000000000000000000000000000000000000000000000000000000000000000b\",\"0x000000000000000000000000000000000000000000000000000000000000000c\",\"0x000000000000000000000000000000000000000000000000000000000000000d\",\"0x000000000000000000000000000000000000000000000000000000000000000e\",\"0x000000000000000000000000000000000000000000000000000000000000000f\",\"0x0000000000000000000000000000000000000000000000000000000000000010\",\"0x0000000000000000000000000000000000000000000000000000000000000011\"]}],\"gasUsed\":\"0x16f48\"},\"id\":67}")]

    public async Task Eth_create_access_list_sample(AccessListProvided accessListProvided, bool optimize, long loads, string expected)
    {
        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(new TestSpecProvider(Berlin.Instance));

        (byte[] code, AccessListForRpc _) = GetTestAccessList(loads);

        AccessListTransactionForRpc transaction = test.JsonSerializer.Deserialize<AccessListTransactionForRpc>($"{{\"type\":\"0x1\", \"data\": \"{code.ToHexString(true)}\"}}")
            ?? throw new InvalidOperationException("Expected an access-list transaction.");

        if (accessListProvided != AccessListProvided.None)
        {
            transaction.AccessList = GetTestAccessList(2, accessListProvided == AccessListProvided.Full).AccessList;
        }

        string serialized = await test.TestEthRpc("eth_createAccessList", transaction, "0x0", null, optimize);
        Assert.That(serialized, Is.EqualTo(expected));
    }

    // The given list adds nothing the run would not find, so the answer is the one for no given list. It has as many
    // addresses and keys as the list the run finds, while missing an address and a key of it.
    [TestCase(true, TestName = "Eth_create_access_list_reports_the_gas_of_the_list_it_returns_when_the_given_list_repeats_an_entry")]
    [TestCase(false, TestName = "Eth_create_access_list_reports_the_gas_of_the_list_it_returns_when_the_given_list_names_a_precompile")]
    public async Task Eth_create_access_list_reports_the_gas_of_the_list_it_returns(bool repeatedEntry)
    {
        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(new TestSpecProvider(Berlin.Instance));

        (byte[] code, AccessListForRpc _) = GetTestAccessList();
        AccessListTransactionForRpc transaction = test.JsonSerializer.Deserialize<AccessListTransactionForRpc>($"{{\"type\":\"0x1\", \"data\": \"{code.ToHexString(true)}\"}}")
            ?? throw new InvalidOperationException("Expected an access-list transaction.");
        string expected = await test.TestEthRpc("eth_createAccessList", transaction, "0x0", null, false);

        Address createdContract = new("0xbd770416a3345f91e4b34576cb804a576fa48eb1");
        AccessList.Builder given = new();
        if (repeatedEntry)
        {
            given.AddAddress(createdContract).AddStorage(UInt256.One).AddAddress(createdContract).AddStorage(UInt256.One);
        }
        else
        {
            given.AddAddress(PrecompiledAddresses.ECRecover).AddAddress(createdContract).AddStorage(UInt256.One).AddStorage((UInt256)2);
        }

        transaction.AccessList = AccessListForRpc.FromAccessList(given.Build());
        string serialized = await test.TestEthRpc("eth_createAccessList", transaction, "0x0", null, false);

        Assert.That(serialized, Is.EqualTo(expected));
    }

    [Test]
    public async Task Eth_createAccessList_cannot_exceed_gas_cap()
    {
        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(new TestSpecProvider(Berlin.Instance));
        ulong gasCap = 60_000;
        test.RpcConfig.GasCap = gasCap;

        // Contract creation with infinite loop; gas 200K should be capped to 60K
        TransactionForRpc transaction = test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"gasPrice\": \"0x0\", \"gas\": \"0x30D40\", \"data\": \"{InfiniteLoopCode.ToHexString(true)}\"}}")
            ?? throw new InvalidOperationException("Expected a transaction.");

        string serialized = await test.TestEthRpc("eth_createAccessList", transaction, "latest", null, true);

        ulong gasUsed = Convert.ToUInt64(JToken.Parse(serialized).SelectToken("result.gasUsed")!.Value<string>(), 16);
        Assert.That(gasUsed, Is.LessThanOrEqualTo(gasCap));
    }

    [Test]
    public async Task Eth_createAccessList_is_rejected_before_berlin([Values] bool berlin)
    {
        IReleaseSpec spec = berlin ? Berlin.Instance : Istanbul.Instance;
        using Context ctx = await Context.Create(new TestSpecProvider(spec));
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\"}}");

        string response = await ctx.Test.TestEthRpc("eth_createAccessList", call.RootElement, "latest");

        JToken parsed = JToken.Parse(response);
        if (berlin)
        {
            Assert.That(parsed["error"], Is.Null, response);
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsed["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput), response);
                Assert.That(parsed["error"]?["message"]?.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(spec.Name)), response);
            }
        }
    }

    [Test]
    public async Task Eth_createAccessList_without_gas_defaults_to_gas_cap_not_block_gas_limit()
    {
        using Context ctx = await Context.Create();

        ulong blockGasLimit = ctx.Test.BlockTree.FindHeadBlock()!.Header.GasLimit;
        ulong gasCap = blockGasLimit + 500_000;
        ctx.Test.RpcConfig.GasCap = gasCap;

        // Inject infinite-loop contract — with no gas field it should consume all of gasCap, not blockGasLimit
        object stateOverride = JsonSerializer.Deserialize<object>(
            $"{{\"0xc200000000000000000000000000000000000000\":{{\"code\":\"{InfiniteLoopCode.ToHexString(true)}\"}}}}")!;

        // No gas field — should default to gasCap, not blockGasLimit
        object transaction = JsonSerializer.Deserialize<object>(
            """{"to":"0xc200000000000000000000000000000000000000"}""")!;

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList", transaction, "latest", stateOverride, false);

        ulong gasUsed = Convert.ToUInt64(JToken.Parse(serialized).SelectToken("result.gasUsed")!.Value<string>(), 16);
        Assert.That(gasUsed, Is.GreaterThan(blockGasLimit),
            $"gas used ({gasUsed}) should reflect gasCap ({gasCap}), not block gas limit ({blockGasLimit})");
    }

    [TestCase("0xfe", "invalid opcode: INVALID", TestName = "Access list designated invalid opcode")]
    [TestCase("0x0c", "invalid opcode: opcode 0xc not defined", TestName = "Access list unassigned opcode")]
    [TestCase("0x01", "stack underflow (0 <=> 2)", TestName = "Access list stack underflow")]
    public async Task Eth_create_access_list_execution_failure_is_reported_with_the_standard_text(string code, string expected)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        object? transaction = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{TestItem.AddressA}}","to":"0xc200000000000000000000000000000000000000","data":"0x01"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            $$$"""{"0xc200000000000000000000000000000000000000":{"code":"{{{code}}}"}}""");

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList", transaction, "latest", stateOverride, true);

        Assert.That(JToken.Parse(serialized).SelectToken("result.error")?.Value<string>(), Is.EqualTo(expected), serialized);
    }

    [Test]
    public async Task Eth_createAccessList_reports_non_convergence_with_a_state_override([Values] bool optimize)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        object? transaction = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{TestItem.AddressA}}","to":"{{TestItem.AddressB}}","gas":"0x100000"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            $$$"""{"{{{TestItem.AddressB}}}":{"code":"0x5a5400"}}""");

        string response = await ctx.Test.TestEthRpc("eth_createAccessList", transaction, "latest", stateOverride, optimize);

        JToken? error = JToken.Parse(response)["error"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?["code"]?.Value<int>(), Is.EqualTo(-32000), response);
            Assert.That(error?["message"]?.Value<string>(), Does.EndWith("Access list did not converge within the iteration limit."), response);
        }
    }

    [Test]
    public async Task Eth_create_access_list_with_state_override()
    {
        using Context ctx = await Context.Create();

        object transaction = JsonSerializer.Deserialize<object>(
            """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000"}""")!;

        // PUSH1 0x01, SLOAD, POP, STOP — reads storage slot 1
        object stateOverride = JsonSerializer.Deserialize<object>(
            """{"0xc200000000000000000000000000000000000000":{"code":"0x6001545000"}}""")!;

        string withOverride = await ctx.Test.TestEthRpc("eth_createAccessList", transaction, "latest", stateOverride, false);
        string withoutOverride = await ctx.Test.TestEthRpc("eth_createAccessList", transaction, "latest", null, false);

        JToken withOverrideResult = JToken.Parse(withOverride);
        JToken withoutOverrideResult = JToken.Parse(withoutOverride);

        Assert.That(withOverrideResult, Is.Not.EqualTo(withoutOverrideResult));
        Assert.That(withOverrideResult.SelectToken("result.accessList")!.ToString(),
            Does.Contain("0x0000000000000000000000000000000000000000000000000000000000000001"));
    }

    // A CREATE collision halts before any frame runs; the returned list must still be the discovered,
    // optimized one (sender stripped), not the request's list echoed back.
    [Test]
    public async Task Eth_createAccessList_optimizes_supplied_entries_when_create_collides()
    {
        using Context ctx = await Context.Create();

        const string supplied = "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        Address createTarget = ContractAddress.From(new Address(CreateAccessListSender), 0);
        string stateOverride = $$$"""{"{{{CreateAccessListSender}}}":{"nonce":"0x0"},"{{{createTarget}}}":{"nonce":"0x1"}}""";
        string transaction = $$$"""{"type":"0x1","from":"{{{CreateAccessListSender}}}","data":"0x00","accessList":[{"address":"{{{CreateAccessListSender}}}","storageKeys":[]},{"address":"{{{supplied}}}","storageKeys":[]}]}""";

        (JToken result, _) = await CallCreateAccessList(ctx, transaction, stateOverride, optimize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"]?.Value<string>(), Is.EqualTo("contract address collision"));
            Assert.That(result["accessList"]!.Select(static e => e["address"]!.Value<string>()), Is.EquivalentTo(new[] { supplied }));
        }
    }

    [Test]
    public async Task Eth_createAccessList_unfunded_sender_without_fee_fields_succeeds()
    {
        // execution-apis #854: when all gas-fee fields are omitted, the request must not fail
        // solely because the sender cannot afford client-selected default fees.
        // London-enabled so the head block has a nonzero base fee — the divergent client
        // behavior is defaulting maxFeePerGas to the base fee and failing affordability.
        using Context ctx = await Context.CreateWithLondonEnabled();

        // Unfunded sender, codeless recipient, zero value, no gas/fee fields.
        (JToken result, long gasUsed) = await CallCreateAccessList(ctx,
            """{"from":"0x000000000000000000000000000000000000dead","to":"0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""",
            stateOverrideJson: null, optimize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"], Is.Null);
            Assert.That(result["accessList"]!.ToArray(), Is.Empty, "expected empty access list for a plain transfer to a codeless account");
            Assert.That(gasUsed, Is.EqualTo(21_000));
        }
    }

    private static async Task<(JToken Result, long GasUsed)> CallCreateAccessList(
        Context ctx, string txJson, string? stateOverrideJson, bool optimize)
    {
        object tx = JsonSerializer.Deserialize<object>(txJson)!;
        object? stateOverride = stateOverrideJson is null
            ? null
            : JsonSerializer.Deserialize<object>(stateOverrideJson);
        string serialized = await ctx.Test.TestEthRpc(
            "eth_createAccessList", tx, "latest", stateOverride, optimize);
        JToken? result = JToken.Parse(serialized)["result"];
        Assert.That(result, Is.Not.Null, $"expected a result, got: {serialized}");
        long gasUsed = Convert.ToInt64(result!["gasUsed"]!.Value<string>(), 16);
        return (result, gasUsed);
    }

    private static void AssertSingleAccessListEntry(JToken result, string address)
    {
        JArray accessList = (JArray)result["accessList"]!;
        Assert.That(accessList, Has.Count.EqualTo(1));
        Assert.That(accessList[0]["address"]!.Value<string>(), Is.EqualTo(address));
    }

    [Test]
    public async Task Eth_createAccessList_returns_out_of_gas_when_al_intrinsic_cost_exceeds_gas_limit()
    {
        using Context ctx = await Context.Create();

        // Contract: PUSH1 1, SLOAD, POP, PUSH1 2, SLOAD, POP, STOP — touches 2 cold storage slots.
        // optimize=true → AL = {0xc200...: [slot1, slot2]} (sender excluded, it has no storage).
        // Pass 1 (cold, no AL): 21000 + 12 + 4200 + 4 = 25,216 gas — fits in 0x6A50 (27,216).
        // Pass 2 (warm + AL intrinsic 6200): intrinsic=27,200, 16 gas remain for execution → OOG on SLOAD.
        const string contractAddr = "0xc200000000000000000000000000000000000000";
        string stateOverride = $$$"""{"{{{contractAddr}}}":{"code":"0x600154506002545000"}}""";
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","to":"{{contractAddr}}","gas":"0x6A50"}""";

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, transaction, stateOverride, optimize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"]!.Value<string>(), Is.EqualTo("out of gas"));
            Assert.That(gasUsed, Is.EqualTo(0x6A50));
            Assert.That(result["accessList"]!.ToArray(), Is.Not.Empty);
        }
    }

    [Test]
    public async Task Eth_createAccessList_gas_calculation()
    {
        using Context ctx = await Context.Create();

        // Plain ETH transfer (value=0 so no new-account charge). Sender and recipient are both
        // pre-warmed as tx.origin / tx.to; no storage is touched → empty optimized access list.
        // Geth: wantGas=21000, wantAL=`[]`
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","to":"0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","gas":"0x5208"}""";

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, transaction, stateOverrideJson: null, optimize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"], Is.Null);
            Assert.That(gasUsed, Is.EqualTo(21_000));
            Assert.That(result["accessList"]!.ToArray(), Is.Empty);
        }
    }

    private const string AccessListContract = "0xc200000000000000000000000000000000000000";
    private const string DelegatedAccount = "0xd1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1";

    // CALL with zero value and empty buffers to the PUSH20 address, then STOP.
    private static string CallCode(string address) => $"0x6000600060006000600073{address[2..]}5af100";

    // Like Geth, the optimized list holds only addresses an opcode named, never those the EVM warmed on its own.
    [TestCase("0x600060006000f000", new string[0], TestName = "Access list leaves out a contract the call created")]
    [TestCase("0x600060006000600060007300000000000000000000000000000000000000015af100", new string[0],
        TestName = "Access list leaves out a precompile a call names")]
    [TestCase("0x6000600060006000600073aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa5af100", new[] { "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
        TestName = "Access list keeps an address a call names")]
    [TestCase("0x6000600060006000600073d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d1d15af100", new[] { DelegatedAccount },
        TestName = "Access list leaves out the delegation target of a called account")]
    public async Task Eth_createAccessList_lists_only_addresses_an_opcode_names(string code, string[] expected)
    {
        using Context ctx = await Context.CreateWithOsakaEnabled();

        (JToken result, _) = await CallCreateAccessList(ctx, AccessListContractCall, AccessListStateOverride(code), optimize: true);

        Assert.That(result["accessList"]!.Select(static e => e["address"]!.Value<string>()), Is.EqualTo(expected), result.ToString());
    }

    // The list names the delegated account but not its target, so the reported gas must pay cold access for the target,
    // as a transaction carrying that list does, even though tracing the access warms every account the run touches.
    [Test]
    public async Task Eth_createAccessList_gas_pays_cold_access_for_a_delegation_target_it_leaves_out()
    {
        // 21,000 intrinsic and 2,400 for the listed account, then five PUSH1, PUSH20 and GAS (20), and a CALL paying
        // warm access for the listed account (100) and cold access for its delegation target (2,600, EIP-7702).
        const long expectedGas = 21_000 + 2_400 + 20 + 100 + 2_600;
        using Context ctx = await Context.CreateWithOsakaEnabled();

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, AccessListContractCall, AccessListStateOverride(CallCode(DelegatedAccount)), optimize: true);

        Assert.That(gasUsed, Is.EqualTo(expectedGas), result.ToString());
    }

    // The contract measures the gas a CALL to the delegated account costs and runs the branch only when that call pays
    // cold access for the delegation target, as a transaction carrying the list does. The list must hold what the branch
    // touches even though tracing the access would have charged the target as warm and skipped the branch.
    [TestCase("73bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb315000", "0xbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", new string[0],
        TestName = "Access list holds an address a branch taken at real gas costs names")]
    [TestCase("6001545000", AccessListContract, new[] { "0x0000000000000000000000000000000000000000000000000000000000000001" },
        TestName = "Access list holds a slot a branch taken at real gas costs loads")]
    public async Task Eth_createAccessList_holds_what_a_branch_taken_at_real_gas_costs_touches(string branch, string touched, string[] storageKeys)
    {
        // GAS, CALL the delegated account, GAS, SUB, then JUMPI to the branch at 0x2e if the call cost over 1,000 gas.
        string code = $"0x5a6000600060006000600073{DelegatedAccount[2..]}5af1505a90036103e810602e57005b{branch}";
        using Context ctx = await Context.CreateWithOsakaEnabled();

        (JToken result, _) = await CallCreateAccessList(ctx, AccessListContractCall, AccessListStateOverride(code), optimize: true);

        JToken[] accessList = result["accessList"]!.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accessList.Select(static e => e["address"]!.Value<string>()), Is.EquivalentTo(new[] { DelegatedAccount, touched }), result.ToString());
            Assert.That(accessList.Single(e => e["address"]!.Value<string>() == touched)["storageKeys"]!.Select(static k => k.Value<string>()),
                Is.EqualTo(storageKeys), result.ToString());
        }
    }

    [Test]
    public async Task Eth_createAccessList_lists_each_storage_key_once_in_ascending_order()
    {
        static string Slot(int slot) => $"0x{slot:x64}";
        // SLOAD slots 3, 1, 2 and 1 again; the caller's list adds slots 5 and 2.
        const string code = "0x6003545060015450600254506001545000";
        string call = $$"""{"from":"{{CreateAccessListSender}}","to":"{{AccessListContract}}","accessList":[{"address":"{{AccessListContract}}","storageKeys":["{{Slot(5)}}","{{Slot(2)}}"]}]}""";
        using Context ctx = await Context.CreateWithOsakaEnabled();

        (JToken result, _) = await CallCreateAccessList(ctx, call, AccessListStateOverride(code), optimize: true);

        JToken[] accessList = result["accessList"]!.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accessList.Select(static e => e["address"]!.Value<string>()), Is.EqualTo(new[] { AccessListContract }), result.ToString());
            Assert.That(accessList[0]["storageKeys"]!.Select(static k => k.Value<string>()),
                Is.EqualTo(new[] { Slot(1), Slot(2), Slot(3), Slot(5) }), result.ToString());
        }
    }

    private static string AccessListContractCall => $$"""{"from":"{{CreateAccessListSender}}","to":"{{AccessListContract}}"}""";

    // The contract under test runs code; the delegated account delegates to a contract that only stops.
    private static string AccessListStateOverride(string code) => $$$"""
        {"{{{AccessListContract}}}":{"code":"{{{code}}}"},
         "{{{DelegatedAccount}}}":{"code":"0xef0100c300000000000000000000000000000000000000"},
         "0xc300000000000000000000000000000000000000":{"code":"0x00"}}
        """;

    public enum AuthorizationSkip { None, HighS, OtherChainId, MaxNonce }

    // A skipped authorization still recovers its authority, but the transaction never warms that authority, so like Geth
    // the list keeps it when the call names it. Only the authority of an authorization that is not skipped is left out.
    [Test]
    public async Task Eth_createAccessList_lists_a_named_authority_only_when_its_tuple_is_skipped([Values] AuthorizationSkip skip)
    {
        using Context ctx = await Context.CreateWithOsakaEnabled();
        ulong chainId = ctx.Test.SpecProvider.ChainId;
        Address codeAddress = new("0xc300000000000000000000000000000000000000");
        EthereumEcdsa ecdsa = new(chainId);
        AuthorizationTuple authorization = skip switch
        {
            AuthorizationSkip.OtherChainId => ecdsa.Sign(TestItem.PrivateKeyB, chainId + 1, codeAddress, 0),
            AuthorizationSkip.MaxNonce => ecdsa.Sign(TestItem.PrivateKeyB, chainId, codeAddress, ulong.MaxValue),
            _ => ecdsa.Sign(TestItem.PrivateKeyB, chainId, codeAddress, 0)
        };
        if (skip == AuthorizationSkip.HighS)
        {
            Signature signature = authorization.AuthoritySignature;
            authorization = new AuthorizationTuple(chainId, authorization.CodeAddress, authorization.Nonce, (byte)(1 - signature.RecoveryId),
                new UInt256(signature.RAsSpan, isBigEndian: true), SecP256k1Curve.N - new UInt256(signature.SAsSpan, isBigEndian: true));
        }

        SetCodeTransactionForRpc transaction = new()
        {
            From = new Address(CreateAccessListSender),
            To = new Address(AccessListContract),
            AuthorizationList = AuthorizationListForRpc.FromAuthorizationList([authorization]),
        };
        object? stateOverride = JsonSerializer.Deserialize<object>(
            $$$"""{"{{{AccessListContract}}}":{"code":"{{{CallCode(TestItem.AddressB.ToString())}}}"}}""");

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList", transaction, "latest", stateOverride, true);

        Assert.That(JToken.Parse(serialized).SelectToken("result.accessList")!.Select(static e => e["address"]!.Value<string>()),
            Is.EqualTo(skip == AuthorizationSkip.None ? [] : new[] { TestItem.AddressB.ToString() }), serialized);
    }

    // The caller's list names only the recipient, which the optimized list leaves out, so the first run must already carry
    // the normalised list. Otherwise that run alone converges, and its gas pays the recipient's entry and a cold call.
    [Test]
    public async Task Eth_createAccessList_normalises_the_callers_list_before_the_first_run()
    {
        // 21,000 intrinsic and 2,400 for the listed callee, then five PUSH1, PUSH20 and GAS (20), and a CALL paying warm
        // access for the listed callee (100).
        const long expectedGas = 21_000 + 2_400 + 20 + 100;
        const string callee = "0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string call = $$"""{"from":"{{CreateAccessListSender}}","to":"{{AccessListContract}}","accessList":[{"address":"{{AccessListContract}}","storageKeys":[]}]}""";
        using Context ctx = await Context.CreateWithOsakaEnabled();

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, call, AccessListStateOverride(CallCode(callee)), optimize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["accessList"]!.Select(static e => e["address"]!.Value<string>()), Is.EqualTo(new[] { callee }), result.ToString());
            Assert.That(gasUsed, Is.EqualTo(expectedGas), result.ToString());
        }
    }

    [Test]
    public async Task Eth_createAccessList_input_error_embeds_tx_hash()
    {
        using Context ctx = await Context.Create();
        object tx = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{CreateAccessListSender}}","to":"0xaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","gas":"0x5207"}""")!;

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList", tx, "latest");

        Assert.That(JToken.Parse(serialized)["error"]!["message"]!.Value<string>(),
            Does.Match("^failed to apply transaction: 0x[0-9a-f]{64} err: intrinsic gas too low"));
    }

    private static IEnumerable<TestCaseData> AccessListRevertCases()
    {
        const string reason = "ERC20: transfer amount exceeds allowance";
        yield return new(Prepare.EvmCode.RevertWithSolidityErrorEncoding(reason).Done, 72, $"execution reverted: {reason}");
        yield return new(Prepare.EvmCode.RevertWithSolidityErrorEncoding("revert").Done, 60, "execution reverted: revert");
        byte[] panic = Prepare.EvmCode
            .PushData("0x4e487b71").PushData(0).Op(Instruction.MSTORE)
            .PushData(1).PushData(32).Op(Instruction.MSTORE)
            .Revert(36, 28).Done;
        yield return new(panic, 30, "execution reverted: assert(false)");
        yield return new(Prepare.EvmCode.RevertWithCustomError([0x08, 0x0a, 0x1c, 0x27]).Done, 24, "execution reverted");
        yield return new(Prepare.EvmCode.Revert(0, 0).Done, 6, "execution reverted");
    }

    [TestCaseSource(nameof(AccessListRevertCases))]
    public async Task Eth_createAccessList_reports_revert_reason_in_result(byte[] revert, int revertGas, string expectedError)
    {
        using Context ctx = await Context.CreateWithOsakaEnabled();
        // Measure SLOAD slot 1. Stop on the cold run and jump to REVERT only when the read costs under 1,000 gas.
        string code = "0x5a600154505a90036103e811601057005b" + revert.ToHexString();
        const long warmRunGas = 21_000 + 2_400 + 1_900 + 100 + 35;

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, AccessListContractCall, AccessListStateOverride(code), optimize: true);

        AssertSingleAccessListEntry(result, AccessListContract);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["accessList"]![0]!["storageKeys"]!.Select(static key => key.Value<string>()), Is.EqualTo(new[] { $"0x{1:x64}" }));
            Assert.That(gasUsed, Is.EqualTo(warmRunGas + revertGas));
            Assert.That(result["error"]!.Value<string>(), Is.EqualTo(expectedError));
        }
    }

    [Test]
    public async Task Eth_createAccessList_gas_calculation_reverting_sstore_returns_access_list_and_vm_error()
    {
        using Context ctx = await Context.Create();

        // Contract creation that writes to storage (SSTORE slot 0x81) then reverts.
        // Bytecode: PUSH1 0x80, PUSH1 0x80, PUSH1 0x80, PUSH1 0x81, SSTORE, REVERT
        // This mirrors Geth's wantVMErr="execution reverted" + wantAL with 1 addr and 1 storage key.
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","gas":"0x186A0","data":"0x608060806080608155fd"}""";

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, transaction, stateOverrideJson: null, optimize: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"]!.Value<string>(), Is.EqualTo("execution reverted"));
            Assert.That(gasUsed, Is.EqualTo(77496));
        }
        // AL must contain the newly created contract address with storage key 0x81.
        // Contract address is deterministic: keccak256(rlp([sender, nonce=0]))[12:]
        Address expectedContract = ContractAddress.From(new Address(CreateAccessListSender), UInt256.Zero);
        JToken[] accessList = result["accessList"]!.ToArray();
        Assert.That(accessList, Has.Length.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accessList[0]["address"]!.Value<string>(), Is.EqualTo(expectedContract.ToString().ToLowerInvariant()));
            Assert.That(
                accessList[0]["storageKeys"]!.ToArray().Count(static k => k.Value<string>() == "0x0000000000000000000000000000000000000000000000000000000000000081"),
                Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Eth_createAccessList_optimize_false_includes_sender_in_access_list()
    {
        using Context ctx = await Context.Create();
        const string contractAddr = "0xc200000000000000000000000000000000000000";
        string stateOverride = $$$"""{"{{{contractAddr}}}":{"code":"0x6001545000"}}""";
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","to":"{{contractAddr}}"}""";

        (JToken result, long gasUsed) = await CallCreateAccessList(ctx, transaction, stateOverride, optimize: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"], Is.Null);
            Assert.That(gasUsed, Is.EqualTo(27_805));
        }
        JToken[] accessList = result["accessList"]!.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accessList.Any(e => e["address"]!.Value<string>() == CreateAccessListSender), Is.True);
            // Contract with slot 1 must also appear.
            Assert.That(accessList.Any(e =>
                e["address"]!.Value<string>() == contractAddr &&
                e["storageKeys"]!.ToArray().Any(
                    k => k.Value<string>() == "0x0000000000000000000000000000000000000000000000000000000000000001")),
                Is.True);
        }
    }

    [Test]
    public async Task Eth_createAccessList_keeps_entries_that_do_not_reduce_gas_under_eip7981()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        const string contractAddr = "0xc200000000000000000000000000000000000000";
        const string accessedAccount = "0x00000000000000000000000000000000deadbeef";
        // PUSH20 accessedAccount; BALANCE; POP; STOP — a single cold account access, no storage.
        string stateOverride = $$$"""{"{{{contractAddr}}}":{"code":"0x7300000000000000000000000000000000deadbeef315000"}}""";
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","to":"{{contractAddr}}"}""";

        // Under EIP-7981 the entry's floor-token surcharge outweighs the cold-access saving. The list still
        // reports the accessed account (execution-apis#946), and the gas is the run with that list:
        // 18005 without it, plus 1280 for a 20-byte address at 4 tokens x 16 gas (EIP-7981 + EIP-7976).
        (JToken optimized, long optimizedGas) = await CallCreateAccessList(ctx, transaction, stateOverride, optimize: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(optimized["error"], Is.Null);
            AssertSingleAccessListEntry(optimized, accessedAccount);
            Assert.That(optimizedGas, Is.EqualTo(18005 + 1280));
        }
    }

    [Test]
    public async Task Eth_createAccessList_keeps_entries_that_only_raise_the_eip8131_content_floor()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(
            new OverridableReleaseSpec(Bogota.Instance) { IsEip7981Enabled = false, IsEip8131Enabled = true }));
        const string contractAddr = "0xc200000000000000000000000000000000000000";
        const string accessedAccount = "0x00000000000000000000000000000000deadbeef";
        const int calldataBytes = 1000;
        // PUSH20 0xdeadbeef; BALANCE; POP; STOP: one cold account access, under a calldata-bound content floor.
        string stateOverride = $$$"""{"{{{contractAddr}}}":{"code":"0x7300000000000000000000000000000000deadbeef315000"}}""";
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","to":"{{contractAddr}}","data":"0x{{new string('0', 2 * calldataBytes)}}"}""";

        // The entry adds 20 bytes to the binding floor, so the run without it is cheaper. The list still reports it,
        // and the gas is the floor with those 20 bytes.
        (JToken optimized, long optimizedGas) = await CallCreateAccessList(ctx, transaction, stateOverride, optimize: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(optimized["error"], Is.Null);
            AssertSingleAccessListEntry(optimized, accessedAccount);
            Assert.That(optimizedGas, Is.EqualTo((long)(GasCostOf.TransactionEip2780 + Eip8038Constants.ColdAccountAccess + (calldataBytes + Address.Size) * Eip8131Constants.FloorGasPerByte)));
        }
    }

    [Test]
    public async Task Eth_createAccessList_optimize_keeps_caller_supplied_entries_that_do_not_reduce_gas()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        const string contractAddr = "0xc200000000000000000000000000000000000000";
        const string accessedAccount = "0x00000000000000000000000000000000deadbeef";
        string stateOverride = $$$"""{"{{{contractAddr}}}":{"code":"0x7300000000000000000000000000000000deadbeef315000"}}""";
        string transaction = $$"""{"from":"{{CreateAccessListSender}}","to":"{{contractAddr}}","accessList":[{"address":"{{accessedAccount}}","storageKeys":[]}]}""";

        (JToken optimized, _) = await CallCreateAccessList(ctx, transaction, stateOverride, optimize: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(optimized["error"], Is.Null);
            AssertSingleAccessListEntry(optimized, accessedAccount);
        }
    }

    [Test]
    public static void ToTransaction_uses_ulong_max_when_gasCap_is_null_or_zero([Values(null, 0UL)] ulong? gasCap)
    {
        LegacyTransactionForRpc rpcTx = new();

        Transaction tx = (Transaction)rpcTx.ToTransaction(gasCap: gasCap);

        Assert.That(tx.GasLimit, Is.EqualTo(ulong.MaxValue), "GasLimit must default to ulong.MaxValue when gasCap is null or 0");
    }

    [Test]
    public static void ToTransaction_defaults_sender_to_zero_when_from_is_null()
    {
        LegacyTransactionForRpc rpcTx = new();

        Transaction tx = (Transaction)rpcTx.ToTransaction();

        Assert.That(tx.SenderAddress, Is.EqualTo(Address.Zero), "SenderAddress must default to Address.Zero when From is null");
    }

    [TestCase(null, null, ulong.MaxValue)]
    [TestCase(null, 0UL, ulong.MaxValue)]
    [TestCase(null, 1_000_000UL, 1_000_000UL)]
    [TestCase(0UL, null, 0UL)]
    [TestCase(0UL, 1_000_000UL, 0UL)]
    [TestCase(50_000UL, null, 50_000UL)]
    [TestCase(50_000UL, 0UL, 50_000UL)]
    [TestCase(50_000UL, 100_000UL, 50_000UL)]
    [TestCase(200_000UL, 100_000UL, 100_000UL)]
    public static void ToTransaction_caps_and_defaults_gas(ulong? gas, ulong? gasCap, object expectedGasLimit)
    {
        LegacyTransactionForRpc rpcTx = new() { Gas = gas };

        Transaction tx = (Transaction)rpcTx.ToTransaction(gasCap: gasCap);

        Assert.That(tx.GasLimit, Is.EqualTo(Convert.ToUInt64(expectedGasLimit)));
    }

    [Test]
    public async Task eth_getBlockByNumber_should_return_withdrawals_correctly()
    {
        using Context ctx = await Context.Create();
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        PersistentReceiptStorage receiptFinder = TestPersistentReceiptStorage.Create();

        Block block = Build.A.Block.WithNumber(1)
            .WithStateRoot(new Hash256("0x1ef7300d8961797263939a3d29bbba4ccf1702fabf02d8ad7a20b454edb6fd2f"))
            .WithTransactions(new[] { Build.A.Transaction.TestObject })
            .WithWithdrawals(new[] { Build.A.Withdrawal.WithAmount(1_000).TestObject })
            .TestObject;

        LogEntry[] entries = new[]
        {
            Build.A.LogEntry.TestObject,
            Build.A.LogEntry.TestObject
        };

        TxReceipt receipt = Build.A.Receipt.WithBloom(new Bloom(entries, new Bloom())).WithAllFieldsFilled
            .WithSender(TestItem.AddressE)
            .WithLogs(entries).TestObject;
        TxReceipt[] receiptsTab = { receipt };
        blockFinder.FindBlock(Arg.Any<BlockParameter>()).Returns(block);
        receiptFinder.Insert(block, receiptsTab);

        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockFinder).WithReceiptFinder(receiptFinder).Build();
        string result = await ctx.Test.TestEthRpc("eth_getBlockByNumber", TestItem.KeccakA.ToString(), "true");

        Assert.That((new EthereumJsonSerializer().Serialize(new
        {
            jsonrpc = "2.0",
            result = new BlockForRpc(block, null, true, Substitute.For<ISpecProvider>()),
            id = 67
        })), Is.EqualTo(result));
    }


    [Test]
    public async Task eth_sendRawTransaction_sender_with_non_delegated_code_is_rejected()
    {
        TestSpecProvider specProvider = new(Prague.Instance);
        specProvider.AllowTestChainOverride = false;

        using TestRpcBlockchain Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(specProvider);

        Transaction testTx = Build.A.Transaction
          .WithType(TxType.SetCode)
          .WithNonce(Test.ReadOnlyState.GetNonce(TestItem.AddressA))
          .WithMaxFeePerGas(9.GWei)
          .WithMaxPriorityFeePerGas(9.GWei)
          .WithGasLimit(GasCostOf.Transaction + GasCostOf.NewAccount)
          .WithAuthorizationCodeIfAuthorizationListTx()
          .WithTo(TestItem.AddressA)
          .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

        string result = await Test.TestEthRpc("eth_sendRawTransaction", Bytes.ToHexString(Rlp.Encode(testTx)));

        JsonRpcErrorResponse actual = new EthereumJsonSerializer().Deserialize<JsonRpcErrorResponse>(result)
            ?? throw new InvalidOperationException("Expected a JSON-RPC error response.");
        Error error = actual.Error
            ?? throw new InvalidOperationException("Expected a JSON-RPC error.");
        Assert.That(error.Message, Does.Contain(AcceptTxResult.SenderIsContract.ToString()));
    }


    [Test]
    public async Task eth_sendRawTransaction_sender_with_delegated_code_is_accepted()
    {
        TestSpecProvider specProvider = new(Prague.Instance);
        specProvider.AllowTestChainOverride = false;

        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(specProvider);
        Transaction setCodeTx = Build.A.Transaction
          .WithType(TxType.SetCode)
          .WithNonce(test.ReadOnlyState.GetNonce(TestItem.AddressB))
          .WithMaxFeePerGas(9.GWei)
          .WithMaxPriorityFeePerGas(9.GWei)
          .WithGasLimit(GasCostOf.Transaction + GasCostOf.NewAccount)
          .WithAuthorizationCode(test.EthereumEcdsa.Sign(TestItem.PrivateKeyB, 0, TestItem.AddressC, test.ReadOnlyState.GetNonce(TestItem.AddressB) + 1))
          .WithTo(TestItem.AddressA)
          .SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        await test.AddBlock(setCodeTx);

        byte[] code = test.ReadOnlyState.GetCode(TestItem.AddressB).ToArray();

        Assert.That(code!.Slice(0, 3), Is.EquivalentTo(Eip7702Constants.DelegationHeader.ToArray()));

        Transaction normalTx = Build.A.Transaction
          .WithNonce(test.ReadOnlyState.GetNonce(TestItem.AddressB))
          .WithMaxFeePerGas(9.GWei)
          .WithMaxPriorityFeePerGas(9.GWei)
          .WithGasLimit(GasCostOf.Transaction)
          .WithTo(TestItem.AddressA)
          .SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        string result = await test.TestEthRpc("eth_sendRawTransaction", Bytes.ToHexString(Rlp.Encode(normalTx)));

        JsonRpcSuccessResponse actual = new EthereumJsonSerializer().Deserialize<JsonRpcSuccessResponse>(result)
            ?? throw new InvalidOperationException("Expected a JSON-RPC success response.");
        Assert.That(actual.Result, Is.Not.Null);
    }

    [Test]
    public async Task eth_sendRawTransaction_returns_correct_error_if_AuthorityTuple_has_null_value()
    {
        TestSpecProvider specProvider = new(Prague.Instance);
        specProvider.AllowTestChainOverride = false;

        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(specProvider);
        Transaction invalidSetCodeTx = Build.A.Transaction
          .WithType(TxType.SetCode)
          .WithNonce(test.ReadOnlyState.GetNonce(TestItem.AddressB))
          .WithMaxFeePerGas(9.GWei)
          .WithMaxPriorityFeePerGas(9.GWei)
          .WithGasLimit(GasCostOf.Transaction + GasCostOf.NewAccount)
          .WithAuthorizationCode(new AllowNullAuthorizationTuple(0, null, 0, new Signature(new byte[65])))
          .WithTo(TestItem.AddressA)
          .SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        string result = await test.TestEthRpc("eth_sendRawTransaction", Bytes.ToHexString(Rlp.Encode(invalidSetCodeTx)));

        JsonRpcErrorResponse actual = new EthereumJsonSerializer().Deserialize<JsonRpcErrorResponse>(result)
            ?? throw new InvalidOperationException("Expected a JSON-RPC error response.");
        Error error = actual.Error
            ?? throw new InvalidOperationException("Expected a JSON-RPC error.");
        Assert.That(error.Code, Is.EqualTo(ErrorCodes.TransactionRejected));
    }

    [Test]
    public async Task eth_getTransactionByHash_returns_correct_values_on_SetCode_tx()
    {
        TestSpecProvider specProvider = new(Prague.Instance);
        specProvider.AllowTestChainOverride = false;

        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(specProvider);

        const int BadYparity = 229;
        const int BadR = 123;
        const int BadS = 123;
        AuthorizationTuple authTuple = new(0, Address.SystemUser, 0, BadYparity, BadR, BadS);
        Transaction setCodeTx = Build.A.Transaction
          .WithType(TxType.SetCode)
          .WithNonce(test.ReadOnlyState.GetNonce(TestItem.AddressB))
          .WithMaxFeePerGas(9.GWei)
          .WithMaxPriorityFeePerGas(9.GWei)
          .WithGasLimit(GasCostOf.Transaction + GasCostOf.NewAccount)
          .WithAuthorizationCode(authTuple)
          .WithTo(TestItem.AddressA)
          .SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        await test.AddBlock(setCodeTx!);

        string jsonFromRpc = await test.TestEthRpc("eth_getTransactionByHash", setCodeTx!.CalculateHash());

        JsonRpcResponse<SetCodeTransactionForRpc> response = new EthereumJsonSerializer().Deserialize<JsonRpcResponse<SetCodeTransactionForRpc>>(jsonFromRpc)
            ?? throw new InvalidOperationException("Expected a JSON-RPC response.");
        SetCodeTransactionForRpc actual = response.Result
            ?? throw new InvalidOperationException("Expected a set-code transaction.");

        AuthorizationListForRpc.RpcAuthTuple result = actual.AuthorizationList!.First();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.YParity, Is.EqualTo(BadYparity), "Y parity should match the one in the transaction");
            Assert.That((int)result.R, Is.EqualTo(BadR), "R should match the one in the transaction");
            Assert.That((int)result.S, Is.EqualTo(BadS), "S should match the one in the transaction");
        }
    }



    [Test]
    public async Task Eth_get_block_by_number_above_the_ancient_barriers_returns_null()
    {
        // Block 1,000,000 is above both the head and the served floor: an unknown block, not pruned history.
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", "0xF4240", "false");
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","result":null,"id":67}"""));
    }

    [Test]
    public async Task Eth_tx_count_by_number_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockTransactionCountByNumber", "0x64");
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block 100"},"id":67}"""));
    }

    [Test]
    public async Task Eth_get_uncle_count_by_block_number_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleCountByBlockNumber", "0x64");
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block 100"},"id":67}"""));
    }

    [Test]
    public async Task Eth_get_transaction_by_block_number_and_index_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByBlockNumberAndIndex", "0x100", "1");
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block 256"},"id":67}"""));
    }

    [Test]
    public async Task Eth_get_block_by_hash_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        ctx.Test.Container.Resolve<IBlockStore>().Delete(ctx.Test.BlockTree.Genesis!.Number, ctx.Test.BlockTree.Genesis!.Hash!);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByHash", ctx.Test.BlockTree.Genesis!.Hash!.ToString(), "true");
        Assert.That(serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block {{ctx.Test.BlockTree.Genesis!.Hash}}"},"id":67}"""));
    }

    [Test]
    public async Task Eth_tx_count_by_hash_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        ctx.Test.Container.Resolve<IBlockStore>().Delete(ctx.Test.BlockTree.Genesis!.Number, ctx.Test.BlockTree.Genesis!.Hash!);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockTransactionCountByHash", ctx.Test.BlockTree.Genesis!.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block {{ctx.Test.BlockTree.Genesis!.Hash}}"},"id":67}"""));
    }

    [Test]
    public async Task Eth_uncle_count_by_hash_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        ctx.Test.Container.Resolve<IBlockStore>().Delete(ctx.Test.BlockTree.Genesis!.Number, ctx.Test.BlockTree.Genesis!.Hash!);
        string serialized = await ctx.Test.TestEthRpc("eth_getUncleCountByBlockHash", ctx.Test.BlockTree.Genesis!.Hash!.ToString());
        Assert.That(serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block {{ctx.Test.BlockTree.Genesis!.Hash}}"},"id":67}"""));
    }

    [Test]
    public async Task Eth_get_transaction_by_block_hash_and_index_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        ctx.Test.Container.Resolve<IBlockStore>().Delete(ctx.Test.BlockTree.Genesis!.Number, ctx.Test.BlockTree.Genesis!.Hash!);
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionByBlockHashAndIndex", ctx.Test.BlockTree.Genesis!.Hash!.ToString(), "1");
        Assert.That(serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block {{ctx.Test.BlockTree.Genesis!.Hash}}"},"id":67}"""));
    }

    [Test]
    public async Task Eth_getBlockReceipts_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockReceipts", "0x100");
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":4444,"message":"Pruned history unavailable for block 256"},"id":67}"""));
    }


    [Test]
    public async Task Eth_get_transaction_receipt_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getTransactionReceipt", TestItem.KeccakA.ToString());
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    /// <summary>
    /// The receipt backfill keeps its lowest-inserted-block pointer under the zero hash in the legacy tx-hash keyed
    /// receipts column. Looking that hash up must answer "no such transaction", not fail decoding the pointer.
    /// </summary>
    [TestCase("eth_getTransactionReceipt")]
    [TestCase("eth_getTransactionByHash")]
    public async Task Zero_hash_lookup_returns_null_after_receipt_backfill(string method)
    {
        using Context ctx = await Context.Create();
        new Nethermind.Synchronization.SyncPointers(ctx.Test.DbProvider.BlocksDb, ctx.Test.DbProvider.ReceiptsDb, ctx.Test.DbProvider.MetadataDb, new ReceiptConfig())
            .LowestInsertedReceiptBlockNumber = 24_600_000;

        string serialized = await ctx.Test.TestEthRpc(method, Keccak.Zero.ToString());
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","result":null,"id":67}"""));
    }

    [TestCase(new byte[] { 0x48, 0x65, 0x6c, 0x6c, 0x6f, 0x20, 0x77, 0x6f, 0x72, 0x6c, 0x64 }, TestName = "AsciiMessage")]
    [TestCase(new byte[] { 0xde, 0xad, 0xbe, 0xaf }, TestName = "NonUtf8Message")]
    public async Task EthSign_WithMessage_RecoversSignerAddress(byte[] message)
    {
        using Context ctx = await Context.Create();

        //Address is auto-generated in WalletExtensions.SetupTestAccounts
        const string keyAddress = "0x7e5f4552091a69125d5dfcb7b8c2659029395bdf";
        string serialized = await ctx.Test.TestEthRpc("eth_sign", keyAddress, message.ToHexString(true));

        JsonRpcResponse<string> response = ctx.Test.JsonSerializer.Deserialize<JsonRpcResponse<string>>(serialized)!;
        Address recovered = new EthereumEcdsa(1).RecoverAddress(new Signature(response.Result!), Eip191Hasher.HashMessage(message))!;

        Assert.That(recovered, Is.EqualTo(new Address(keyAddress)));
    }

    [Test]
    public async Task Eth_get_block_access_list_by_hash()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        Hash256 blockHash = ctx.Test.BlockTree.Head!.Hash!;
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", blockHash);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":" + ExpectedHeadBlockAccessList + ",\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_block_access_list_by_number_or_tag([Values("0x3", "latest")] string blockParameter)
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", blockParameter);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":" + ExpectedHeadBlockAccessList + ",\"id\":67}"));
    }

    [TestCase("0x64")]
    [TestCase("0x0000000000000000000000000000000000000000000000000000000000000000")]
    [TestCase("pending")]
    public async Task Eth_get_block_access_list_unknown_block_returns_null(string blockParameter)
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", blockParameter);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_block_access_list_non_canonical_require_canonical_hash()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        Block parent = ctx.Test.BlockTree.FindBlock(ctx.Test.BlockTree.Head!.Header.ParentHash!)!;
        Block nonCanonical = Build.A.Block.WithParent(parent).WithExtraData([1]).TestObject;
        ctx.Test.BlockTree.SuggestBlock(nonCanonical, BlockTreeSuggestOptions.ForceDontSetAsMain);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", new BlockParameter(nonCanonical.Hash!, true));
        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32000,\"message\":\"{nonCanonical.Hash} block is not canonical\"}},\"id\":67}}"));
    }

    [Test]
    public async Task Eth_get_block_access_list_ancient_block_pruned()
    {
        using Context ctx = await Context.CreateWithAncientBarriers(10000);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", "0x100");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":4444,\"message\":\"Pruned history unavailable for block 256\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_block_access_list_unavailable_before_fork()
    {
        using Context ctx = await Context.Create(); // Amsterdam disabled
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", "0x3");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32001,\"message\":\"Resource not found\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_block_access_list_by_hash_pruned()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        Block head = ctx.Test.BlockTree.Head!;
        ctx.Test.Container.Resolve<IBlockAccessListStore>().Delete(head.Number, head.Hash!);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", head.Hash!);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":4444,\"message\":\"Pruned history unavailable\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_get_block_access_list_by_number_pruned()
    {
        const long number = 3;
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        Hash256 blockHash = ctx.Test.BlockTree.FindLevel(number)!.BlockInfos[0].BlockHash;
        ctx.Test.Container.Resolve<IBlockAccessListStore>().Delete(number, blockHash);
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockAccessList", "0x3");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":4444,\"message\":\"Pruned history unavailable\"},\"id\":67}"));
    }

    public class AllowNullAuthorizationTuple : AuthorizationTuple
    {
        public AllowNullAuthorizationTuple(ulong chainId, Address? codeAddress, ulong nonce, Signature? sig)
            : base(chainId, Address.Zero, nonce, new Signature(new byte[65]))
        {
            CodeAddress = codeAddress!;
            AuthoritySignature = sig!;
        }
    }

    private static (byte[] ByteCode, AccessListForRpc AccessList) GetTestAccessList(long loads = 2, bool allowSystemUser = true)
    {
        AccessList.Builder builder = new();
        if (allowSystemUser)
        {
            builder.AddAddress(Address.SystemUser);
            for (int i = 0; i < (int)loads; i++)
            {
                builder.AddStorage((UInt256)(i + 1));
            }
        }
        builder.AddAddress(TestItem.AddressC);
        AccessList accessList = builder.Build();

        Prepare code = Prepare.EvmCode;

        for (int i = 1; i <= loads; i++)
        {
            // accesses Address.SystemUser with storage
            code = code.PushData(i)
                .Op(Instruction.SLOAD);
        }

        byte[] byteCode = code
            // accesses TestItem.AddressC without storage
            .PushData(TestItem.AddressC)
            .Op(Instruction.BALANCE)
            // return
            .PushData(new byte[] { 1, 2, 3 }.PadRight(32))
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(3)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;
        return (byteCode, AccessListForRpc.FromAccessList(accessList));
    }

    protected class Context : IDisposable
    {
        private TestRpcBlockchain? _testCtx;
        private TestRpcBlockchain? _auraCtx;

        public Func<TestRpcBlockchain> TestFactory { get; set; } = null!;
        public Func<TestRpcBlockchain> AuraTestFactory { get; set; } = null!;

        public TestRpcBlockchain Test
        {
            get => _testCtx ??= TestFactory();
            set => _testCtx = value;
        }

        public TestRpcBlockchain AuraTest
        {
            get => _auraCtx ??= AuraTestFactory();
            set => _auraCtx = value;
        }

        private Context() { }

        public static async Task<Context> CreateWithLondonEnabled(IWallet? wallet = null)
        {
            OverridableReleaseSpec releaseSpec = new(London.Instance) { Eip1559TransitionBlock = 1 };
            TestSpecProvider specProvider = new(releaseSpec);
            return await Create(specProvider, wallet: wallet);
        }

        public static async Task<Context> CreateWithCancunEnabled()
        {
            OverridableReleaseSpec releaseSpec = new(Cancun.Instance);
            TestSpecProvider specProvider = new(releaseSpec);
            return await Create(specProvider);
        }

        public static async Task<Context> CreateWithOsakaEnabled()
        {
            OverridableReleaseSpec releaseSpec = new(Osaka.Instance);
            TestSpecProvider specProvider = new(releaseSpec);
            return await Create(specProvider);
        }

        public static async Task<Context> CreateWithAmsterdamEnabled()
        {
            OverridableReleaseSpec releaseSpec = new(Amsterdam.Instance);
            TestSpecProvider specProvider = new(releaseSpec);
            return await Create(specProvider);
        }

        public static async Task<Context> CreateWithAncientBarriers(ulong blockNumber) => await Create(configurer: builder =>
        {
            builder.AddDecorator<ISyncConfig>((_, config) =>
            {
                ulong cutBlock = blockNumber;
                config.AncientBodiesBarrier = cutBlock;
                config.AncientReceiptsBarrier = cutBlock;
                config.PivotNumber = cutBlock;
                config.SnapSync = true;
                return config;
            });
        });

        public static Task<Context> Create(ISpecProvider? specProvider = null,
            IBlockchainBridge? blockchainBridge = null,
            Action<ContainerBuilder>? configurer = null,
            bool? useFlatDb = null,
            int estimateErrorMargin = 0,
            IWallet? wallet = null)
        {
            Action<ContainerBuilder> wrappedConfigurer = builder =>
            {
                if (specProvider is not null) builder.AddSingleton<ISpecProvider>(specProvider);
                configurer?.Invoke(builder);
            };

            TestRpcBlockchain.Builder<TestRpcBlockchain> testBlockchainBuilder = TestRpcBlockchain.ForTest(SealEngineType.NethDev)
                .WithBlockchainBridge(blockchainBridge!)
                .WithConfig(new JsonRpcConfig { EstimateErrorMargin = estimateErrorMargin, Timeout = -1 })
                .WithBlocksConfig(new BlocksConfig() { ParallelExecution = false });

            // Left unset, the chain follows the suite-wide backend selection.
            if (useFlatDb is not null)
            {
                testBlockchainBuilder.WithFlatDb(useFlatDb.Value);
            }

            if (wallet is not null)
            {
                testBlockchainBuilder.WithWallet(wallet);
            }

            return Task.FromResult(new Context
            {
                TestFactory = () => testBlockchainBuilder.Build(wrappedConfigurer).Result,
                AuraTestFactory = () => TestRpcBlockchain.ForTest(SealEngineType.AuRa)
                    .Build(wrappedConfigurer).Result
            });
        }

        public void Dispose()
        {
            _testCtx?.Dispose();
            _auraCtx?.Dispose();
        }
    }

    [Test]
    public async Task Eth_getBlockByNumber_with_empty_string_block_parameter_returns_invalid_params()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_getBlockByNumber", "", false);
        Assert.That(serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32602,"message":"missing value for required argument 0"},"id":67}"""));
    }
}
