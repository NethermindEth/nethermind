// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.EraE.Archive;
using Nethermind.Int256;
using AccumulatorCalculator = Nethermind.Era1.AccumulatorCalculator;
using EraException = Nethermind.Era1.Exceptions.EraException;
using EraVerificationException = Nethermind.Era1.Exceptions.EraVerificationException;
using EraValidator = Nethermind.EraE.Proofs.Validator;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;
using NSubstitute;

namespace Nethermind.EraE.Test.Archive;

internal class EraReaderTests
{
    [Test]
    public async Task VerifyContent_requires_an_accumulator_for_a_pre_merge_epoch([Values] bool useTrustedAccumulator)
    {
        using TestEraFile file = await TestEraFile.Create(0, 1);
        using EraReader reader = new(file.FilePath);
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        EraValidator? validator = null;
        if (useTrustedAccumulator)
        {
            validator = new EraValidator(specProvider, [TestItem.KeccakA.ValueHash256], null, null);
        }
        else
        {
            specProvider.MergeBlockNumber.Returns(new ForkActivation(1));
        }

        Assert.That(
            () => reader.VerifyContent(specProvider, Substitute.For<IBlockValidator>(), validator: validator),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("Missing AccumulatorRoot"));
    }

    [Test, NonParallelizable]
    public async Task VerifyContent_returns_transactions_when_validation_fails([Values] bool throwFromValidator)
    {
        Transaction source = Build.A.Transaction.WithType(TxType.EIP1559).Signed().TestObject;
        using TestEraFile file = await TestEraFile.Create(1, 0, transaction: source);
        Transaction? decoded = null;
        IBlockValidator validator = Substitute.For<IBlockValidator>();
        validator.ValidateBodyAgainstHeader(Arg.Any<BlockHeader>(), Arg.Any<BlockBody>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                decoded = call.Arg<BlockBody>().Transactions[0];
                if (throwFromValidator) throw new OperationCanceledException();
                return false;
            });

        using EraReader reader = new(file.FilePath);
        Assert.That(() => reader.VerifyContent(MainnetSpecProvider.Instance, validator, verifyConcurrency: 1),
            throwFromValidator ? Throws.InstanceOf<OperationCanceledException>() : Throws.TypeOf<EraVerificationException>());
        Assert.That(decoded, Is.Not.Null);
        Assert.That(decoded!.Type, Is.EqualTo(TxType.Legacy), "Returning to the pool resets the transaction type.");
    }

    [Test, NonParallelizable]
    public async Task Imported_transactions_do_not_consume_the_network_pool([Values] bool postMerge)
    {
        Transaction source = Build.A.Transaction.Signed().TestObject;
        using TestEraFile file = await TestEraFile.Create(postMerge ? 0U : 1U, postMerge ? 1U : 0U, transaction: source);
        HashSet<Transaction> pooled = TransactionPoolTestHelper.Refill();

        using EraReader reader = new(file.FilePath);
        (Block block, _) = await reader.GetBlockByNumber(0);
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions[0].Hash, Is.EqualTo(source.Hash));
            Assert.That(pooled.Contains(block.Transactions[0]), Is.False);
        }
    }

    [TestCase(3U, 0U)]
    [TestCase(0U, 3U)]
    public async Task GetBlockByNumber_ReturnsCorrectBlockNumbers(uint preMergeCount, uint postMergeCount)
    {
        ulong totalCount = preMergeCount + postMergeCount;
        using TestEraFile file = await TestEraFile.Create(preMergeCount: preMergeCount, postMergeCount: postMergeCount);
        using EraReader sut = new(file.FilePath);

        for (ulong i = 0; i < totalCount; i++)
        {
            (Block block, _) = await sut.GetBlockByNumber(i);
            Assert.That(block.Number, Is.EqualTo(i));
        }
    }

    [Test]
    public async Task ReadAccumulatorRoot_InPreMergeEpoch_ReturnsRootOfContents()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 3, postMergeCount: 0);
        using EraReader sut = new(file.FilePath);

        Assert.That(sut.ReadAccumulatorRoot(), Is.EqualTo(ComputeAccumulatorRoot(file.Contents)));
    }

    [Test]
    public async Task VerifyContent_PreMergeEpoch_AccumulatorMatchesComputed()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 3, postMergeCount: 0);

        ValueHash256 expectedRoot = ComputeAccumulatorRoot(file.Contents);

        using EraReader sut = new(file.FilePath);
        ValueHash256 verifiedRoot = await sut.VerifyContent(MainnetSpecProvider.Instance, Always.Valid);

        Assert.That(verifiedRoot, Is.EqualTo(expectedRoot));
    }

    [TestCase(3U, 0U, 2UL, TestName = "Duplicate number in pre-merge epoch")]
    [TestCase(3U, 0U, 3UL, TestName = "Number past the last block")]
    [TestCase(0U, 3U, 2UL, TestName = "Duplicate number in post-merge epoch")]
    [TestCase(0U, 3U, 0UL, TestName = "Number below its slot in post-merge epoch")]
    public async Task VerifyContent_HeaderNumberDiffersFromSlot_ThrowsEraVerificationException(uint preMergeCount, uint postMergeCount, ulong storedNumber)
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount, postMergeCount);
        file.OverwriteHeaderNumber(1, storedNumber);
        using EraReader sut = new(file.FilePath);

        Assert.That(async () => await sut.VerifyContent(MainnetSpecProvider.Instance, Always.Valid),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("header number"));
    }

    [Test]
    public async Task GetAsyncEnumerator_InPreMergeEpoch_YieldsAllBlocks()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 3, postMergeCount: 0);
        using EraReader sut = new(file.FilePath);

        List<(Block, TxReceipt[])> result = await sut.ToListAsync();
        Assert.That(result, Has.Count.EqualTo(3));
        Assert.That(result.Select(r => r.Item1.Number), Is.EqualTo([0L, 1L, 2L]));
    }

    [Test]
    public async Task ReadAccumulatorRoot_InPostMergeEpoch_ThrowsEraException()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 0, postMergeCount: 3);
        using EraReader sut = new(file.FilePath);

        Assert.That(() => sut.ReadAccumulatorRoot(), Throws.TypeOf<EraException>());
    }

    /// <remarks>EIP-7668 activates by timestamp, so a number-only spec lookup would expect 256-byte receipt blooms.</remarks>
    [Test]
    public async Task VerifyContent_resolves_timestamp_activated_receipt_rules([Values] bool eip7668)
    {
        IReleaseSpec postFork = eip7668 ? new OverridableReleaseSpec(Bogota.Instance) { IsEip7668Enabled = true } : Bogota.Instance;
        CustomSpecProvider specProvider = new(((ForkActivation)0, Bogota.Instance), (new ForkActivation(0, 1), postFork));
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 0, postMergeCount: 2, specProvider);
        using EraReader sut = new(file.FilePath);

        Assert.That(async () => await sut.VerifyContent(specProvider, Always.Valid), Throws.Nothing);
    }

    [Test]
    public async Task VerifyContent_InPostMergeEpoch_ReturnsDefaultHash()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 0, postMergeCount: 3);
        using EraReader sut = new(file.FilePath);

        ValueHash256 result = await sut.VerifyContent(MainnetSpecProvider.Instance, Always.Valid);
        Assert.That(result, Is.EqualTo(default(ValueHash256)), "post-merge epochs have no accumulator");
    }

    [TestCase(2, TestName = "Transition epoch whose stored total difficulty reaches the terminal one")]
    [TestCase(3, TestName = "Transition epoch whose stored total difficulty is below the terminal one")]
    public async Task VerifyContent_InTransitionEpoch_AccumulatorCoversOnlyPreMergeBlocks(int terminalBlocks)
    {
        TestSpecProvider specProvider = new(Frontier.Instance) { TerminalTotalDifficulty = (ulong)terminalBlocks * BlockHeaderBuilder.DefaultDifficulty };
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 2, postMergeCount: 2, specProvider);

        ValueHash256 expectedRoot = ComputeAccumulatorRoot(file.Contents.Where(c => !c.Block.Header.IsPostMerge));

        using EraReader sut = new(file.FilePath);
        ValueHash256 verifiedRoot = await sut.VerifyContent(specProvider, Always.Valid);

        Assert.That(verifiedRoot, Is.EqualTo(expectedRoot), "transition epoch accumulator must only cover pre-merge blocks");
    }

    [Test]
    public async Task VerifyContent_rejects_pre_merge_blocks_after_the_post_merge_tail()
    {
        TestSpecProvider specProvider = new(Frontier.Instance) { TerminalTotalDifficulty = 2 * BlockHeaderBuilder.DefaultDifficulty };
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 2, postMergeCount: 2, specProvider, trailingPreMergeCount: 1);
        using EraReader sut = new(file.FilePath);

        Assert.That(async () => await sut.VerifyContent(specProvider, Always.Valid),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("follows a post-merge block"));
    }

    [TestCase(false, null, TestName = "Zero-difficulty blocks without a terminal total difficulty")]
    [TestCase(true, 2, TestName = "Zero-difficulty blocks in front of the pre-merge blocks")]
    public async Task VerifyContent_rejects_zero_difficulty_blocks_outside_the_post_merge_tail(bool postMergeFirst, int? terminalBlocks)
    {
        TestSpecProvider specProvider = new(Frontier.Instance)
        {
            TerminalTotalDifficulty = terminalBlocks is { } count ? (ulong)count * BlockHeaderBuilder.DefaultDifficulty : null
        };
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 2, postMergeCount: 2, specProvider, postMergeFirst: postMergeFirst);
        using EraReader sut = new(file.FilePath);

        Assert.That(async () => await sut.VerifyContent(specProvider, Always.Valid),
            Throws.TypeOf<EraVerificationException>().With.Message.Contains("does not follow the terminal block"));
    }

    [Test]
    public async Task GetBlockByNumber_InTransitionEpoch_FirstPostMergeBlockHasIsPostMergeTrue()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 2, postMergeCount: 2);
        using EraReader sut = new(file.FilePath);

        (Block postMergeBlock, _) = await sut.GetBlockByNumber(2UL);
        Assert.That(postMergeBlock.Header.IsPostMerge, Is.True);
    }

    [Test]
    public async Task GetBlockByNumber_WithBelowRangeNumber_ThrowsArgumentOutOfRangeException()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 2, postMergeCount: 0);
        using EraReader sut = new(file.FilePath);

        Assert.That(async () => await sut.GetBlockByNumber(ulong.MaxValue), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public async Task GetBlockByNumber_WithAboveRangeNumber_ThrowsArgumentOutOfRangeException()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 2, postMergeCount: 0);
        using EraReader sut = new(file.FilePath);

        Assert.That(async () => await sut.GetBlockByNumber(999UL), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public async Task GetBlockByNumber_WithSlimEncodedReceipts_BloomIsReconstructedFromLogs()
    {
        using TestEraFile file = await TestEraFile.Create(preMergeCount: 1, postMergeCount: 0);
        using EraReader sut = new(file.FilePath);

        (_, TxReceipt[] receipts) = await sut.GetBlockByNumber(0UL);

        Assert.That(receipts, Is.Not.Empty);
        Assert.That(receipts[0].Bloom, Is.Not.Null, "bloom must be auto-computed from logs");
    }

    private static ValueHash256 ComputeAccumulatorRoot(IEnumerable<(Block Block, TxReceipt[] Receipts)> contents)
    {
        using AccumulatorCalculator calculator = new();
        UInt256 totalDifficulty = UInt256.Zero;
        foreach ((Block block, _) in contents)
        {
            totalDifficulty += BlockHeaderBuilder.DefaultDifficulty;
            calculator.Add(block.Hash!, totalDifficulty);
        }
        return calculator.ComputeRoot();
    }
}
