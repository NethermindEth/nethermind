// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Ethereum.Transaction.Test;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public class TransactionJsonTest : GeneralStateTestBase
{
    private static readonly Address Recipient = new("0x67eb8fcbef83a0662b030f8bc89a10070c167a66");
    private static readonly Address Coinbase = new("0x2adc25665018aa1fe0e6bc666dac8fc2697ff9ba");
    private static readonly UInt256 SenderBalance = 1_000_000;
    private static readonly UInt256 RecipientBalance = 1;
    private static readonly UInt256 CoinbaseBalance = 1;
    private static readonly UInt256 TransferredValue = 1_000;

    /// <summary>
    /// In range for every signature validator - r and s are non-zero and below the curve order, and
    /// v is 27 - yet no public key recovers from it.
    /// </summary>
    private static readonly Signature UnrecoverableSignature = new(5, 1, 27);

    [Test]
    public void Can_load_access_lists()
    {
        const string lists =
            "{\"accessLists\": [[{\"address\": \"0x0001020304050607080900010203040506070809\", \"storageKeys\": [\"0x00\", \"0x01\"]}]]}";

        EthereumJsonSerializer serializer = new();
        TransactionJson txJson = serializer.Deserialize<TransactionJson>(lists);
        txJson.SecretKey = TestItem.PrivateKeyA.KeyBytes;
        txJson.Value = new UInt256[1];
        txJson.GasLimit = new ulong[1];
        txJson.Data = new byte[1][];
        Assert.That(txJson.AccessLists, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txJson.AccessLists[0][0].Address, Is.EqualTo(new Address("0x0001020304050607080900010203040506070809")));
            Assert.That(txJson.AccessLists[0][0].StorageKeys[1][0], Is.EqualTo((byte)1));
        }

        Nethermind.Core.Transaction tx = JsonToEthereumTest.Convert(new PostStateJson { Indexes = new IndexesJson() }, txJson);
        Assert.That(tx.AccessList, Is.Not.Null);
    }

    [Test]
    public void Convert_sets_AccessList_type_when_accessLists_field_present_but_empty()
    {
        const string json =
            """{"accessLists": [[]], "secretKey": "0x0000000000000000000000000000000000000000000000000000000000000001", "value": ["0x00"], "gasLimit": ["0x0186a0"], "data": ["0x"]}""";

        EthereumJsonSerializer serializer = new();
        TransactionJson txJson = serializer.Deserialize<TransactionJson>(json);

        Nethermind.Core.Transaction tx = JsonToEthereumTest.Convert(new PostStateJson { Indexes = new IndexesJson() }, txJson);

        Assert.That(tx.Type, Is.EqualTo(TxType.AccessList), "presence of accessLists field (even empty) should set Type 1");
    }

    [Test]
    public async Task Amsterdam_state_test_without_env_slot_number_defaults_to_zero()
    {
        Address contract = new("0x0000000000000000000000707690000000008024");
        using PrivateKey senderKey = new("0x45a915e4d060149eb4365960e6a7a45f334393093061116b197e3240065ff2d8");
        Nethermind.Core.Transaction transaction = Build.A.Transaction
            .WithChainId(1)
            .WithGasPrice(0x10)
            .WithGasLimit(0x100000)
            .WithNonce(0UL)
            .To(contract)
            .WithValue(0)
            .SignedAndResolved(senderKey)
            .TestObject;

        GeneralStateTest test = new()
        {
            Name = nameof(Amsterdam_state_test_without_env_slot_number_defaults_to_zero),
            Category = "state",
            Fork = Amsterdam.Instance,
            ForkName = Amsterdam.Instance.Name,
            CurrentCoinbase = new Address("0xb94f5374fce5edbc8e2a8697c15331677e6ebf0b"),
            CurrentDifficulty = new UInt256(0x200000),
            CurrentGasLimit = 0x26e1f476fe1e22,
            CurrentNumber = 1,
            CurrentTimestamp = 1000,
            CurrentBaseFee = 0x10,
            CurrentRandom = new Hash256("0x0000000000000000000000000000000000000000000000000000000000200000"),
            PreviousHash = new Hash256("0x044852b2a670ade5407e78fb2863c51de9fcb96542a07186fe3aeda6bb8a116d"),
            Pre = new()
            {
                [contract] = new()
                {
                    Code = Bytes.FromHexString("0x4b600055"),
                    Balance = 1_000_000_000,
                },
                [senderKey.Address] = new()
                {
                    Balance = UInt256.Parse("0xffffffffff"),
                }
            },
            PostHash = new Hash256("0xbb8e5ab8df3709e0abf2d53bb3bdbbea8159d35ea16d2c7fb5921fbc3de31ef6"),
            Transaction = transaction,
        };

        EthereumTestResult result = await RunTest(test);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Pass, Is.True);
            Assert.That(result.StateRoot, Is.EqualTo(test.PostHash));
        }
    }

    /// <summary>
    /// An AccessList transaction with an empty access list sent against Istanbul (pre-Berlin)
    /// must be rejected. The post-state root must equal the pre-state root - the invalid tx
    /// should not mutate state.
    /// Expected hash from pyspec: test_eip2930_tx_validity[fork_Istanbul-invalid-state_test]
    /// </summary>
    [Test]
    public async Task Invalid_pre_berlin_access_list_tx_with_empty_list_preserves_prestate_root()
    {
        Address sender = new("0x1ad9bc24818784172ff393bb6f89f094d4d2ca29");
        Address recipient = new("0x67eb8fcbef83a0662b030f8bc89a10070c167a66");

        Nethermind.Core.Transaction transaction = Build.A.Transaction
            .WithType(TxType.AccessList)
            .WithChainId(1)
            .WithAccessList(AccessList.Empty)
            .WithGasLimit(100_000)
            .WithGasPrice(10)
            .WithNonce(0UL)
            .To(recipient)
            .WithValue(0)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        // Override sender to match the pyspec fixture key
        transaction.SenderAddress = sender;

        GeneralStateTest test = new()
        {
            Name = nameof(Invalid_pre_berlin_access_list_tx_with_empty_list_preserves_prestate_root),
            Category = "state",
            Fork = Istanbul.Instance,
            ForkName = Istanbul.Instance.Name,
            CurrentCoinbase = new Address("0x2adc25665018aa1fe0e6bc666dac8fc2697ff9ba"),
            CurrentDifficulty = new UInt256(0x020000),
            CurrentGasLimit = 120_000_000,
            CurrentNumber = 1,
            CurrentTimestamp = 1000,
            PreviousHash = Keccak.Zero,
            Pre = new()
            {
                [recipient] = new()
                {
                    Nonce = 1UL,
                    Balance = UInt256.Zero,
                    Code = [0x60, 0x01, 0x60, 0x00, 0x55],  // PUSH1 1 PUSH1 0 SSTORE
                    Storage = new() { [UInt256.Zero] = new UInt256(0xdeadbeef).ToBigEndian() }
                },
                [sender] = new()
                {
                    Nonce = 0UL,
                    Balance = UInt256.Parse("1000000000000000000000"),
                    Code = [],
                    Storage = []
                }
            },
            // Expected post-state root from pyspec fixture (pre-state unchanged)
            PostHash = new Hash256("0x43c19943b2c4a638fe07dbc954c1422032ea7c5e17d0d659f25a5324ed75f0be"),
            Transaction = transaction,
        };

        EthereumTestResult result = await RunTest(test);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StateRoot, Is.EqualTo(test.PostHash), "invalid AccessList tx on pre-Berlin fork should not mutate state");
            Assert.That(result.Pass, Is.True);
        }
    }

    /// <summary>
    /// A state-test fixture names its sender, but the account that executes has to be the one the
    /// fixture's own signature recovers to. An in-range yet unrecoverable signature recovers to
    /// nobody, so the transaction must be rejected rather than run as the funded account the fixture
    /// names: no value moves and the sender's nonce stays put.
    /// </summary>
    /// <remarks>
    /// The recoverable case is the control - the same fixture shape does transfer and does advance the
    /// nonce, so the rejection is attributable to the signature alone. Mirrors upstream
    /// <c>frontier/validation/test_transaction.py::test_unrecoverable_signature</c>.
    /// </remarks>
    [Test]
    public async Task Fixture_transaction_executes_only_as_the_sender_its_signature_recovers([Values] bool signatureRecovers)
    {
        using PrivateKey senderKey = new("0x45a915e4d060149eb4365960e6a7a45f334393093061116b197e3240065ff2d8");

        Nethermind.Core.Transaction pinned = new()
        {
            Nonce = 0,
            GasPrice = UInt256.Zero,
            GasLimit = GasCostOf.Transaction,
            To = Recipient,
            Value = TransferredValue,
        };

        if (signatureRecovers)
        {
            new EthereumEcdsa(BlockchainIds.Mainnet).Sign(senderKey, pinned, isEip155Enabled: false);
        }
        else
        {
            pinned.Signature = UnrecoverableSignature;
        }

        PostStateJson postStateJson = new()
        {
            ExpectException = "TransactionException.INVALID_SIGNATURE_VRS",
            Txbytes = Rlp.Encode(pinned, RlpBehaviors.SkipTypedWrapping),
        };
        TransactionJson transactionJson = new() { Sender = senderKey.Address };

        Dictionary<Address, AccountState> pre = Accounts(senderKey.Address, SenderBalance, senderNonce: 0, RecipientBalance);
        Dictionary<Address, AccountState> expectedPost = signatureRecovers
            ? Accounts(senderKey.Address, SenderBalance - TransferredValue, senderNonce: 1, RecipientBalance + TransferredValue)
            : pre;

        GeneralStateTest test = new()
        {
            Name = nameof(Fixture_transaction_executes_only_as_the_sender_its_signature_recovers),
            Category = "state",
            Fork = Frontier.Instance,
            ForkName = Frontier.Instance.Name,
            CurrentCoinbase = Coinbase,
            CurrentDifficulty = new UInt256(0x020000),
            CurrentGasLimit = 1_000_000,
            CurrentNumber = 1,
            CurrentTimestamp = 1000,
            PreviousHash = Keccak.Zero,
            Pre = pre,
            PostHash = StateRootOf(expectedPost),
            Transaction = JsonToEthereumTest.Convert(postStateJson, transactionJson, BlockchainIds.Mainnet),
        };

        EthereumTestResult result = await RunTest(test);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StateRoot, Is.EqualTo(test.PostHash),
                "the signature, not the fixture's named sender, decides whether value moves and the nonce advances");
            Assert.That(result.Error,
                Is.EqualTo(signatureRecovers ? null : TransactionResult.SenderNotSpecified.ErrorDescription),
                "an unrecoverable signature leaves the transaction with no sender to execute as");
        }
    }

    /// <summary>
    /// A state-test fixture carries an EIP-8141 frame transaction's frames and sender only in its txbytes,
    /// with no secret key, so conversion must decode them whether or not the fixture expects a rejection.
    /// </summary>
    [Test]
    public void Frame_transaction_is_converted_from_txbytes([Values] bool expectException)
    {
        Nethermind.Core.Transaction frameTx = new()
        {
            Type = TxType.FrameTx,
            ChainId = BlockchainIds.Mainnet,
            SenderAddress = TestItem.AddressA,
            Frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 50_000, 0, default),
                new TxFrame(FrameMode.Sender, FrameFlags.None, Recipient, 50_000, TransferredValue, default),
            ],
            DecodedMaxFeePerGas = 7,
        };

        PostStateJson postStateJson = new()
        {
            Indexes = new IndexesJson(),
            ExpectException = expectException ? "TransactionException.TYPE_6_INVALID_FRAME_FORMAT" : null,
            Txbytes = Rlp.Encode(frameTx, RlpBehaviors.SkipTypedWrapping),
        };
        TransactionJson transactionJson = new() { Sender = TestItem.AddressA };

        Nethermind.Core.Transaction converted = JsonToEthereumTest.Convert(postStateJson, transactionJson);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(converted.Type, Is.EqualTo(TxType.FrameTx));
            Assert.That(converted.SenderAddress, Is.EqualTo(TestItem.AddressA));
            Assert.That(converted.Frames, Has.Length.EqualTo(2));
            Assert.That(converted.Frames![1].Value, Is.EqualTo(TransferredValue));
        }
    }

    /// <summary>
    /// A frame transaction's segregated proofs travel only in its pooled wrapper, which state-test txbytes may carry as
    /// transaction tests do, while a blob-carrying one without proofs to segregate stays in the payload form.
    /// </summary>
    [Test]
    public void Frame_transaction_txbytes_decode_from_the_pooled_wrapper_or_the_payload([Values] bool pooled)
    {
        Nethermind.Core.Transaction frameTx = pooled
            ? FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1), FrameTxTestFrames.DefaultSelfVerify())
            : FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.DefaultSelfVerify());
        frameTx.ChainId = BlockchainIds.Mainnet;
        frameTx.DecodedMaxFeePerGas = 7;
        if (!pooled) frameTx.BlobVersionedHashes = [TestItem.KeccakA.BytesToArray()];
        PostStateJson postStateJson = new()
        {
            Indexes = new IndexesJson(),
            Txbytes = pooled
                ? MempoolTxDecoder.Instance.Encode(new MempoolTransaction(frameTx, null), RlpBehaviors.SkipTypedWrapping)
                : TxDecoder.Instance.Encode(frameTx, RlpBehaviors.SkipTypedWrapping),
        };

        Nethermind.Core.Transaction converted = JsonToEthereumTest.Convert(postStateJson, new TransactionJson { Sender = TestItem.AddressA });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(converted.SenderAddress, Is.EqualTo(TestItem.AddressA));
            Assert.That(converted.Frames![0].Data.ToArray(), Is.EqualTo(frameTx.Frames![0].Data.ToArray()));
            Assert.That(converted.CarriesBlobs, Is.EqualTo(!pooled));
        }
    }

    /// <summary>
    /// EIP-8141 and EIP-8250 static-validity fixtures put a field past its width in the template of a frame
    /// transaction they expect to be rejected. The file must still load, and the case must still be rejected:
    /// its txbytes carry the same over-wide field and do not decode. The txbytes are the fixtures' own; the secret
    /// key is not, and is there so that the template, which cannot describe a frame transaction, could be signed.
    /// </summary>
    [TestCase("0x00", "0x00", "0x010000000000000000000000000000000000000000000000000000000000000000",
        "0x06f8ab018094f6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ffcfce010380c8830186a083061a808080f85cf85a0194f6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ff80b841009c80b16aee0bf0804316732a0e3fafb554c455db959553027e7deced90bd9ce542e74d1e5f322cd0984c55792388b399512c04eee2f6e07dc2e5a6aaf149b55fe480a101000000000000000000000000000000000000000000000000000000000000000080c0",
        TestName = "max_fee_overflow")]
    [TestCase("0x00", "0x010000000000000000000000000000000000000000000000000000000000000000", "0x07",
        "0x06f8ab018094f6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ffcfce010380c8830186a083061a808080f85cf85a0194f6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ff80b841006d3d6a531c3d8e8b70f7cbf21693a924d3d2edb33ba25970a65e2d5bfbdc3e15034838e8cb171dee386b0edc6ce52361448257c189648aa52a8512b840173e55e4a10100000000000000000000000000000000000000000000000000000000000000000780c0",
        TestName = "priority_fee_overflow")]
    [TestCase("0x010000000000000000", "0x00", "0x07",
        "0x06f89701c382beef8901000000000000000094f6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ffcfce010380c8830186a083061a808080f85cf85a0194f6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ff80b841005aa230bd4a1e8ad082a462c3fc49d6ed35fc08f21efa8a9396e392983a9319604982ffe6a2f241b19450f180ab16345bb52fdd1683f444f2cdcee84bd99bc52bc3800780c0",
        TestName = "seq_beyond_width")]
    public void Frame_transaction_with_field_beyond_its_width_loads_and_is_rejected(
        string nonce, string maxPriorityFeePerGas, string maxFeePerGas, string txbytes)
    {
        string json = $$"""
            {
              "beyond_width": {
                "env": { "currentCoinbase": "0x2adc25665018aa1fe0e6bc666dac8fc2697ff9ba", "currentGasLimit": "0x07270e00",
                         "currentNumber": "0x01", "currentTimestamp": "0x03e8", "currentDifficulty": "0x00", "currentBaseFee": "0x07" },
                "pre": {},
                "transaction": { "nonce": "{{nonce}}", "maxPriorityFeePerGas": "{{maxPriorityFeePerGas}}", "maxFeePerGas": "{{maxFeePerGas}}",
                                 "gasLimit": ["0x07270e00"], "to": "0x00000000000000000000000000000000000000aa", "value": ["0x00"],
                                 "data": ["0x"], "sender": "0xf6c3a9edc1afa0ad5b720e4d42e1437c43d3b3ff",
                                 "secretKey": "0x45a915e4d060149eb4365960e6a7a45f334393093061116b197e3240065ff2d8" },
                "post": { "Osaka": [{ "hash": "{{Keccak.Zero}}", "logs": "{{Keccak.Zero}}", "indexes": { "data": 0, "gas": 0, "value": 0 },
                                      "txbytes": "{{txbytes}}", "expectException": "TransactionException.TYPE_6_INVALID_FRAME_FORMAT" }] }
              }
            }
            """;

        GeneralStateTest test = JsonToEthereumTest.ConvertStateTest(json).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.LoadFailure, Is.Null);
            Assert.That(test.Transaction!.SenderAddress, Is.EqualTo(Address.Zero), "an undecodable frame transaction must be rejected");
        }
    }

    private static Dictionary<Address, AccountState> Accounts(Address sender, UInt256 senderBalance, ulong senderNonce, UInt256 recipientBalance) => new()
    {
        [sender] = new() { Balance = senderBalance, Nonce = senderNonce },
        [Recipient] = new() { Balance = recipientBalance },
        [Coinbase] = new() { Balance = CoinbaseBalance },
    };

    private static Hash256 StateRootOf(Dictionary<Address, AccountState> accounts)
    {
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(null);
        InitializeTestState(accounts, worldState, MainnetSpecProvider.Instance);
        return worldState.StateRoot;
    }
}
