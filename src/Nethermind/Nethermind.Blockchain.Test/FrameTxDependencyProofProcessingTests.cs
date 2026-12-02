// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Init.Modules;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

/// <summary>A block whose EIP-8141 frame transactions carry their segregated proofs elided, processed with its
/// dependency proof, with a proof that does not fit, and without one.</summary>
public class FrameTxDependencyProofProcessingTests
{
    private static readonly PrivateKey Signer = TestItem.PrivateKeyE;

    public enum ProofDelivery { Carried, Tampered, Missing }

    /// <summary>The block is judged on its dependency proof: with it the block is processed, with one that does not
    /// match the header it is invalid, and without one it reaches no verdict and is never cached as bad.</summary>
    [Test]
    public async Task Block_with_elided_proofs_is_judged_only_on_its_dependency_proof([Values] ProofDelivery delivery)
    {
        using BasicTestBlockchain chain = await CreateChain();
        Block block = await BuildChildWithProofFrame(chain);
        // A validating node receives the transactions as the block carries them, without their segregated proofs.
        Block received = new(block.Header, new BlockBody(Array.ConvertAll(block.Transactions, Stripped), [], block.Withdrawals))
        {
            DependencyProof = delivery switch
            {
                ProofDelivery.Carried => block.DependencyProof,
                ProofDelivery.Tampered => Tampered(block.DependencyProof!),
                _ => null,
            },
        };
        Assume.That(FrameTxValidation.HasStrippedProof(received.Transactions[0]), "precondition: the block carries the proof elided");

        BlockRemovedEventArgs result = await Suggest(chain, received);

        IEnumerable<Block> badBlocks = chain.Container.Resolve<IBadBlockStore>().GetAll();
        using (Assert.EnterMultipleScope())
        {
            switch (delivery)
            {
                case ProofDelivery.Carried:
                    Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Success), result.Exception?.ToString());
                    Assert.That(chain.Container.Resolve<IDependencyProofStore>().Get(block.Number, block.Hash!), Is.EqualTo(block.DependencyProof));
                    Assert.That(FrameTxValidation.HasStrippedProof(received.Transactions[0]), Is.True, "the processed block keeps no proof");
                    break;
                case ProofDelivery.Tampered:
                    Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.ProcessingError));
                    Assert.That(badBlocks.Select(static b => b.Hash), Does.Contain(block.Hash));
                    break;
                default:
                    Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Exception));
                    Assert.That(result.Exception, Is.TypeOf<BlockDependencyProof.UnavailableException>());
                    Assert.That(badBlocks, Is.Empty);
                    Assert.That(chain.Container.Resolve<IDependencyProofStore>().Get(block.Number, block.Hash!), Is.Null, "a missing proof is not stored");
                    break;
            }
        }
    }

    /// <summary>A block read back from the store carries no proof; the stored one is handed to it when it is processed
    /// again.</summary>
    [Test]
    public async Task Stored_block_is_processed_again_with_its_stored_dependency_proof()
    {
        using BasicTestBlockchain chain = await CreateChain();
        Block block = await BuildChildWithProofFrame(chain);
        Assert.That((await Suggest(chain, block)).ProcessingResult, Is.EqualTo(ProcessingResult.Success));

        Block stored = new BlockDecoder().Decode(chain.Container.Resolve<IBlockStore>().GetRlp(block.Number, block.Hash!))!;
        Assume.That(stored.DependencyProof, Is.Null, "precondition: a stored block carries no proof");
        Assume.That(FrameTxValidation.HasStrippedProof(stored.Transactions[0]), "precondition: a stored block carries the proof elided");
        BlockHeader parent = chain.BlockTree.FindParentHeader(stored.Header, BlockTreeLookupOptions.None)!;

        IBlockProcessor processor = ((MainProcessingContext)chain.MainProcessingContext).LifetimeScope.Resolve<IBlockProcessor>();
        IReleaseSpec spec = chain.SpecProvider.GetSpec(stored.Header);
        using (chain.MainWorldState.BeginScope(parent))
        {
            (Block processed, TxReceipt[] receipts) = processor.ProcessOne(stored.WithReplacedHeader(stored.Header.Clone()), ProcessingOptions.ReadOnlyChain,
                NullBlockTracer.Instance, spec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipts.Single().StatusCode, Is.EqualTo(TxFrameReceipt.StatusSuccess));
                Assert.That(processed.Header.StateRoot, Is.EqualTo(block.Header.StateRoot));
            }
        }
    }

    private static Task<BasicTestBlockchain> CreateChain() =>
        BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Eip8141Prototype.Instance) { AllowTestChainOverride = false })
            .WithGenesisPostProcessor((_, state, _) => state.CreateAccount(Signer.Address, 100.Ether)));

    /// <summary>A child of the head that the node's producer builds, never suggested, carrying one default-code frame
    /// transaction approved on a secp256k1 proof frame, with its dependency proof built and its header committed to it.</summary>
    private static async Task<Block> BuildChildWithProofFrame(BasicTestBlockchain chain)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = chain.SpecProvider.ChainId,
            SenderAddress = Signer.Address,
            Frames = [FrameTxTestFrames.Secp256k1Proof(Signer.Address), FrameTxTestFrames.DefaultSelfVerify(proofIndex: 0, gasLimit: 60_000)],
            GasPrice = 1.GWei,
            DecodedMaxFeePerGas = 10.GWei,
            MaxFee = 1.Ether,
        };
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
        FrameTxTestFrames.SignSecp256k1(tx, Signer);
        tx.Hash = tx.CalculateHash();
        AcceptTxResult accepted = chain.TxPool.SubmitTx(tx, TxHandlingOptions.PersistentBroadcast);
        Assume.That(accepted, Is.EqualTo(AcceptTxResult.Accepted), accepted.ToString());

        chain.Timestamper.Add(TimeSpan.FromSeconds(12));
        Block block = (await chain.BlockProducer.BuildBlock(chain.BlockTree.Head!.Header))!;
        Assume.That(block.Transactions, Has.Length.EqualTo(1), "precondition: the producer includes the frame transaction");
        Assume.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.Compute(block.DependencyProof!)), "precondition: the header commits to the built proof");
        return block;
    }

    private static async Task<BlockRemovedEventArgs> Suggest(BasicTestBlockchain chain, Block block)
    {
        TaskCompletionSource<BlockRemovedEventArgs> removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.BlockRemoved += (_, e) => { if (e.BlockHash == block.Hash) removed.TrySetResult(e); };
        Assert.That(chain.BlockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
        return await removed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary><paramref name="tx"/> as a block carries it: its segregated proofs elided.</summary>
    private static Transaction Stripped(Transaction tx) => TxDecoder.Instance.Decode(TxDecoder.Instance.EncodeTx(tx))!;

    /// <summary>A dependency proof whose single proof has one byte flipped, with the length unchanged.</summary>
    private static byte[] Tampered(byte[] dependencyProof)
    {
        byte[] tampered = (byte[])dependencyProof.Clone();
        tampered[^1] ^= 1;
        return tampered;
    }
}
