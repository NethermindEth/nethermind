// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc.Modules.Proof;
using Nethermind.Logging;
using Nethermind.Optimism.CL;
using Nethermind.Optimism.CL.P2P;
using Nethermind.Optimism.Rpc;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Test.ChainSpecStyle;
using Nethermind.TxPool;
using NSubstitute;
using IIPResolver = Nethermind.Network.IIPResolver;
using NUnit.Framework;

namespace Nethermind.Optimism.Test;

[Parallelizable(ParallelScope.All)]
public class OptimismModuleTests
{
    [Test]
    public void Invalid_cl_p2p_host_reports_the_configuration_key()
    {
        OptimismConfig config = new() { ClP2PHost = "localhost" };
        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        using OptimismCLP2P p2p = new(
            Substitute.For<IExecutionEngineManager>(),
            10,
            [],
            config,
            TestItem.AddressA,
            Substitute.For<ITimestamper>(),
            ipResolver,
            LimboLogs.Instance);

        Assert.That(
            async () => await p2p.Run(CancellationToken.None),
            Throws.TypeOf<InvalidConfigurationException>()
                .With.Message.Contains($"{nameof(IOptimismConfig)}.{nameof(IOptimismConfig.ClP2PHost)}"));
    }

    [TestCase(true, TestName = "CL enabled registers the CL startup step")]
    [TestCase(false, TestName = "CL disabled skips the CL startup step")]
    public void ClEnabled_gates_cl_registration(bool clEnabled)
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };
        OptimismConfig config = new() { ClEnabled = clEnabled };

        ContainerBuilder builder = new();
        builder.RegisterModule(new OptimismModule(chainSpec, config));
        using IContainer container = builder.Build();

        bool clStepRegistered = container.Resolve<IEnumerable<StepInfo>>()
            .Any(step => step.StepType == typeof(StartOptimismCl));

        Assert.That(clStepRegistered, Is.EqualTo(clEnabled));
    }

    [Test]
    public void Payload_transaction_count_guard_is_disabled()
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };

        ContainerBuilder builder = new();
        builder.RegisterModule(new OptimismModule(chainSpec, new OptimismConfig()));
        using IContainer container = builder.Build();

        Assert.That(container.Resolve<Merge.Plugin.Data.PayloadTransactionCountGuard>(), Is.SameAs(Merge.Plugin.Data.PayloadTransactionCountGuard.Disabled));
    }

    [Test]
    public void Tracing_environment_replays_with_the_optimism_block_processor()
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };
        ContainerBuilder builder = new();
        builder.RegisterModule(new BlockProcessingModule(new InitConfig(), new BlocksConfig()));
        builder.RegisterModule(new OptimismModule(chainSpec, new OptimismConfig()));
        using IContainer container = builder.Build();
        IBlockValidationModule[] validationModules = container.Resolve<IBlockValidationModule[]>();

        // Configured like the debug and trace RPC environments.
        using ILifetimeScope tracingScope = container.BeginLifetimeScope(tracing => tracing
            .AddModule(validationModules)
            .AddModule(new TransactionTraceModule(validationModules)));

        tracingScope.ComponentRegistry.TryGetRegistration(
            new KeyedService(TransactionTraceModule.BlockProcessorKey, typeof(BlockProcessor)), out IComponentRegistration? registration);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracingScope.IsRegistered<TransactionTraceExecutor>(), Is.True, "the environment replays transaction prefixes");
            Assert.That(registration?.Activator.LimitType, Is.EqualTo(typeof(OptimismTransactionTraceBlockProcessor)));
        }
    }

    // The eth_sendTransaction tests wire their forwarding node the same way.
    [TestCase("http://localhost:8545", true, TestName = "Node that forwards to the sequencer has no transaction pool")]
    [TestCase("", false, TestName = "Empty sequencer URL keeps the transaction pool")]
    [TestCase(" ", false, TestName = "Blank sequencer URL keeps the transaction pool")]
    public void Sequencer_url_decides_whether_the_node_has_a_transaction_pool(string sequencerUrl, bool forwardsToSequencer)
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };
        ITxPool txPool = Substitute.For<ITxPool>();
        ContainerBuilder builder = new();
        builder.RegisterInstance(txPool).As<ITxPool>();
        builder.RegisterModule(new OptimismModule(chainSpec, new OptimismConfig { SequencerUrl = sequencerUrl }));
        using IContainer container = builder.Build();

        Assert.That(container.Resolve<ITxPool>(), Is.SameAs(forwardsToSequencer ? NullTxPool.Instance : txPool));
    }

    [Test]
    public void Proof_rpc_module_is_decorated_with_deposit_receipt_fields()
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };
        ContainerBuilder builder = new();
        builder.RegisterModule(new OptimismModule(chainSpec, new OptimismConfig()));
        builder.RegisterInstance(Substitute.For<IProofRpcModule>()).As<IProofRpcModule>();
        builder.RegisterInstance(Substitute.For<IReceiptFinder>()).Keyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        using IContainer container = builder.Build();

        Assert.That(container.Resolve<IProofRpcModule>(), Is.TypeOf<OptimismProofRpcModule>());
    }

    [Test]
    public void Receipt_finder_gives_no_stored_receipts_as_a_receipts_message_carries_them()
    {
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };
        IReceiptFinder inner = Substitute.For<IReceiptFinder>();
        inner.TryAppendNetworkReceipts(Arg.Any<BlockHeader>(), Arg.Any<bool>(), Arg.Any<ArrayPoolList<byte>>()).Returns(true);
        TxReceipt[] receipts = [Build.A.Receipt.TestObject];
        inner.Get(TestItem.KeccakA).Returns(receipts);
        ContainerBuilder builder = new();
        builder.RegisterInstance(inner).As<IReceiptFinder>();
        builder.RegisterModule(new OptimismModule(chainSpec, new OptimismConfig()));
        using IContainer container = builder.Build();
        IReceiptFinder receiptFinder = container.Resolve<IReceiptFinder>();
        using ArrayPoolList<byte> destination = new(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiptFinder.TryAppendNetworkReceipts(Build.A.BlockHeader.TestObject, withBloom: false, destination), Is.False);
            Assert.That(receiptFinder.Get(TestItem.KeccakA), Is.SameAs(receipts));
            inner.DidNotReceiveWithAnyArgs().TryAppendNetworkReceipts(Arg.Any<BlockHeader>(), Arg.Any<bool>(), Arg.Any<ArrayPoolList<byte>>());
        }
    }

    [Test]
    public void Receipt_finder_forwards_prefetch_to_inner_finder([Values(null, true, false)] bool? prefetchBodies)
    {
        PrefetchRecordingReceiptFinder inner = new();
        OptimismReceiptFinder receiptFinder = new(inner);
        (ulong Number, ValueHash256 Hash)[] blocks = [(3UL, TestItem.KeccakA.ValueHash256), (5UL, TestItem.KeccakB.ValueHash256)];

        if (prefetchBodies is { } flag)
        {
            receiptFinder.Prefetch(blocks, flag);
        }
        else
        {
            receiptFinder.Prefetch(blocks);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.LastBlocks, Is.EqualTo(blocks));
            Assert.That(inner.LastPrefetchBodies, Is.EqualTo(prefetchBodies));
        }
    }

    private sealed class PrefetchRecordingReceiptFinder : IReceiptFinder
    {
        public (ulong Number, ValueHash256 Hash)[]? LastBlocks { get; private set; }
        public bool? LastPrefetchBodies { get; private set; }

        public Hash256? FindBlockHash(Hash256 txHash) => null;
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => [];
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => [];
        public bool CanGetReceiptsByHash(ulong blockNumber) => true;
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            iterator = default;
            return false;
        }

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks)
        {
            LastBlocks = blocks.ToArray();
            LastPrefetchBodies = null;
        }

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, bool prefetchBodies)
        {
            LastBlocks = blocks.ToArray();
            LastPrefetchBodies = prefetchBodies;
        }
    }

    [Test]
    public void Spec_change_validator_preserves_pre_bedrock_legacy_validation()
    {
        const ulong chainId = 10;
        IOptimismReleaseSpec preBedrock = OptimismReleaseSpecSubstitute.Create();
        preBedrock.IsEip1559Enabled.Returns(false);
        IOptimismReleaseSpec postBedrock = OptimismReleaseSpecSubstitute.Create();
        postBedrock.IsEip1559Enabled.Returns(true);
        Transaction transaction = Build.A.Transaction
            .WithGasLimit(0)
            .SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyA)
            .TestObject;
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.ChainId.Returns(chainId);
        ChainSpec chainSpec = new()
        {
            EngineChainSpecParametersProvider = new TestChainSpecParametersProvider(new OptimismChainSpecEngineParameters())
        };
        ContainerBuilder builder = new();
        builder.RegisterInstance(new SpecChangeTxValidator(chainId))
            .Keyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey);
        builder.RegisterModule(new OptimismModule(chainSpec, new OptimismConfig()));
        builder.RegisterInstance(specProvider).As<ISpecProvider>();
        using IContainer container = builder.Build();
        ITxValidator validator = container.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey);
        string ethereumFingerprint = new SpecChangeTxValidator(chainId).PersistenceFingerprint;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validator, Is.TypeOf<OptimismSpecChangeTxValidator>());
            Assert.That(container.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey), Is.SameAs(validator));
            Assert.That(((ISpecChangeTxValidator)validator).PersistenceFingerprint, Does.Contain(ethereumFingerprint));
            Assert.That(validator.IsWellFormed(transaction, preBedrock).AsBool(), Is.True);
            Assert.That(validator.IsWellFormed(transaction, postBedrock).AsBool(), Is.False);
        }
    }

    [TestCase(TxType.Legacy, true, true, 1ul, false)]
    [TestCase(TxType.DepositTx, true, true, 1ul, false)]
    [TestCase(TxType.Legacy, true, true, 0ul, true)]
    [TestCase(TxType.DepositTx, true, true, 0ul, true)]
    [TestCase(TxType.Legacy, true, false, 1ul, true)]
    [TestCase(TxType.DepositTx, true, false, 1ul, true)]
    [TestCase(TxType.Legacy, false, true, 1ul, true)]
    [TestCase(TxType.DepositTx, false, true, 1ul, false)]
    public void Full_and_delta_validation_respect_optimism_gas_limit_cap(
        TxType transactionType,
        bool isEip1559Enabled,
        bool isEip7825Enabled,
        ulong gasLimitAboveCap,
        bool expected)
    {
        const ulong chainId = 10;
        OptimismReleaseSpec spec = new()
        {
            IsEip1559Enabled = isEip1559Enabled,
            IsEip7825Enabled = isEip7825Enabled
        };
        TransactionBuilder<Transaction> transactionBuilder = Build.A.Transaction
            .WithType(transactionType)
            .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap + gasLimitAboveCap)
            .WithSenderAddress(TestItem.AddressA);
        Transaction transaction = transactionType == TxType.Legacy
            ? transactionBuilder.SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyA).TestObject
            : transactionBuilder.TestObject;
        ITxValidator fullValidator = transactionType == TxType.DepositTx
            ? Always.Valid
            : new OptimismLegacyTxValidator(chainId);
        OptimismSpecChangeTxValidator specChangeValidator = new(chainId);
        ValidationResult specChangeResult = specChangeValidator.IsWellFormed(transaction, spec);
        ValidationResult admissionResult = fullValidator.IsWellFormed(transaction, spec);

        if (admissionResult)
        {
            admissionResult = specChangeValidator.IsWellFormedAfterFullValidation(transaction, spec);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(specChangeResult.AsBool, Is.EqualTo(expected));
            Assert.That(admissionResult.AsBool, Is.EqualTo(expected));
        }
    }

    [TestCase(false, ulong.MaxValue, null)]
    [TestCase(true, ulong.MaxValue - 1, null)]
    [TestCase(true, ulong.MaxValue, TxErrorMessages.NonceTooHigh)]
    public void Legacy_validation_respects_eip2681_nonce_cap_after_bedrock(
        bool isEip1559Enabled,
        ulong nonce,
        string? expectedError)
    {
        const ulong chainId = 10;
        OptimismReleaseSpec spec = new() { IsEip1559Enabled = isEip1559Enabled };
        Transaction transaction = Build.A.Transaction
            .WithNonce(nonce)
            .SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyA)
            .TestObject;

        ValidationResult result = new OptimismLegacyTxValidator(chainId).IsWellFormed(transaction, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.AsBool, Is.EqualTo(expectedError is null));
            Assert.That(result.Error, Is.EqualTo(expectedError));
        }
    }

    [Test]
    public void Full_validation_prioritizes_sender_independent_errors_over_intrinsic_gas()
    {
        OptimismReleaseSpec spec = new() { IsEip1559Enabled = true };
        Transaction transaction = Build.A.Transaction
            .WithGasLimit(0)
            .TestObject;

        ValidationResult result = new OptimismLegacyTxValidator(10).IsWellFormed(transaction, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.AsBool, Is.False);
            Assert.That(result.Error, Is.EqualTo(TxErrorMessages.InvalidTxSignature));
        }
    }
}
