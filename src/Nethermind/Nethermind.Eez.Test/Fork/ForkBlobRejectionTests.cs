// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Spec;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkBlobRejectionTests
{
    private const ulong F = ForkChainFixture.ForkNumber;
    private const ulong Timestamp = ForkChainFixture.FirstEraTimestamp - 100;
    private static readonly EezChainRules Rules = ForkChainFixture.Rules();

    private IContainer _node = null!;
    private ISpecProvider _specs = null!;
    private EezSpecChangeTxValidator _validator = null!;
    private BasicTestBlockchain? _chain;

    [SetUp]
    public void SetUp()
    {
        _node = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
            .AddModule(EezTestProfiles.CreateModule(new EezConfig(), Rules))
            .Build();
        _specs = _node.Resolve<ISpecProvider>();
        _validator = (EezSpecChangeTxValidator)_node.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey);
    }

    [TearDown]
    public void TearDown()
    {
        _chain?.Dispose();
        _node.Dispose();
    }

    [Test]
    public void Pool_BlobTx_HeadBelowF_Accepted([Values] bool decorated)
    {
        Transaction blob = BlobTransaction(_specs.ChainId);
        IReleaseSpec belowF = Decorate(HeadSpec(F - 1), decorated);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_validator.IsWellFormed(blob, belowF).AsBool(), Is.True, "the legacy chain still takes blob transactions");
            Assert.That(_validator.IsWellFormedAfterFullValidation(blob, belowF).AsBool(), Is.True, "the legacy chain still takes blob transactions");
            Assert.That(_validator.IsWellFormedLight(new LightTransaction(blob), belowF).AsBool(), Is.True, "a stored blob transaction stays below F");
        }
    }

    [Test]
    public void Pool_BlobTx_HeadAtF_Rejected([Values] bool decorated)
    {
        Transaction blob = BlobTransaction(_specs.ChainId);
        Transaction frame = new() { Type = TxType.FrameTx, ChainId = _specs.ChainId, BlobVersionedHashes = [new byte[32]] };
        IReleaseSpec atF = Decorate(HeadSpec(F), decorated);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(atF is EezReleaseSpec, Is.EqualTo(!decorated), "precondition: the decorator hides the era spec type");
            Assert.That(_validator.IsWellFormed(blob, atF).Error, Is.EqualTo(EezSpecChangeTxValidator.BlobTransactionNotAllowed), "the next block is the first era block");
            Assert.That(_validator.IsWellFormedAfterFullValidation(blob, atF).Error, Is.EqualTo(EezSpecChangeTxValidator.BlobTransactionNotAllowed),
                "the pool calls only this method after the block-import validator accepted the transaction");
            Assert.That(_validator.IsWellFormedLight(new LightTransaction(blob), atF).Error, Is.EqualTo(EezSpecChangeTxValidator.BlobTransactionNotAllowed),
                "a blob transaction stored before the fork is not revived and block building does not select it");
            Assert.That(_validator.IsWellFormed(frame, atF).Error, Is.EqualTo(EezSpecChangeTxValidator.BlobTransactionNotAllowed),
                "blobs are refused whatever transaction type carries them");
        }
    }

    [Test]
    public void MainTxValidator_BlobTx_ValidUnderLegacySpecRefusedUnderEraSpec()
    {
        ITxValidator validator = _node.Resolve<ITxValidator>();
        Transaction blobTx = MempoolBlobTransaction(_specs.ChainId).Transaction;
        IReleaseSpec forkBlock = _specs.GetSpec(new ForkActivation(F, Timestamp));
        IReleaseSpec firstEraBlock = _specs.GetSpec(new ForkActivation(F + 1, ForkChainFixture.FirstEraTimestamp));

        ValidationResult legacy = validator.IsWellFormed(blobTx, forkBlock, 0, TxValidationOptions.SkipBlobProofs);
        ValidationResult era = validator.IsWellFormed(blobTx, firstEraBlock, 0, TxValidationOptions.SkipBlobProofs);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator, Is.TypeOf<EezBlobFirstTxValidator>(), "precondition: the node's main transaction validator runs the EEZ blob rule first");
            Assert.That(legacy.AsBool(), Is.True, $"a blob transaction under the legacy spec of F stays valid for trace and replay: {legacy.Error}");
            Assert.That(era.Error, Is.EqualTo(EezSpecChangeTxValidator.BlobTransactionNotAllowed), "the era spec gets the EEZ refusal, not the blob gas limit error");
        }
    }

    [Test]
    public void EraSpec_BlobGasPerTx_IsZeroLikeItsBlobLimit()
    {
        IReleaseSpec forkBlock = _specs.GetSpec(new ForkActivation(F, Timestamp));
        IReleaseSpec firstEraBlock = _specs.GetSpec(new ForkActivation(F + 1, ForkChainFixture.FirstEraTimestamp));
        Transaction blobTx = Build.A.Transaction.WithShardBlobTxTypeAndFields(spec: Prague.Instance).WithChainId(_specs.ChainId).WithTo(TestItem.AddressC)
            .SignedAndResolved(new EthereumEcdsa(_specs.ChainId), TestItem.PrivateKeyA).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkBlock.GasCosts.MaxBlobGasPerTx, Is.Not.Zero, "the fork block keeps its legacy gas costs");
            Assert.That(firstEraBlock.GasCosts.MaxBlobGasPerTx, Is.Zero, "the era gas costs follow the era blob limit");
            Assert.That(MaxBlobCountBlobTxValidator.Instance.IsWellFormed(blobTx, forkBlock).AsBool(), Is.True, "precondition: the legacy spec takes the blob");
            Assert.That(MaxBlobCountBlobTxValidator.Instance.IsWellFormed(blobTx, firstEraBlock).AsBool(), Is.False, "the blob gas check refuses it under the era spec");
        }
    }

    [Test]
    public void HeadSpec_AtF_IsTheFirstEraBlockSpec()
    {
        IReleaseSpec forkBlock = _specs.GetSpec(new ForkActivation(F, Timestamp));
        IReleaseSpec firstEraBlock = _specs.GetSpec(new ForkActivation(F + 1, ForkChainFixture.FirstEraTimestamp));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkBlock.MaxBlobsPerTx, Is.Not.Zero, "the fork block keeps its legacy spec");
            Assert.That(firstEraBlock.MaxBlobsPerTx, Is.Zero, "precondition: the first era block runs under the era spec");
            Assert.That(HeadSpec(F - 1), Is.SameAs(_specs.GetSpec(new ForkActivation(F - 1, Timestamp))), "below F the head spec is the head's own");
            Assert.That(HeadSpec(F), Is.SameAs(firstEraBlock), "at F the pool takes only what the first era block can include");
            Assert.That(HeadSpec(F + 1), Is.SameAs(firstEraBlock), "above F the head spec is the head's own era spec");
        }
    }

    [Test]
    public void Pool_Fingerprint_NamesTheForkBlock()
    {
        string plain = new EezSpecChangeTxValidator(_specs.ChainId).PersistenceFingerprint;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_validator.PersistenceFingerprint, Is.EqualTo($"{plain}|fork:{F}:{ForkChainFixture.Hash}"),
                "a pool validated under another fork block revalidates its stored transactions");
            Assert.That(new EezSpecChangeTxValidator(_specs.ChainId, EezChainRules.Rollup0).PersistenceFingerprint, Is.EqualTo(plain),
                "a chain without a fork keeps its stored marker");
        }
    }

    [Test]
    public void Block_F_WithBlobTxWithdrawalsAndBeaconRoot_Valid()
    {
        Block f = Build.A.Block.WithNumber(F).WithTransactions(BlobTransaction(_specs.ChainId)).WithWithdrawals(1)
            .WithBlobGasUsed(Eip4844Constants.GasPerBlob).WithExcessBlobGas(0).WithParentBeaconBlockRoot(Keccak.Compute("legacy beacon root")).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BlockValidator(Rules).ValidateSuggestedBlock(f, Parent(F), out string? error), Is.True, $"the fork block is a legacy block: {error}");
            Assert.That(BlockValidator(Rules).ValidateBodyAgainstHeader(f.Header, f.Body, out string? bodyError), Is.True, $"the fork block's body is legacy: {bodyError}");
        }
    }

    [TestCase(F + 1, TestName = "Block_N_WithBlobTx_Invalid")]
    [TestCase(F + 2, TestName = "Block_N1_WithBlobTx_Invalid")]
    public void Block_Era_WithBlobTx_Invalid(ulong number)
    {
        Block block = Build.A.Block.WithNumber(number).WithDifficulty(0).WithNonce(0).WithTransactions(BlobTransaction(_specs.ChainId)).WithWithdrawals(0)
            .WithBlobGasUsed(Eip4844Constants.GasPerBlob).WithExcessBlobGas(0).WithParentBeaconBlockRoot(Keccak.Zero).TestObject;

        bool valid = BlockValidator(Rules).ValidateSuggestedBlock(block, Parent(number), out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False, "an era block carries no blob transaction");
            Assert.That(error, Is.EqualTo(EezBlockValidator.BlobTransactionNotAllowed), "the blob rule, not another check, refuses it");
        }
    }

    [Test]
    public void Block_N_TxWithNonEmptyBlobHashes_Invalid()
    {
        Transaction frame = new() { Type = TxType.FrameTx, BlobVersionedHashes = [new byte[32]] };
        Block block = Build.A.Block.WithNumber(F + 1).WithDifficulty(0).WithNonce(0).WithTransactions(frame).WithWithdrawals(0).WithParentBeaconBlockRoot(Keccak.Zero).TestObject;

        bool valid = BlockValidator(Rules).ValidateSuggestedBlock(block, Parent(F + 1), out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False, "an era block carries no blob versioned hashes");
            Assert.That(error, Is.EqualTo(EezBlockValidator.BlobTransactionNotAllowed), "the blob rule, not another check, refuses it");
        }
    }

    [Test]
    public void Block_N_WithWithdrawalsOrBeaconRoot_Invalid()
    {
        Block withdrawing = Build.A.Block.WithNumber(F + 1).WithDifficulty(0).WithNonce(0).WithWithdrawals(1).WithBlobGasUsed(0).WithExcessBlobGas(0)
            .WithParentBeaconBlockRoot(Keccak.Zero).TestObject;
        Block beaconRoot = Build.A.Block.WithNumber(F + 1).WithDifficulty(0).WithNonce(0).WithWithdrawals(0).WithBlobGasUsed(0).WithExcessBlobGas(0)
            .WithParentBeaconBlockRoot(Keccak.Compute("beacon")).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BlockValidator(Rules).ValidateBodyAgainstHeader(withdrawing.Header, withdrawing.Body, out string? withdrawalsError), Is.False, "an era block mints no withdrawals");
            Assert.That(withdrawalsError, Is.EqualTo(EezBlockValidator.WithdrawalsNotAllowed), "the withdrawals rule refuses it");
            Assert.That(BlockValidator(Rules).ValidateSuggestedBlock(withdrawing, Parent(F + 1), out string? suggestedError), Is.False, "an era block mints no withdrawals");
            Assert.That(suggestedError, Is.EqualTo(EezBlockValidator.WithdrawalsNotAllowed), "the withdrawals rule refuses it");
            Assert.That(BlockValidator(Rules).ValidateBodyAgainstHeader(beaconRoot.Header, beaconRoot.Body, out string? beaconError), Is.False, "an era block commits to no beacon root");
            Assert.That(beaconError, Is.EqualTo(EezBlockValidator.ConsensusLayerFieldsNotAllowed), "the consensus layer rule refuses it");
        }
    }

    [TestCase(F, true, TestName = "NativeGroups_AtF_NotChecked")]
    [TestCase(F + 1, false, TestName = "NativeGroups_AtN_Checked")]
    public void NativeGroups_OnlyInTheEra(ulong number, bool valid)
    {
        Transaction systemSender = Build.A.Transaction.WithChainId(_specs.ChainId).SignedAndResolved(new EthereumEcdsa(_specs.ChainId), TestItem.PrivateKeyB).TestObject;
        systemSender.SenderAddress = Address.SystemUser;
        Block block = Build.A.Block.WithNumber(number).WithDifficulty(0).WithNonce(0).WithTransactions(systemSender).WithWithdrawals(0)
            .WithBlobGasUsed(0).WithExcessBlobGas(0).WithParentBeaconBlockRoot(Keccak.Zero).TestObject;

        bool accepted = BlockValidator(Rules).ValidateBodyAgainstHeader(block.Header, block.Body, out string? error);
        bool suggested = BlockValidator(Rules).ValidateSuggestedBlock(block, Parent(number), out string? suggestedError);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.EqualTo(valid), error);
            Assert.That(error, valid ? Is.Null : Does.Contain("system sender"), "native groups are an era rule");
            Assert.That(suggested, Is.EqualTo(valid), suggestedError);
            Assert.That(suggestedError, valid ? Is.Null : Does.Contain("system sender"), "native groups are an era rule for a suggested block too");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Pool_PendingBlobTx_DroppedWhenHeadReachesF()
    {
        await StartForkNode(2);
        MempoolTransaction blob = MempoolBlobTransaction(_chain!.SpecProvider.ChainId);
        Assert.That(_chain.TxPool.SubmitTx(blob, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted), "precondition: the pool takes a blob transaction below F");

        ImportUnprocessed(1);
        Assert.That(_chain.TxPool.GetPendingBlobTransactionsCount(), Is.EqualTo(1), "the blob transaction stays pending while the head is below F");
        ImportUnprocessed(2);

        Assert.That(() => _chain.TxPool.GetPendingBlobTransactionsCount(), Is.Zero.After(10_000, 50), "the pool drops pending blob transactions when the head reaches F");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task SendRawTransaction_Blob_AfterF_Rejected([Values] bool decorated)
    {
        await StartForkNode(0, decorated);
        MempoolTransaction blob = MempoolBlobTransaction(_chain!.SpecProvider.ChainId);
        IEthRpcModule eth = _chain.Container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        byte[] raw = MempoolTxDecoder.Instance.Encode(blob, RlpBehaviors.SkipTypedWrapping);
        IReleaseSpec headSpec = _chain.Container.Resolve<IChainHeadSpecProvider>().GetCurrentHeadSpec();

        ResultWrapper<Hash256> result = await eth.eth_sendRawTransaction(raw);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(headSpec is EezReleaseSpec, Is.EqualTo(!decorated), "precondition: the decorator hides the era spec type");
            Assert.That(headSpec.MaxBlobsPerTx, Is.Zero, "the head spec at F is an era spec");
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure), "eth_sendRawTransaction refuses a blob transaction at F");
            Assert.That(result.Result.Error, Does.Contain(EezSpecChangeTxValidator.BlobTransactionNotAllowed), "the pool's blob rule refuses it");
            Assert.That(_chain.TxPool.GetPendingBlobTransactionsCount(), Is.Zero, "nothing reaches the pool");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Producer_NotRevalidatedPool_SelectsNoBlobTx()
    {
        await StartForkNode(0);
        ulong chainId = _chain!.SpecProvider.ChainId;
        MempoolTransaction blob = MempoolBlobTransaction(chainId);
        Transaction frame = new()
        {
            Type = TxType.FrameTx,
            ChainId = chainId,
            BlobVersionedHashes = [new byte[32]],
            SenderAddress = TestItem.AddressD,
            GasLimit = 21_000,
            DecodedMaxFeePerGas = 10.GWei,
            GasPrice = 1.GWei,
            Hash = Keccak.Compute("frame"),
        };
        Transaction transfer = Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(chainId).WithTo(TestItem.AddressC).WithMaxFeePerGas(10.GWei)
            .WithMaxPriorityFeePerGas(1.GWei).WithGasLimit(21_000).SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyC).TestObject;
        ITxPool pool = Substitute.For<ITxPool>();
        pool.GetPendingForProduction(Arg.Any<BlockHeader>(), Arg.Any<bool>(), Arg.Any<UInt256>()).Returns(new PendingTransactionsView(
            new Dictionary<AddressAsKey, MempoolTransaction[]> { [frame.SenderAddress!] = [frame], [transfer.SenderAddress!] = [transfer] },
            new Dictionary<AddressAsKey, MempoolTransaction[]> { [blob.SenderAddress!] = [blob] },
            false));
        BlockHeader f = _chain.BlockTree.Head!.Header;
        BlockHeader n = Build.A.BlockHeader.WithParent(f).WithTimestamp(f.Timestamp + ForkChainFixture.BlockTimeSeconds).WithGasLimit(ForkChainFixture.EraGasLimit).TestObject;
        using ILifetimeScope scope = _chain.Container.BeginLifetimeScope(builder => builder
            .AddSingleton(pool)
            .AddSingleton<IBlockProducerTxSourceFactory, TxPoolTxSourceFactory>());

        Transaction[] selected = scope.Resolve<IBlockProducerTxSourceFactory>().Create().GetTransactions(f, n, n.GasLimit).Select(static t => t.Transaction).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected, Does.Contain(transfer), "precondition: the producer selects an ordinary transaction from the same pool");
            Assert.That(selected, Does.Not.Contain(blob.Transaction), "block building never selects a blob transaction for an era block");
            Assert.That(selected, Does.Not.Contain(frame), "block building never selects a transaction with blob versioned hashes for an era block");
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Node_BlockAtNWithBlobTx_Invalid()
    {
        await StartForkNode(0);
        BlockHeader f = _chain!.BlockTree.Head!.Header;
        Block n = Build.A.Block.WithParent(f).WithDifficulty(0).WithNonce(0).WithTransactions(BlobTransaction(_chain.SpecProvider.ChainId)).TestObject;

        bool valid = _chain.Container.Resolve<IBlockValidator>().ValidateSuggestedBlock(n, f, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False, "the node refuses a first era block with a blob transaction");
            Assert.That(error, Is.EqualTo(EezBlockValidator.BlobTransactionNotAllowed), "the node's block validator applies the era blob rule");
        }
    }

    private async Task StartForkNode(ulong fork, bool decorated = false)
    {
        await KzgPolynomialCommitments.InitializeAsync();
        EezChainRules rules = ForkChainFixture.Rules().WithFork(ForkChainFixture.Anchor with { Number = fork });
        ConcurrentDictionary<IReleaseSpec, IReleaseSpec> wrapped = new();
        _chain = await BasicTestBlockchain.Create(builder =>
        {
            builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance) { AllowTestChainOverride = false })
                .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = false })
                .AddModule(EezTestProfiles.CreateModule(new EezConfig(), rules));
            if (decorated)
                builder.AddDecorator<ISpecProvider>((_, inner) => new OverridableSpecProvider(inner, spec => wrapped.GetOrAdd(spec, static s => new WrappedSpec(s))));
        });
    }

    private void ImportUnprocessed(ulong number)
    {
        Block parent = _chain!.BlockTree.Head!;
        Block block = Build.A.Block.WithParent(parent).WithNumber(number).WithTimestamp(parent.Timestamp + 1).WithStateRoot(parent.StateRoot!).TestObject;
        _chain.BlockTree.SuggestBlock(block, BlockTreeSuggestOptions.None);
        _chain.BlockTree.TryUpdateMainChain(block.Header, true, true);
    }

    private IReleaseSpec HeadSpec(ulong head)
    {
        IBlockFinder blockFinder = Substitute.For<IBlockFinder>();
        blockFinder.FindBestSuggestedHeader().Returns(Build.A.BlockHeader.WithNumber(head).WithTimestamp(head > F ? ForkChainFixture.FirstEraTimestamp : Timestamp).TestObject);
        return new ForkHeadSpecProvider(new ChainHeadSpecProvider(_specs, blockFinder), blockFinder, Rules.Fork!).GetCurrentHeadSpec();
    }

    private static IReleaseSpec Decorate(IReleaseSpec spec, bool decorated) => decorated ? new WrappedSpec(spec) : spec;

    private static Transaction BlobTransaction(ulong chainId) => MempoolBlobTransaction(chainId).Transaction;

    private static MempoolTransaction MempoolBlobTransaction(ulong chainId) =>
        Build.A.Transaction.WithShardBlobTxTypeAndFields(spec: Prague.Instance).WithChainId(chainId).WithTo(TestItem.AddressC)
            .WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(1.GWei).WithMaxFeePerBlobGas(10.GWei).WithGasLimit(21_000)
            .SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyB).MempoolTestObject;

    private static BlockHeader Parent(ulong number) => Build.A.BlockHeader.WithNumber(number - 1).TestObject;

    private EezBlockValidator BlockValidator(EezChainRules rules) =>
        new Rollup0NativeBlockValidator(Always.Valid, Always.Valid, Always.Valid, _specs, LimboLogs.Instance, rules);

    private sealed class WrappedSpec(IReleaseSpec spec) : ReleaseSpecDecorator(spec);
}
