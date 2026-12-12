// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.Int256;
using Nethermind.JsonRpc.Data;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using static Nethermind.Core.Test.Builders.FrameTxTestFrames;

namespace Nethermind.JsonRpc.Test.Modules.RpcTransaction;

/// <summary>
/// The generated writers replace the metadata path for RPC responses, so any byte they write differently changes the wire
/// format; reads must still go through the metadata path unchanged.
/// </summary>
public class GeneratedJsonWriterTests
{
    private static readonly JsonSerializerOptions[] AllOptions =
    [
        EthereumJsonSerializer.JsonOptions,
        EthereumJsonSerializer.JsonOptionsIndented,
        EthereumJsonSerializer.JsonRpcRequestOptions,
    ];

    private static IEnumerable<TestCaseData> Values()
    {
        foreach ((string name, Transaction tx) in Transactions())
        {
            yield return new TestCaseData(TransactionForRpc.FromTransaction(tx, new TransactionForRpcContext(BlockchainIds.Mainnet))).SetArgDisplayNames($"{name}, pending");
            yield return new TestCaseData(TransactionForRpc.FromTransaction(tx, new TransactionForRpcContext(BlockchainIds.Mainnet, TestItem.KeccakB, 25_000_000, 7, 1_700_000_000, 10 * Unit.GWei, Eip8141Prototype.Instance)))
                .SetArgDisplayNames($"{name}, mined");
        }

        (string firstName, Transaction first) = Transactions().First();
        yield return new TestCaseData(TransactionForRpc.FromTransaction(first, new TransactionForRpcContext(BlockchainIds.Mainnet, TestItem.KeccakB, 25_000_000, 7, 1_700_000_000, 10 * Unit.GWei,
                Eip8141Prototype.Instance, extraFields: ExtraFields.Contents)))
            .SetArgDisplayNames($"{firstName}, mined, extra fields");

        yield return new TestCaseData(new LegacyTransactionForRpc()).SetArgDisplayNames("legacy, all null");
        yield return new TestCaseData(new AccessListTransactionForRpc()).SetArgDisplayNames("access list, all null");
        yield return new TestCaseData(new EIP1559TransactionForRpc()).SetArgDisplayNames("1559, all null");
        yield return new TestCaseData(new BlobTransactionForRpc()).SetArgDisplayNames("blob, all null");
        yield return new TestCaseData(new SetCodeTransactionForRpc()).SetArgDisplayNames("set code, all null");
        yield return new TestCaseData(new FrameTransactionForRpc()).SetArgDisplayNames("frame, all null");
        yield return new TestCaseData(new BlobTransactionForRpc { Blobs = [[1, 2]], Commitments = [], Proofs = [[3]], BlobVersionedHashes = [] })
            .SetArgDisplayNames("blob, network wrapper");
        yield return new TestCaseData(new EIP1559TransactionForRpc { AccessList = AccessListForRpc.FromAccessList(AccessList.Empty), Input = [] })
            .SetArgDisplayNames("1559, empty collections");

        yield return new TestCaseData(new BlockForRpc()).SetArgDisplayNames("block, all default");
        foreach ((string name, Block block) in Blocks())
        {
            yield return new TestCaseData(new BlockForRpc(block, includeFullTransactionData: true, MainnetSpecProvider.Instance)).SetArgDisplayNames($"{name}, full");
            yield return new TestCaseData(new BlockForRpc(block, includeFullTransactionData: false, MainnetSpecProvider.Instance)).SetArgDisplayNames($"{name}, hashes");
        }

        (string blockName, Block firstBlock) = Blocks().First();
        yield return new TestCaseData(new BlockForRpc(firstBlock, includeFullTransactionData: true, MainnetSpecProvider.Instance, fields: ExtraFields))
            .SetArgDisplayNames($"{blockName}, full, extra fields");

        yield return new TestCaseData(new FilterLog(3, 25_000_000, 1_700_000_000, TestItem.KeccakA, 2, TestItem.KeccakB, TestItem.AddressA, [1, 2, 3], [TestItem.KeccakC, TestItem.KeccakD], removed: true))
            .SetArgDisplayNames("log, removed");
        yield return new TestCaseData(new FilterLog(0, 0, 0, null!, 0, null!, null!, null!, null!)).SetArgDisplayNames("log, nulls");
        yield return new TestCaseData(new FilterLog(0, 1, 2, TestItem.KeccakA, 0, TestItem.KeccakB, TestItem.AddressA, [], [])).SetArgDisplayNames("log, empty");
        yield return new TestCaseData(new FilterLog(0, 1, 2, TestItem.KeccakA, 0, TestItem.KeccakB, TestItem.AddressA, [], [], extraFields: ExtraFields.Contents))
            .SetArgDisplayNames("log, extra fields");

        yield return new TestCaseData(new ReceiptForRpc()).SetArgDisplayNames("receipt, all default");
        foreach ((string name, ReceiptForRpc receipt) in Receipts())
        {
            yield return new TestCaseData(receipt).SetArgDisplayNames(name);
        }

        yield return new TestCaseData(new LogEntryForRpc()).SetArgDisplayNames("receipt log, all default");
        yield return new TestCaseData(new LogEntryForRpc { Removed = false, LogIndex = 4, TransactionIndex = 2, TransactionHash = TestItem.KeccakA, BlockHash = TestItem.KeccakB, BlockNumber = 25_000_000, BlockTimestamp = 1_700_000_000, Address = TestItem.AddressA, Data = [1, 2], Topics = [TestItem.KeccakC] })
            .SetArgDisplayNames("receipt log");
        yield return new TestCaseData(new LogEntryForRpc { LogIndex = 4, BlockNumber = 25_000_000, Address = TestItem.AddressA, Data = [1, 2], Topics = [], ExtraFields = ExtraFields.Contents })
            .SetArgDisplayNames("receipt log, extra fields");
    }

    private static readonly RpcBlockFields ExtraFields = MillisecondRpcFields.Of(1_700_000_000_600);

    [TestCaseSource(nameof(Values))]
    public void Generated_writer_writes_the_metadata_path_bytes(object value)
    {
        foreach (JsonSerializerOptions options in AllOptions)
        {
            JsonSerializerOptions metadataOptions = GeneratedJsonWriters.CreateMetadataOptions(options);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(UsesGeneratedWriter(value.GetType(), options), Is.True, "the generated writer deferred to the metadata path");
                if (value is TransactionForRpc)
                {
                    // Serializing as the runtime type reaches the metadata path; as TransactionForRpc it dispatches to the writer.
                    byte[] expected = Serialize(value, value.GetType(), options);
                    Assert.That(Serialize(value, typeof(TransactionForRpc), options), Is.EqualTo(expected));
                    Assert.That(WriteDirectly(GetWriter(value.GetType(), options), value, options), Is.EqualTo(expected));
                }
                else
                {
                    Assert.That(Serialize(value, value.GetType(), options), Is.EqualTo(Serialize(value, value.GetType(), metadataOptions)));
                }
            }
        }
    }

    [TestCaseSource(nameof(Values))]
    public void Reads_match_the_metadata_path(object value)
    {
        Type declared = value is TransactionForRpc ? typeof(TransactionForRpc) : value.GetType();
        foreach (JsonSerializerOptions options in AllOptions)
        {
            JsonSerializerOptions metadataOptions = GeneratedJsonWriters.CreateMetadataOptions(options);
            byte[] json = Serialize(value, declared, metadataOptions);

            Assert.That(ReadOutcome(json, declared, options, metadataOptions), Is.EqualTo(ReadOutcome(json, declared, metadataOptions, metadataOptions)));
        }
    }

    // A type the metadata path cannot read (FilterLog has no usable constructor) must fail the same way.
    private static string ReadOutcome(byte[] json, Type type, JsonSerializerOptions readOptions, JsonSerializerOptions metadataOptions)
    {
        try
        {
            object? read = TypeInfoJsonSerializer.Deserialize(json, type, readOptions);
            return Convert.ToHexString(Serialize(read, type, metadataOptions));
        }
        catch (Exception e)
        {
            return $"{e.GetType()}: {e.Message}";
        }
    }

    [Test]
    public void Malformed_requests_fail_as_through_the_metadata_path(
        [Values("""{"type":"0x2","nonce":"zz"}""", """{"type":"0x2","gas":[]}""", """{"type":"0x4","authorizationList":{}}""")] string json)
    {
        JsonSerializerOptions options = EthereumJsonSerializer.JsonRpcRequestOptions;
        Exception? expected = Catch(() => TypeInfoJsonSerializer.Deserialize<TransactionForRpc>(json, GeneratedJsonWriters.CreateMetadataOptions(options)));
        Exception? actual = Catch(() => TypeInfoJsonSerializer.Deserialize<TransactionForRpc>(json, options));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected, Is.Not.Null);
            Assert.That(actual?.GetType(), Is.EqualTo(expected?.GetType()));
            Assert.That(actual?.Message, Is.EqualTo(expected?.Message));
        }
    }

    [Test]
    public void Options_the_writers_cannot_honour_use_the_metadata_path()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.WriteAsString };
        EIP1559TransactionForRpc value = (EIP1559TransactionForRpc)TransactionForRpc.FromTransaction(Transactions().First(static t => t.Name == "1559").Tx, new TransactionForRpcContext(BlockchainIds.Mainnet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(UsesGeneratedWriter(typeof(EIP1559TransactionForRpc), options), Is.False);
            Assert.That(Serialize(value, typeof(TransactionForRpc), options), Is.EqualTo(Serialize(value, value.GetType(), options)));
        }
    }

    [Test]
    public void Preserved_references_keep_the_whole_operation_on_the_metadata_path()
    {
        // A writer cannot join the enclosing operation's reference resolver, so a repeated block must still become a $ref.
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions) { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.Preserve };
        BlockForRpc block = new(Blocks().First().Block, includeFullTransactionData: true, MainnetSpecProvider.Instance);
        object[] value = [block, block];

        byte[] json = Serialize(value, typeof(object[]), options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.GetTypeInfo(typeof(BlockForRpc)).Converter, Is.Not.InstanceOf<IGeneratedJsonWriter>());
            Assert.That(json, Is.EqualTo(Serialize(value, typeof(object[]), GeneratedJsonWriters.CreateMetadataOptions(options))));
            Assert.That(System.Text.Encoding.UTF8.GetString(json), Does.Contain("{\"$ref\":\""));
        }
    }

    [Test]
    public void Contracts_customized_by_a_resolver_modifier_use_the_metadata_path()
    {
        DefaultJsonTypeInfoResolver modified = new();
        modified.Modifiers.Add(static info =>
        {
            if (info.Type != typeof(FilterLog)) return;
            foreach (JsonPropertyInfo property in info.Properties)
            {
                if (property.Name == "removed") property.ShouldSerialize = static (_, _) => false;
            }
        });

        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.TypeInfoResolverChain.Insert(0, modified);
        FilterLog value = new(3, 25_000_000, 1_700_000_000, TestItem.KeccakA, 2, TestItem.KeccakB, TestItem.AddressA, [1], [TestItem.KeccakC], removed: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(UsesGeneratedWriter(typeof(FilterLog), options), Is.False);
            Assert.That(System.Text.Encoding.UTF8.GetString(Serialize(value, typeof(FilterLog), options)), Does.Not.Contain("removed"));
        }
    }

    [Test]
    public void Wrapped_resolvers_fall_back_to_metadata([Values] bool log, [Values] bool modify, [Values(1, 2)] int wrappers)
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        JsonSerializerOptions control = GeneratedJsonWriters.CreateMetadataOptions(options);
        for (int i = 0; i < wrappers; i++)
        {
            options.TypeInfoResolver = options.TypeInfoResolver!.WithAddedModifier(Modify);
            control.TypeInfoResolver = control.TypeInfoResolver!.WithAddedModifier(Modify);
        }

        object value = log
            ? new FilterLog(3, 25_000_000, 1_700_000_000, TestItem.KeccakA, 2, TestItem.KeccakB, TestItem.AddressA, [1], [TestItem.KeccakC], removed: true)
            : new BlockForRpc(Blocks().First().Block, includeFullTransactionData: true, MainnetSpecProvider.Instance);
        Type type = value.GetType();
        JsonSerializerOptions fallback = GeneratedJsonWriters.CreateMetadataOptions(options);
        Assert.That(fallback.GetTypeInfo(type).Converter, Is.Not.InstanceOf<IGeneratedJsonWriter>());

        byte[] expected = Serialize(value, type, control);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Serialize(value, type, options), Is.EqualTo(expected));
            Assert.That(Serialize(null, type, options), Is.EqualTo(Serialize(null, type, control)));
            Assert.That(ReadOutcome(expected, type, options, control), Is.EqualTo(ReadOutcome(expected, type, control, control)));
        }

        void Modify(JsonTypeInfo info)
        {
            if (modify && info.Kind == JsonTypeInfoKind.Object && info.Properties.Count > 0)
                info.Properties[0].ShouldSerialize = static (_, _) => false;
        }
    }

    [Test]
    public void Converter_for_a_wider_type_uses_the_metadata_path()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Insert(0, new WithdrawalsAsObjectConverter());
        BlockForRpc value = new() { Withdrawals = [] };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(UsesGeneratedWriter(typeof(BlockForRpc), options), Is.False);
            Assert.That(System.Text.Encoding.UTF8.GetString(Serialize(value, typeof(BlockForRpc), options)), Does.Contain("\"withdrawals\":\"converted\""));
        }
    }

    [Test]
    public void Null_reaches_a_converter_registered_after_the_generated_writer()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions);
        options.Converters.Add(new NullHandlingBlockConverter());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(System.Text.Encoding.UTF8.GetString(Serialize(null, typeof(BlockForRpc), options)), Is.EqualTo("\"custom-null\""));
            Assert.That(TypeInfoJsonSerializer.Deserialize<BlockForRpc>("null", options), Is.Not.Null);
        }
    }

    private sealed class NullHandlingBlockConverter : System.Text.Json.Serialization.JsonConverter<BlockForRpc>
    {
        public override bool HandleNull => true;

        public override BlockForRpc Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new();

        public override void Write(Utf8JsonWriter writer, BlockForRpc value, JsonSerializerOptions options) => writer.WriteStringValue("custom-null");
    }

    [Test]
    public void Block_transactions_keep_the_serializer_depth_limit()
    {
        // Only the transactions array nests to depth 2, so the limit can only be hit inside it.
        Block source = Build.A.Block.WithNumber(3).WithTransactions(Transactions().First().Tx).TestObject;
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions) { MaxDepth = 2 };

        using (Assert.EnterMultipleScope())
        {
            foreach (bool full in new[] { false, true })
            {
                BlockForRpc block = new(source, full, MainnetSpecProvider.Instance);
                Assert.That(() => Serialize(block, typeof(BlockForRpc), options), Throws.InstanceOf<JsonException>(), full ? "full" : "hashes");
            }

            Assert.That(() => Serialize(new BlockForRpc { Transactions = new Hash256[] { null! } }, typeof(BlockForRpc), options), Throws.InstanceOf<JsonException>(), "null element");
            Assert.That(() => Serialize(new BlockForRpc { Transactions = Array.Empty<Hash256>() }, typeof(BlockForRpc), new JsonSerializerOptions(EthereumJsonSerializer.JsonOptions) { MaxDepth = 2 }),
                Throws.Nothing, "nothing nested");
        }
    }

    // STJ adapts a converter for a wider type by casting; a generated writer cannot call it as JsonConverter<Withdrawal[]>.
    private sealed class WithdrawalsAsObjectConverter : System.Text.Json.Serialization.JsonConverter<object>
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert == typeof(Withdrawal[]);

        public override object Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options) => writer.WriteStringValue("converted");
    }

    [Test]
    public void Each_options_instance_builds_writer_state_once_however_they_alternate()
    {
        JsonSerializerOptions[] all =
        [
            EthereumJsonSerializer.JsonOptions,
            EthereumJsonSerializer.JsonOptionsIndented,
            FreshSerializerOptions(),
            GeneratedJsonWriters.CreateMetadataOptions(EthereumJsonSerializer.JsonOptions),
        ];
        // STJ keeps metadata, converters included, only for read-only options.
        foreach (JsonSerializerOptions options in all) options.MakeReadOnly();
        BlockForRpc block = new(Blocks().First().Block, includeFullTransactionData: true, MainnetSpecProvider.Instance);
        Dictionary<JsonSerializerOptions, (System.Text.Json.Serialization.JsonConverter Block, System.Text.Json.Serialization.JsonConverter Transactions, object? State, byte[] Json)> first = [with(ReferenceEqualityComparer.Instance)];

        for (int round = 0; round < 3; round++)
        {
            foreach (JsonSerializerOptions options in all)
            {
                // STJ keeps one converter per options; a writer it created keeps the state it built for those options.
                System.Text.Json.Serialization.JsonConverter blockConverter = options.GetTypeInfo(typeof(BlockForRpc)).Converter;
                (System.Text.Json.Serialization.JsonConverter, System.Text.Json.Serialization.JsonConverter, object?, byte[]) seen = (blockConverter, options.GetTypeInfo(typeof(TransactionForRpc)).Converter,
                    (blockConverter as IGeneratedJsonWriter)?.GetState(options), Serialize(block, typeof(BlockForRpc), options));
                if (first.TryAdd(options, seen)) continue;

                (System.Text.Json.Serialization.JsonConverter Block, System.Text.Json.Serialization.JsonConverter Transactions, object? State, byte[] Json) expected = first[options];
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(seen.Item1, Is.SameAs(expected.Block));
                    Assert.That(seen.Item2, Is.SameAs(expected.Transactions));
                    Assert.That(seen.Item3, Is.SameAs(expected.State), "the state was built again");
                    Assert.That(seen.Item4, Is.EqualTo(expected.Json));
                }
            }
        }

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < all.Length; i++)
            {
                (System.Text.Json.Serialization.JsonConverter Block, System.Text.Json.Serialization.JsonConverter Transactions, object? State, byte[] Json) entry = first[all[i]];
                bool generated = i != all.Length - 1;
                Assert.That(entry.Block is IGeneratedJsonWriter, Is.EqualTo(generated), "only the metadata copy lacks the block writer");
                Assert.That(entry.State is not null, Is.EqualTo(generated));
                Assert.That(entry.Json, Is.EqualTo(Serialize(block, typeof(BlockForRpc), GeneratedJsonWriters.CreateMetadataOptions(all[i]))));
                for (int j = 0; j < i; j++)
                {
                    Assert.That(entry.Transactions, Is.Not.SameAs(first[all[j]].Transactions), "options share a dispatching converter");
                    if (generated) Assert.That(entry.Block, Is.Not.SameAs(first[all[j]].Block), "options share a block writer");
                }
            }
        }
    }

    [Test]
    public void Dispatch_keeps_one_writer_per_type()
    {
        GeneratedJsonDispatch dispatch = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dispatch.TryGetWriter(typeof(EIP1559TransactionForRpc), out IGeneratedJsonWriter? writer), Is.True);
            Assert.That(dispatch.TryGetWriter(typeof(EIP1559TransactionForRpc), out IGeneratedJsonWriter? again), Is.True);
            Assert.That(again, Is.SameAs(writer));
            Assert.That(new GeneratedJsonDispatch().TryGetWriter(typeof(EIP1559TransactionForRpc), out IGeneratedJsonWriter? other), Is.True);
            Assert.That(other, Is.Not.SameAs(writer), "each dispatching converter needs writers of its own");
            Assert.That(dispatch.TryGetWriter(typeof(BlockForRpc), out _), Is.False);
        }
    }

    // Writer state carries the property names and converters of the options it was built for, so reusing it for other
    // options would write their names and values wrongly.
    [Test]
    public void A_writer_used_with_options_it_is_not_bound_to_builds_their_state_without_keeping_it()
    {
        JsonSerializerOptions bound = EthereumJsonSerializer.JsonOptions;
        JsonSerializerOptions other = new(bound) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        other.MakeReadOnly();
        JsonSerializerOptions mutable = new(bound) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        BlockForRpc block = new(Blocks().First().Block, includeFullTransactionData: true, MainnetSpecProvider.Instance);
        TransactionForRpc transaction = block.Transactions!.Full![0];

        // The block writer STJ created for the bound options, and dispatch writers that bind to the first read-only options they serve.
        IGeneratedJsonWriter owned = (IGeneratedJsonWriter)bound.GetTypeInfo(typeof(BlockForRpc)).Converter;
        IGeneratedJsonWriter firstMutable = CreateDispatchWriter(transaction.GetType());
        firstMutable.GetState(mutable);
        IGeneratedJsonWriter firstBound = CreateDispatchWriter(transaction.GetType());
        firstBound.GetState(bound);

        foreach ((IGeneratedJsonWriter writer, object value) in new (IGeneratedJsonWriter, object)[] { (owned, block), (firstMutable, transaction), (firstBound, transaction) })
        {
            using (Assert.EnterMultipleScope())
            {
                object? state = writer.GetState(bound);
                Assert.That(writer.GetState(bound), Is.SameAs(state), "the bound state was not kept");
                object? fromOther = writer.GetState(other);
                Assert.That(writer.GetState(other), Is.Not.Null.And.Not.SameAs(fromOther), "state for other options was kept");
                Assert.That(WriteDirectly(writer, value, other), Is.EqualTo(Serialize(value, value.GetType(), GeneratedJsonWriters.CreateMetadataOptions(other))));
                Assert.That(WriteDirectly(writer, value, bound), Is.EqualTo(Serialize(value, value.GetType(), GeneratedJsonWriters.CreateMetadataOptions(bound))));
                Assert.That(writer.GetState(bound), Is.SameAs(state), "other options replaced the bound state");
            }
        }
    }

    private static IGeneratedJsonWriter CreateDispatchWriter(Type type) =>
        GeneratedJsonWriters.TryCreateDispatchWriter(type, out IGeneratedJsonWriter? writer) ? writer : throw new AssertionException($"no dispatch writer for {type.Name}");

    private static JsonSerializerOptions FreshSerializerOptions()
    {
        OptionsProbe probe = new();
        new EthereumJsonSerializer([probe]).Serialize(new Probe());
        return probe.Options ?? throw new AssertionException("the serializer did not reach the probe");
    }

    private sealed class Probe;

    private sealed class OptionsProbe : System.Text.Json.Serialization.JsonConverter<Probe>
    {
        public JsonSerializerOptions? Options { get; private set; }

        public override Probe Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Probe value, JsonSerializerOptions options)
        {
            Options = options;
            writer.WriteNullValue();
        }
    }

    [Test]
    public void Naming_policy_is_applied_at_run_time()
    {
        JsonSerializerOptions options = new(EthereumJsonSerializer.JsonOptions) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        BlockForRpc value = new(Blocks().First().Block, includeFullTransactionData: true, MainnetSpecProvider.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(UsesGeneratedWriter(typeof(BlockForRpc), options), Is.True);
            Assert.That(Serialize(value, value.GetType(), options), Is.EqualTo(Serialize(value, value.GetType(), GeneratedJsonWriters.CreateMetadataOptions(options))));
        }
    }

    private static IEnumerable<(string Name, Transaction Tx)> Transactions()
    {
        AccessList accessList = new AccessList.Builder().AddAddress(TestItem.AddressC).AddStorage(UInt256.One).AddStorage(2).Build();

        yield return ("legacy", Build.A.Transaction.WithType(TxType.Legacy).WithNonce(1).WithGasPrice(7).WithTo(TestItem.AddressB).WithValue(5).SignedAndResolved().TestObject);
        yield return ("legacy, pre-155", Build.A.Transaction.WithType(TxType.Legacy).WithChainId(null).WithData([1, 2]).SignedAndResolved(TestItem.PrivateKeyA, isEip155Enabled: false).TestObject);
        yield return ("legacy, create", Build.A.Transaction.WithType(TxType.Legacy).WithTo(null).WithCode([0x60, 0x00]).SignedAndResolved().TestObject);
        yield return ("access list", Build.A.Transaction.WithType(TxType.AccessList).WithChainId(BlockchainIds.Mainnet).WithAccessList(accessList).SignedAndResolved().TestObject);
        yield return ("1559", Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(BlockchainIds.Mainnet).WithMaxFeePerGas(30).WithMaxPriorityFeePerGas(2).WithData([9]).SignedAndResolved().TestObject);
        yield return ("blob", Build.A.Transaction.WithType(TxType.Blob).WithChainId(BlockchainIds.Mainnet).WithShardBlobTxTypeAndFields(2).WithMaxFeePerGas(30).SignedAndResolved().TestObject);
        yield return ("set code", Build.A.Transaction.WithType(TxType.SetCode).WithChainId(BlockchainIds.Mainnet).WithAuthorizationCodeIfAuthorizationListTx().WithMaxFeePerGas(30).SignedAndResolved().TestObject);
        yield return ("frame", FrameTx(SelfVerify(PrefixFrameGas), OnlyVerify()));
    }

    private static IEnumerable<(string Name, ReceiptForRpc Receipt)> Receipts()
    {
        LogEntry[] logs = [new(TestItem.AddressA, [1, 2, 3], [TestItem.KeccakC, TestItem.KeccakD]), new(TestItem.AddressB, [], [])];
        TxGasInfo gasInfo = new(10 * Unit.GWei);
        foreach ((string name, Transaction tx) in Transactions())
        {
            TxReceipt receipt = Receipt(tx.Type, logs);
            receipt.Recipient = tx.To;
            receipt.ContractAddress = tx.To is null ? TestItem.AddressC : null;
            if (tx.Type == TxType.FrameTx)
            {
                receipt.Payer = TestItem.AddressD;
                receipt.FrameReceipts = [new(TxFrameReceipt.StatusSuccess, 7, 3, [logs[0]]), new(TxFrameReceipt.StatusSkipped, 0, 0, []), new(TxFrameReceipt.StatusFailure, 5, 0, [logs[1]])];
            }

            TxGasInfo txGasInfo = tx.Type == TxType.Blob ? new(10 * Unit.GWei, 3, 131072) : gasInfo;
            yield return ($"receipt, {name}", new ReceiptForRpc(TestItem.KeccakA, receipt, 1_700_000_000, txGasInfo, logIndexStart: 5));
        }

        TxReceipt failed = Receipt(TxType.EIP1559, []);
        failed.StatusCode = 0;
        yield return ("receipt, failed, no logs", new ReceiptForRpc(TestItem.KeccakA, failed, 1_700_000_000, gasInfo));

        TxReceipt preByzantium = Receipt(TxType.Legacy, logs);
        preByzantium.PostTransactionState = TestItem.KeccakE;
        yield return ("receipt, pre-Byzantium root", new ReceiptForRpc(TestItem.KeccakA, preByzantium, 1, default));

        TxReceipt noLogs = Receipt(TxType.Legacy, null!);
        noLogs.BlockHash = null;
        yield return ("receipt, null logs and block hash", new ReceiptForRpc(TestItem.KeccakA, noLogs, 0, default));

        ReceiptForRpc materialized = new(TestItem.KeccakA, Receipt(TxType.EIP1559, logs), 1_700_000_000, gasInfo) { BlockGasUsed = 10, ExecutionGasUsed = 11 };
        materialized.Logs = [.. materialized.Logs!];
        yield return ("receipt, materialized logs and gas breakdown", materialized);

        yield return ("receipt, null logs list", new ReceiptForRpc(TestItem.KeccakA, Receipt(TxType.EIP1559, logs), 1_700_000_000, gasInfo) { Logs = null });

        static TxReceipt Receipt(TxType type, LogEntry[] logs) => new()
        {
            TxType = type,
            StatusCode = 1,
            TxHash = TestItem.KeccakA,
            BlockHash = TestItem.KeccakB,
            BlockNumber = 25_000_000,
            Index = 3,
            GasUsed = 21_000,
            GasUsedTotal = 63_000,
            Sender = TestItem.AddressA,
            Recipient = TestItem.AddressB,
            Logs = logs,
            Bloom = logs is null ? null : new Bloom(logs),
        };
    }

    private static IEnumerable<(string Name, Block Block)> Blocks()
    {
        Transaction[] transactions = [.. Transactions().Where(static t => t.Tx.Type != TxType.FrameTx).Select(static t => t.Tx)];
        yield return ("block, cancun", Build.A.Block.WithNumber(25_000_000).WithBaseFeePerGas(7).WithTransactions(transactions)
            .WithWithdrawals(Build.A.Withdrawal.WithIndex(1).WithValidatorIndex(2).WithRecipient(TestItem.AddressB).WithAmount(3).TestObject)
            .WithBlobGasUsed(131072).WithExcessBlobGas(0).WithParentBeaconBlockRoot(TestItem.KeccakE).TestObject);
        yield return ("block, pre-merge", Build.A.Block.WithNumber(1).WithDifficulty(17).WithTotalDifficulty(17L).WithUncles(Build.A.BlockHeader.TestObject).TestObject);
        yield return ("block, empty", Build.A.Block.WithNumber(2).WithTransactions([]).WithWithdrawals([]).TestObject);
    }

    private static IGeneratedJsonWriter GetWriter(Type type, JsonSerializerOptions options) =>
        GeneratedJsonWriters.TryCreateDispatchWriter(type, out IGeneratedJsonWriter? dispatch) ? dispatch
        : options.GetTypeInfo(type).Converter as IGeneratedJsonWriter ?? throw new AssertionException($"{type.Name} does not resolve to a generated writer");

    // Registered writers come from the resolver chain, which skips them for options they cannot honour.
    private static bool UsesGeneratedWriter(Type type, JsonSerializerOptions options) =>
        GeneratedJsonWriters.TryCreateDispatchWriter(type, out IGeneratedJsonWriter? dispatch)
            ? dispatch.IsActive(options)
            : options.GetTypeInfo(type).Converter is IGeneratedJsonWriter writer && writer.IsActive(options);

    private static byte[] WriteDirectly(IGeneratedJsonWriter writer, object value, JsonSerializerOptions options)
    {
        System.Buffers.ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter json = new(buffer, new JsonWriterOptions { Encoder = options.Encoder, Indented = options.WriteIndented, NewLine = options.NewLine }))
        {
            writer.WriteValue(json, value, options);
        }

        return buffer.WrittenSpan.ToArray();
    }

    [Test]
    public void Transaction_writers_are_reached_only_through_the_dispatch()
    {
        using (Assert.EnterMultipleScope())
        {
            foreach (JsonSerializerOptions options in AllOptions)
            {
                Assert.That(options.TypeInfoResolverChain.OfType<IGeneratedJsonWriterResolver>().Select(static w => w.WrittenType), Is.EquivalentTo(new[] { typeof(BlockForRpc), typeof(FilterLog), typeof(ReceiptForRpc), typeof(LogEntryForRpc) }));
            }

            foreach (Type type in new[] { typeof(LegacyTransactionForRpc), typeof(AccessListTransactionForRpc), typeof(EIP1559TransactionForRpc), typeof(BlobTransactionForRpc), typeof(SetCodeTransactionForRpc), typeof(FrameTransactionForRpc) })
            {
                Assert.That(GeneratedJsonWriters.TryCreateDispatchWriter(type, out _), Is.True, type.Name);
            }
        }
    }

    private static byte[] Serialize(object? value, Type type, JsonSerializerOptions options) => TypeInfoJsonSerializer.SerializeToUtf8Bytes(value, type, options);

    private static Exception? Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }
}
