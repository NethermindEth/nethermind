// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Arkiv.Execution;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

[TestFixture]
public sealed class ArkivBlockValidatorTests
{
    private const ulong ChainId = TestBlockchainIds.ChainId;
    private static readonly IReleaseSpec Spec = Prague.Instance;
    private static readonly EthereumEcdsa Ecdsa = new(ChainId);

    [TestCase(TxType.AccessList)]
    [TestCase(TxType.EIP1559)]
    public void Accepts_typed_transfer_with_access_list_at_transfer_gas(TxType type)
    {
        Transaction transaction = BuildTypedTransfer(type);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
        }
    }

    [Test]
    public void Accepts_blob_transfer_with_access_list_at_transfer_gas()
    {
        Transaction transaction = BuildBlobTransfer();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
        }
    }

    [Test]
    public void Accepts_set_code_transfer_with_authorization_at_transfer_gas()
    {
        Transaction transaction = BuildSetCodeTransfer([new AuthorizationTuple(0, TestItem.AddressA, 0, 0, 0, 0)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
        }
    }

    [Test]
    public void Accepts_set_code_transfer_with_empty_authorization_list()
    {
        Transaction transaction = BuildSetCodeTransfer([]);

        Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.True);
    }

    /// <summary>Arkiv's own reason for the envelopes the stock rules let create; a type-4 creation keeps EIP-7702's.</summary>
    [TestCase(TxType.Legacy, ArkivBlockValidator.ContractCreationNotSupported)]
    [TestCase(TxType.AccessList, ArkivBlockValidator.ContractCreationNotSupported)]
    [TestCase(TxType.EIP1559, ArkivBlockValidator.ContractCreationNotSupported)]
    [TestCase(TxType.SetCode, TxErrorMessages.NotAllowedCreateTransaction)]
    public void Rejects_contract_creation_for_supported_transaction_types(TxType type, string error)
    {
        Transaction transaction = BuildContractCreation(type);

        Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).Error, Is.EqualTo(error));
    }

    /// <summary>The cases above under their earlier signature, each type with the reason it gets.</summary>
    [TestCase(TxType.Legacy)]
    [TestCase(TxType.AccessList)]
    [TestCase(TxType.EIP1559)]
    [TestCase(TxType.SetCode)]
    public void Rejects_contract_creation_for_supported_transaction_types(TxType type) =>
        Rejects_contract_creation_for_supported_transaction_types(
            type, type == TxType.SetCode ? TxErrorMessages.NotAllowedCreateTransaction : ArkivBlockValidator.ContractCreationNotSupported);

    [Test]
    public void Rejects_data_that_exceeds_transfer_gas()
    {
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithData([1])
            .WithAccessList(AccessList.Empty)
            .WithMaxFeePerGas(1)
            .WithMaxPriorityFeePerGas(1)
            .WithGasLimit(GasCostOf.Transaction)
            .SignedAndResolved()
            .TestObject;

        Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool(), Is.False);
    }

    [TestCase(0, 21_009UL, ExpectedResult = false)]
    [TestCase(0, 21_010UL, ExpectedResult = true)]
    [TestCase(1, 21_039UL, ExpectedResult = false)]
    [TestCase(1, 21_040UL, ExpectedResult = true)]
    public bool Floor_pricing_uses_Arkiv_data_tokens(byte data, ulong gasLimit)
    {
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.Legacy)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithData([data])
            .WithGasLimit(gasLimit)
            .SignedAndResolved()
            .TestObject;

        return new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).AsBool();
    }

    /// <summary>
    /// A block just large enough for an access-list transfer at Arkiv's price, also under EIP-7778, whose minimum block
    /// gas would add Ethereum's access-list charge.
    /// </summary>
    [Test]
    public void Validates_typed_transfer_through_Arkiv_block_validator([Values] bool eip7778)
    {
        TestSpecProvider specProvider = new(new OverridableReleaseSpec(Spec) { IsEip7778Enabled = eip7778 });
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        Block block = Build.A.Block
            .WithParent(parent)
            .WithGasLimit(GasCostOf.Transaction)
            .WithBlobGasUsed(0)
            .WithExcessBlobGas(0)
            .WithWithdrawals(Array.Empty<Withdrawal>())
            .WithTransactions(BuildTypedTransfer(TxType.AccessList))
            .TestObject;
        ArkivBlockValidator validator = new(specProvider, Always.Valid, Always.Valid, LimboLogs.Instance);

        Assert.That(validator.ValidateSuggestedBlock(block, parent, out string? error, validateHashes: false), Is.True, error);
    }

    [Test]
    public void Protocol_purge_requires_the_authenticated_envelope_and_block_nonce()
    {
        const ulong blockNumber = 1;
        Hash256[] keys = new Hash256[4_000];
        Array.Fill(keys, Hash256.Zero);
        Transaction matching = ArkivPurge.Create(ChainId, blockNumber, keys);
        matching.SenderAddress = TestItem.AddressA;
        Transaction nearMatch = ArkivPurge.Create(ChainId, blockNumber + 1, keys);
        ArkivTransactionValidator validator = new(ChainId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ArkivPurge.IsProtocolPurge(matching, Ecdsa, blockNumber), Is.True);
            Assert.That(ArkivPurge.IsProtocolPurge(nearMatch, Ecdsa, blockNumber), Is.False);
            Assert.That(
                validator.IsWellFormedForBlock(matching, Spec, 30_000_000, blockNumber).AsBool(),
                Is.True);
            Assert.That(
                validator.IsWellFormedForBlock(nearMatch, Spec, 30_000_000, blockNumber).Error,
                Is.EqualTo(TxErrorMessages.IntrinsicGasTooLow));
            Assert.That(matching.SenderAddress, Is.EqualTo(ArkivPurge.Sender));
        }
    }

    /// <summary>
    /// A purge that differs from the block's in one field is not the protocol purge, though the protocol key signed it;
    /// nor is the block's own envelope signed with another key.
    /// </summary>
    [TestCase("none", ExpectedResult = true)]
    [TestCase("type", ExpectedResult = false)]
    [TestCase("chain id", ExpectedResult = false)]
    [TestCase("nonce", ExpectedResult = false)]
    [TestCase("destination", ExpectedResult = false)]
    [TestCase("selector", ExpectedResult = false)]
    [TestCase("gas limit", ExpectedResult = false)]
    [TestCase("max fee", ExpectedResult = false)]
    [TestCase("tip", ExpectedResult = false)]
    [TestCase("value", ExpectedResult = false)]
    [TestCase("access list", ExpectedResult = false)]
    [TestCase("blob hashes", ExpectedResult = false)]
    [TestCase("authorizations", ExpectedResult = false)]
    [TestCase("signer", ExpectedResult = false)]
    public bool Protocol_purge_differs_in_no_field(string difference)
    {
        const ulong blockNumber = 1;
        Transaction purge = ArkivPurge.Create(ChainId, blockNumber, ManyKeys(1));
        EthereumEcdsa signing = difference == "chain id" ? new(ChainId + 1) : Ecdsa;
        switch (difference)
        {
            case "type": purge.Type = TxType.SetCode; purge.AuthorizationList = []; break;
            case "nonce": purge.Nonce++; break;
            case "destination": purge.To = TestItem.AddressB; break;
            case "selector": purge.Data = (byte[])[.. purge.Data.Span[..3], 0, .. purge.Data.Span[4..]]; break;
            case "gas limit": purge.GasLimit++; break;
            case "max fee": purge.DecodedMaxFeePerGas -= 1; break;
            case "tip": purge.GasPrice = 1; break;
            case "value": purge.Value = 1; break;
            case "access list": purge.AccessList = new AccessList.Builder().AddAddress(TestItem.AddressC).Build(); break;
            case "blob hashes": purge.BlobVersionedHashes = [new byte[32]]; break;
            case "authorizations": purge.AuthorizationList = [new AuthorizationTuple(0, TestItem.AddressA, 0, 0, 0, 0)]; break;
        }
        signing.Sign(difference == "signer" ? TestItem.PrivateKeyA : ArkivProducerTests.PurgeKey, purge);

        Assert.That(Ecdsa.Verify(ArkivPurge.Sender, purge), Is.EqualTo(difference != "signer"), "signed by the protocol key");
        return ArkivPurge.IsProtocolPurge(purge, Ecdsa, blockNumber);
    }

    /// <summary>
    /// The protocol purge's gas limit is fixed at 1 000 000, below the calldata floor of a purge naming 800 keys,
    /// and arkiv-reth v1.0.0 accepts such a block, the purge halting out of gas inside it.
    /// </summary>
    [Test]
    public void Accepts_protocol_purge_below_its_calldata_floor()
    {
        Transaction purge = ArkivPurge.Create(ChainId, 1, ManyKeys(800));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purge.GasLimit, Is.LessThan(CalldataFloor(purge.Data.Span)));
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormedForBlock(purge, Spec, 30_000_000, 1).AsBool(), Is.True);
        }
    }

    /// <summary>
    /// The controls for the purge above: below its calldata floor only the exact protocol purge is taken; every other call is refused, a
    /// user's purgeExpired call to the Arkiv address included.
    /// </summary>
    [TestCase("0xad9e3f1c", "0x4400000000000000000000000000000000000044", TestName = "purgeExpired from a user to the Arkiv address")]
    [TestCase("0xad9e3f1c", "0x0000000000000000000000000000000000000045", TestName = "purgeExpired to another address")]
    [TestCase("0x12345678", "0x4400000000000000000000000000000000000044", TestName = "another call to the Arkiv address")]
    [TestCase("0xad9e3f", "0x4400000000000000000000000000000000000044", TestName = "a truncated selector to the Arkiv address")]
    public void Refuses_other_calls_below_their_calldata_floor(string selector, string to)
    {
        byte[] data = [.. Bytes.FromHexString(selector), .. ArkivPurge.Calldata(ManyKeys(800)).AsSpan(4)];
        Transaction call = BuildCall(new Address(to), data);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.GasLimit, Is.LessThan(CalldataFloor(data)));
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormedForBlock(call, Spec, 30_000_000, 1).Error, Is.EqualTo(TxErrorMessages.IntrinsicGasTooLow));
        }
    }

    /// <summary>
    /// Type-3 transactions whose blob versioned hashes have the given versions, their destination and blob fee cap set.
    /// arkiv-reth v1.0.0 accepts a block carrying one; Nethermind's stock rule, which the pool keeps, refuses it.
    /// </summary>
    [TestCase(new byte[0])]
    [TestCase(new byte[] { 0 })]
    [TestCase(new byte[] { 1, 2 })]
    public void Accepts_blob_hash_lists_the_stock_rule_refuses(byte[] versions)
    {
        Transaction transaction = BuildBlobTransaction([.. versions.Select(BlobHash)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec).Error, Is.Null);
            Assert.That(new TxValidator(ChainId).IsWellFormed(transaction, Spec).Error,
                Is.EqualTo(versions.Length == 0 ? TxErrorMessages.BlobTxMissingBlobs : TxErrorMessages.InvalidBlobVersionedHashVersion));
        }
    }

    /// <summary>
    /// Rabdi's chain spec allows nine blobs a block, as arkiv-reth v1.0.0 does; the dev genesis of the other tests
    /// names no blob schedule, which leaves Nethermind at Cancun's six.
    /// </summary>
    [Test]
    public void Rabdi_blocks_carry_up_to_nine_blobs()
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(RabdiFixture.GenesisFile);

        Assert.That(new ChainSpecBasedSpecProvider(chainSpec).GetFinalSpec().MaxBlobCount, Is.EqualTo(9));
    }

    /// <summary>The controls for the hash lists above: the other blob field checks are the stock ones.</summary>
    [TestCase("no destination", TxErrorMessages.TxMissingTo)]
    [TestCase("no blob fee cap", null)]
    [TestCase("no blob list", null)]
    [TestCase("more blobs than a transaction may carry", null)]
    public void Refuses_blob_transactions_the_stock_rules_refuse(string shape, string? expected)
    {
        Transaction transaction = shape switch
        {
            "no destination" => BuildBlobTransaction([], static tx => tx.To = null),
            "no blob fee cap" => BuildBlobTransaction([], static tx => tx.MaxFeePerBlobGas = null),
            "no blob list" => BuildBlobTransaction([], static tx => tx.BlobVersionedHashes = null),
            _ => BuildBlobTransaction([.. Enumerable.Repeat(BlobHash(1), (int)Spec.MaxBlobsPerTx + 1)]),
        };

        ValidationResult stock = new TxValidator(ChainId).IsWellFormed(transaction, Spec);
        ValidationResult arkiv = new ArkivTransactionValidator(ChainId).IsWellFormed(transaction, Spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stock.AsBool(), Is.False);
            Assert.That(arkiv.Error, Is.EqualTo(stock.Error));
            if (expected is not null) Assert.That(arkiv.Error, Is.EqualTo(expected));
        }
    }

    private static byte[] BlobHash(byte version) => [version, .. new byte[31]];

    private static Hash256[] ManyKeys(int count) => [.. Enumerable.Repeat(new Hash256(Enumerable.Repeat((byte)1, 32).ToArray()), count)];

    /// <summary>EIP-7623's floor for <paramref name="data"/>: what a call carrying it must pay at least.</summary>
    private static ulong CalldataFloor(ReadOnlySpan<byte> data)
    {
        ulong tokens = 0;
        foreach (byte value in data) tokens += value == 0 ? 1UL : 4UL;
        return GasCostOf.Transaction + tokens * 10;
    }

    /// <summary>A user's EIP-1559 call with the protocol purge's gas limit.</summary>
    private static Transaction BuildCall(Address to, byte[] data) => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ChainId)
        .WithTo(to)
        .WithData(data)
        .WithGasLimit(ArkivPurge.GasLimit)
        .WithMaxFeePerGas(1)
        .WithMaxPriorityFeePerGas(0)
        .SignedAndResolved()
        .TestObject;

    /// <summary>
    /// A signed blob transfer carrying <paramref name="blobVersionedHashes"/>, then changed by <paramref name="change"/>:
    /// a blob transaction without a blob fee cap or a hash list has no encoding to sign.
    /// </summary>
    private static Transaction BuildBlobTransaction(byte[][] blobVersionedHashes, Action<Transaction>? change = null)
    {
        Transaction transaction = Build.A.Transaction
            .WithType(TxType.Blob)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(GasCostOf.Transaction)
            .WithMaxFeePerGas(1)
            .WithMaxPriorityFeePerGas(1)
            .WithMaxFeePerBlobGas(Unit.GWei)
            .WithBlobVersionedHashes(blobVersionedHashes)
            .SignedAndResolved()
            .TestObject;
        change?.Invoke(transaction);
        return transaction;
    }

    private static Transaction BuildTypedTransfer(TxType type)
    {
        TransactionBuilder<Transaction> builder = Build.A.Transaction
            .WithType(type)
            .WithChainId(ChainId)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(GasCostOf.Transaction)
            .WithAccessList(new AccessList.Builder().AddAddress(TestItem.AddressC).Build());

        if (type == TxType.EIP1559)
        {
            builder.WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(1);
        }

        return builder.SignedAndResolved().TestObject;
    }

    private static Transaction BuildBlobTransfer() => Build.A.Transaction
        .WithType(TxType.Blob)
        .WithChainId(ChainId)
        .WithTo(TestItem.AddressB)
        .WithGasLimit(GasCostOf.Transaction)
        .WithMaxFeePerGas(1)
        .WithMaxPriorityFeePerGas(1)
        .WithMaxFeePerBlobGas(1)
        .WithBlobVersionedHashes(1)
        .WithAccessList(new AccessList.Builder().AddAddress(TestItem.AddressC).Build())
        .SignedAndResolved()
        .TestObject;

    private static Transaction BuildContractCreation(TxType type)
    {
        TransactionBuilder<Transaction> builder = Build.A.Transaction
            .WithType(type)
            .WithChainId(ChainId)
            .WithTo(null)
            .WithData(Array.Empty<byte>())
            .WithGasLimit(100_000);

        if (type is TxType.AccessList)
        {
            builder.WithAccessList(AccessList.Empty);
        }

        if (type is TxType.EIP1559 or TxType.SetCode)
        {
            builder.WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(1);
        }

        if (type is TxType.SetCode)
        {
            builder.WithAuthorizationCode(Array.Empty<AuthorizationTuple>());
        }

        return builder.SignedAndResolved().TestObject;
    }

    private static Transaction BuildSetCodeTransfer(AuthorizationTuple[] authorizations) => Build.A.Transaction
        .WithType(TxType.SetCode)
        .WithChainId(ChainId)
        .WithTo(TestItem.AddressB)
        .WithGasLimit(GasCostOf.Transaction)
        .WithMaxFeePerGas(1)
        .WithMaxPriorityFeePerGas(1)
        .WithAuthorizationCode(authorizations)
        .SignedAndResolved()
        .TestObject;
}
