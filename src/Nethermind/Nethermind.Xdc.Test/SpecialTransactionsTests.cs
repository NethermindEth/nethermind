// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.TxPool;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Test.Helpers;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Nethermind.Xdc.Test;

internal class SpecialTransactionsTests
{
    [Test]
    public void Block_validation_matches_the_intrinsic_gas_rules_for_signing_transactions([Values] bool isSigning)
    {
        XdcReleaseSpec spec = new() { BlockSignerContract = TestItem.AddressA };
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        IHeaderValidator headerValidator = Substitute.For<IHeaderValidator>();
        headerValidator.ValidateOrphaned(Arg.Any<BlockHeader>(), out Arg.Any<string?>()).Returns(true);
        XdcBlockValidator validator = new(new TxValidator(1), headerValidator, Substitute.For<IUnclesValidator>(),
            specProvider, LimboLogs.Instance);
        Transaction tx = Build.A.Transaction
            .WithTo(isSigning ? spec.BlockSignerContract : TestItem.AddressB)
            .WithGasLimit(0)
            .SignedAndResolved()
            .TestObject;
        Block block = Build.A.Block.WithTransactions(tx).TestObject;

        Assert.That(validator.ValidateOrphanedBlock(block, out string? error), Is.EqualTo(isSigning), error);
    }

    private bool IsTimeForOnchainSignature(IXdcReleaseSpec spec, ulong blockNumber) =>
        blockNumber % spec.MergeSignRange == 0;

    private Task ProposeBatchTransferTxFrom(PrivateKey source, PrivateKey destination, UInt256 amount, int count, XdcTestBlockchain chain) =>
        Task.Run(() =>
        {
            static (PrivateKey, PrivateKey) swap(PrivateKey a, PrivateKey b) => (b, a);

            for (int i = 0; i < count; i++)
            {
                (source, destination) = swap(source, destination);
                CreateTransferTxFrom(source, destination, amount, chain);
            }
        });

    private Transaction CreateTransferTxFrom(PrivateKey source, PrivateKey destination, UInt256 amount, XdcTestBlockchain chain)
    {
        ulong nonce = chain.TxPool.GetLatestPendingNonce(source.Address);

        Transaction tx = Build.A.Transaction
            .WithSenderAddress(source.Address)
            .WithTo(destination.Address)
            .WithValue(amount)
            .WithType(TxType.Legacy)
            .WithGasPrice(XdcConstants.DefaultMinGasPrice * XdcConstants.Gas50xMultiplier)
            .WithNonce(nonce)
            .TestObject;

        Signer signer = new(chain.SpecProvider.ChainId, source, NullLogManager.Instance);
        signer.TrySign(tx);

        tx.Hash = tx.CalculateHash();

        chain.TxPool.SubmitTx(tx, TxHandlingOptions.None);

        return tx;
    }

    private PrivateKey[] FilledAccounts(XdcTestBlockchain chain)
    {
        XdcReleaseSpec? genesisSpec = chain.SpecProvider.GenesisSpec as XdcReleaseSpec;
        IEnumerable<PrivateKey> pks = chain.MasterNodeCandidates
            .Where(k => genesisSpec!.GenesisMasterNodes.Contains(k.Address));
        return pks.ToArray();
    }


    [Test]
    public async Task SignTx_Is_Dispatched_On_MergeSignRange_Block([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(1, true);

        ulong mergeSignBlockRange = 5;

        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.MergeSignRange = mergeSignBlockRange;
            spec.IsEip1559Enabled = enableEip1559;
        });

        blockChain.StartHotStuffModule();

        XdcBlockHeader? head = blockChain.BlockTree.Head!.Header as XdcBlockHeader;
        do
        {
            await blockChain.TriggerAndSimulateBlockProposalAndVoting();
            head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header;
        }
        while (!IsTimeForOnchainSignature(blockChain.SpecProvider.GetXdcSpec(head), head.Number - 1));

        Assert.That(blockChain.BlockTree.Head.Number, Is.EqualTo(mergeSignBlockRange + 1));

        Transaction[] pendingTxs = blockChain.BlockTree.Head.Transactions;
        // Sign tx might have been included in the block already, or could still be pending
        if (pendingTxs.Length == 0)
            pendingTxs = [.. blockChain.TxPool.GetPendingTransactions().Select(static tx => tx.Transaction)];

        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetFinalSpec();
        IEnumerable<Transaction> signTxs = pendingTxs.Where(r => r.To == spec.BlockSignerContract);

        Assert.That(signTxs, Is.Not.Empty);

        Transaction specialTx = signTxs.First();

        ulong blockTarget = (ulong)(new UInt256(specialTx.Data.Span.Slice(4, 32), true));

        Assert.That(blockTarget, Is.EqualTo(mergeSignBlockRange));
    }

    [Test]
    public async Task SignTx_Is_Not_Dispatched_Outside_MergeSignRange_Block([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(1, true);

        ulong mergeSignBlockRange = 5;

        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.MergeSignRange = mergeSignBlockRange;
            spec.IsEip1559Enabled = enableEip1559;
        });

        blockChain.StartHotStuffModule();

        XdcBlockHeader? head = blockChain.BlockTree.Head!.Header as XdcBlockHeader;
        do
        {
            await blockChain.TriggerAndSimulateBlockProposalAndVoting();
            head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header;
        }
        while (!IsTimeForOnchainSignature(blockChain.SpecProvider.GetXdcSpec(head), head.Number + 1));

        Transaction[] receipts = [.. blockChain.TxPool.GetPendingTransactions().Select(static tx => tx.Transaction)];

        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetFinalSpec();
        Assert.That(receipts.Any(r => r.To == spec.BlockSignerContract
                       || r.To == spec.RandomizeSMCBinary), Is.False);
    }

    [Test]
    public async Task Special_Tx_Is_Executed_Before_Normal_Txs([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(1, true);

        ulong mergeSignBlockRange = 5;

        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.MergeSignRange = mergeSignBlockRange;
            spec.IsEip1559Enabled = enableEip1559;
        });

        blockChain.StartHotStuffModule();

        XdcBlockHeader? head = blockChain.BlockTree.Head!.Header as XdcBlockHeader;
        IXdcReleaseSpec spec = blockChain.SpecProvider.GetXdcSpec(head!);

        Random random = new();

        PrivateKey[] accounts = FilledAccounts(blockChain);

        for (ulong i = 1; i < spec.MergeSignRange + 2; i++)
        {
            if (head!.Number == mergeSignBlockRange + 1)
            {
                PrivateKey source = accounts.ElementAt(random.Next() % accounts.Length);
                PrivateKey dest = accounts.Except([source]).ElementAt(random.Next() % (accounts.Length - 1));
                await ProposeBatchTransferTxFrom(source, dest, 1, 2, blockChain);
            }

            await blockChain.TriggerAndSimulateBlockProposalAndVoting();
            head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header;
        }

        XdcBlockHeader block = (XdcBlockHeader)blockChain.BlockTree.Head.Header;
        spec = blockChain.SpecProvider.GetXdcSpec(block!);

        TxReceipt[] receipts = blockChain.ReceiptStorage.Get(block.Hash!);

        Assert.That(receipts, Is.Not.Empty);
        Assert.That(receipts.Length, Is.GreaterThan(1));

        bool onlyEncounteredSpecialTx = true;
        foreach (TxReceipt transaction in receipts)
        {
            if (transaction.Recipient == spec.BlockSignerContract || transaction.Recipient == spec.RandomizeSMCBinary)
            {
                if (!onlyEncounteredSpecialTx)
                {
                    // we encountered a normal transaction before so special txs are not lumped at the start
                    Assert.Fail();
                }
            }
            else
            {
                onlyEncounteredSpecialTx = false;
            }
        }
    }

    [Test]
    public async Task Tx_With_With_BlackListed_Sender_Fails_Validation([Values] bool blackListingActivated, [Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.BlackListedAddresses = [blockChain.Signer.Address];
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsBlackListingEnabled = blackListingActivated;
            spec.IsTipTrc21FeeEnabled = false;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(BlobBaseFeeCalculator.Instance, blockChain.SpecProvider, blockChain.MainWorldState, moqVm, Substitute.For<ICodeInfoRepository>(), NullLogManager.Instance, Substitute.For<IMasternodeVotingContract>());


        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head, spec));

        Transaction txSign = SignTransactionManager.CreateTxSign((UInt256)head.Number, head.Hash!, blockChain.TxPool.GetLatestPendingNonce(TestItem.AddressA), spec.BlockSignerContract, blockChain.Signer.Address);
        blockChain.Signer.TrySign(txSign);
        txSign.Hash = txSign.CalculateHash();

        TransactionResult? result = null;

        try
        {
            result = transactionProcessor.Execute(txSign, NullTxTracer.Instance);
        }
        catch
        {
            result = TransactionResult.Ok;
        }

        if (blackListingActivated)
        {
            Assert.That(result.Value.Error, Is.EqualTo(XdcTransactionResult.ContainsBlacklistedAddressError));
        }
        else
        {
            Assert.That(result.Value.Error, Is.Not.EqualTo(XdcTransactionResult.ContainsBlacklistedAddressError));
        }
    }


    [Test]
    public async Task Tx_With_With_BlackListed_Receiver_Fails_Validation([Values] bool blackListingActivated, [Values] bool enableEip1559)
    {

        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.BlackListedAddresses = [TestItem.AddressA];
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsBlackListingEnabled = blackListingActivated;
            spec.IsTipTrc21FeeEnabled = false;
        });
        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(
            BlobBaseFeeCalculator.Instance,
            blockChain.SpecProvider,
            blockChain.MainWorldState,
            moqVm,
            Substitute.For<ICodeInfoRepository>(),
            NullLogManager.Instance,
            Substitute.For<IMasternodeVotingContract>());


        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head, spec));

        ulong nonce = blockChain.ReadOnlyState.GetNonce(blockChain.Signer.Address);

        Transaction tx = Build.A.Transaction
            .WithNonce(nonce)
            .WithSenderAddress(blockChain.Signer.Address)
            .WithTo(TestItem.AddressA).TestObject;
        blockChain.Signer.TrySign(tx);

        TransactionResult? result = null;

        try
        {
            result = transactionProcessor.Execute(tx, NullTxTracer.Instance);
        }
        catch
        {
            result = TransactionResult.Ok;
        }

        if (blackListingActivated)
        {
            Assert.That(result.Value.Error, Is.EqualTo(XdcTransactionResult.ContainsBlacklistedAddressError));
        }
        else
        {
            Assert.That(result.Value.Error, Is.Not.EqualTo(XdcTransactionResult.ContainsBlacklistedAddressError));
        }
    }

    [Test]
    public async Task Malformed_WrongLength_SpecialTx_Fails_Validation([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsTipTrc21FeeEnabled = false;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head, spec));

        Transaction? tx = SignTransactionManager.CreateTxSign((UInt256)head.Number, head.Hash!, blockChain.TxPool.GetLatestPendingNonce(blockChain.Signer.Address), spec.BlockSignerContract, blockChain.Signer.Address);

        // damage the data field in the tx
        tx.Data = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();

        blockChain.Signer.TrySign(tx);
        tx.Hash = tx.CalculateHash();

        AcceptTxResult result = blockChain.TxPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
    }

    [Test]
    public async Task Malformed_SenderNonceLesserThanTxNonce_SignTx_Fails_Validation([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsTipTrc21FeeEnabled = false;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(
            BlobBaseFeeCalculator.Instance,
            blockChain.SpecProvider,
            blockChain.MainWorldState,
            moqVm,
            Substitute.For<ICodeInfoRepository>(),
            NullLogManager.Instance,
            Substitute.For<IMasternodeVotingContract>());


        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head, spec));


        blockChain.MainWorldState.IncrementNonce(blockChain.Signer.Address);
        ulong nonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);


        Transaction txWithSmallerNonce = SignTransactionManager.CreateTxSign((UInt256)head.Number, head.Hash!, nonce - 1, spec.BlockSignerContract, blockChain.Signer.Address);

        // damage the data field in the tx
        txWithSmallerNonce.Data = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();

        blockChain.Signer.TrySign(txWithSmallerNonce);
        txWithSmallerNonce.Hash = txWithSmallerNonce.CalculateHash();

        TransactionResult? result = null;

        try
        {
            result = transactionProcessor.Execute(txWithSmallerNonce, NullTxTracer.Instance);
        }
        catch
        {
            result = TransactionResult.Ok;
        }

        Assert.That(result.Value.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooLow));
    }

    [Test]
    public async Task Malformed_SenderNonceBiggerLesserThanTxNonce_SignTx_Fails_Validation([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsTipTrc21FeeEnabled = false;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(
            BlobBaseFeeCalculator.Instance,
            blockChain.SpecProvider,
            blockChain.MainWorldState,
            moqVm,
            Substitute.For<ICodeInfoRepository>(),
            NullLogManager.Instance,
            Substitute.For<IMasternodeVotingContract>());


        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head, spec));


        blockChain.MainWorldState.IncrementNonce(blockChain.Signer.Address);
        ulong nonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);


        Transaction txWithBiggerNonce = SignTransactionManager.CreateTxSign((UInt256)head.Number, head.Hash!, nonce + 1, spec.BlockSignerContract, blockChain.Signer.Address);

        // damage the data field in the tx
        txWithBiggerNonce.Data = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();

        blockChain.Signer.TrySign(txWithBiggerNonce);
        txWithBiggerNonce.Hash = txWithBiggerNonce.CalculateHash();

        TransactionResult? result = null;

        try
        {
            result = transactionProcessor.Execute(txWithBiggerNonce, NullTxTracer.Instance);
        }
        catch
        {
            result = TransactionResult.Ok;
        }

        Assert.That(result.Value.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooHigh));
    }


    [Test]
    public async Task Malformed_SenderNonceEqualLesserThanTxNonce_SignTx_Fails_Validation([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsTipTrc21FeeEnabled = false;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(
            BlobBaseFeeCalculator.Instance,
            blockChain.SpecProvider,
            blockChain.MainWorldState,
            moqVm,
            Substitute.For<ICodeInfoRepository>(),
            NullLogManager.Instance,
            Substitute.For<IMasternodeVotingContract>());


        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head, spec));


        blockChain.MainWorldState.IncrementNonce(blockChain.Signer.Address);
        ulong nonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);

        Transaction validNonceTx = SignTransactionManager.CreateTxSign((UInt256)head.Number, head.Hash!, nonce, spec.BlockSignerContract, blockChain.Signer.Address);

        // damage the data field in the tx
        validNonceTx.Data = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();

        blockChain.Signer.TrySign(validNonceTx);
        validNonceTx.Hash = validNonceTx.CalculateHash();

        TransactionResult? result = null;

        try
        {
            result = transactionProcessor.Execute(validNonceTx, NullTxTracer.Instance);
        }
        catch
        {
            result = TransactionResult.Ok;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Value.Error, Is.Not.EqualTo(TransactionResult.ErrorType.TransactionNonceTooHigh));
            Assert.That(result.Value.Error, Is.Not.EqualTo(TransactionResult.ErrorType.TransactionNonceTooLow));
        }
    }

    [Test]
    public async Task Malformed_WrongBlockNumber_BlockTooHigh_SignTx_Fails_Validation([Values] bool enableEip1559)
    {
        ulong epochLength = 10;
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(epochLength * 3, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.EpochLength = epochLength;
        });

        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        UInt256 tooHighBlockNumber = (UInt256)head.Number + 2;
        Transaction txTooHigh = SignTransactionManager.CreateTxSign(
            tooHighBlockNumber,
            head.Hash!,
            blockChain.TxPool.GetLatestPendingNonce(blockChain.Signer.Address),
            spec.BlockSignerContract,
            blockChain.Signer.Address);

        blockChain.Signer.TrySign(txTooHigh);
        txTooHigh.Hash = txTooHigh.CalculateHash();

        AcceptTxResult result = blockChain.TxPool.SubmitTx(txTooHigh, TxHandlingOptions.PersistentBroadcast);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
    }

    [Test]
    public async Task Malformed_WrongBlockNumber_BlockTooLow_SignTx_Fails_Validation([Values] bool enableEip1559)
    {
        ulong epochLength = 10;
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(epochLength * 3, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.EpochLength = epochLength;
        });

        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        blockChain.MainWorldState.BeginScope(head);

        ulong lowerBound = head.Number.SaturatingSub(spec.EpochLength * 2);
        UInt256 tooLowBlockNumber = lowerBound;
        Transaction txTooLow = SignTransactionManager.CreateTxSign(
            tooLowBlockNumber,
            head.Hash!,
            blockChain.TxPool.GetLatestPendingNonce(blockChain.Signer.Address),
            spec.BlockSignerContract,
            blockChain.Signer.Address);

        blockChain.Signer.TrySign(txTooLow);
        txTooLow.Hash = txTooLow.CalculateHash();

        AcceptTxResult result = blockChain.TxPool.SubmitTx(txTooLow, TxHandlingOptions.PersistentBroadcast);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
    }

    [Test]
    public async Task Malformed_WrongBlockNumber_BlockWithinRange_SignTx_Fails_Validation([Values] bool enableEip1559)
    {
        ulong epochLength = 10;
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(epochLength * 3, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.EpochLength = epochLength;
        });

        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        // Header.Number is current block; we must pass:
        //   blkNumber < header.Number
        //   blkNumber > header.Number - (EpochLength * 2)
        //
        // Pick something comfortably in the middle of that interval.
        ulong upper = head.Number - 1;
        ulong lower = head.Number.SaturatingSub(spec.EpochLength * 2) + 1;
        ulong validBlockNumber = lower + (upper - lower) / 2;

        Transaction tx =
            SignTransactionManager.CreateTxSign(
                (UInt256)validBlockNumber,
                head.Hash!,
                blockChain.TxPool.GetLatestPendingNonce(blockChain.Signer.Address),
                spec.BlockSignerContract,
                blockChain.Signer.Address);

        blockChain.Signer.TrySign(tx);
        tx.Hash = tx.CalculateHash();

        AcceptTxResult result = blockChain.TxPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Accepted));
    }

    [Test]
    public async Task SignTx_From_NonEpochCandidate_Fails_Validation([Values] bool enableEip1559)
    {
        ulong epochLength = 10;
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(epochLength * 3, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.EpochLength = epochLength;
        });

        XdcBlockHeader head = (XdcBlockHeader)blockChain.BlockTree.Head!.Header!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec(head);

        Address address = TestItem.AddressA;
        PrivateKey privateKey = TestItem.PrivateKeyA;

        Assert.That(spec.GenesisMasterNodes.Contains(address), Is.False);

        Transaction tx = SignTransactionManager.CreateTxSign(
            (UInt256)head.Number,
            head.Hash!,
            blockChain.TxPool.GetLatestPendingNonce(address),
            spec.BlockSignerContract,
            address);

        Signer signer = new(
            blockChain.SpecProvider.ChainId,
            privateKey,
            NullLogManager.Instance
        );
        signer.TrySign(tx);
        tx.Hash = tx.CalculateHash();

        AcceptTxResult result = blockChain.TxPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);

        Assert.That(result, Is.EqualTo(AcceptTxResult.Invalid));
        Assert.That(result.ToString(), Does.Contain("Special transaction sender is not an epoch candidate"));
    }

    [Test]
    public async Task SignTx_Increments_Nonce_And_Emits_Log_And_Consume_NoGas([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsTipTrc21FeeEnabled = false;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(
            BlobBaseFeeCalculator.Instance,
            blockChain.SpecProvider,
            blockChain.MainWorldState,
            moqVm,
            Substitute.For<ICodeInfoRepository>(),
            NullLogManager.Instance,
            Substitute.For<IMasternodeVotingContract>());


        Block head = blockChain.BlockTree.Head!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec((XdcBlockHeader)head.Header);

        blockChain.MainWorldState.BeginScope(head.Header);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head.Header, spec));

        ulong initialNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
        UInt256 initialBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);

        Transaction? tx = SignTransactionManager.CreateTxSign((UInt256)head.Number - 1, head.ParentHash!, initialNonce, spec.BlockSignerContract, blockChain.Signer.Address);

        blockChain.Signer.TrySign(tx);
        tx.Hash = tx.CalculateHash();

        BlockReceiptsTracer receiptsTracer = new();

        int initialCountOfReceipts = receiptsTracer.TxReceipts.Length;

        receiptsTracer.StartNewBlockTrace(head);
        receiptsTracer.StartNewTxTrace(tx);

        TransactionResult? result = transactionProcessor.Execute(tx, receiptsTracer);

        Assert.That(result.Value.EvmExceptionType, Is.EqualTo(EvmExceptionType.None), $"specialTx to {spec.BlockSignerContract} should succeed");


        receiptsTracer.EndTxTrace();
        receiptsTracer.EndBlockTrace();

        ulong finalNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
        UInt256 finalBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);
        int finalCountOfReceipts = receiptsTracer.TxReceipts.Length;
        TxReceipt? finalReceipt = receiptsTracer.TxReceipts[^1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finalNonce, Is.EqualTo(initialNonce + 1));
            Assert.That(finalBalance, Is.EqualTo(initialBalance));
            Assert.That(finalCountOfReceipts, Is.EqualTo(initialCountOfReceipts + 1));
            Assert.That(finalReceipt?.Logs?.Length, Is.EqualTo(1));
            Assert.That(finalReceipt?.Logs?[0].Address, Is.EqualTo(spec.BlockSignerContract));
        }
    }

    [Test]
    public async Task Valid_SpecialTx_NotSign_Call_EmptyTx_Handler([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
            spec.IsTipTrc21FeeEnabled = false;

            spec.IsTIPXDCXReceiver = true;

            spec.TradingStateAddressBinary = new Address("0x00000000000000000000000000000000b000091");
            spec.XDCXAddressBinary = new Address("0x00000000000000000000000000000000b000092");
            spec.XDCXLendingAddressBinary = new Address("0x00000000000000000000000000000000b000093");
            spec.XDCXLendingFinalizedTradeAddressBinary = new Address("0x00000000000000000000000000000000b000094");
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor transactionProcessor = new(
            BlobBaseFeeCalculator.Instance,
            blockChain.SpecProvider,
            blockChain.MainWorldState,
            moqVm,
            Substitute.For<ICodeInfoRepository>(),
            NullLogManager.Instance,
            Substitute.For<IMasternodeVotingContract>());


        Block head = blockChain.BlockTree.Head!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec((XdcBlockHeader)head.Header);

        blockChain.MainWorldState.BeginScope(head.Header);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head.Header, spec));

        Address[] addresses = [
            spec.TradingStateAddressBinary,
            spec.XDCXLendingAddressBinary,
            spec.XDCXAddressBinary,
            spec.XDCXLendingFinalizedTradeAddressBinary,
            ];

        BlockReceiptsTracer receiptsTracer = new();

        receiptsTracer.StartNewBlockTrace(head);
        foreach (Address address in addresses)
        {
            UInt256 initialNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
            UInt256 initialBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);

            Transaction? tx = Build.A.Transaction
                .WithType(TxType.Legacy)
                .WithSenderAddress(blockChain.Signer.Address)
                .WithTo(address).TestObject;

            blockChain.Signer.TrySign(tx);

            int initialCountOfReceipts = receiptsTracer.TxReceipts.Length;

            receiptsTracer.StartNewTxTrace(tx);

            TransactionResult? result = transactionProcessor.Execute(tx, receiptsTracer);

            Assert.That(result.Value.EvmExceptionType, Is.EqualTo(EvmExceptionType.None), $"specialTx to {address} should succeed");

            receiptsTracer.EndTxTrace();

            UInt256 finalNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
            UInt256 finalBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);
            int finalCountOfReceipts = receiptsTracer.TxReceipts.Length;
            TxReceipt? finalReceipt = receiptsTracer.TxReceipts[^1];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(finalNonce, Is.EqualTo(initialNonce), $"specialTx to {address} does not increment nonce, initialNonce: {initialNonce}, finalNonce: {finalNonce}");
                Assert.That(initialBalance, Is.EqualTo(finalBalance), $"specialTx to {address} does not increment nonce, initialBalance: {initialNonce}, finalBalance: {finalNonce}");
                Assert.That(finalCountOfReceipts, Is.EqualTo(initialCountOfReceipts + 1));
                Assert.That(finalReceipt?.Logs?.Length, Is.EqualTo(1));
                Assert.That(finalReceipt?.Logs?[0].Address, Is.EqualTo(address));
            }
        }
        receiptsTracer.EndBlockTrace();

        Assert.That(receiptsTracer.TxReceipts.Length, Is.EqualTo(addresses.Length));
    }

    [Test]
    public async Task SignTx_With_ZeroBalance_CanBeIncludedInBlock_And_ReceiptIsEmitted([Values] bool enableEip1559)
    {
        XdcTestBlockchain chain = await XdcTestBlockchain.Create();

        chain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
        });

        XdcBlockHeader head = (XdcBlockHeader)chain.BlockTree.Head!.Header;
        IXdcReleaseSpec spec = chain.SpecProvider.GetXdcSpec(head, chain.XdcContext.CurrentRound);
        ulong epochLength = spec.EpochLength;

        // Add blocks up to epochLength (E) + 15 and create a signing tx that will be inserted in the next block
        await chain.AddBlocks(epochLength + 15 - 3);
        XdcBlockHeader? header915 = chain.BlockTree.Head!.Header as XdcBlockHeader;
        Assert.That(header915, Is.Not.Null);
        PrivateKey signer915 = chain.Signer.Key!;
        Address owner = signer915.Address;

        // Ensure signer has 0 balance BEFORE the block that includes the SignTx is committed
        using (chain.MainWorldState.BeginScope(header915!))
        {
            chain.MainWorldState.CreateAccountIfNotExists(chain.Signer.Address, UInt256.Zero);
            chain.MainWorldState.Commit((IReleaseSpec)spec, NullStateTracer.Instance);
        }

        ISignTransactionManager signTxManager = chain.Container.Resolve<ISignTransactionManager>();
        await signTxManager.SubmitTransactionSign(head, spec);

        await chain.AddBlockMayHaveExtraTx();

        XdcBlockHeader block = (XdcBlockHeader)chain.BlockTree.Head!.Header;

        // Get receipts of the block after (i.e., the block that included the SignTx)
        TxReceipt[] receipts = chain.ReceiptStorage.Get(block.Hash!);
        Assert.That(receipts, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts, Is.Not.Empty);
            Assert.That(receipts.Any(r => r.Recipient == spec.BlockSignerContract), Is.True);
        }
    }

    [Test]
    public async Task RandomizeTx_IncrementNonce_And_Is_Treated_As_Free([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor? transactionProcessor = blockChain.TxProcessor as XdcTransactionProcessor;

        Block head = blockChain.BlockTree.Head!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec((XdcBlockHeader)head.Header);

        // Ensure signer has 0 balance BEFORE the block that includes the SignTx is committed
        using (blockChain.MainWorldState.BeginScope(head.Header!))
        {
            byte[] dummyRuntimeCode = [0x60, 0x00, 0x60, 0x00, 0x01, 0x50, 0x00]; // PUSH1 PUSH1 ADD POP STOP
            blockChain.MainWorldState.CreateAccountIfNotExists(spec.RandomizeSMCBinary, UInt256.Zero);
            blockChain.MainWorldState.InsertCode(
                spec.RandomizeSMCBinary,
                Keccak.Compute(dummyRuntimeCode),
                dummyRuntimeCode,
                spec);
        }

        blockChain.MainWorldState.BeginScope(head.Header);
        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head.Header, spec));

        UInt256 initialNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
        UInt256 initialBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.Legacy)
            .WithSenderAddress(blockChain.Signer.Address)
            .WithTo(spec.RandomizeSMCBinary)
            .WithGasPrice(UInt256.Zero)
            .WithValue(UInt256.Zero)
            .TestObject;

        blockChain.Signer.TrySign(tx);

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(head);
        receiptsTracer.StartNewTxTrace(tx);

        TransactionResult result = transactionProcessor!.Execute(tx, receiptsTracer);

        receiptsTracer.EndTxTrace();
        receiptsTracer.EndBlockTrace();

        UInt256 finalNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
        UInt256 finalBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);
        TxReceipt receipt = receiptsTracer.TxReceipts[^1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.None));
            Assert.That(finalNonce, Is.EqualTo(initialNonce + 1));
            Assert.That(finalBalance, Is.EqualTo(initialBalance)); // zero gas price => no balance change
            Assert.That(receiptsTracer.TxReceipts.Length, Is.Not.EqualTo(0));
            Assert.That(receipt.GasUsed, Is.GreaterThan(0));
        }
    }


    [Test]
    public async Task RandomizeTx_From_ZeroBalance_Account([Values] bool enableEip1559)
    {
        XdcTestBlockchain blockChain = await XdcTestBlockchain.Create(5, false);
        blockChain.ChangeReleaseSpec((spec) =>
        {
            spec.IsEip1559Enabled = enableEip1559;
        });

        VirtualMachine moqVm = new(new BlockhashProvider(new BlockhashCache(blockChain.Container.Resolve<IHeaderFinder>(), NullLogManager.Instance), NullLogManager.Instance), blockChain.SpecProvider, NullLogManager.Instance);

        XdcTransactionProcessor? transactionProcessor = blockChain.TxProcessor as XdcTransactionProcessor;

        Block head = (Block)blockChain.BlockTree.Head!;
        XdcReleaseSpec spec = (XdcReleaseSpec)blockChain.SpecProvider.GetXdcSpec((XdcBlockHeader)head.Header);

        moqVm.SetBlockExecutionContext(new BlockExecutionContext(head.Header, spec));

        using (blockChain.MainWorldState.BeginScope(head.Header!))
        {
            blockChain.MainWorldState.CreateAccountIfNotExists(blockChain.Signer.Address, UInt256.Zero);
            blockChain.MainWorldState.Commit((IReleaseSpec)spec, NullStateTracer.Instance);

            byte[] dummyRuntimeCode = [0x60, 0x00, 0x60, 0x00, 0x01, 0x50, 0x00]; // PUSH1 PUSH1 ADD POP STOP
            blockChain.MainWorldState.CreateAccountIfNotExists(spec.RandomizeSMCBinary, UInt256.Zero);
            blockChain.MainWorldState.InsertCode(
                spec.RandomizeSMCBinary,
                Keccak.Compute(dummyRuntimeCode),
                dummyRuntimeCode,
                spec);
        }

        blockChain.MainWorldState.BeginScope(head.Header);

        UInt256 initialNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
        UInt256 initialBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.Legacy)
            .WithSenderAddress(blockChain.Signer.Address)
            .WithTo(spec.RandomizeSMCBinary)
            .WithGasPrice(UInt256.Zero)
            .WithValue(UInt256.Zero)
            .TestObject;

        blockChain.Signer.TrySign(tx);

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(head);
        receiptsTracer.StartNewTxTrace(tx);

        TransactionResult result = transactionProcessor!.Execute(tx, receiptsTracer);

        receiptsTracer.EndTxTrace();
        receiptsTracer.EndBlockTrace();

        UInt256 finalNonce = blockChain.MainWorldState.GetNonce(blockChain.Signer.Address);
        UInt256 finalBalance = blockChain.MainWorldState.GetBalance(blockChain.Signer.Address);
        TxReceipt receipt = receiptsTracer.TxReceipts[^1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.None));
            Assert.That(finalNonce, Is.EqualTo(initialNonce + 1));
            Assert.That(finalBalance, Is.EqualTo(initialBalance)); // zero gas price => no balance change
            Assert.That(receiptsTracer.TxReceipts.Length, Is.Not.EqualTo(0));
            Assert.That(receipt.GasUsed, Is.GreaterThan(0));
        }
    }
}
