// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

[Parallelizable(ParallelScope.All)]
public class FrameTxParallelBalValidationTests
{
    private static readonly Address Sender = TestItem.AddressF;

    private static readonly byte[] WriteThenRevert = Prepare.EvmCode
        .PushData(1).PushData(1).Op(Instruction.SSTORE)
        .PushData(0).PushData(0).Op(Instruction.REVERT).Done;

    private static readonly byte[] Approve = Prepare.EvmCode
        .PushData(1).Op(Instruction.SLOAD).Op(Instruction.POP)
        .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    public enum FrameCase { Approved, MissingSlot, MissingAccount }

    [Test]
    public async Task Frame_with_undeclared_access_reports_transaction_or_bal_error([Values] bool parallelExecution, [Values] FrameCase frameCase)
    {
        bool approves = frameCase == FrameCase.Approved;
        ConcurrentQueue<(Hash256? Block, ProcessingOptions Options)> attempts = new();
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(FramesDevnet1.Instance))
            .AddDecorator<IBlockProcessor>((_, inner) => new AttemptRecordingBlockProcessor(inner, attempts))
            .Intercept<IBlocksConfig>(blocksConfig => blocksConfig.ParallelExecution = parallelExecution)
            .WithGenesisPostProcessor((_, state, specProvider) =>
            {
                state.CreateAccount(Sender, approves ? UInt256.Zero : 1.Ether);
                if (approves)
                {
                    state.CreateAccount(TestItem.AddressE, 1.Ether);
                    state.InsertCode(TestItem.AddressE, Prepare.EvmCode.PushData(Sender).Op(Instruction.SELFDESTRUCT).Done, specProvider.GenesisSpec);
                }
                state.InsertCode(Sender, approves ? Approve : WriteThenRevert, specProvider.GenesisSpec);
            }));
        // The approving frame's payer is funded by the preceding transaction, only in the validated prefix.
        Block produced = approves
            ? await chain.AddBlock(Build.A.Transaction.WithTo(TestItem.AddressE).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject)
            : await chain.AddBlock();
        Assert.That(produced.Transactions.Length, Is.EqualTo(approves ? 1 : 0));
        ReadOnlyBlockAccessList list = chain.Container.Resolve<IBlockAccessListStore>().Get(produced.Number, produced.Hash!)!;

        ReadOnlyBlockAccessList claimed = frameCase == FrameCase.MissingSlot
            ? new([.. list.AccountChanges.AsSpan().ToArray().Append(new ReadOnlyAccountChanges(Sender)).OrderBy(static a => a.Address)], list.ItemCount + 1)
            : list;

        Transaction[] transactions = [.. produced.Transactions, FrameTx(approves)];
        BlockHeader header = produced.Header.Clone();
        header.TxRoot = TxTrie.CalculateRoot(transactions);
        header.BlockAccessListHash = Keccak.Compute(Rlp.Encode(claimed));
        header.Hash = header.CalculateHash();
        Block suggested = new(header, transactions, [], produced.Withdrawals) { BlockAccessList = claimed };
        BlockHeader parent = chain.BlockTree.FindHeader(produced.ParentHash!, BlockTreeLookupOptions.None)!;

        Action process = () => chain.BranchProcessor.Process(parent, [suggested], ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance);

        Assert.That(process, Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(approves ? "InvalidBlockLevelAccessList" : "never set a payer"));
        bool[] forcedSequential = [.. attempts.Where(a => a.Block == suggested.Hash).Select(static a => a.Options.ContainsFlag(ProcessingOptions.ForceSequentialBlockAccessList))];
        Assert.That(forcedSequential, Is.EqualTo(new[] { false }));
    }

    private sealed class AttemptRecordingBlockProcessor(IBlockProcessor inner, ConcurrentQueue<(Hash256? Block, ProcessingOptions Options)> attempts) : IBlockProcessor
    {
        public event Action<Block>? TransactionsExecuted
        {
            add => inner.TransactionsExecuted += value;
            remove => inner.TransactionsExecuted -= value;
        }

        public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token = default)
        {
            attempts.Enqueue((suggestedBlock.Hash, options));
            return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        }
    }

    private static Transaction FrameTx(bool approves)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 0,
            SenderAddress = Sender,
            Frames = [new TxFrame(approves ? FrameMode.Verify : FrameMode.Default, approves ? FrameFlags.ApproveExecutionAndPayment : FrameFlags.None,
                approves ? null : Sender, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default)],
            FrameSignatures = [],
            GasPrice = 1.GWei,
            DecodedMaxFeePerGas = 1.GWei,
        };
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
        tx.Hash = tx.CalculateHash();
        return tx;
    }
}
