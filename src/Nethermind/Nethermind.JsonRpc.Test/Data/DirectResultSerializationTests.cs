// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Converters;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Data;

/// <summary>Results written straight from blocks, transactions and receipts must match their RPC models byte for byte.</summary>
[Parallelizable(ParallelScope.All)]
public class DirectResultSerializationTests
{
    private const ulong ChainId = BlockchainIds.Mainnet;

    // These model members belong to paths the handwritten writers deliberately do not cover. Block seal fields are
    // supplied by consensus plugins, blob sidecars are intentionally omitted by the direct transaction writer, and
    // receipt gas breakdown/frame fields belong to debug or model-only frame fallback paths. Every other metadata
    // property must be observed in at least one direct response, including properties that are null in some fixtures.
    private static readonly IReadOnlyDictionary<Type, IReadOnlySet<string>> DirectWriterModelOnlyProperties = new Dictionary<Type, IReadOnlySet<string>>
    {
        [typeof(BlockForRpc)] = new HashSet<string>(StringComparer.Ordinal) { "author", "signature", "step" },
        [typeof(BlobTransactionForRpc)] = new HashSet<string>(StringComparer.Ordinal) { "blobs", "commitments", "proofs" },
        [typeof(ReceiptForRpc)] = new HashSet<string>(StringComparer.Ordinal)
        {
            "blockGasUsed", "executionGasUsed", "storageGasUsed", "payer", "frameReceipts",
        },
    };

    // The converter's item type is internal to Facade and intentionally has no test-assembly friend access. Keep the
    // nested converter shape covered without widening production visibility.
    private static readonly Type AccessListItemModelType = typeof(AccessListForRpc).GetNestedType("Item", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("AccessListForRpc.Item metadata type was not found.");

    private static readonly Type[] DirectWriterModelTypes =
    [
        typeof(BlockForRpc),
        typeof(Withdrawal),
        typeof(LegacyTransactionForRpc),
        typeof(AccessListTransactionForRpc),
        typeof(EIP1559TransactionForRpc),
        typeof(BlobTransactionForRpc),
        typeof(SetCodeTransactionForRpc),
        AccessListItemModelType,
        typeof(AuthorizationListForRpc.RpcAuthTuple),
        typeof(ReceiptForRpc),
        typeof(LogEntryForRpc),
    ];

    private sealed class FixedTimestampMsProvider : IBlockTimestampMsProvider
    {
        public ulong? GetTimestampMs(BlockHeader header) => header.Timestamp * 1000 + 123;
    }

    private sealed class CustomBlockConverter : JsonConverter<BlockForRpc>
    {
        public override BlockForRpc Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new JsonException();

        public override void Write(Utf8JsonWriter writer, BlockForRpc value, JsonSerializerOptions options) => writer.WriteNullValue();
    }

    private sealed class CustomNullableBoolConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new JsonException();

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options) => writer.WriteStringValue("custom");
    }

    private sealed class CustomNullableTxTypeConverter : JsonConverter<TxType?>
    {
        public override TxType? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new JsonException();

        public override void Write(Utf8JsonWriter writer, TxType? value, JsonSerializerOptions options) => writer.WriteStringValue("custom");
    }

    private sealed class NullableContractResolver<T>(JsonConverter<T> converter) : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            type == typeof(T) ? JsonMetadataServices.CreateValueInfo<T>(options, converter) : null;
    }

    private sealed class ThrowingResult : DirectResultWrapper<BlockForRpc?>
    {
        protected override BlockForRpc? CreateData() => throw new InvalidOperationException();

        protected override void WriteResult(Utf8JsonWriter writer) => writer.WriteNullValue();
    }

    private sealed class DerivedReceiptConverter : TxReceiptConverter;

    private sealed class CustomResolver(bool handlesBlock) : IJsonTypeInfoResolver
    {
        private readonly DefaultJsonTypeInfoResolver _fallback = new();

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (!handlesBlock || type != typeof(BlockForRpc)) return null;

            return _fallback.GetTypeInfo(type, options);
        }
    }

    private sealed class FormattingBlockResolver : IJsonTypeInfoResolver
    {
        private readonly DefaultJsonTypeInfoResolver _fallback = new();

        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (type != typeof(BlockForRpc)) return null;

            JsonTypeInfo? info = _fallback.GetTypeInfo(type, options);
            if (info is null) return null;

            foreach (JsonPropertyInfo property in info.Properties)
            {
                if (property.Name == "number")
                {
                    property.Name = "formattedNumber";
                    break;
                }
            }

            return info;
        }
    }

    private sealed class TrackingMemoryOwner(byte[] bytes) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory => bytes;

        public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }

    public static IEnumerable<TestCaseData> SpecProviders()
    {
        yield return new TestCaseData(new TestSpecProvider(Amsterdam.Instance) { ChainId = ChainId }).SetArgDisplayNames("Amsterdam, never merges");
        yield return new TestCaseData(new TestSpecProvider(Osaka.Instance) { ChainId = ChainId }).SetArgDisplayNames("osaka, never merges");
        yield return new TestCaseData(new TestSpecProvider(Prague.Instance) { ChainId = ChainId, TerminalTotalDifficulty = 0 }).SetArgDisplayNames("prague, merged");
        yield return new TestCaseData(new TestSpecProvider(London.Instance) { ChainId = 5 }).SetArgDisplayNames("london");
        yield return new TestCaseData(new TestSpecProvider(Frontier.Instance) { ChainId = ChainId }).SetArgDisplayNames("frontier");
    }

    /// <summary>Every transaction type written by hand, in the shapes that change what its model holds.</summary>
    public static IEnumerable<TestCaseData> Transactions()
    {
        foreach (Transaction transaction in AllTransactions())
        {
            yield return new TestCaseData(transaction).SetArgDisplayNames($"{transaction.Type}, nonce {transaction.Nonce}");
        }
    }

    [Test]
    public void Direct_path_is_taken_with_the_response_options()
    {
        using ThrowingResult result = new();
        ArrayBufferWriter<byte> buffer = new();

        JsonRpcResponseWriter.Write(buffer, result, EthereumJsonSerializer.JsonOptions);

        Assert.That(Encoding.UTF8.GetString(buffer.WrittenSpan), Is.EqualTo("""{"jsonrpc":"2.0","result":null,"id":null}"""));
    }

    [Test]
    public void Direct_path_rejects_custom_result_converter()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Add(new CustomBlockConverter());

        Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
    }

    [Test]
    public void Direct_path_rejects_custom_nullable_transaction_type_converter()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Add(new CustomNullableTxTypeConverter());

        Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
    }

    [Test]
    public void Direct_path_accepts_the_runner_receipt_converter()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Add(new TxReceiptConverter());

        Assert.That(DirectJson.IsEligibleOptions(options), Is.True);
    }

    [Test]
    public void Direct_path_accepts_unrelated_converter()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Add(new DerivedReceiptConverter());

        Assert.That(DirectJson.IsEligibleOptions(options), Is.True);
    }

    [Test]
    public void Direct_path_rejects_modified_default_resolver()
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(static _ => { });
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions) { TypeInfoResolver = resolver };

        Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
    }

    [Test]
    public void Direct_path_accepts_unrelated_resolver()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.TypeInfoResolverChain.Insert(0, new CustomResolver(handlesBlock: false));

        Assert.That(DirectJson.IsEligibleOptions(options), Is.True);
    }

    [Test]
    public void Direct_path_rejects_resolver_for_a_handwritten_model()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.TypeInfoResolverChain.Insert(0, new CustomResolver(handlesBlock: true));

        Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
    }

    [Test]
    public void Direct_path_accepts_unmodified_default_resolver()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };

        Assert.That(DirectJson.IsEligibleOptions(options), Is.True);
    }

    [Test]
    public void Direct_path_rejects_resolver_after_generated_writer()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        int generatedWriterIndex = -1;
        for (int i = 0; i < options.TypeInfoResolverChain.Count; i++)
        {
            if (options.TypeInfoResolverChain[i] is IGeneratedJsonWriterResolver resolver && resolver.WrittenType == typeof(BlockForRpc))
            {
                generatedWriterIndex = i;
                break;
            }
        }

        Assert.That(generatedWriterIndex, Is.GreaterThanOrEqualTo(0));
        options.TypeInfoResolverChain.Insert(generatedWriterIndex + 1, new FormattingBlockResolver());

        BlockForRpc model = new() { Number = 7 };
        JsonSerializerOptions metadataOptions = GeneratedJsonWriters.CreateMetadataOptions(options);
        byte[] actual = TypeInfoJsonSerializer.SerializeToUtf8Bytes(model, typeof(BlockForRpc), options);
        byte[] expected = TypeInfoJsonSerializer.SerializeToUtf8Bytes(model, typeof(BlockForRpc), metadataOptions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(Encoding.UTF8.GetString(actual), Does.Contain("\"formattedNumber\""));
            Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
        }
    }

    [Test]
    public void Direct_paths_emit_every_serializable_model_property()
    {
        Assert.That(DirectJson.CanWrite(EthereumJsonSerializer.JsonOptions), Is.True);
        JsonSerializerOptions metadataOptions = GeneratedJsonWriters.CreateMetadataOptions(EthereumJsonSerializer.JsonOptions);
        Dictionary<Type, HashSet<string>> emitted = [];

        Block[] blocks = [.. Blocks()];
        Block knownTotalDifficultyBlock = blocks.Single(static block => block.Number == 1);
        IBlockFinder blockFinder = BlockFinderWithKnownTotalDifficulty(knownTotalDifficultyBlock);
        foreach (Block block in blocks)
        {
            BlockForRpcFactory factory = new(blockFinder, new FixedTimestampMsProvider());
            foreach (bool fullTransactions in new[] { false, true })
            {
                using DirectBlockResult blockResult = DirectBlockResult.Create(block, fullTransactions, new TestSpecProvider(Amsterdam.Instance) { ChainId = ChainId }, factory);
                AddDirectResultShape(emitted, typeof(BlockForRpc), blockResult, value => AddBlockNestedShapes(emitted, value));
            }
        }

        Transaction[] allTypes = BlockForRpcWireFormatTests.AllTypes();
        foreach (Transaction transaction in allTypes.DistinctBy(static t => t.Type))
        {
            Block block = Build.A.Block.WithNumber(7).WithTimestamp(1_700_000_000).WithBaseFeePerGas(11).WithTransactions(transaction).TestObject;
            TransactionForRpcContext context = new(ChainId, block.Hash!, block.Number, 0, block.Timestamp, block.BaseFeePerGas, Osaka.Instance,
                excessBlobGas: 0, blockTimestampMs: 1_700_000_000_500);
            using DirectTransactionResult transactionResult = new(transaction, context);
            AddDirectResultShape(emitted, TransactionModelType(transaction.Type), transactionResult, value => AddTransactionNestedShapes(emitted, value));
        }

        Transaction legacy = allTypes.First(static transaction => transaction.Type == TxType.Legacy);
        Transaction blob = allTypes.First(static transaction => transaction.Type == TxType.Blob);
        foreach (Transaction transaction in new[] { legacy, blob })
        {
            foreach (TxReceipt receipt in Receipts(transaction))
            {
                TxGasInfo gasInfo = transaction.Type == TxType.Blob ? new(9, 3, 131072) : new(7);
                foreach (ulong? timestampMs in new ulong?[] { null, 1_700_000_000_250 })
                {
                    using DirectReceiptResult receiptResult = new(transaction.Hash!, receipt, 1_700_000_000, gasInfo, 1, timestampMs);
                    AddDirectResultShape(emitted, typeof(ReceiptForRpc), receiptResult, value => AddReceiptNestedShapes(emitted, value));
                }
            }
        }

        using (Assert.EnterMultipleScope())
        {
            foreach (Type modelType in DirectWriterModelTypes)
            {
                Assert.That(emitted.ContainsKey(modelType), Is.True, $"No direct sample covered {modelType.Name}.");
                if (!emitted.TryGetValue(modelType, out HashSet<string>? actual)) continue;

                Assert.That(actual, Is.EquivalentTo(SerializablePropertyNames(modelType, metadataOptions)), modelType.Name);
            }
        }
    }

    [Test]
    public void Direct_block_total_difficulty_uses_factory_lookup()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        TestSpecProvider nonMerge = new(Amsterdam.Instance) { ChainId = ChainId };
        IBlockFinder knownFinder = BlockFinderWithKnownTotalDifficulty(block);
        using DirectBlockResult known = DirectBlockResult.Create(block, false, nonMerge, new BlockForRpcFactory(knownFinder, NullBlockTimestampMsProvider.Instance));
        knownFinder.Received(1).GetTotalDifficulty(Arg.Is<BlockHeader>(header => ReferenceEquals(header, block.Header)));
        Assert.That(Write(known), Does.Contain("\"totalDifficulty\":\"0x11\""));
        knownFinder.Received(1).GetTotalDifficulty(Arg.Is<BlockHeader>(header => ReferenceEquals(header, block.Header)));
        _ = known.Data;
        knownFinder.Received(1).GetTotalDifficulty(Arg.Is<BlockHeader>(header => ReferenceEquals(header, block.Header)));

        IBlockFinder absentFinder = Substitute.For<IBlockFinder>();
        using DirectBlockResult absent = DirectBlockResult.Create(block, false, nonMerge, new BlockForRpcFactory(absentFinder, NullBlockTimestampMsProvider.Instance));
        Assert.That(Write(absent), Does.Not.Contain("\"totalDifficulty\""));
        _ = absent.Data;
        absentFinder.Received(1).GetTotalDifficulty(Arg.Any<BlockHeader>());

        TestSpecProvider merge = new(Prague.Instance) { ChainId = ChainId, TerminalTotalDifficulty = 0 };
        IBlockFinder mergeFinder = Substitute.For<IBlockFinder>();
        mergeFinder.GetTotalDifficulty(Arg.Any<BlockHeader>()).Returns((UInt256?)17);
        using DirectBlockResult merged = DirectBlockResult.Create(block, false, merge, new BlockForRpcFactory(mergeFinder, NullBlockTimestampMsProvider.Instance));
        Assert.That(Write(merged), Does.Not.Contain("\"totalDifficulty\""));
        _ = merged.Data;
        mergeFinder.DidNotReceive().GetTotalDifficulty(Arg.Any<BlockHeader>());
    }

    [Test]
    public void Direct_block_total_difficulty_lookup_failure_happens_during_result_creation()
    {
        Block block = Build.A.Block.WithNumber(1).TestObject;
        TestSpecProvider nonMerge = new(Amsterdam.Instance) { ChainId = ChainId };
        IBlockFinder finder = Substitute.For<IBlockFinder>();
        finder.GetTotalDifficulty(Arg.Is<BlockHeader>(header => ReferenceEquals(header, block.Header)))
            .Returns(_ => throw new InvalidOperationException("total difficulty lookup failed"));

        Assert.That(
            () => DirectBlockResult.Create(block, false, nonMerge, new BlockForRpcFactory(finder, NullBlockTimestampMsProvider.Instance)),
            Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("total difficulty lookup failed"));
    }

    [Test]
    public void Materialized_block_model_is_written_after_being_mutated()
    {
        Block block = Build.A.Block.WithBeneficiary(TestItem.AddressA).WithNumber(1).TestObject;
        TestSpecProvider specProvider = new(Osaka.Instance) { ChainId = ChainId };
        using DirectBlockResult result = DirectBlockResult.Create(block, fullTransactions: false, specProvider, new BlockForRpcFactory(BlockFinderWithKnownTotalDifficulty(block), NullBlockTimestampMsProvider.Instance));
        result.Data!.Miner = TestItem.AddressF;

        string actual = Write(result);
        string expected = Write(ResultWrapper<BlockForRpc?>.Success(result.Data));

        Assert.That(actual, Is.EqualTo(expected));
    }

    [TestCaseSource(nameof(SpecProviders))]
    public void Block_matches_its_model(ISpecProvider specProvider)
    {
        foreach (Block block in Blocks())
        {
            foreach (IBlockTimestampMsProvider timestamps in new IBlockTimestampMsProvider[] { NullBlockTimestampMsProvider.Instance, new FixedTimestampMsProvider() })
            {
                BlockForRpcFactory factory = new(BlockFinderWithKnownTotalDifficulty(block), timestamps);
                AssertSameAsModel(DirectBlockResult.Create(block, fullTransactions: true, specProvider, factory), $"block {block.Number}, full");
                AssertSameAsModel(DirectBlockResult.Create(block, fullTransactions: false, specProvider, factory), $"block {block.Number}, hashes");

                ValueHash256[] hashes = block.Transactions.Select(static t => t.Hash?.ValueHash256 ?? default).ToArray();
                Block withoutTransactions = new(block.Header, block.Body.WithChangedTransactions([])) { EncodedSize = block.EncodedSize ?? 1234 };
                AssertSameAsModel(new DirectBlockResult(withoutTransactions, fullTransactions: false, specProvider, factory, hashes), $"block {block.Number}, stored hashes");
            }
        }
    }

    [TestCaseSource(nameof(Transactions))]
    public void Transaction_matches_its_model(Transaction transaction)
    {
        Block block = Build.A.Block.WithNumber(7).WithTimestamp(1_700_000_000).WithBaseFeePerGas(11).WithTransactions(transaction).TestObject;
        TransactionForRpcContext[] contexts =
        [
            new(ChainId, block.Hash!, block.Number, 0, block.Timestamp, block.BaseFeePerGas, Osaka.Instance, excessBlobGas: 0, blockTimestampMs: 1_700_000_000_500),
            new(ChainId, block.Hash!, block.Number, 3, block.Timestamp, block.BaseFeePerGas, London.Instance),
            new(5),
            default,
        ];

        foreach (TransactionForRpcContext context in contexts)
        {
            AssertSameAsModel(new DirectTransactionResult(transaction, context), $"context {context}");
        }
    }

    [Test]
    public void Direct_transaction_result_dispose_releases_a_delayed_transaction_hash()
    {
        byte[] encodedTransaction = [1, 2, 3];
        TrackingMemoryOwner owner = new(encodedTransaction);
        Transaction transaction = Build.A.Transaction.TestObject;
        transaction.SetPreHashMemoryNoLock(owner.Memory, owner);
        Hash256 expectedHash = Keccak.Compute(encodedTransaction);
        using DirectTransactionResult result = new(transaction, new TransactionForRpcContext(ChainId));

        Assert.That(transaction.IsHashCalculated, Is.False);
        result.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.DisposeCount, Is.EqualTo(1));
            Assert.That(transaction.IsHashCalculated, Is.True);
            Assert.That(transaction.Hash, Is.EqualTo(expectedHash));
        }
    }

    [Test]
    public void Direct_block_result_dispose_releases_delayed_transaction_hashes_before_writing()
    {
        byte[] encodedTransaction = [1, 2, 3];
        TrackingMemoryOwner owner = new(encodedTransaction);
        Transaction transaction = Build.A.Transaction.TestObject;
        Hash256 expectedHash = Keccak.Compute(encodedTransaction);
        Block block = Build.A.Block.WithTransactions(transaction).TestObject;
        transaction.SetPreHashMemoryNoLock(owner.Memory, owner);
        TestSpecProvider specProvider = new(Amsterdam.Instance) { ChainId = ChainId };
        BlockForRpcFactory factory = new(Substitute.For<IBlockFinder>(), NullBlockTimestampMsProvider.Instance);
        using DirectBlockResult result = DirectBlockResult.Create(block, fullTransactions: false, specProvider, factory);

        Assert.That(transaction.IsHashCalculated, Is.False);
        result.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.DisposeCount, Is.EqualTo(1));
            Assert.That(transaction.IsHashCalculated, Is.True);
            Assert.That(transaction.Hash, Is.EqualTo(expectedHash));
        }
    }

    [Test]
    public void Direct_block_result_dispose_does_not_touch_transactions_when_hashes_are_precomputed()
    {
        byte[] encodedTransaction = [1, 2, 3];
        TrackingMemoryOwner owner = new(encodedTransaction);
        Transaction transaction = Build.A.Transaction.TestObject;
        Hash256 expectedHash = Keccak.Compute(encodedTransaction);
        Block block = Build.A.Block.WithTransactions(transaction).TestObject;
        transaction.SetPreHashMemoryNoLock(owner.Memory, owner);
        ValueHash256[] hashes = [expectedHash.ValueHash256];
        TestSpecProvider specProvider = new(Amsterdam.Instance) { ChainId = ChainId };
        BlockForRpcFactory factory = new(Substitute.For<IBlockFinder>(), NullBlockTimestampMsProvider.Instance);
        using DirectBlockResult result = DirectBlockResult.Create(block, fullTransactions: false, specProvider, factory, hashes);

        Assert.That(transaction.IsHashCalculated, Is.False);
        result.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.DisposeCount, Is.Zero);
            Assert.That(transaction.IsHashCalculated, Is.False);
        }

        Hash256 actualHash = transaction.Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.DisposeCount, Is.EqualTo(1));
            Assert.That(transaction.IsHashCalculated, Is.True);
            Assert.That(actualHash, Is.EqualTo(expectedHash));
        }
    }

    [TestCaseSource(nameof(Transactions))]
    public void Receipt_matches_its_model(Transaction transaction)
    {
        foreach (TxReceipt receipt in Receipts(transaction))
        {
            foreach (TxGasInfo gasInfo in new TxGasInfo[] { new(7), new(null), new(9, 3, 131072) })
            {
                AssertSameAsModel(new DirectReceiptResult(transaction.Hash!, receipt, 1_700_000_000, gasInfo, 5, null), "no ms timestamp");
                AssertSameAsModel(new DirectReceiptResult(transaction.Hash!, receipt, 1_700_000_000, gasInfo, 0, 1_700_000_000_250), "ms timestamp");
            }
        }
    }

    [TestCase(false, TestName = "Receipt_with_custom_nullable_bool_converter_matches_before_and_after_data_is_read")]
    [TestCase(true, TestName = "Receipt_with_custom_nullable_bool_resolver_matches_before_and_after_data_is_read")]
    public void Receipt_with_custom_nullable_bool_registration_matches_before_and_after_data_is_read(bool resolverOnly)
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        if (resolverOnly)
        {
            options.TypeInfoResolverChain.Insert(0, new NullableContractResolver<bool?>(new CustomNullableBoolConverter()));
        }
        else
        {
            options.Converters.Add(new CustomNullableBoolConverter());
        }

        Transaction transaction = AllTransactions()[0];
        using DirectReceiptResult result = new(transaction.Hash!, Receipts(transaction).First(), 1_700_000_000, new TxGasInfo(7), 5, null);

        string before = Write(result, options);
        _ = result.Data;
        string after = Write(result, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
            Assert.That(before, Is.EqualTo(after));
            Assert.That(after, Does.Contain("\"removed\":\"custom\""));
        }
    }

    [Test]
    public void Direct_path_rejects_resolver_for_custom_nullable_transaction_type()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.TypeInfoResolverChain.Insert(0, new NullableContractResolver<TxType?>(new CustomNullableTxTypeConverter()));

        Assert.That(DirectJson.IsEligibleOptions(options), Is.False);
    }

    [Test]
    public void Frame_receipt_matches_its_model()
    {
        LogEntry[] logs =
        [
            Build.A.LogEntry.WithAddress(TestItem.AddressB).WithData([1, 2]).WithTopics(TestItem.KeccakA).TestObject,
            Build.A.LogEntry.WithAddress(TestItem.AddressC).WithData([3, 4]).WithTopics(TestItem.KeccakB).TestObject,
        ];
        TxReceipt receipt = new()
        {
            TxType = TxType.FrameTx,
            TxHash = TestItem.KeccakC,
            BlockHash = TestItem.KeccakD,
            BlockNumber = 7,
            Index = 1,
            GasUsed = 26_000,
            GasUsedTotal = 42_000,
            EffectiveGasPrice = 13,
            Sender = TestItem.AddressA,
            Recipient = TestItem.AddressB,
            StatusCode = TxFrameReceipt.StatusFailure,
            Logs = logs,
            Bloom = new Bloom(logs),
            Payer = TestItem.AddressD,
            FrameReceipts =
            [
                new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 21_000, 1_000, [logs[0]]),
                new TxFrameReceipt(TxFrameReceipt.StatusFailure, 5_000, 0, [logs[1]]),
            ],
        };

        using DirectReceiptResult result = new(TestItem.KeccakC, receipt, 1_700_000_000, new TxGasInfo(7), 3, null);
        AssertSameAsModel(result, "frame receipt");
    }

    [TestCaseSource(nameof(SpecProviders))]
    public void Block_receipts_match_their_model(ISpecProvider specProvider)
    {
        Transaction[] transactions = AllTransactions();
        Block block = Build.A.Block.WithNumber(9).WithTimestamp(1_700_000_000).WithBaseFeePerGas(11).WithExcessBlobGas(0).WithTransactions(transactions).TestObject;
        IReleaseSpec spec = specProvider.GetSpec(block.Header);

        TxReceipt[] positional = transactions.Select((t, i) => Receipts(t, i, block).First()).ToArray();
        TxReceipt[] shuffled = transactions.Select((t, i) => Receipts(t, transactions.Length - 1 - i, block).First()).ToArray();
        foreach (TxReceipt[] receipts in new[] { positional, shuffled, positional[..2] })
        {
            foreach (bool perReceipt in new[] { false, true })
            {
                AssertSameAsModel(new DirectBlockReceiptsResult(block, receipts, spec, perReceipt, null), $"{receipts.Length} receipts, per receipt {perReceipt}");
                AssertSameAsModel(new DirectBlockReceiptsResult(block, receipts, spec, perReceipt, 1_700_000_000_250), $"{receipts.Length} receipts, per receipt {perReceipt}, ms");
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Block_receipts_reject_null_after_non_positional_receipt(bool logIndexPerReceipt)
    {
        Transaction[] transactions = AllTransactions()[..2];
        Block block = Build.A.Block.WithNumber(9).WithTransactions(transactions).TestObject;
        IReleaseSpec spec = new TestSpecProvider(Amsterdam.Instance) { ChainId = ChainId }.GetSpec(block.Header);
        TxReceipt[] receipts = [Receipts(transactions[0], index: 1, block).First(), null!];

        Assert.That(
            () => new DirectBlockReceiptsResult(block, receipts, spec, logIndexPerReceipt, null),
            Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("A block receipt is missing."));
    }

    [Test]
    public void Model_is_built_when_read_and_written_with_other_options()
    {
        Transaction transaction = AllTransactions()[0];
        DirectTransactionResult result = new(transaction, new TransactionForRpcContext(ChainId));

        ArrayBufferWriter<byte> indented = new();
        JsonRpcResponseWriter.Write(indented, result, EthereumJsonSerializer.JsonOptionsIndented);
        ArrayBufferWriter<byte> expected = new();
        JsonRpcResponseWriter.Write(expected, ResultWrapper<TransactionForRpc?>.Success(result.Data), EthereumJsonSerializer.JsonOptionsIndented);

        TransactionForRpc? first = result.Data;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first!.Hash, Is.EqualTo(transaction.Hash));
            Assert.That(result.Data, Is.SameAs(first));
            Assert.That(Encoding.UTF8.GetString(indented.WrittenSpan), Is.EqualTo(Encoding.UTF8.GetString(expected.WrittenSpan)));
        }
    }

    private static void AssertSameAsModel<T>(DirectResultWrapper<T> direct, string description) where T : class?
    {
        // Written before the model is first read, so the direct path is what produces it.
        string actual = Write(direct);
        string expected = Write(ResultWrapper<T>.Success(direct.Data));
        Assert.That(actual, Is.EqualTo(expected), description);
    }

    private static void AddDirectResultShape(
        IDictionary<Type, HashSet<string>> emitted,
        Type modelType,
        JsonRpcResponse response,
        Action<JsonElement>? addNestedShapes = null)
    {
        // Keep this write before any Data access: eligibility plus the fresh wrapper is the direct path under test.
        using JsonDocument document = JsonDocument.Parse(Write(response));
        JsonElement result = document.RootElement.GetProperty("result");
        AddProperties(emitted, modelType, result);
        addNestedShapes?.Invoke(result);
    }

    private static void AddBlockNestedShapes(IDictionary<Type, HashSet<string>> emitted, JsonElement block)
        => AddObjectArrayShapes(emitted, block, "withdrawals", typeof(Withdrawal));

    private static void AddTransactionNestedShapes(IDictionary<Type, HashSet<string>> emitted, JsonElement transaction)
    {
        AddObjectArrayShapes(emitted, transaction, "accessList", AccessListItemModelType);
        AddObjectArrayShapes(emitted, transaction, "authorizationList", typeof(AuthorizationListForRpc.RpcAuthTuple));
    }

    private static void AddReceiptNestedShapes(IDictionary<Type, HashSet<string>> emitted, JsonElement receipt)
        => AddObjectArrayShapes(emitted, receipt, "logs", typeof(LogEntryForRpc));

    private static void AddObjectArrayShapes(IDictionary<Type, HashSet<string>> emitted, JsonElement parent, string propertyName, Type modelType)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement values) || values.ValueKind != JsonValueKind.Array) return;

        foreach (JsonElement value in values.EnumerateArray())
        {
            if (value.ValueKind == JsonValueKind.Object) AddProperties(emitted, modelType, value);
        }
    }

    private static void AddProperties(IDictionary<Type, HashSet<string>> emitted, Type modelType, JsonElement value)
    {
        Assert.That(value.ValueKind, Is.EqualTo(JsonValueKind.Object), modelType.Name);
        if (!emitted.TryGetValue(modelType, out HashSet<string>? properties))
        {
            properties = [];
            emitted.Add(modelType, properties);
        }

        foreach (JsonProperty property in value.EnumerateObject()) properties.Add(property.Name);
    }

    private static HashSet<string> SerializablePropertyNames(Type modelType, JsonSerializerOptions metadataOptions)
    {
        JsonTypeInfo typeInfo = metadataOptions.GetTypeInfo(modelType);
        Assert.That(typeInfo.Kind, Is.EqualTo(JsonTypeInfoKind.Object), modelType.Name);
        DirectWriterModelOnlyProperties.TryGetValue(modelType, out IReadOnlySet<string>? modelOnly);

        HashSet<string> names = [];
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (property.Get is null || IsAlwaysIgnored(property) || modelOnly?.Contains(property.Name) == true) continue;
            names.Add(property.Name);
        }

        return names;
    }

    private static bool IsAlwaysIgnored(JsonPropertyInfo property) =>
        property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true)
            .OfType<JsonIgnoreAttribute>()
            .Any(static attribute => attribute.Condition == JsonIgnoreCondition.Always) == true;

    private static IBlockFinder BlockFinderWithKnownTotalDifficulty(Block block)
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.GetTotalDifficulty(Arg.Is<BlockHeader>(header => ReferenceEquals(header, block.Header))).Returns((UInt256?)17);
        return blockFinder;
    }

    private static Type TransactionModelType(TxType type) => type switch
    {
        TxType.Legacy => typeof(LegacyTransactionForRpc),
        TxType.AccessList => typeof(AccessListTransactionForRpc),
        TxType.EIP1559 => typeof(EIP1559TransactionForRpc),
        TxType.Blob => typeof(BlobTransactionForRpc),
        TxType.SetCode => typeof(SetCodeTransactionForRpc),
        _ => throw new AssertionException($"No direct transaction model for {type}.")
    };

    private static string Write(JsonRpcResponse response)
        => Write(response, EthereumJsonSerializer.JsonOptions);

    private static string Write(JsonRpcResponse response, JsonSerializerOptions options)
    {
        ArrayBufferWriter<byte> buffer = new();
        JsonRpcResponseWriter.Write(buffer, response, options);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static Transaction[] AllTransactions()
    {
        AccessList accessList = new AccessList.Builder()
            .AddAddress(TestItem.AddressC).AddStorage(UInt256.One).AddStorage(UInt256.MaxValue)
            .AddAddress(TestItem.AddressD)
            .Build();
        AuthorizationTuple authorization = new EthereumEcdsa(ChainId).Sign(TestItem.PrivateKeyB, ChainId, TestItem.AddressE, 3);

        return
        [
            .. BlockForRpcWireFormatTests.AllTypes(),
            Build.A.Transaction.WithType(TxType.Legacy).WithNonce(11).WithGasPrice(7).WithTo(TestItem.AddressB).SignedAndResolved(TestItem.PrivateKeyC, isEip155Enabled: false).TestObject,
            Build.A.Transaction.WithType(TxType.Legacy).WithNonce(12).WithChainId(ChainId).WithTo(TestItem.AddressB).WithSenderAddress(null).TestObject,
            Build.A.Transaction.WithType(TxType.Legacy).WithNonce(13).WithChainId(null).WithTo(TestItem.AddressB).WithSenderAddress(TestItem.AddressA).TestObject,
            Build.A.Transaction.WithType(TxType.AccessList).WithNonce(14).WithChainId(null).WithGasPrice(3).WithAccessList(accessList).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.AccessList).WithNonce(15).WithChainId(ChainId).WithAccessList(null).TestObject,
            Build.A.Transaction.WithType(TxType.EIP1559).WithNonce(16).WithChainId(ChainId).WithTo(null).WithCode([0x60, 0x01]).WithMaxFeePerGas(5).WithMaxPriorityFeePerGas(5).WithAccessList(accessList).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.EIP1559).WithNonce(17).WithChainId(ChainId).WithMaxFeePerGas(UInt256.MaxValue).WithMaxPriorityFeePerGas(1).WithValue(UInt256.MaxValue).WithData(new byte[300]).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.Blob).WithNonce(19).WithChainId(ChainId).WithShardBlobTxTypeAndFields(3, isMempoolTx: false).WithMaxFeePerBlobGas(1_000_000).WithAccessList(accessList).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.SetCode).WithNonce(20).WithChainId(ChainId).WithAuthorizationCode([authorization, authorization]).WithMaxFeePerGas(30).SignedAndResolved().TestObject,
            Build.A.Transaction.WithType(TxType.SetCode).WithNonce(21).WithChainId(ChainId).WithAuthorizationCode([]).WithMaxFeePerGas(30).SignedAndResolved().TestObject,
        ];
    }

    private static IEnumerable<Block> Blocks()
    {
        Transaction[] transactions = AllTransactions();
        yield return Build.A.Block.WithNumber(25_000_000).WithTimestamp(1_700_000_000).WithBaseFeePerGas(7).WithTransactions(transactions)
            .WithWithdrawals(Build.A.Withdrawal.WithIndex(1).WithValidatorIndex(2).WithRecipient(TestItem.AddressB).WithAmount(3).TestObject, Build.A.Withdrawal.TestObject)
            .WithBlobGasUsed(131072).WithExcessBlobGas(0).WithParentBeaconBlockRoot(TestItem.KeccakE).WithRequestsHash(TestItem.KeccakF)
            .WithBlockAccessListHash(TestItem.KeccakA).WithSlotNumber(7).TestObject;
        yield return Build.A.Block.WithNumber(1).WithDifficulty(17).WithNonce(ulong.MaxValue).WithExtraData([1, 2, 3])
            .WithUncles(Build.A.BlockHeader.TestObject, Build.A.BlockHeader.WithNumber(3).TestObject).WithTransactions(transactions[..3]).TestObject;
        yield return Build.A.Block.WithNumber(2).WithTransactions([]).WithWithdrawals([]).TestObject;
        yield return Build.A.Block.WithNumber(3).WithTransactions(transactions[5..]).WithBeneficiary(null!).WithMixHash(null!).TestObject;
    }

    private static IEnumerable<TxReceipt> Receipts(Transaction transaction, int index = 0, Block? block = null)
    {
        LogEntry[] logs =
        [
            Build.A.LogEntry.WithAddress(TestItem.AddressA).WithData([1, 2]).WithTopics(TestItem.KeccakA, TestItem.KeccakB).TestObject,
            Build.A.LogEntry.WithAddress(TestItem.AddressB).WithData([]).WithTopics().TestObject,
        ];

        TxReceipt Create(bool withState, LogEntry[]? receiptLogs, Address? contract) => new()
        {
            TxType = transaction.Type,
            Index = index,
            TxHash = transaction.Hash,
            BlockHash = block?.Hash ?? TestItem.KeccakC,
            BlockNumber = block?.Number ?? 7,
            GasUsed = 21_000,
            GasUsedTotal = 42_000,
            EffectiveGasPrice = 13,
            Sender = transaction.SenderAddress,
            Recipient = transaction.To,
            ContractAddress = contract,
            StatusCode = 1,
            PostTransactionState = withState ? TestItem.KeccakD : null,
            Logs = receiptLogs,
            Bloom = receiptLogs is null ? Bloom.Empty : new Bloom(receiptLogs),
        };

        yield return Create(withState: false, logs, contract: null);
        yield return Create(withState: true, [], TestItem.AddressF);
        yield return Create(withState: false, null, null);
    }
}
