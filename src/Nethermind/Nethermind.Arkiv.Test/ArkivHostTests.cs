// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Messages;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Merge.Plugin.Data;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The node as the Runner composes it (<see cref="ArkivHost"/>): blocks built by its registered producer and imported
/// through <c>engine_newPayloadV4</c>, so each verdict below is the one a node gives. The Block admission table of
/// <c>tools/Arkiv/docs/compatibility.md</c> sets it beside arkiv-reth v1.0.0's.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivHostTests
{
    private static readonly PrivateKey Sender = ArkivHost.Keys[0];

    /// <summary>The transfers' recipient, hardhat's account #9.</summary>
    private static readonly Address Recipient = ArkivHost.Keys[8].Address;

    private static readonly Address CodeAddress = new("0xabababababababababababababababababababab");

    /// <summary>Block 1 carrying only the protocol purge, with no key to purge: its root and gas, as arkiv-reth built it.</summary>
    private static readonly Hash256 PurgeOnlyRoot = new("0x4f13d193e9953e36cc9168fc6d2723c972ba0889b7aa9f3b4727cedcaad83563");

    private const ulong PurgeOnlyGas = 21_830;

    // Genesis----------------------------------------------------------------------------------------------------------

    [Test]
    public async Task Starts_on_the_dev_genesis_arkiv_reth_ran()
    {
        await using ArkivHost host = await ArkivHost.Start();
        BlockHeader genesis = host.BlockTree.Genesis!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(genesis.Hash, Is.EqualTo(ArkivHost.GenesisHash));
            Assert.That(genesis.StateRoot, Is.EqualTo(ArkivHost.GenesisRoot));
            foreach (PrivateKey key in ArkivHost.Keys)
            {
                Assert.That(host.TrieAccount(genesis, key.Address).Balance.IsZero, Is.False, $"{key.Address} is funded by the dev genesis");
            }
        }
    }

    /// <summary>
    /// The registered producer builds the block as arkiv-reth does: the protocol purge first, at the genesis base fee kept
    /// as the floor (London's rule would give 0.875 gwei), to the root arkiv-reth reaches; the node then imports it.
    /// </summary>
    [Test]
    public async Task Builds_and_imports_a_block_as_arkiv_reth_does()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = await host.Produce();
        Transaction purge = block.Transactions[0];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Has.Length.EqualTo(1));
            Assert.That(purge.Hash, Is.EqualTo(ArkivPurge.Create(ArkivHost.ChainId, 1, []).Hash));
            Assert.That(purge.SenderAddress, Is.EqualTo(ArkivPurge.Sender));
            Assert.That(block.BaseFeePerGas, Is.EqualTo(ArkivHost.GenesisBaseFee));
            Assert.That(block.StateRoot, Is.EqualTo(PurgeOnlyRoot));
            Assert.That(block.GasUsed, Is.EqualTo(PurgeOnlyGas));
        }

        await host.Import(block);
        Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(block.Hash));
    }

    /// <summary>
    /// The account trie the node keeps beside GolemDB (for historical balance and nonce reads) holds, after a block, the
    /// values Arkiv's executor reports for every account the block wrote.
    /// </summary>
    [Test]
    public async Task Mirrors_the_accounts_a_block_wrote_into_the_account_trie()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Address fresh = new("0x00000000000000000000000000000000000a11ce");
        BlockHeader genesis = host.BlockTree.Genesis!;
        Transaction transfer = Tx(TxType.EIP1559, 21_000, to: fresh);

        Block block = await host.ProduceAndImport(transfer);

        Assert.That(host.Chain.TryGetResult(block.Hash!, out ArkivBlockResult result), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Accounts.Select(static a => a.Address), Does.Contain(Sender.Address).And.Contain(fresh));
            foreach (ArkivAccount account in result.Accounts)
            {
                Assert.That(host.TrieAccount(block.Header, account.Address), Is.EqualTo((true, account.Balance, account.Nonce)), $"{account.Address}");
            }
            Assert.That(host.TrieAccount(genesis, fresh).Exists, Is.False);
            Assert.That(host.TrieAccount(block.Header, fresh), Is.EqualTo((true, UInt256.One, 0UL)));
            Assert.That(host.TrieAccount(block.Header, Sender.Address).Nonce, Is.EqualTo(1));
        }
    }

    // Import-----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// With each block committed to the store as it imports (no held head) and no checkpoints, a block whose execution
    /// reaches the header's Arkiv root but whose receipts root is wrong is refused by the checks after its execution, and
    /// moves nothing: the store's head and the block tree's head stay at its parent, and it leaves no result and no root
    /// mapping. Its valid sibling then imports over that parent, which no store restore could have brought back.
    /// </summary>
    [Test]
    public async Task A_block_refused_after_its_execution_moves_nothing_and_its_sibling_imports()
    {
        await using ArkivHost host = await ArkivHost.Start(configureArkiv: static arkiv => arkiv.HoldHeadBlock = false);
        Block parent = await host.ProduceAndImport();
        Block block = await host.Produce(Tx(TxType.EIP1559, 21_000, to: Recipient));
        Block refused = ArkivHost.Craft(block, block.Transactions, receiptsRoot: Keccak.Compute("not the receipts root"));

        PayloadStatusV1 status = await host.NewPayload(refused);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(host.Chain.Head, Is.EqualTo((parent.Number, parent.Hash!)), "the store's head");
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(parent.Hash));
            Assert.That(host.Chain.TryGetResult(refused.Hash!, out _), Is.False, "no result is published");
            Assert.That(host.Chain.TrieRootOf(refused.Hash), Is.Null, "no root mapping");
        }

        await host.Import(block);
        Assert.That(host.Chain.Head, Is.EqualTo((block.Number, block.Hash!)));
    }

    // Admission--------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The block validator the node resolves (Arkiv's, as decorated) takes a type-1 transfer with an access list at
    /// transfer gas, which the stock rule refuses (21 000 + 2 400 + 1 900 needed).
    /// </summary>
    [Test]
    public async Task The_registered_block_validator_takes_an_access_list_transfer_at_transfer_gas()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction transfer = Tx(TxType.AccessList, 21_000, accessList: OneSlot);
        Block block = await host.Produce(transfer);
        BlockHeader parent = host.BlockTree.Head!.Header;

        IBlockValidator validator = host.Container.Resolve<IBlockValidator>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Does.Contain(transfer));
            Assert.That(validator.ValidateSuggestedBlock(block, parent, out string? error), Is.True, error);
            Assert.That(new TxValidator(ArkivHost.ChainId).IsWellFormed(transfer, host.Spec(block)).Error, Is.EqualTo(TxErrorMessages.IntrinsicGasTooLow));
        }
    }

    // Shapes-----------------------------------------------------------------------------------------------------------

    private static readonly AccessList OneSlot = new AccessList.Builder().AddAddress(Recipient).AddStorage(UInt256.Zero).Build();

    private static byte[] NonZero(int count) => Enumerable.Repeat((byte)0xab, count).ToArray();

    /// <summary>"Mixed" calldata: 40 non-zero bytes, then 60 zero bytes.</summary>
    private static readonly byte[] Mixed = [.. NonZero(40), .. new byte[60]];

    /// <summary>EIP-7623's floor for <paramref name="data"/>, which Arkiv's executor charges at least.</summary>
    private static ulong Floor(byte[] data) => 21_000 + 10 * (ulong)data.Sum(static b => b == 0 ? 1 : 4);

    /// <summary>The shapes arkiv-reth v1.0.0 and Nethermind both took, each in a block of its own.</summary>
    public static IEnumerable<TestCaseData> AcceptedShapes()
    {
        yield return Case("type2-access-list-1addr-1key-gas-21000", () => Tx(TxType.EIP1559, 21_000, accessList: OneSlot));
        yield return Case("type1-access-list-1addr-1key-gas-21000", () => Tx(TxType.AccessList, 21_000, accessList: OneSlot));
        yield return Case("type4-one-auth-gas-21000", () => Tx(TxType.SetCode, 21_000, authorizations: 1));
        yield return Case("type4-empty-auth-list-gas-100000", () => Tx(TxType.SetCode, 100_000, authorizations: 0));
        yield return Case("control-type2-access-list-gas-25300", () => Tx(TxType.EIP1559, 25_300, accessList: OneSlot));
        yield return Case("7702-empty-list-gas-21000", () => Tx(TxType.SetCode, 21_000, authorizations: 0));
        yield return Case("type2-gas-above-the-eip7825-cap", () => Tx(TxType.EIP1559, 16_777_217));
        yield return Case("type0-without-a-chain-id", () => Changed(Tx(TxType.Legacy, 21_000), eip155: false));
        foreach (byte version in (byte[])[0, 1, 2])
        {
            yield return Case($"type3-blob-hash-version-{version}", () => BlobTx([BlobHash(version)]));
        }
        foreach ((string label, byte[] data) in Calldata())
        {
            foreach (TxType type in (TxType[])[TxType.Legacy, TxType.EIP1559, TxType.SetCode])
            {
                ulong floor = Floor(data);
                yield return Case($"intrinsic-{label}-type{(int)type}-gas-{floor}", () => Tx(type, floor, data, authorizations: 1));
                yield return Case($"intrinsic-{label}-type{(int)type}-gas-{floor + 1}", () => Tx(type, floor + 1, data, authorizations: 1));
            }
        }
    }

    /// <summary>The shapes both clients refused, carried after the purge in a block of their own.</summary>
    public static IEnumerable<TestCaseData> RefusedShapes()
    {
        foreach (TxType type in (TxType[])[TxType.Legacy, TxType.AccessList, TxType.EIP1559])
        {
            yield return Case($"create-type{(int)type}", () => Tx(type, 100_000, [0x60, 0x00], create: true), ArkivBlockValidator.ContractCreationNotSupported);
        }
        byte[] bigInit = NonZero(64);
        yield return Case($"create-type2-gas-{Floor(bigInit)}", () => Tx(TxType.EIP1559, Floor(bigInit), bigInit, create: true), ArkivBlockValidator.ContractCreationNotSupported);
        yield return Case($"create-type2-gas-{Floor(bigInit) + 32_004}", () => Tx(TxType.EIP1559, Floor(bigInit) + 32_004, bigInit, create: true), ArkivBlockValidator.ContractCreationNotSupported);
        foreach ((string label, byte[] data) in Calldata())
        {
            foreach (TxType type in (TxType[])[TxType.Legacy, TxType.EIP1559, TxType.SetCode])
            {
                ulong floor = Floor(data);
                ulong legacy = 21_000 + 4 * (ulong)data.Sum(static b => b == 0 ? 1 : 4);
                foreach (ulong gas in new SortedSet<ulong> { floor - 1, legacy }.Where(g => g < floor))
                {
                    yield return Case($"intrinsic-{label}-type{(int)type}-gas-{gas}", () => Tx(type, gas, data, authorizations: 1), TxErrorMessages.IntrinsicGasTooLow);
                }
            }
        }
        yield return Case("type2-priority-fee-above-the-fee-cap", () => Changed(Tx(TxType.EIP1559, 21_000), static tx => tx.GasPrice = tx.DecodedMaxFeePerGas + 1), TxErrorMessages.InvalidMaxPriorityFeePerGas);
        yield return Case("type2-fee-cap-below-the-base-fee", () => Changed(Tx(TxType.EIP1559, 21_000), static tx => tx.GasPrice = tx.DecodedMaxFeePerGas = ArkivHost.GenesisBaseFee - 1), RefusedByArkiv);
        yield return Case("type2-nonce-one-too-high", () => Changed(Tx(TxType.EIP1559, 21_000), static tx => tx.Nonce = 1), RefusedByArkiv);
        yield return Case("type2-nonce-2^64-1", () => Changed(Tx(TxType.EIP1559, 21_000), static tx => tx.Nonce = ulong.MaxValue), TxErrorMessages.NonceTooHigh);
        yield return Case("type2-s-above-half-the-curve-order", () => WithHighS(Tx(TxType.EIP1559, 21_000)), TxErrorMessages.InvalidTxSignature);
        yield return Case("type3-ten-blob-hashes", () => BlobTx([.. Enumerable.Repeat(BlobHash(1), 10)]), "BlockBlobGasExceeded");
        yield return Case("type3-blob-fee-cap-2^128", () => BlobTx([BlobHash(1)], UInt256.One << 128), RefusedByArkiv);
    }

    /// <summary>The shapes arkiv-reth v1.0.0 takes and Nethermind does not, carried as the refused ones are.</summary>
    public static IEnumerable<TestCaseData> DifferingShapes()
    {
        yield return Case("type0-another-chain-id", () => Changed(Tx(TxType.Legacy, 21_000), chainId: 1), TxErrorMessages.InvalidTxSignature);
        yield return Case("type2-another-chain-id", () => Changed(Tx(TxType.EIP1559, 21_000), chainId: 1), TxErrorMessages.InvalidTxChainId(ArkivHost.ChainId, 1));
        yield return Case("type3-blob-fee-cap-below-the-blob-base-fee", () => BlobTx([BlobHash(1)], UInt256.Zero), "max fee per blob gas less than block blob gas fee");
    }

    /// <summary>The start of the reason for a block Arkiv's own code refuses, as it decodes or executes it.</summary>
    private const string RefusedByArkiv = "Arkiv refused the block";

    private static byte[] BlobHash(byte version) => [version, .. new byte[31]];

    private static IEnumerable<(string Label, byte[] Data)> Calldata() => [("nodata", []), ("nz100", NonZero(100)), ("mixed", Mixed)];

    private static TestCaseData Case(string shape, Func<Transaction> make, string? error = null) =>
        (error is null ? new TestCaseData(make) : new TestCaseData(make, error)).SetArgDisplayNames(shape);

    [TestCaseSource(nameof(AcceptedShapes))]
    public async Task Imports_what_arkiv_reth_accepts(Func<Transaction> make)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction tx = make();
        Block block = await host.Produce(tx);
        Assert.That(block.Transactions, Does.Contain(tx), "the producer took it");

        PayloadStatusV1 status = await host.NewPayload(block);
        Assert.That(status.Status, Is.EqualTo(PayloadStatus.Valid), status.ValidationError);
        TxReceipt receipt = host.Receipts(block).Single(r => r.TxHash == tx.Hash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(block.BlobGasUsed, Is.EqualTo((ulong)(tx.BlobVersionedHashes?.Length ?? 0) * Eip4844Constants.GasPerBlob));
            Assert.That(host.Chain.TryGetResult(block.Hash!, out ArkivBlockResult result), Is.True);
            Assert.That(result.StateRoot, Is.EqualTo(block.StateRoot));
            Assert.That(host.TrieAccount(block.Header, Sender.Address).Nonce, Is.EqualTo(1));
        }
    }

    [TestCaseSource(nameof(RefusedShapes))]
    public Task Refuses_what_arkiv_reth_refuses(Func<Transaction> make, string error) => AssertRefused(make, error);

    [TestCaseSource(nameof(DifferingShapes))]
    public Task Refuses_what_arkiv_reth_accepts(Func<Transaction> make, string error) => AssertRefused(make, error);

    private static async Task AssertRefused(Func<Transaction> make, string error)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block template = await host.Produce();
        Transaction tx = make();
        template.Header.BlobGasUsed = BlobGasCalculator.CalculateBlobGas(tx);
        Block block = ArkivHost.Craft(template, [template.Transactions[0], tx]);

        PayloadStatusV1 status = await host.NewPayload(block);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(status.ValidationError, Does.Contain(error));
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(ArkivHost.GenesisHash));
        }
    }

    /// <summary>
    /// A block this node built, sent back as bytes: the decoder bounds a transaction's authorizations, at one for each
    /// 12 500 gas of <c>Blocks.MaxGasLimit</c> and one more, and does not bound its storage keys so. arkiv-reth v1.0.0
    /// takes all three.
    /// </summary>
    [TestCase(TxType.EIP1559, 80_002, true)]
    [TestCase(TxType.SetCode, 80_001, true)]
    [TestCase(TxType.SetCode, 80_002, false)]
    public async Task Decodes_a_long_list_up_to_its_bound(TxType type, int count, bool decodes)
    {
        await using ArkivHost host = await ArkivHost.Start();
        AccessList.Builder keys = new AccessList.Builder().AddAddress(Recipient);
        if (type == TxType.EIP1559) for (int key = 0; key < count; key++) keys.AddStorage((UInt256)key);
        Transaction tx = Tx(type, 21_000, accessList: keys.Build(), authorizations: count);
        Block block = await host.Produce(tx);
        Assert.That(block.Transactions, Does.Contain(tx), "the producer took it");
        ExecutionPayloadV3 payload = ExecutionPayloadV3.Create(block);
        payload.Transactions = [.. payload.Transactions];

        ResultWrapper<PayloadStatusV1> result = await host.Engine.engine_newPayloadV4(payload, [], block.ParentBeaconBlockRoot, block.ExecutionRequests ?? []);

        Assert.That(result.Data.Status, Is.EqualTo(decodes ? PayloadStatus.Valid : PayloadStatus.Invalid), result.Data.ValidationError);
        if (!decodes) Assert.That(result.Data.ValidationError, Does.StartWith("Transaction 1 is not valid"));
    }

    /// <summary>A transaction may ask for all the gas the purge left of the block's limit, and for no more.</summary>
    [TestCase(0UL, PayloadStatus.Valid)]
    [TestCase(1UL, PayloadStatus.Invalid)]
    public async Task A_gas_limit_is_bounded_by_the_gas_left_in_the_block(ulong over, string expected)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block template = await host.Produce(Tx(TxType.EIP1559, 21_000));
        Transaction tx = Tx(TxType.EIP1559, template.GasLimit - PurgeOnlyGas + over);
        Block block = ArkivHost.Craft(template, [template.Transactions[0], tx]);

        PayloadStatusV1 status = await host.NewPayload(block);
        Assert.That(status.Status, Is.EqualTo(expected), status.ValidationError);
        if (over != 0) Assert.That(status.ValidationError, Does.Contain("is more than blocks available gas"));
    }

    // Purge------------------------------------------------------------------------------------------------------------

    private static readonly Hash256[] Keys800 = [.. Enumerable.Repeat(new Hash256(Enumerable.Repeat((byte)1, 32).ToArray()), 800)];

    /// <summary>
    /// Block 1 carrying the protocol purge naming 800 keys. Its calldata floor is above the purge's fixed gas limit;
    /// arkiv-reth v1.0.0 accepts the block, the purge halting out of gas inside it (a failed receipt using no gas, the
    /// state as after an empty purge), and so does the node.
    /// </summary>
    [Test]
    public async Task Imports_the_protocol_purge_naming_800_keys_with_its_failed_receipt()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block template = await host.Produce();
        Transaction purge = ArkivPurge.Create(ArkivHost.ChainId, 1, Keys800);
        Block block = ArkivHost.Craft(template, [purge],
            stateRoot: PurgeOnlyRoot,
            gasUsed: 0,
            receiptsRoot: new Hash256("0x9b8c53ea067dc3b6b92753e4cb82ac0ea9573f6807424f7f58b7a38681c56dc0"),
            bloom: Bloom.Empty);

        await host.Import(block);
        TxReceipt receipt = host.Receipts(block).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(purge.GasLimit, Is.LessThan(Floor(purge.Data.ToArray())));
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(receipt.GasUsedTotal, Is.Zero);
            Assert.That(host.BlockTree.Head!.Hash, Is.EqualTo(block.Hash));
        }
    }

    /// <summary>
    /// The controls for the purge above: a purgeExpired call from anyone but the protocol sender is not the protocol purge, so it pays its
    /// calldata floor like an ordinary call below its floor, and both are refused.
    /// </summary>
    [TestCase(true, TxErrorMessages.IntrinsicGasTooLow)]
    [TestCase(false, TxErrorMessages.IntrinsicGasTooLow)]
    public async Task Refuses_an_impostor_purge_and_an_ordinary_call_below_its_floor(bool impostor, string error)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block template = await host.Produce();
        byte[] data = ArkivPurge.Calldata(Keys800);
        if (!impostor) data[0] ^= 0xff;
        Transaction call = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(ArkivHost.ChainId)
            .WithTo(ArkivPurge.Arkiv)
            .WithData(data)
            .WithGasLimit(ArkivPurge.GasLimit)
            .WithMaxFeePerGas(10 * Unit.GWei)
            .WithMaxPriorityFeePerGas(0)
            .SignedAndResolved(ArkivHost.Ecdsa, Sender)
            .TestObject;
        Block block = ArkivHost.Craft(template, [template.Transactions[0], call]);

        PayloadStatusV1 status = await host.NewPayload(block);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(status.ValidationError, Does.Contain(error));
        }
    }

    // Blobs------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A type-3 transaction with an empty list of blob versioned hashes, its destination and blob fee cap set, imported
    /// through newPayloadV4. arkiv-reth v1.0.0 accepts the block, and so does the node. The pool's rule stays the stock
    /// one.
    /// </summary>
    [Test]
    public async Task Imports_a_blob_transaction_without_blobs()
    {
        await using ArkivHost host = await ArkivHost.Start();
        Transaction tx = BlobTx([]);
        Block block = await host.Produce(tx);
        Assert.That(block.Transactions, Does.Contain(tx), "the producer took it");

        await host.Import(block);
        TxReceipt receipt = host.Receipts(block).Single(r => r.TxHash == tx.Hash);
        Assert.That(host.Chain.TryGetResult(block.Hash!, out ArkivBlockResult result), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.BlobGasUsed, Is.Zero);
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(result.StateRoot, Is.EqualTo(block.StateRoot));
            Assert.That(host.TrieAccount(block.Header, Sender.Address), Is.EqualTo((true, result.Accounts.Single(a => a.Address == Sender.Address).Balance, 1UL)));
            Assert.That(host.Container.Resolve<ITxValidator>().IsWellFormed(tx, host.Spec(block)).Error, Is.EqualTo(TxErrorMessages.BlobTxMissingBlobs), "the pool's rule");
        }
    }

    /// <summary>A type-3 transfer from <see cref="Sender"/>'s first nonce carrying <paramref name="blobVersionedHashes"/>, at the fees the comparison with arkiv-reth used unless <paramref name="maxFeePerBlobGas"/> is given.</summary>
    private static Transaction BlobTx(byte[][] blobVersionedHashes, UInt256? maxFeePerBlobGas = null) => Build.A.Transaction
        .WithType(TxType.Blob)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(0)
        .WithTo(Recipient)
        .WithValue(1)
        .WithGasLimit(21_000)
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .WithMaxFeePerBlobGas(maxFeePerBlobGas ?? Unit.GWei)
        .WithBlobVersionedHashes(blobVersionedHashes)
        .SignedAndResolved(ArkivHost.Ecdsa, Sender)
        .TestObject;

    // Decoding---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A fee cap of 2^128 does not fit Arkiv's executor, which refuses the block as one it cannot decode; the
    /// node reports it invalid. A fee cap of 2^128 - 1 decodes and is refused for the sender's funds.
    /// </summary>
    [TestCase(false, "block rlp")]
    [TestCase(true, "funds")]
    public async Task A_fee_cap_wider_than_128_bits_is_an_invalid_block(bool fits, string error)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block template = await host.Produce();
        UInt256 feeCap = fits ? (UInt256.One << 128) - 1 : UInt256.One << 128;
        Transaction tx = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(ArkivHost.ChainId)
            .WithTo(Recipient)
            .WithValue(1)
            .WithGasLimit(21_000)
            .WithMaxFeePerGas(feeCap)
            .WithMaxPriorityFeePerGas(0)
            .SignedAndResolved(ArkivHost.Ecdsa, Sender)
            .TestObject;
        Block block = ArkivHost.Craft(template, [template.Transactions[0], tx]);

        PayloadStatusV1 status = await host.NewPayload(block);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(status.ValidationError, Does.Contain("Arkiv refused the block"));
            Assert.That(status.ValidationError, Does.Contain(error));
        }

        // The node goes on: the template imports.
        await host.Import(template);
    }

    // Budget-----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// With a byte budget below the protocol purge's size, the producer still puts the purge in (it is exempt), once,
    /// and a transfer from the pool, which is not, does not fit.
    /// </summary>
    [TestCase(0, false)]
    [TestCase(1024, true)]
    public async Task The_purge_is_exempt_from_the_byte_budget_and_pool_transactions_are_not(long budgetKilobytes, bool fits)
    {
        await using ArkivHost host = await ArkivHost.Start(blocks => blocks.BlockProductionMaxTxKilobytes = budgetKilobytes);
        Transaction transfer = Tx(TxType.EIP1559, 21_000);
        Assert.That(host.Container.Resolve<ITxPool>().SubmitTx(transfer, TxHandlingOptions.PersistentBroadcast), Is.EqualTo(AcceptTxResult.Accepted));

        Block block = await host.Produce();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions.Count(static tx => tx.SenderAddress == ArkivPurge.Sender), Is.EqualTo(1));
            Assert.That(block.Transactions[0].SenderAddress, Is.EqualTo(ArkivPurge.Sender));
            Assert.That(block.Transactions.Contains(transfer), Is.EqualTo(fits));
        }
        await host.Import(block);
    }

    // Helpers ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A transfer (or, with <paramref name="create"/>, a creation) from <see cref="Sender"/>'s first nonce, at the
    /// fees the comparison with arkiv-reth used. A type-4 one carries the sender's signed delegation <paramref name="authorizations"/> times.
    /// </summary>
    private static Transaction Tx(TxType type, ulong gas, byte[]? data = null, AccessList? accessList = null, bool create = false, int authorizations = 1, Address? to = null)
    {
        TransactionBuilder<Transaction> builder = Build.A.Transaction
            .WithType(type)
            .WithChainId(ArkivHost.ChainId)
            .WithNonce(0)
            .WithTo(create ? null : to ?? Recipient)
            .WithValue(create ? 0 : 1)
            .WithData(data ?? [])
            .WithGasLimit(gas);
        builder = type is TxType.Legacy or TxType.AccessList
            ? builder.WithGasPrice(3 * Unit.GWei)
            : builder.WithMaxFeePerGas(10 * Unit.GWei).WithMaxPriorityFeePerGas(Unit.GWei);
        if (accessList is not null || type == TxType.AccessList) builder = builder.WithAccessList(accessList ?? AccessList.Empty);
        if (type == TxType.SetCode)
        {
            builder = builder.WithAuthorizationCode([.. Enumerable.Repeat(ArkivHost.Ecdsa.Sign(Sender, ArkivHost.ChainId, CodeAddress, 1), authorizations)]);
        }
        return builder.SignedAndResolved(ArkivHost.Ecdsa, Sender).TestObject;
    }

    /// <summary><paramref name="tx"/> after <paramref name="change"/>, signed again by <see cref="Sender"/> for <paramref name="chainId"/>.</summary>
    private static Transaction Changed(Transaction tx, Action<Transaction>? change = null, ulong chainId = ArkivHost.ChainId, bool eip155 = true)
    {
        change?.Invoke(tx);
        new EthereumEcdsa(chainId).Sign(Sender, tx, eip155);
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    /// <summary><paramref name="tx"/> under the other signature of its hash by the same key, which EIP-2 rules out.</summary>
    private static Transaction WithHighS(Transaction tx)
    {
        Signature low = tx.Signature!;
        UInt256 r = new(low.RAsSpan, isBigEndian: true);
        UInt256 s = new(low.SAsSpan, isBigEndian: true);
        tx.Signature = new Signature(r, SecP256k1Curve.N - s, low.V == 27 ? 28UL : 27UL);
        tx.Hash = tx.CalculateHash();
        return tx;
    }
}
