// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Core;
using NUnit.Framework;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Collections;
using NSubstitute;
using Nethermind.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs.Forks;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Autofac;

namespace Nethermind.Consensus.Test;

[TestFixture]
public class RecoverSignaturesTest
{
    private static readonly IEthereumEcdsa _ecdsa = new EthereumEcdsa(BlockchainIds.GenericNonRealNetwork);

    [Test]
    public void RecoverData_SenderIsNotRecoveredAndNotInPool_SenderAndAuthorityIsRecovered()
    {
        PrivateKey signer = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithAuthorizationCode(_ecdsa.Sign(authority, 0, Address.Zero, 0))
            .SignedAndResolved(signer)
            .WithSenderAddress(null)
            .TestObject;

        Block block = Build.A.Block
            .WithTransactions([tx])
            .TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.IsAuthorizationListEnabled.Returns(true);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        RecoverSignatures sut = new(
            _ecdsa,
            specProvider,
            Substitute.For<ILogManager>());

        sut.RecoverData(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.SenderAddress, Is.EqualTo(signer.Address));
            Assert.That(tx.AuthorizationList.First().Authority, Is.EqualTo(authority.Address));
        }
    }

    [TestCase(0, 0)]
    [TestCase(0, 1)]
    [TestCase(2, 7)]
    [TestCase(3, 10)]
    public void RecoverData_with_a_range_recovers_only_the_transactions_in_it(int start, int end)
    {
        Transaction[] txs = SignedTransactions(10);
        Block block = Build.A.Block.WithTransactions(txs).TestObject;

        CreateRangeSut().RecoverData(block, start, end);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < txs.Length; i++)
            {
                Assert.That(txs[i].SenderAddress, i >= start && i < end ? Is.EqualTo(TestItem.AddressA) : Is.Null, $"transaction {i}");
            }
        }
    }

    [Test]
    public void RecoverDataForTransactionTrace_leaves_the_block_senders_and_recovers_the_inclusion_list()
    {
        Transaction[] txs = SignedTransactions(5);
        Transaction included = Signed(TestItem.PrivateKeyB, 0);
        Block block = Build.A.Block.WithTransactions(txs).TestObject;
        block.InclusionListTransactions = [included];

        CreateRangeSut().RecoverDataForTransactionTrace(block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.Null);
            Assert.That(included.SenderAddress, Is.EqualTo(TestItem.AddressB));
        }
    }

    [Test]
    public void Inclusion_list_recovers_only_omitted_senders([Values(1, 4)] int omittedCount)
    {
        Transaction included = Signed(TestItem.PrivateKeyA, 0);
        Transaction[] omitted = Enumerable.Range(0, omittedCount).Select(i => Signed(TestItem.PrivateKeyB, (ulong)i)).ToArray();
        Transaction[] entries = [included, .. omitted];
        Block block = Build.A.Block.WithGasLimit(30_000_000).WithTransactions([Signed(TestItem.PrivateKeyA, 0)])
            .WithInclusionListTransactions(entries).TestObject;

        RecoverSignatures sut = new(new EthereumEcdsa(TestBlockchainIds.ChainId), new TestSpecProvider(Bogota.Instance), LimboLogs.Instance);
        sut.RecoverData(block);
        using ArrayPoolList<int> remaining = InclusionListValidator.SelectCandidates(block, entries, Bogota.Instance, missingSendersOnly: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(included.SenderAddress, Is.Null);
            Assert.That(block.Transactions[0].SenderAddress, Is.EqualTo(TestItem.AddressA));
            Assert.That(omitted.Select(tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressB));
            Assert.That(remaining, Is.Empty);
        }
    }

    private static RecoverSignatures CreateRangeSut()
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        return new RecoverSignatures(_ecdsa, specProvider, Substitute.For<ILogManager>());
    }

    /// <summary>A canonical secp256k1 proof frame has its signer recovered ahead of execution, over the canonical
    /// signature hash for a zero msg and over its own msg otherwise; a proof that is not a canonical signature is left
    /// to the precompile.</summary>
    [TestCase(false, false, true)]
    [TestCase(true, false, true)]
    [TestCase(false, true, false)]
    public void RecoverData_FrameTxOnlyBlock_RecoversSecp256k1ProofSigners(bool explicitMsg, bool highS, bool recovered)
    {
        PrivateKey signer = TestItem.PrivateKeyB;
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            explicitMsg ? FrameTxTestFrames.DigestProof(signer, 7) : FrameTxTestFrames.Secp256k1Proof(signer.Address),
            FrameTxTestFrames.SelfVerify());
        tx.ChainId = BlockchainIds.GenericNonRealNetwork;
        tx.DecodedMaxFeePerGas = 100;
        if (!explicitMsg) FrameTxTestFrames.SignSecp256k1(tx, signer);
        if (highS)
        {
            TxFrame proof = tx.Frames![0];
            byte[] data = proof.Data.ToArray();
            UInt256 s = new(data.AsSpan(TxFrame.ClaimLength + 33, 32), isBigEndian: true);
            (SecP256k1Curve.N - s).ToBigEndian(data.AsSpan(TxFrame.ClaimLength + 33, 32));
            tx.Frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, data);
        }

        ValueHash256 message = explicitMsg ? new ValueHash256(tx.Frames![0].GetProofMsg()) : FrameTxSigHash.ComputeValue(tx);
        Block block = Build.A.Block.WithTransactions([tx]).TestObject;
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        RecoverSignatures sut = new(_ecdsa, specProvider, Substitute.For<ILogManager>());

        sut.RecoverData(block);

        Assert.That(tx.Frames![0].TryGetSecp256k1Recovery(in message, out Address recoveredSigner), Is.EqualTo(recovered));
        if (recovered) Assert.That(recoveredSigner, Is.EqualTo(signer.Address));
    }

    /// <summary>Recovery ahead of execution settles exactly the proofs the protocol verifier accepts, so it never settles
    /// one the verifier would reject.</summary>
    [TestCase("canonical", true)]
    [TestCase("high-s", false)]
    [TestCase("v=2", false)]
    [TestCase("r=0", false)]
    [TestCase("r=N", false)]
    [TestCase("wrong-length", false)]
    public void RecoverData_Secp256k1Proof_AgreesWithTheProtocolVerifier(string mutation, bool canonical)
    {
        TxFrame proof = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 7);
        byte[] data = proof.Data.ToArray();
        Span<byte> signature = data.AsSpan(TxFrame.ClaimLength);
        switch (mutation)
        {
            case "high-s":
                (SecP256k1Curve.N - new UInt256(signature.Slice(33, 32), isBigEndian: true)).ToBigEndian(signature.Slice(33, 32));
                signature[0] ^= 1;
                break;
            case "v=2":
                signature[0] = 2;
                break;
            case "r=0":
                signature.Slice(1, 32).Clear();
                break;
            case "r=N":
                SecP256k1Curve.N.ToBigEndian(signature.Slice(1, 32));
                break;
            case "wrong-length":
                data = [.. data, 0];
                break;
        }
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA,
            new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, data),
            FrameTxTestFrames.SelfVerify());
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);

        new RecoverSignatures(_ecdsa, specProvider, Substitute.For<ILogManager>()).RecoverData(Build.A.Block.WithTransactions([tx]).TestObject);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.Frames![0].HasSecp256k1Recovery(), Is.EqualTo(canonical), "recovered");
            Assert.That(Secp256k1ProtocolVerifier.Instance.Run(data, Eip8141Prototype.Instance).IsSuccess, Is.EqualTo(canonical), "verified");
        }
    }

    /// <summary>A proof the pool's protocol verifier accepted is recovered from the sender cache, not by the ECDSA.</summary>
    [Test]
    public void RecoverData_Secp256k1ProofVerifiedOnAdmission_IsNotRecoveredAgain()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 0x5c),
            FrameTxTestFrames.SelfVerify());
        Assert.That(FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Eip8141Prototype.Instance, preempt: null, out _, out string error), Is.True, error);
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        RecoverSignatures sut = new(Substitute.For<IEthereumEcdsa>(), specProvider, Substitute.For<ILogManager>());

        sut.RecoverData(Build.A.Block.WithTransactions([tx]).TestObject);

        bool recovered = tx.Frames![0].TryGetSecp256k1Recovery(new ValueHash256(tx.Frames[0].GetProofMsg()), out Address signer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered, Is.True);
            Assert.That(signer, Is.EqualTo(TestItem.AddressB));
        }
    }

    [Test]
    public void RecoverData_SenderRecoveredButAuthorityMissing_RecoversAuthority()
    {
        PrivateKey signer = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithAuthorizationCode(_ecdsa.Sign(authority, 0, Address.Zero, 0))
            .SignedAndResolved(signer)
            .TestObject;

        Block block = Build.A.Block
            .WithTransactions([tx])
            .TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.IsAuthorizationListEnabled.Returns(true);
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        RecoverSignatures sut = new(
            _ecdsa,
            specProvider,
            Substitute.For<ILogManager>());

        sut.RecoverData(block);

        Assert.That(tx.AuthorizationList[0].Authority, Is.EqualTo(authority.Address));
    }

    [Test]
    public void RecoverData_FirstSenderAlreadyRecovered_RecoversRemainingSenders()
    {
        PrivateKey signerA = TestItem.PrivateKeyA;
        PrivateKey signerB = TestItem.PrivateKeyB;
        Transaction recovered = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithNonce(0)
            .SignedAndResolved(signerA)
            .TestObject;
        Transaction notRecovered = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithNonce(1)
            .SignedAndResolved(signerB)
            .WithSenderAddress(null)
            .TestObject;

        Block block = Build.A.Block
            .WithTransactions([recovered, notRecovered])
            .TestObject;

        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        RecoverSignatures sut = new(
            _ecdsa,
            specProvider,
            Substitute.For<ILogManager>());

        sut.RecoverData(block);

        Assert.That(notRecovered.SenderAddress, Is.EqualTo(signerB.Address));
    }

#nullable enable

    private const int DrainTimeoutMs = 10_000;
    private const int PollMs = 5;

    private sealed class SignalWork(TaskCompletionSource signal) : IThreadPoolWorkItem
    {
        public void Execute() => signal.SetResult();
    }

    [Test]
    public void Recovery_shares_worker_budget_with_authorization_lists([Values] bool background, [Values(0, 1, 3, 4)] int budget, [Values] bool shared)
    {
        using ManualResetEventSlim recovering = new();
        using ManualResetEventSlim release = new(!background || !shared || budget < 3);
        ConcurrentBag<int> observedBudgets = [];
        IEthereumEcdsa ecdsa = Substitute.For<IEthereumEcdsa>();
        ecdsa.RecoverAddress(Arg.Any<Signature>(), Arg.Any<ValueHash256>()).Returns(_ =>
        {
            observedBudgets.Add(ParallelUnbalancedWork.WorkerScheduler.Current?.Concurrency ?? 0);
            recovering.Set();
            release.Wait(DrainTimeoutMs * 2);
            return TestItem.AddressA;
        });
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.IsAuthorizationListEnabled.Returns(true);
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<IEthereumEcdsa>(ecdsa)
            .Build();
        RecoverSignatures recovery = container.Resolve<RecoverSignatures>();
        Transaction[] txs = new Transaction[4];
        ulong baseNonce = UnseenNonce();
        for (int i = 0; i < txs.Length; i++)
        {
            AuthorizationTuple[] authorizations = new AuthorizationTuple[4];
            for (int j = 0; j < authorizations.Length; j++)
                authorizations[j] = _ecdsa.Sign(TestItem.PrivateKeyA, 0, Address.Zero, baseNonce + (ulong)(i * authorizations.Length + j));
            txs[i] = Build.A.Transaction.WithType(TxType.SetCode).WithNonce(baseNonce + (ulong)i)
                .WithAuthorizationCode(authorizations).SignedAndResolved(TestItem.PrivateKeyA).WithSenderAddress(null).TestObject;
        }

        ParallelUnbalancedWork.WorkerGroup? group = shared ? new(budget == 0 ? 2 : budget) : null;
        using ParallelUnbalancedWork.WorkerScope? entered = group?.Enter();
        using ParallelUnbalancedWork.WorkerScope? outer = budget == 0 ? null : ParallelUnbalancedWork.BeginWorkerScope(budget);
        if (background)
        {
            recovery.StartRecovery(TestItem.KeccakA, txs, spec);
            if (!release.IsSet)
            {
                TaskCompletionSource competing = new(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    Assert.That(recovering.Wait(DrainTimeoutMs), Is.True);
                    group!.Queue(new SignalWork(competing));
                    Assert.That(competing.Task.Wait(DrainTimeoutMs), Is.True);
                }
                finally
                {
                    release.Set();
                }
            }
            Assert.That(() => recovery.IsRecoveryInFlight(txs), Is.False.After(DrainTimeoutMs, PollMs));
            if (group?.Concurrency == 1) recovery.RecoverData(txs, spec);
        }
        else recovery.RecoverData(txs, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedBudgets.Count, Is.InRange(16, 20));
            int expectedBudget = group?.Concurrency ?? (background ? Math.Max(1, Environment.ProcessorCount / 2) : budget == 0 ? Environment.ProcessorCount : budget);
            if (background && group is { Concurrency: > 2 }) expectedBudget -= 2;
            Assert.That(observedBudgets, Is.All.EqualTo(expectedBudget));
            Assert.That(txs.Select(tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
            Assert.That(txs.SelectMany(tx => tx.AuthorizationList!).Select(auth => auth.Authority), Is.All.EqualTo(TestItem.AddressA));
            Assert.That(ParallelUnbalancedWork.WorkerScope.Current, Is.SameAs(outer ?? entered));
        }
    }

    [Test]
    public void Recovery_shares_worker_budget_with_frame_tx_proofs([Values] bool background)
    {
        ConcurrentBag<int> observedBudgets = [];
        IEthereumEcdsa ecdsa = Substitute.For<IEthereumEcdsa>();
        ecdsa.RecoverAddress(Arg.Any<Signature>(), Arg.Any<ValueHash256>()).Returns(_ =>
        {
            observedBudgets.Add(ParallelUnbalancedWork.WorkerScheduler.Current?.Concurrency ?? 0);
            return TestItem.AddressA;
        });
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        RecoverSignatures recovery = new(ecdsa, specProvider, Substitute.For<ILogManager>());

        TxFrame[] frames = new TxFrame[7];
        // Digests unique to each case, as the sender cache would otherwise serve the second case from the first.
        for (int i = 0; i < 6; i++)
            frames[i] = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyA, (byte)(i + (background ? 0xa1 : 0xb1)));
        frames[6] = FrameTxTestFrames.SelfVerify();
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, frames);
        tx.ChainId = BlockchainIds.GenericNonRealNetwork;
        tx.DecodedMaxFeePerGas = 100;
        Transaction[] txs = [tx];

        if (background)
        {
            recovery.StartRecovery(TestItem.KeccakA, txs, spec);
            Assert.That(() => recovery.IsRecoveryInFlight(txs), Is.False.After(DrainTimeoutMs, PollMs));
        }
        else
        {
            recovery.RecoverData(txs, spec);
        }

        using (Assert.EnterMultipleScope())
        {
            int expectedBudget = background ? Math.Max(1, Environment.ProcessorCount / 2) : Environment.ProcessorCount;
            Assert.That(observedBudgets.Count, Is.EqualTo(6));
            Assert.That(observedBudgets, Is.All.EqualTo(expectedBudget));
            Assert.That(tx.Frames!.Take(6).Select(static f => f.HasSecp256k1Recovery()), Is.All.True);
        }
    }

    /// <summary>
    /// Block warming looks a block's transactions up by hash on its own threads, the mempool runs' takeover among them;
    /// background recovery hashes each transaction it recovers as it goes, so none of them is hashed there.
    /// </summary>
    [Test]
    public void StartRecovery_LeavesEveryTransactionItRecoveredHashed([Values(2, 6)] int count)
    {
        // Decoded as a payload is: hashed on the first read.
        Transaction[] txs = TxsDecoder.DecodeTxs(
            [.. SignedTransactions(count).Select(static tx => Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping))], skipErrors: false).Transactions;
        Assert.That(txs.Select(static tx => tx.IsHashCalculated), Is.All.False, "precondition: decoding leaves the hashes to the first read");
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        RecoverSignatures sut = new(_ecdsa, specProvider, Substitute.For<ILogManager>());

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create());

        Assert.That(() => sut.IsRecoveryInFlight(txs), Is.False.After(DrainTimeoutMs, PollMs));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
            Assert.That(txs.Select(static tx => tx.IsHashCalculated), Is.All.True);
        }
    }

    [Test]
    public void Recovery_batches_hash_only_the_borrowed_bytes_and_cover_the_tail([Values] bool replace)
    {
        const int count = 513;
        Transaction[] txs = SignedTransactions(count);
        byte[][] encodings = Array.ConvertAll(txs, Encode);
        for (int i = 0; i < count; i++) txs[i].SetPreHashMemoryNoLock(encodings[i]);
        // A precomputed hash in a claim leaves both neighbouring runs eligible for batching.
        for (int i = 5; i < count; i += 16) _ = txs[i].Hash;
        byte[] original = encodings[0];
        if (replace) encodings[0] = encodings[1];
        RecoverSignatures sut = new(_ecdsa, Substitute.For<ISpecProvider>(), LimboLogs.Instance);

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create(), encodings);
        Assert.That(() => sut.IsRecoveryInFlight(txs), Is.False.After(DrainTimeoutMs, PollMs));

        encodings[0] = original;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs.Select(static tx => tx.IsHashCalculated), Is.All.True);
            Assert.That(txs.Select(static tx => tx.Hash), Is.EqualTo(encodings.Select(static bytes => Keccak.Compute(bytes))));
            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
        }
    }

    /// <summary>
    /// Workers hash a batch ahead of their claims when a batch kernel exists; a helper on the processing thread
    /// hashes only the transactions it recovers, as its caller waits on one sender.
    /// </summary>
    [Test]
    public void Recovery_hashes_ahead_only_on_its_workers()
    {
        int workers = Math.Max(1, Environment.ProcessorCount / 2);
        // Past the furthest point the workers can hash ahead to from their first claims.
        int helpedUntil = 2 * workers + 40;
        using ManualResetEventSlim gate = new();
        Transaction[] txs = SignedTransactions(helpedUntil + 32);
        byte[][] encodings = Array.ConvertAll(txs, Encode);
        for (int i = 0; i < txs.Length; i++) txs[i].SetPreHashMemoryNoLock(encodings[i]);
        GatedEcdsa ecdsa = new(_ecdsa, gate, [.. txs.Select(static tx => tx.Signature!)], Environment.CurrentManagedThreadId);
        RecoverSignatures sut = new(ecdsa, Substitute.For<ISpecProvider>(), LimboLogs.Instance);

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create(), encodings);
        ISenderRecoveryProgress progress = sut.GetInFlight(txs)!;
        try
        {
            Assert.That(() => ecdsa.Parked, Is.EqualTo(workers).After(DrainTimeoutMs, PollMs), "each worker parks on its first claim");
            int hashedByWorkers = txs.Count(static tx => tx.IsHashCalculated);
            if (KeccakHash.MaxBatchWidth != 0) Assert.That(hashedByWorkers, Is.GreaterThan(workers), "the workers hash ahead of their claims");
            else Assert.That(hashedByWorkers, Is.EqualTo(workers), "without a batch kernel only the claims are hashed");

            progress.HelpUntilRecovered(txs[helpedUntil]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(txs[helpedUntil].SenderAddress, Is.EqualTo(TestItem.AddressA));
                Assert.That(txs.Take(helpedUntil + 1).Select(static tx => tx.IsHashCalculated), Is.All.True);
                Assert.That(txs.Skip(helpedUntil + 1).Select(static tx => tx.IsHashCalculated), Is.All.False, "the helper does not hash ahead");
            }
        }
        finally
        {
            ReleaseAndDrain(gate, sut, txs);
        }
    }

    [Test]
    public void StartRecovery_WhileRunning_PipelineStepLeavesTheBlockAlone()
    {
        using ManualResetEventSlim gate = new();
        Transaction[] txs =
        [
            Signed(TestItem.PrivateKeyA, UnseenNonce()),
            Signed(TestItem.PrivateKeyB, UnseenNonce()),
        ];
        // The block constructor copies the array, so only the shared transaction objects identify the recovery.
        Block block = new(Build.A.BlockHeader.TestObject, txs, []);
        RecoverSignatures sut = CreateSut(gate, txs[0], txs[1]);

        sut.StartRecovery(block.Hash!, txs, ReleaseSpecSubstitute.Create());

        // On a regression the step recovers inline and parks on the gate, so it must not run on the test thread.
        Task step = Task.Run(() => sut.RecoverDataForQueuedProcessing(block));
        try
        {
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
            Assert.That(sut.IsRecoveryInFlight(block.Transactions), Is.True);
#pragma warning restore NUnit2045
            Assert.That(step.Wait(DrainTimeoutMs), Is.True, "the pipeline step must not wait for the running recovery");
            Assert.That(txs[0].SenderAddress, Is.Null, "the pipeline step must not recover behind the running recovery");
        }
        finally
        {
            ReleaseAndDrain(gate, sut, txs, step);
        }

        Assert.That(txs.Select(static tx => tx.SenderAddress), Is.EqualTo(new[] { TestItem.AddressA, TestItem.AddressB }));
    }

    /// <summary>
    /// Tracing and one-time processing read transaction fields before execution, so their entry point must
    /// recover every sender while another recovery is in flight. An array of the same length starting with the same
    /// transaction, as a payload-improvement build produces, is not that recovery: the processing thread would help
    /// it, recovering another block's senders.
    /// </summary>
    [Test]
    public void RecoverData_WhileAnotherRecoveryIsInFlight_StillRecoversEverySender()
    {
        using ManualResetEventSlim gate = new();
        ulong nonce = UnseenNonce();
        Transaction shared = Signed(TestItem.PrivateKeyA, nonce);
        Transaction parked = Signed(TestItem.PrivateKeyC, nonce + 1);
        Transaction[] inFlight = [shared, parked];
        Transaction[] traced = [shared, Signed(TestItem.PrivateKeyB, nonce + 2)];
        Block block = new(Build.A.BlockHeader.TestObject, traced, []);
        RecoverSignatures sut = CreateSut(gate, parked);

        try
        {
            sut.StartRecovery(TestItem.KeccakA, inFlight, ReleaseSpecSubstitute.Create());

            Assert.That(sut.IsRecoveryInFlight(block.Transactions), Is.False, "only the same transactions identify the recovery");

            sut.RecoverData(block);

            Assert.That(traced[1].SenderAddress, Is.EqualTo(TestItem.AddressB));
        }
        finally
        {
            ReleaseAndDrain(gate, sut, inFlight);
        }
    }

    /// <summary>
    /// Tracing and one-time processing must not defer to the recovery in flight, even when it is recovering the very
    /// same transactions: they read the senders as soon as the call returns.
    /// </summary>
    [Test]
    public void RecoverData_WhileTheSameTransactionsAreRecovering_RecoversEverySenderWithoutWaiting()
    {
        using ManualResetEventSlim gate = new();
        Transaction[] txs = SignedTransactions(2);
        Block block = new(Build.A.BlockHeader.TestObject, txs, []);
        GatedEcdsa ecdsa = new(_ecdsa, gate, [txs[0].Signature!], Environment.CurrentManagedThreadId);
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        RecoverSignatures sut = new(ecdsa, specProvider, Substitute.For<ILogManager>());

        sut.StartRecovery(block.Hash!, txs, spec);
        try
        {
            Assert.That(() => ecdsa.Parked, Is.EqualTo(1).After(DrainTimeoutMs, PollMs), "the worker holds the first transaction");
            Assert.That(sut.IsRecoveryInFlight(txs), Is.True);

            sut.RecoverData(block);

            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
        }
        finally
        {
            ReleaseAndDrain(gate, sut, txs);
        }
    }

    [Test]
    public void StartRecovery_Cancelled_LeavesTheRemainingSendersToThePipeline([Values] bool parallel)
    {
        using ManualResetEventSlim gate = new();
        using CancellationTokenSource cts = new();
        // More transactions than workers, so a cancelled parallel run cannot have claimed them all.
        Transaction[] txs = SignedTransactions(parallel ? Environment.ProcessorCount + 4 : 2);
        RecoverSignatures sut = CreateSut(gate, txs);

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create(), cancellationToken: cts.Token);
        cts.Cancel();
        ReleaseAndDrain(gate, sut, txs);

        Assert.That(txs.Select(static tx => tx.SenderAddress), Has.Some.Null);
    }

    [Test]
    public void StartRecovery_ResentPayload_DoesNotStartASecondRecovery()
    {
        using ManualResetEventSlim gate = new();
        ulong nonce = UnseenNonce();
        Transaction[] first = SignedTransactions(2, nonce);
        Transaction[] resent = SignedTransactions(2, nonce);
        RecoverSignatures sut = CreateSut(gate, first[0], first[1]);

        try
        {
            sut.StartRecovery(TestItem.KeccakA, first, ReleaseSpecSubstitute.Create());
            sut.StartRecovery(TestItem.KeccakA, resent, ReleaseSpecSubstitute.Create());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sut.IsRecoveryInFlight(first), Is.True);
                Assert.That(sut.IsRecoveryInFlight(resent), Is.False, "the resent payload's own transactions stay with the pipeline");
            }
        }
        finally
        {
            ReleaseAndDrain(gate, sut, first);
        }
    }

    /// <summary>
    /// <see cref="RecoverSignatures.StartRecovery"/> is called on the injected instance and the skip is read by
    /// the pipeline step; were those two different instances the check would always be false and every block
    /// would be recovered twice, with nothing failing.
    /// </summary>
    [Test]
    public void PipelineStepAndInjectedInstance_AreTheSame()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .Build();

        Assert.That(
            container.Resolve<IReadOnlyList<IBlockPreprocessorStep>>(),
            Has.Some.SameAs(container.Resolve<RecoverSignatures>()));
    }

    public enum Encodings { SignedTampered, Swapped, Short }

    /// <summary>Signed payloads are hashed out of the given encodings, and encodings of other transactions are ignored.</summary>
    [Test]
    public void Recovery_HashesSignedPayloadsOutOfAlignedEncodings(
        [Values] bool background, [Values] Encodings kind, [Values(TxType.Legacy, TxType.EIP1559)] TxType type)
    {
        // A random nonce gives transactions signing hashes the process-wide sender cache has not seen.
        // An encoding carrying the transaction's own signature over another payload makes its use show in the
        // recovered addresses.
        ulong nonce = UnseenNonce();
        Transaction[] txs = [Signed(TestItem.PrivateKeyA, nonce, type), Signed(TestItem.PrivateKeyB, nonce + 1, type)];
        byte[][] encodings = kind switch
        {
            Encodings.SignedTampered => [EncodeTampered(txs[0]), EncodeTampered(txs[1])],
            Encodings.Swapped => [Encode(txs[1]), Encode(txs[0])],
            _ => [Encode(txs[0])],
        };
        bool used = kind == Encodings.SignedTampered;
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        RecoverSignatures sut = new(_ecdsa, specProvider, Substitute.For<ILogManager>());

        if (background)
        {
            sut.StartRecovery(TestItem.KeccakA, txs, spec, encodings);
            Assert.That(() => sut.IsRecoveryInFlight(txs), Is.False.After(DrainTimeoutMs, PollMs));
        }
        else
        {
            sut.RecoverData(new Block(Build.A.BlockHeader.TestObject, txs, []) { EncodedTransactions = encodings });
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs[0].SenderAddress, used ? Is.Not.EqualTo(TestItem.PrivateKeyA.Address) : Is.EqualTo(TestItem.PrivateKeyA.Address));
            Assert.That(txs[1].SenderAddress, used ? Is.Not.EqualTo(TestItem.PrivateKeyB.Address) : Is.EqualTo(TestItem.PrivateKeyB.Address));
        }
    }

    /// <summary>
    /// A consumer that needs a sender a worker holds recovers the transactions no worker has claimed on its own thread
    /// instead of recovering that one again, and leaves the held one to its worker once nothing is left to claim.
    /// </summary>
    [Test]
    public void HelpUntilRecovered_ClaimsTheUnclaimedSenders_AndLeavesTheHeldOneToItsWorker()
    {
        int workers = Math.Max(1, Environment.ProcessorCount / 2);
        using ManualResetEventSlim gate = new();
        Transaction[] txs = SignedTransactions(workers + 8);
        GatedEcdsa ecdsa = new(_ecdsa, gate, [.. txs.Select(static tx => tx.Signature!)], Environment.CurrentManagedThreadId);
        RecoverSignatures sut = new(ecdsa, Substitute.For<ISpecProvider>(), Substitute.For<ILogManager>());

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create());
        ISenderRecoveryProgress progress = sut.GetInFlight(txs)!;
        try
        {
            // Each worker parks on its first claim; the first one claimed holds the first transaction.
            Assert.That(() => ecdsa.Parked, Is.GreaterThan(0).After(DrainTimeoutMs, PollMs), "a worker parks on its first claim");

            progress.HelpUntilRecovered(txs[0]);

            // The helper's count is final once it returns; a worker that started late may still be on its way to the
            // gate with what it claimed, so the parked count is waited for.
            int helped = ecdsa.RecoveredOnUnparkedThread;
            Assert.That(helped, Is.Positive, "the unclaimed senders are recovered here");
            Assert.That(() => ecdsa.Parked, Is.EqualTo(txs.Length - helped).After(DrainTimeoutMs, PollMs), "whatever no worker holds is recovered here");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txs[0].SenderAddress, Is.Null, "a held sender is left to its worker");
                Assert.That(progress.IsCompleted, Is.False, "the parked workers still hold their claims");
            }
        }
        finally
        {
            ReleaseAndDrain(gate, sut, txs);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
            Assert.That(progress.Recovered, Is.EqualTo(txs.Length));
        }
    }

    /// <summary>A helper stops claiming as soon as its own sender lands, leaving later transactions to the workers.</summary>
    [Test]
    public void HelpUntilRecovered_StopsOnceItsOwnSenderLands()
    {
        using ManualResetEventSlim gate = new();
        // Few enough to be recovered one at a time on the work item's own thread, which parks on the first.
        Transaction[] txs = SignedTransactions(3);
        GatedEcdsa ecdsa = new(_ecdsa, gate, [txs[0].Signature!], Environment.CurrentManagedThreadId);
        RecoverSignatures sut = new(ecdsa, Substitute.For<ISpecProvider>(), Substitute.For<ILogManager>());

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create());
        ISenderRecoveryProgress progress = sut.GetInFlight(txs)!;
        try
        {
            Assert.That(() => ecdsa.Parked, Is.EqualTo(1).After(DrainTimeoutMs, PollMs), "the worker holds the first transaction");

            progress.HelpUntilRecovered(txs[1]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(txs[1].SenderAddress, Is.EqualTo(TestItem.AddressA));
                Assert.That(txs[2].SenderAddress, Is.Null, "a later transaction is left to the worker");
                Assert.That(ecdsa.RecoveredOnUnparkedThread, Is.EqualTo(1));
            }
        }
        finally
        {
            ReleaseAndDrain(gate, sut, txs);
        }

        Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
    }

    /// <summary>
    /// A helper recovers other transactions on the caller's thread, so an unexpected failure on one of them must not
    /// reach the caller: its own sender is left to its own attempt, as without help.
    /// </summary>
    [Test]
    public void HelpUntilRecovered_KeepsAnotherTransactionsFailureFromTheCaller()
    {
        using ManualResetEventSlim gate = new();
        Transaction[] txs = SignedTransactions(Math.Max(1, Environment.ProcessorCount / 2) + 4);
        GatedEcdsa ecdsa = new(_ecdsa, gate, [.. txs.Select(static tx => tx.Signature!)], Environment.CurrentManagedThreadId, unparkedThrows: true);
        RecoverSignatures sut = new(ecdsa, Substitute.For<ISpecProvider>(), Substitute.For<ILogManager>());

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create());
        ISenderRecoveryProgress progress = sut.GetInFlight(txs)!;
        try
        {
            Assert.That(() => ecdsa.Parked, Is.GreaterThan(0).After(DrainTimeoutMs, PollMs), "a worker holds the first transaction");

            Assert.That(() => progress.HelpUntilRecovered(txs[0]), Throws.Nothing);
            Assert.That(ecdsa.RecoveredOnUnparkedThread, Is.EqualTo(1), "the helper stops at the failure");
        }
        finally
        {
            ReleaseAndDrain(gate, sut, txs);
        }
    }

    /// <summary>
    /// A worker that fails unexpectedly ends the recovery with transactions unclaimed. A helper that took the recovery
    /// before then claims nothing, so a completed recovery's count is final and the senders are left to their own
    /// attempts, as without help.
    /// </summary>
    [Test]
    public void HelpUntilRecovered_ClaimsNothing_AfterAWorkerFailureEndedTheRecovery()
    {
        using ManualResetEventSlim gate = new();
        // Few enough to be recovered one at a time on the work item's own thread, which the failure ends.
        Transaction[] txs = SignedTransactions(3);
        GatedEcdsa ecdsa = new(_ecdsa, gate, [txs[0].Signature!], parkedThrows: true);
        RecoverSignatures sut = new(ecdsa, Substitute.For<ISpecProvider>(), Substitute.For<ILogManager>());

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create());
        ISenderRecoveryProgress progress = sut.GetInFlight(txs)!;
        gate.Set();
        Assert.That(progress.WaitForCompletion(DrainTimeoutMs), Is.True, "the failure ends the recovery");

        progress.HelpUntilRecovered(txs[2]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.Null);
            Assert.That(progress.Recovered, Is.Zero);
        }
    }

    /// <summary>
    /// The workers can finish while a helper still recovers a transaction it claimed; the recovery completes only once
    /// that helper leaves, so a consumer never reads a completed recovery with a sender still missing.
    /// </summary>
    [Test]
    public void Recovery_CompletesOnlyAfterAHelperStillRecovering_WhenItsWorkersFinishFirst()
    {
        int workers = Math.Max(1, Environment.ProcessorCount / 2);
        using ManualResetEventSlim workerGate = new();
        using ManualResetEventSlim helperGate = new();
        Transaction[] txs = SignedTransactions(workers + 1);
        ISenderRecoveryProgress? progress = null;
        Thread helper = new(() => progress!.HelpUntilRecovered(txs[0]));
        GatedEcdsa ecdsa = new(_ecdsa, workerGate, [.. txs.Select(static tx => tx.Signature!)], helper.ManagedThreadId, helperGate);
        RecoverSignatures sut = new(ecdsa, Substitute.For<ISpecProvider>(), Substitute.For<ILogManager>());

        sut.StartRecovery(TestItem.KeccakA, txs, ReleaseSpecSubstitute.Create());
        progress = sut.GetInFlight(txs)!;
        try
        {
            Assert.That(() => ecdsa.Parked, Is.GreaterThan(0).After(DrainTimeoutMs, PollMs), "a worker holds the first transaction");
            helper.Start();
            Assert.That(() => ecdsa.RecoveredOnUnparkedThread, Is.EqualTo(1).After(DrainTimeoutMs, PollMs), "the helper holds an unclaimed transaction");

            workerGate.Set();
            Assert.That(() => txs.Count(static tx => tx.SenderAddress is null), Is.EqualTo(1).After(DrainTimeoutMs, PollMs), "the workers recover everything else");

            Assert.That(progress.WaitForCompletion(200), Is.False, "the helper's sender has not landed");
        }
        finally
        {
            workerGate.Set();
            helperGate.Set();
            Assert.That(helper.ThreadState == ThreadState.Unstarted || helper.Join(DrainTimeoutMs), Is.True, "the helper must leave once released");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(progress.WaitForCompletion(DrainTimeoutMs), Is.True);
            Assert.That(txs.Select(static tx => tx.SenderAddress), Is.All.EqualTo(TestItem.AddressA));
            Assert.That(progress.Recovered, Is.EqualTo(txs.Length));
        }
    }

    private static byte[] Encode(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

    private static byte[] EncodeTampered(Transaction tx) =>
        Encode(Build.A.Transaction.WithType(tx.Type).WithChainId(tx.ChainId).WithNonce(tx.Nonce + 2).WithSignature(tx.Signature!).TestObject);

    private static Transaction Signed(PrivateKey signer, ulong nonce, TxType type = TxType.Legacy) =>
        Build.A.Transaction.WithType(type).WithNonce(nonce).SignedAndResolved(signer).WithSenderAddress(null).TestObject;

    private static Transaction[] SignedTransactions(int count) => SignedTransactions(count, UnseenNonce());

    private static Transaction[] SignedTransactions(int count, ulong firstNonce) =>
        Enumerable.Range(0, count).Select(i => Signed(TestItem.PrivateKeyA, firstNonce + (ulong)i)).ToArray();

    /// <summary>
    /// A nonce no other test signs with, so the process-wide sender cache holds no entry for the transaction and its
    /// recovery reaches the ecdsa under test.
    /// </summary>
    private static ulong UnseenNonce() => TestContext.CurrentContext.Random.NextULong(ulong.MaxValue / 2);

    private static RecoverSignatures CreateSut(ManualResetEventSlim gate, params Transaction[] parked)
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(releaseSpec);
        GatedEcdsa ecdsa = new(_ecdsa, gate, parked.Select(static tx => tx.Signature!).ToArray());
        return new RecoverSignatures(ecdsa, specProvider, Substitute.For<ILogManager>());
    }

    /// <summary>Lets the parked recoveries through and waits for everything started, so no thread outlives the gate.</summary>
    private static void ReleaseAndDrain(ManualResetEventSlim gate, RecoverSignatures sut, Transaction[] txs, Task? started = null)
    {
        gate.Set();
        started?.Wait(DrainTimeoutMs);
        Assert.That(() => sut.IsRecoveryInFlight(txs), Is.False.After(DrainTimeoutMs, PollMs));
    }

    /// <summary>
    /// Delegates to a real ecdsa, parking the recoveries of the given signatures on a gate, except on
    /// <paramref name="unparkedThread"/>, and counting the recoveries made on that thread; those wait on
    /// <paramref name="unparkedGate"/> instead when one is given, and fail with an unexpected exception when
    /// <paramref name="unparkedThrows"/> is set. Parked recoveries fail the same way once released when
    /// <paramref name="parkedThrows"/> is set.
    /// </summary>
    private sealed class GatedEcdsa(IEthereumEcdsa inner, ManualResetEventSlim gate, Signature[] parked, int unparkedThread = -1, ManualResetEventSlim? unparkedGate = null, bool unparkedThrows = false, bool parkedThrows = false) : IEthereumEcdsa
    {
        private int _parked;
        private int _onUnparkedThread;

        public ulong ChainId => inner.ChainId;
        public int Parked => Volatile.Read(ref _parked);
        public int RecoveredOnUnparkedThread => Volatile.Read(ref _onUnparkedThread);

        public Address? RecoverAddress(Signature signature, in ValueHash256 message)
        {
            if (Environment.CurrentManagedThreadId == unparkedThread)
            {
                Interlocked.Increment(ref _onUnparkedThread);
                unparkedGate?.Wait();
                return unparkedThrows ? throw new InvalidOperationException("unexpected recovery failure") : inner.RecoverAddress(signature, in message);
            }

            foreach (Signature candidate in parked)
            {
                if (ReferenceEquals(candidate, signature))
                {
                    Interlocked.Increment(ref _parked);
                    gate.Wait();
                    if (parkedThrows) throw new InvalidOperationException("unexpected recovery failure");
                    break;
                }
            }

            return inner.RecoverAddress(signature, in message);
        }

        public Signature Sign(PrivateKey privateKey, in ValueHash256 message) => inner.Sign(privateKey, in message);
        public PublicKey? RecoverPublicKey(Signature signature, in ValueHash256 message) => inner.RecoverPublicKey(signature, in message);
        public CompressedPublicKey? RecoverCompressedPublicKey(Signature signature, in ValueHash256 message) => inner.RecoverCompressedPublicKey(signature, in message);
    }
}
