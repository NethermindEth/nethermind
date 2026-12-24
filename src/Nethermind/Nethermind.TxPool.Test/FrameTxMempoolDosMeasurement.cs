// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Spec;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core.Test.Modules;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

/// <summary>
/// Measures mempool rejection latency for invalid EIP-8141 frame transactions using a real
/// EVM-backed simulator and TxPool. Reports raw-sample p50/p99 for total admission and simulation.
/// </summary>
/// <remarks>
/// Unlike the other measurement harnesses, this exercises the complete admission path with a real
/// simulator. Simulation uses <c>FrameTxValidationTracer</c>, so its timings are not directly comparable
/// with EVM-only measurements using <c>NullTxTracer</c>.
///
/// Results are appended as <c>RESULT key=value</c> lines to <c>FRAME_MEMPOOL_DOS_OUT</c>, then
/// <c>FRAME_RETRY_OUT</c>, or <c>frame-mempool-dos.txt</c> in the temp directory.
/// </remarks>
[TestFixture]
[Explicit("measurement harness")]
[NonParallelizable]
public class FrameTxMempoolDosMeasurement
{
    /// <summary>Untimed submissions used to warm the instrumented interpreter.</summary>
    private const int Warmup = 600;
    private const int Samples = 1_000;
    private const long BlockGasLimit = 30_000_000;

    /// <summary>Shared verification floor used by the baseline measurement.</summary>
    private const ulong VerifyGas = Eip8141Constants.MaxVerifyGas;

    private const ulong Ceiling100k = 100_000;
    private const ulong Ceiling235_8k = 235_800;
    private const ulong Ceiling250k = 250_000;
    private const ulong Ceiling300k = 300_000;
    private const ulong Ceiling400k = 400_000;
    private const ulong Ceiling500k = 500_000;

    /// <summary>soispoke v2's declared profile budget across VERIFY, recent-root and signature costs.</summary>
    private const ulong SoispokeProfileBudget = Ceiling235_8k;
    private const ulong SoispokeVerifyFrameGas = 225_000;

    /// <summary>The plain ceiling sweep shared by the keccak-wide budget-burning and signature-stuffed cases.</summary>
    private static readonly ulong[] SweptCeilings =
        [Ceiling100k, Ceiling235_8k, Ceiling250k, Ceiling300k, Ceiling400k, Ceiling500k];

    /// <summary>Small frame budget reserved by the signature-stuffing shape.</summary>
    private const ulong MinimalFrameGas = 400;

    /// <summary>Maximum secp256k1 proof frames that fit after reserving <see cref="MinimalFrameGas"/>, beside the
    /// VERIFY frame within <see cref="Eip8141Constants.MaxFrames"/>.</summary>
    private static int StuffedProofCount(ulong ceiling) =>
        (int)Math.Min((ceiling - MinimalFrameGas) / FrameTxTestFrames.Secp256k1ProofGas, Eip8141Constants.MaxFrames - 1);

    /// <summary>Hardware-relative floor used to detect accidentally cached signature recovery.</summary>
    private const double MinRecoveryFractionForCredibleWork = 0.5;

    private const int RecoveryCalibrationSamples = 200;

    /// <summary>Minimum fraction of available gas a budget-burning shape must consume.</summary>
    private const double BudgetBurnFloor = 0.99;

    /// <summary>Allowed difference between declared frame gas and EVM entry gas.</summary>
    private const ulong MaxFrameEntryCharge = 3_000;

    private const string Groth16ArtifactRootVariable = "FRAME_GROTH16_ARTIFACTS";

    private static readonly byte[] ProofInvalidSelector = [0x7f, 0xcd, 0xd1, 0xf4];

    /// <summary>Tolerance when cross-checking Groth16 frame gas against <c>gas.txt</c>.</summary>
    private const double Groth16GasTolerance = 0.02;

    /// <summary>Threshold below which no call is pairing-sized. <see cref="PaidPairingCallGas"/> already implies
    /// this once a call exists; kept only so a prefix that fails before any pairing-sized call gets its own
    /// message instead of being misread as an underpaid pairing.</summary>
    private const long MinPairingCallGas = 150_000;

    private const long Bn254FourPairPrice = 181_000;

    /// <summary>STATICCALL cost of a fully paid four-pair ecPairing: its price plus the warm access to the pre-warmed precompile.</summary>
    private const long PaidPairingCallGas = Bn254FourPairPrice + (long)GasCostOf.WarmStateRead;

    private static readonly Address Sender = TestItem.AddressA;
    private static readonly UInt256 SenderBalance = 1_000.Ether;

    private readonly record struct Groth16Sweep(
        string Directory, ulong SweepCeiling, ulong FrameGasLimit, ulong ExpectedFrameGas, Groth16Failure Failure);

    private enum Groth16Failure
    {
        RevertsProofInvalid,
        ReturnsFalse,
    }

    private readonly record struct FrameGasReadout(ulong Available, ulong Burned, int Ops);

    private static readonly Dictionary<string, Groth16Sweep> Groth16Sweeps = new()
    {
        ["groth16-250k"] = new Groth16Sweep(
            "sweep-250k", 250_000, 250_000, 240_731, Groth16Failure.RevertsProofInvalid),
        ["groth16-300k"] = new Groth16Sweep(
            "sweep-300k", 300_000, 300_000, 292_843, Groth16Failure.RevertsProofInvalid),
        ["groth16-400k"] = new Groth16Sweep(
            "sweep-400k", 400_000, 400_000, 390_553, Groth16Failure.RevertsProofInvalid),
        ["groth16-500k"] = new Groth16Sweep(
            "sweep-500k", 500_000, 500_000, 488_241, Groth16Failure.RevertsProofInvalid),
        ["groth16-soispoke-v2"] = new Groth16Sweep(
            "sweep-soispoke", SoispokeProfileBudget, SoispokeVerifyFrameGas, 202_307, Groth16Failure.ReturnsFalse),
    };

    private static IEnumerable<TestCaseData> BudgetBurningCases()
    {
        foreach (string shape in new string[] { "jump", "keccak" })
        {
            foreach (ulong ceiling in SweptCeilings)
            {
                yield return new TestCaseData(shape, ceiling);
            }
        }

        foreach (ulong ceiling in SweptCeilings)
        {
            yield return new TestCaseData("keccak-wide", ceiling);
        }
    }

    private static IEnumerable<TestCaseData> Groth16Cases()
    {
        foreach (string shape in new string[]
                 { "groth16-250k", "groth16-300k", "groth16-400k", "groth16-500k", "groth16-soispoke-v2" })
        {
            yield return new TestCaseData(shape);
        }
    }

    private static IEnumerable<TestCaseData> CeilingCases()
    {
        foreach (ulong ceiling in SweptCeilings)
        {
            if (ceiling < Eip8141Constants.MaxVerifyGas)
            {
                continue;
            }

            yield return new TestCaseData(ceiling);
        }
    }

    private long _lastPairingCallGas;

    private ILogManager _logManager = null!;
    private ISpecProvider _specProvider = null!;
    private EthereumEcdsa _ethereumEcdsa = null!;
    private BasicTestBlockchain? _chain;
    private TestReadOnlyStateProvider _poolState = null!;
    private IBlockTree _blockTree = null!;
    private TxPool _txPool = null!;
    private FrameTxPrefixSimulator? _realSimulator;
    private List<double> _simulateMicros = null!;

    private ulong _frameExecutionGasLimit = VerifyGas;
    private ulong _verifyGasCeiling = VerifyGas;

    private int _proofCount;

    /// <summary>Never reset, so no transaction finds its proof signers in the process-wide signer cache.</summary>
    private static int s_nextProofChain;

    private byte[] _frameCalldataPrefix = [];

    [SetUp]
    public void Setup()
    {
        _logManager = LimboLogs.Instance;
        _specProvider = new TestSpecProvider(Eip8141Prototype.Instance);
        _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);
        _simulateMicros = [with(Warmup + Samples + 1)];
        _frameExecutionGasLimit = VerifyGas;
        _frameCalldataPrefix = [];
        _proofCount = 0;

        _txPool = null!;
        _realSimulator = null;
        _chain = null;
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_txPool is not null) await _txPool.DisposeAsync();
        _realSimulator?.Dispose();
        _chain?.Dispose();
    }

    /// <summary>
    /// Measures rejection of prefixes that exhaust their frame budget. Shapes vary CPU work per unit
    /// of gas while keeping their behavior stable across ceilings.
    /// </summary>
    [TestCaseSource(nameof(BudgetBurningCases))]
    public Task Reject_cost_of_a_budget_burning_prefix(string shape, ulong ceiling) => MeasureFrameRejection(shape, ceiling);

    /// <summary>Measures immediate rejection caused by a banned validation-prefix opcode.</summary>
    [TestCase(Ceiling100k)]
    public Task Reject_cost_of_a_banned_opcode_prefix(ulong ceiling) => MeasureFrameRejection("banned-opcode", ceiling);

    /// <summary>Measures rejection after a complete Groth16 verification with an invalid proof or input.</summary>
    [TestCaseSource(nameof(Groth16Cases))]
    public Task Reject_cost_of_a_groth16_verifier_prefix(string shape) =>
        MeasureFrameRejection(shape, Groth16Sweeps[shape].FrameGasLimit);

    /// <summary>Measures ordinary transaction rejection as the non-frame admission baseline.</summary>
    [Test]
    public async Task Reject_cost_of_an_ordinary_transaction()
    {
        await BuildHarness(senderCode: []);

        Transaction probe = OrdinaryTx(0);
        AcceptTxResult probeResult = _txPool.SubmitTx(probe, TxHandlingOptions.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probeResult, Is.EqualTo(AcceptTxResult.InsufficientFunds),
                $"the baseline must be rejected for want of funds, not by another filter (got {probeResult})");
            Assert.That(probe.SenderAddress, Is.EqualTo(TestItem.AddressB), "the sender was not recovered, so no ecrecover was paid for");
            Assert.That(_simulateMicros, Is.Empty, "an ordinary transaction must never reach the frame simulator");
        }

        SubmitWarmup(BuildOrdinarySamples(1, Warmup));

        List<double> submitMicros = TimeSamples(BuildOrdinarySamples(1 + Warmup, Samples),
            result => result == AcceptTxResult.InsufficientFunds,
            (i, result) => $"sample {i} was not rejected for want of funds: {result}");

        Assert.That(_simulateMicros, Is.Empty, "the baseline must not have run the EVM");

        submitMicros.Sort();
        Emit($"case=ecrecover_baseline shape=ordinary_1559 samples={submitMicros.Count} "
             + $"submit_p50_us={Percentile(submitMicros, 0.50):F1} "
             + $"submit_p99_us={Percentile(submitMicros, 0.99):F1} "
             + $"submit_max_us={submitMicros[^1]:F1} "
             + $"simulate_samples=0 rejected_by=InsufficientFunds");
    }

    private async Task MeasureFrameRejection(string shape, ulong ceiling)
    {
        bool isGroth16 = Groth16Sweeps.TryGetValue(shape, out Groth16Sweep sweep);
        byte[] code;
        if (isGroth16)
        {
            code = LoadGroth16Sweep(sweep);
        }
        else
        {
            _frameExecutionGasLimit = ceiling;
            code = PrefixCode(shape);
        }

        await BuildHarness(code, isGroth16 ? sweep.SweepCeiling : ceiling);

        // Probe outside the timed loop to verify that the intended workload entered the EVM.
        FrameGasReadout gas = isGroth16
            ? AssertGroth16FailsAfterThePairing(sweep)
            : ProbeSyntheticShape(shape, ceiling);

        // Immediate rejection spends almost no gas, so normalize it by offered rather than burned gas.
        bool normalizeByOffered = shape == "banned-opcode";
        ulong normalizingGas = normalizeByOffered ? _frameExecutionGasLimit : gas.Burned;

        long probeFailuresBefore = Volatile.Read(ref Metrics.PendingTransactionsFrameTxSimulationFailed);

        Transaction probe = FrameTx(0);
        AcceptTxResult probeResult = _txPool.SubmitTx(probe, TxHandlingOptions.None);
        string probeReason = probeResult.ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probeResult, Is.EqualTo(AcceptTxResult.FrameSimulationFailed),
                $"the probe must be rejected by the simulation stage, not by a cheaper upstream filter (got {probeReason})");
            Assert.That(_simulateMicros, Is.Not.Empty, "the simulation decorator recorded nothing, so the EVM never ran");
            Assert.That(_txPool.GetPendingTransactionsCount(), Is.Zero, "a rejected frame transaction must not occupy a pool slot");
            Assert.That(Volatile.Read(ref Metrics.PendingTransactionsFrameTxSimulationFailed),
                Is.GreaterThan(probeFailuresBefore), "the simulation-failure counter did not move");
            Assert.That(probeReason, Does.Contain(ExpectedRejectionReason(shape)),
                $"the prefix was rejected, but not the way {shape} rejects, so the sample is not the shape it claims to be");
        }

        SubmitWarmup(BuildFrameSamples(1, Warmup));

        Transaction[] samples = BuildFrameSamples(1 + Warmup, Samples);
        _simulateMicros.Clear();

        long simulationFailuresBefore = Volatile.Read(ref Metrics.PendingTransactionsFrameTxSimulationFailed);

        List<double> submitMicros = TimeSamples(samples,
            result => result == AcceptTxResult.FrameSimulationFailed,
            (i, result) => $"sample {i} was not rejected by the simulation stage: {result}");

        Assert.That(_simulateMicros, Has.Count.EqualTo(Samples),
            "one simulation per submission is what makes the two spans comparable");

        // Samples are paired, so subtraction gives the non-EVM cost for each submission.
        List<double> nonEvmMicros = [with(Samples)];
        for (int i = 0; i < Samples; i++) nonEvmMicros.Add(submitMicros[i] - _simulateMicros[i]);

        List<double> simulateMicros = [.. _simulateMicros];
        submitMicros.Sort();
        simulateMicros.Sort();
        nonEvmMicros.Sort();

        Emit($"case=frame_reject shape={shape} verify_gas={_frameExecutionGasLimit} "
             + (isGroth16 ? $"sweep_ceiling={sweep.SweepCeiling} measurement_scope=isolated_verifier " : "")
             + (isGroth16 ? $"pairing_call_gas={_lastPairingCallGas} " : "")
             + $"frame_gas_available={gas.Available} frame_gas_burned={gas.Burned} frame_ops={gas.Ops} samples={Samples} "
             + $"submit_p50_us={Percentile(submitMicros, 0.50):F1} "
             + $"submit_p99_us={Percentile(submitMicros, 0.99):F1} "
             + $"submit_max_us={submitMicros[^1]:F1} "
             + $"simulate_p50_us={Percentile(simulateMicros, 0.50):F1} "
             + $"simulate_p99_us={Percentile(simulateMicros, 0.99):F1} "
             + $"simulate_max_us={simulateMicros[^1]:F1} "
             + $"nonevm_p50_us={Percentile(nonEvmMicros, 0.50):F1} "
             + $"nonevm_p99_us={Percentile(nonEvmMicros, 0.99):F1} "
             + $"submit_us_per_Mgas={Percentile(submitMicros, 0.50) * 1_000_000 / normalizingGas:F1} "
             + $"us_per_Mgas_basis={(normalizeByOffered ? "offered" : "burned")} "
             + $"simulation_failures={Volatile.Read(ref Metrics.PendingTransactionsFrameTxSimulationFailed) - simulationFailuresBefore} "
             + $"reject_reason=\"{probeReason}\"");
    }

    // Nearest-rank keeps every reported percentile tied to an observed sample.
    private static double Percentile(List<double> sorted, double quantile)
    {
        if (sorted.Count == 0) return double.NaN;
        int rank = (int)Math.Ceiling(quantile * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }

    private void SubmitWarmup(Transaction[] warmup)
    {
        for (int i = 0; i < warmup.Length; i++) _txPool.SubmitTx(warmup[i], TxHandlingOptions.None);
    }

    private List<double> TimeSamples(
        Transaction[] samples, Func<AcceptTxResult, bool> isExpected, Func<int, AcceptTxResult, string> describeFailure)
    {
        List<double> submitMicros = [with(samples.Length)];
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            AcceptTxResult result = _txPool.SubmitTx(samples[i], TxHandlingOptions.None);
            submitMicros.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            if (!isExpected(result)) Assert.Fail(describeFailure(i, result));
        }
        return submitMicros;
    }

    private static byte[] JumpLoop() =>
        Prepare.EvmCode
            .Op(Instruction.JUMPDEST)
            .PushData(0)
            .Op(Instruction.JUMP)
            .Done;

    private static byte[] KeccakLoop() =>
        Prepare.EvmCode
            .Op(Instruction.JUMPDEST)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.KECCAK256)
            .Op(Instruction.POP)
            .PushData(0)
            .Op(Instruction.JUMP)
            .Done;

    private static byte[] KeccakWideLoop() =>
        Prepare.EvmCode
            .Op(Instruction.JUMPDEST)
            .PushData(4096)
            .PushData(0)
            .Op(Instruction.KECCAK256)
            .Op(Instruction.POP)
            .PushData(0)
            .Op(Instruction.JUMP)
            .Done;

    // TIMESTAMP is rejected immediately outside the canonical expiry verifier.
    private static byte[] BannedOpcode() =>
        Prepare.EvmCode
            .Op(Instruction.TIMESTAMP)
            .Op(Instruction.POP)
            .Op(Instruction.STOP)
            .Done;

    [TestCaseSource(nameof(CeilingCases))]
    public async Task Reject_cost_of_a_signature_stuffed_prefix(ulong ceiling)
    {
        int count = StuffedProofCount(ceiling);

        await BuildHarness(PrefixCode("banned-opcode"), ceiling);
        _frameExecutionGasLimit = MinimalFrameGas;
        _proofCount = count;

        ulong declaredGas = FrameTxValidation.ValidationWorkGas(FrameTx(0));
        Assert.That(declaredGas, Is.LessThanOrEqualTo(ceiling),
            "the declared budget must fit the ceiling it claims, or the row is labelled with a budget the "
            + "transaction never asked for");

        // The frame count can bind before the ceiling does, so the probe one gas over it widens the VERIFY frame.
        long gasRefusalsBefore = Metrics.PendingTransactionsFrameTxVerifyGasTooHigh;
        _frameExecutionGasLimit = MinimalFrameGas + ceiling - declaredGas + 1;
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
        Assert.That(_txPool.SubmitTx(FrameTx(0), TxHandlingOptions.None),
            Is.EqualTo(AcceptTxResult.FrameTxVerifyGasTooHigh),
            $"{count} proof frames behind a prefix one gas over {ceiling} must be refused by the declared-gas gate; "
            + "if they are not, the pool is not enforcing the ceiling this row claims");
#pragma warning restore NUnit2045
        Assert.That(Metrics.PendingTransactionsFrameTxVerifyGasTooHigh, Is.EqualTo(gasRefusalsBefore + 1));
        _frameExecutionGasLimit = MinimalFrameGas;

        long signatureFailuresBefore = Metrics.PendingTransactionsFrameTxProofInvalid;
#pragma warning disable NUnit2045 // Keep transaction admission and its dependent pool state or subsequent admissions fail-fast.
        Assert.That(_txPool.SubmitTx(FrameTx(0), TxHandlingOptions.None),
            Is.Not.EqualTo(AcceptTxResult.Accepted), "the probe was admitted");
#pragma warning restore NUnit2045
        Assert.That(Metrics.PendingTransactionsFrameTxProofInvalid, Is.EqualTo(signatureFailuresBefore + 1),
            "the refusal must come from the proof filter, or this measures a cheaper upstream one");
        Assert.That(_simulateMicros, Is.Empty,
            "the EVM must not run: this cost is charged before simulation, which is the point");

        SubmitWarmup(BuildFrameSamples(1, Warmup));

        Transaction[] samples = BuildFrameSamples(1 + Warmup, Samples);
        long sampledFailuresBefore = Metrics.PendingTransactionsFrameTxProofInvalid;
        List<double> submitMicros = TimeSamples(samples,
            result => result != AcceptTxResult.Accepted,
            (i, _) => $"sample {i} was admitted");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Metrics.PendingTransactionsFrameTxProofInvalid,
                Is.EqualTo(sampledFailuresBefore + Samples),
                "every timed submission must have been refused by the proof filter");
            Assert.That(_simulateMicros, Is.Empty, "the EVM must not run for any sample");
        }

        submitMicros.Sort();
        double p50 = Percentile(submitMicros, 0.50);
        double admissionPerSignature = p50 / count;

        double recoveryMicros = TimeOneRecovery();
        Assert.That(admissionPerSignature, Is.GreaterThan(recoveryMicros * MinRecoveryFractionForCredibleWork),
            $"{admissionPerSignature:F1} us per signature against a locally timed recovery of "
            + $"{recoveryMicros:F1} us is too cheap for real curve work; suspect a cache");

        Emit($"case=signature_reject scheme=secp256k1 ceiling={ceiling} signatures={count} "
             + $"declared_gas={declaredGas} samples={Samples} submit_p50_us={p50:F1} "
             + $"submit_p99_us={Percentile(submitMicros, 0.99):F1} admission_us_per_signature={admissionPerSignature:F2} "
             + $"submit_max_us={submitMicros[^1]:F1} tx_bytes={FrameTx(0).GetLength()} "
             + $"submit_us_per_Mgas={p50 / declaredGas * 1_000_000:F1} basis=declared_prefix_gas evm_ran=no");
    }

    /// <summary>Times median secp256k1 recovery cost using the admission implementation.</summary>
    private double TimeOneRecovery()
    {
        Hash256 digest = new(ValueKeccak.Compute("calibration"u8).ToByteArray());
        Signature signature = _ethereumEcdsa.Sign(TestItem.PrivateKeyA, digest);

        for (int i = 0; i < RecoveryCalibrationSamples; i++) _ethereumEcdsa.RecoverAddress(signature, digest);

        List<double> micros = [with(RecoveryCalibrationSamples)];
        for (int i = 0; i < RecoveryCalibrationSamples; i++)
        {
            long start = Stopwatch.GetTimestamp();
            _ethereumEcdsa.RecoverAddress(signature, digest);
            micros.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }

        micros.Sort();
        return Percentile(micros, 0.50);
    }

    private static byte[] PrefixCode(string shape) => shape switch
    {
        "jump" => JumpLoop(),
        "keccak" => KeccakLoop(),
        "keccak-wide" => KeccakWideLoop(),
        "banned-opcode" => BannedOpcode(),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown prefix shape")
    };

    private static string ExpectedRejectionReason(string shape) => shape switch
    {
        "banned-opcode" => "banned opcode TIMESTAMP",
        _ when Groth16Sweeps.TryGetValue(shape, out Groth16Sweep sweep)
               && sweep.Failure == Groth16Failure.ReturnsFalse
            => "validation prefix never set a payer",
        _ => "validation prefix frame reverted"
    };

    /// <summary>
    /// Probes a synthetic shape outside the timed path and verifies that it received and consumed the gas
    /// its measurement claims.
    /// </summary>
    private FrameGasReadout ProbeSyntheticShape(string shape, ulong ceiling)
    {
        FrameGasReadout readout = ProbeFrame();

        Assert.That(readout.Available, Is.GreaterThanOrEqualTo(ceiling - MaxFrameEntryCharge),
            $"{shape} entered the EVM with {readout.Available} gas against the {ceiling} it declared. CapFrameGas "
            + $"capped it at the configured budget {_verifyGasCeiling}, so these are the "
            + "constant's numbers wearing this ceiling's label.");

        if (shape == "banned-opcode")
        {
            Assert.That(readout.Burned, Is.LessThan(MaxFrameEntryCharge),
                $"{shape} burned {readout.Burned} gas, so it did not abort on its first instruction and the "
                + "sample is not the shape it claims to be");
        }
        else
        {
            Assert.That(readout.Burned, Is.GreaterThanOrEqualTo((ulong)(readout.Available * BudgetBurnFloor)),
                $"{shape} consumed {readout.Burned} of the {readout.Available} gas it was granted, so it did not "
                + "burn its budget and the µs/Mgas denominator is not the work that was done");
        }

        return readout;
    }

    /// <summary>
    /// Executes one validation-prefix transaction with action and instruction tracing, returning top-level
    /// frame gas and instruction counts.
    /// </summary>
    private FrameGasReadout ProbeFrame(FrameGasProbeTracer? tracer = null)
    {
        BlockHeader head = _blockTree.Head!.Header;
        FrameGasProbeTracer probe = tracer ?? new FrameGasProbeTracer();
        probe.MaxVerifyGas = _verifyGasCeiling;

        using IReadOnlyTxProcessorSource source = _chain!.ReadOnlyTxProcessingEnvFactory.Create();
        using (IReadOnlyTxProcessingScope scope = source.Build(head))
        {
            scope.TransactionProcessor.SetBlockExecutionContext(head);
            scope.TransactionProcessor.Process(FrameTx(0), probe, ExecutionOptions.FrameValidationPrefixOnly);
        }

        Assert.That(probe.TopLevelFrames, Is.EqualTo(1),
            "the sender's code never entered the EVM, so the frame ran EIP-8141 default verify code and the "
            + "measurement would describe a signature-list revert instead of the intended work");

        return new FrameGasReadout(probe.TopLevelFrameGasAvailable, probe.TopLevelFrameGas, probe.TopLevelOps);
    }

    /// <summary>
    /// Prices the margin a measured-charge width scheme needs. The EIP-8141 validation prefix may read only
    /// <c>tx.sender</c> storage, so the only way a sender can make its own prefix cost more between admission and a
    /// later revalidation is to have it read one more of its own slots cold. Each such slot is exactly one
    /// <see cref="GasCostOf.ColdSLoad"/> under EIP-2929, which is the per-slot margin, and no foreign state change can
    /// move the number.
    /// </summary>
    [Test]
    public async Task Margin_each_added_sender_slot_costs_one_cold_sload([Values(8, 16)] int slots)
    {
        _frameExecutionGasLimit = VerifyGas;
        await BuildHarness(OwnStorageReadPrefix(slots));

        FrameGasProbeTracer probe = new();
        FrameGasReadout readout = ProbeFrame(probe);

        (int Count, long Gas) sload = probe.Histogram[Instruction.SLOAD];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sload.Count, Is.EqualTo(slots),
                "the prefix did not read each seeded sender slot once, so the per-slot cost is not isolated");
            Assert.That(sload.Gas, Is.EqualTo(slots * (long)GasCostOf.ColdSLoad),
                "a distinct sender slot read for the first time is a cold SLOAD, so the growth a measured charge "
                + "must tolerate is exactly this many gas per slot the sender adds to its own prefix");
        }

        Emit($"case=margin_cold_sload slots={slots} prefix_gas_burned={readout.Burned} "
             + $"sload_gas={sload.Gas} per_slot_gas={sload.Gas / slots} eip2929_cold_sload={GasCostOf.ColdSLoad}");
    }

    /// <summary>Verify code that reads a run of distinct <c>tx.sender</c> storage slots, each a first-touch cold
    /// SLOAD, then stops, so the measured prefix gas is a fixed overhead plus one cold SLOAD per slot.</summary>
    private static byte[] OwnStorageReadPrefix(int slots)
    {
        Prepare code = Prepare.EvmCode;
        for (int slot = 0; slot < slots; slot++)
        {
            code = code.PushData(slot).Op(Instruction.SLOAD).Op(Instruction.POP);
        }

        return code.Op(Instruction.STOP).Done;
    }

    /// <summary>Loads runtime bytecode and invalid calldata for one Groth16 sweep point.</summary>
    private byte[] LoadGroth16Sweep(Groth16Sweep sweep)
    {
        byte[] verifierCode = Groth16Artifact(sweep, "verifier.hex");
        _frameCalldataPrefix = Groth16Artifact(sweep, "calldata-invalid.hex");
        _frameExecutionGasLimit = sweep.FrameGasLimit;
        return verifierCode;
    }

    private static byte[] Groth16Artifact(Groth16Sweep sweep, string fileName)
    {
        string root = Groth16ArtifactRoot();
        string path = Path.Combine(root, sweep.Directory, fileName);
        if (!File.Exists(path))
        {
            Assert.Ignore($"Groth16 artifact {path} is missing; build it with the artifacts tree's generate.sh, "
                          + "or point FRAME_GROTH16_ARTIFACTS at a tree that has it. Must be built after the "
                          + "active-matrix build (frame-verify-gas); older artifact trees may not contain the "
                          + "250k/400k controls or the soispoke v2 profile.");
        }

        return Bytes.FromHexString(File.ReadAllText(path).Trim());
    }

    /// <summary>
    /// Verifies that the Groth16 workload reached a correctly priced four-pair BN254 pairing and consumed
    /// approximately the expected gas.
    /// </summary>
    private FrameGasReadout AssertGroth16FailsAfterThePairing(Groth16Sweep sweep)
    {
        FrameGasProbeTracer probe = new();
        FrameGasReadout readout = ProbeFrame(probe);

        DumpHistogram(sweep.Directory, probe);
        Assert.That(readout.Available, Is.GreaterThanOrEqualTo(sweep.FrameGasLimit - MaxFrameEntryCharge),
            $"{sweep.Directory} entered the EVM with {readout.Available} gas against the {sweep.FrameGasLimit} it "
            + $"declared. CapFrameGas capped it at the configured budget {_verifyGasCeiling}, "
            + "so these are the constant's numbers wearing this ceiling's label.");
        if (sweep.Failure == Groth16Failure.RevertsProofInvalid)
        {
            Assert.That(probe.TopLevelRevertOutput, Is.EqualTo(ProofInvalidSelector),
                "the frame did not revert ProofInvalid(), so it failed somewhere other than the pairing equation");
        }
        else
        {
            Assert.That(probe.TopLevelRevertOutput, Is.Null.Or.Empty,
                "this verifier returns false rather than reverting, so a revert means the frame failed for "
                + "some reason other than the pairing equation");
        }
        Assert.That(probe.CallCosts, Has.Some.GreaterThan(MinPairingCallGas),
            $"{sweep.Directory} made no ecPairing-sized call, so the prefix failed before the pairing and the "
            + "measurement describes an early exit rather than the full-cost workload");
        _lastPairingCallGas = 0;
        foreach (long cost in probe.CallCosts)
        {
            if (cost > _lastPairingCallGas) _lastPairingCallGas = cost;
        }

        Assert.That(_lastPairingCallGas, Is.EqualTo(PaidPairingCallGas),
            $"{sweep.Directory}'s pairing call cost {_lastPairingCallGas} against the {PaidPairingCallGas} of a paid "
            + $"4-pair check. Below it, 63/64 of the frame's gas left ecPairing short of its {Bn254FourPairPrice} "
            + "price, so it failed out of gas before any curve work and ProofInvalid() describes that early exit; "
            + "above it, ecPairing errored and burned the gas forwarded to it, the call expanded memory, or it is "
            + "not a 4-pair check.");

        long slack = (long)(sweep.ExpectedFrameGas * Groth16GasTolerance);
        Assert.That((long)readout.Burned, Is.EqualTo((long)sweep.ExpectedFrameGas).Within(slack),
            $"{sweep.Directory} burned {readout.Burned} gas against the {sweep.ExpectedFrameGas} its "
            + "gas.txt measured under Foundry. A small offset is expected and documented on Groth16GasTolerance; "
            + "a large one means the payload or the verifier is not the one the artifact ships.");

        return readout;
    }

    private static void DumpHistogram(string label, FrameGasProbeTracer probe)
    {
        List<KeyValuePair<Instruction, (int Count, long Gas)>> rows = [.. probe.Histogram];
        rows.Sort((a, b) => b.Value.Gas.CompareTo(a.Value.Gas));
        foreach (KeyValuePair<Instruction, (int Count, long Gas)> row in rows)
        {
            Diagnostic($"HIST {label} op={row.Key} count={row.Value.Count} gas={row.Value.Gas}");
        }

        Diagnostic($"CALLS {label} " + string.Join(",", probe.CallCosts));
    }

    private Transaction[] BuildFrameSamples(int firstSalt, int count)
    {
        Transaction[] txs = new Transaction[count];
        for (int i = 0; i < count; i++) txs[i] = FrameTx(firstSalt + i);
        return txs;
    }

    private Transaction[] BuildOrdinarySamples(int firstNonce, int count)
    {
        Transaction[] txs = new Transaction[count];
        for (int i = 0; i < count; i++) txs[i] = OrdinaryTx(firstNonce + i);
        return txs;
    }

    /// <summary>
    /// Builds a frame transaction with a fixed nonce and varying calldata salt, keeping rejected samples at
    /// the next nonce while giving each a distinct hash and distinct proof signatures.
    /// </summary>
    private Transaction FrameTx(int salt)
    {
        byte[] data = new byte[_frameCalldataPrefix.Length + 32];
        _frameCalldataPrefix.CopyTo(data, 0);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(data.Length - 4), salt);

        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = _specProvider.ChainId,
            Nonce = 0,
            SenderAddress = Sender,
            Frames = [.. FrameTxTestFrames.RecoveredSecp256k1Proofs(_proofCount, s_nextProofChain++), new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: _frameExecutionGasLimit, UInt256.Zero, data)],
            GasLimit = 1_000_000,
            GasPrice = 1.GWei,
            DecodedMaxFeePerGas = 1.GWei,
        };
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    private Transaction OrdinaryTx(int nonce) =>
        Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithChainId(_specProvider.ChainId)
            .WithNonce((ulong)nonce)
            .WithTo(TestItem.AddressC)
            .WithValue(1)
            .WithGasLimit(100_000)
            .WithMaxFeePerGas(1.GWei)
            .WithMaxPriorityFeePerGas(1.GWei)
            .Signed(_ethereumEcdsa, TestItem.PrivateKeyB)
            .TestObject;

    /// <summary>
    /// Creates a TxPool and real frame simulator backed by equivalent pool-state and EVM-state views.
    /// </summary>
    /// <remarks>The EVM side is the chain's production processing wiring, so the code cache and blockhash
    /// policy the simulation runs under are the ones a node uses; only the pool's chain-head view is seeded
    /// separately, which is what the two views existing at all is here to check.</remarks>
    private async Task BuildHarness(byte[] senderCode, ulong verifyGasCeiling = 0)
    {
        _verifyGasCeiling = Math.Max(verifyGasCeiling, Eip8141Constants.MaxVerifyGas);
        _chain = await BasicTestBlockchain.Create(builder =>
        {
            builder.AddSingleton(_specProvider);
            builder.WithGenesisPostProcessor((_, worldState, specProvider) =>
            {
                // Replaces the account TestBlockchain funds in genesis, dropping the placeholder code so only
                // the measured code is reachable. Its storage slot survives; no measured shape reads storage.
                worldState.CreateAccount(Sender, SenderBalance);
                if (senderCode.Length > 0) worldState.InsertCode(Sender, senderCode, specProvider.GenesisSpec);
                worldState.RecalculateStateRoot();
            });
        });

        // The pool refuses everything while the tree reports a zero best-suggested block, so the head has to
        // be a block rather than genesis before anything is submitted.
        await _chain.AddBlock();

        _poolState = new TestReadOnlyStateProvider();
        _poolState.CreateAccount(Sender, SenderBalance);
        if (senderCode.Length > 0) _poolState.InsertCode(senderCode, Sender);

        _blockTree = _chain.BlockTree;

        // The container registration shares the process-wide code cache; production hands the simulator its
        // own env (BlockProcessingModule) so a rolled-back deposit cannot outlive its scope.
        IReadOnlyTxProcessingEnvFactory envFactory = new AutoReadOnlyTxProcessingEnvFactory(
            _chain.Container, _chain.WorldStateManager, shareCodeCache: false);

        AssertSeededCodeIsVisibleAtHead(envFactory, _blockTree.Head!.Header, senderCode);

        // The per-head budget sheds admission after a second of simulation against one head. This harness
        // times single rejections against a fixed head, so leaving it at the default would measure the
        // shed path instead of the prefix; the flood harness is where shedding belongs.
        TxPoolConfig txPoolConfig = new()
        {
            GasLimit = BlockGasLimit,
            FrameTxMaxVerifyGas = verifyGasCeiling,
            FrameTxSimulationBudgetPerHeadMs = int.MaxValue,
        };
        _realSimulator = new FrameTxPrefixSimulator(
            envFactory,
            _blockTree,
            _specProvider,
            txPoolConfig,
            _logManager);

        _txPool = CreatePool(new TimingSimulator(_realSimulator, _simulateMicros), txPoolConfig);
    }

    /// <summary>Confirms that both pool and EVM views contain the sender code before measurement.</summary>
    /// <param name="envFactory">The same factory the simulator under measurement is given.</param>
    private void AssertSeededCodeIsVisibleAtHead(IReadOnlyTxProcessingEnvFactory envFactory, BlockHeader head, byte[] senderCode)
    {
        if (senderCode.Length == 0) return;

        Assert.That(_poolState.GetCode(Sender), Is.SequenceEqualTo(senderCode),
            "the pool's chain-head view does not carry the sender's code, so the two stores disagree");

        using IReadOnlyTxProcessorSource source = envFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(head);
        Assert.That(scope.WorldState.GetCode(Sender), Is.SequenceEqualTo(senderCode),
            "the simulator's view of the head does not carry the sender's code, so the EVM would run "
            + "default verify code and the measurement would describe the wrong work");
    }

    private TxPool CreatePool(IFrameTxPrefixSimulator frameTxPrefixSimulator, TxPoolConfig txPoolConfig)
    {
        ChainHeadInfoProvider headInfo = new(
            new ChainHeadSpecProvider(_specProvider, _blockTree),
            _blockTree,
            _poolState, new());

        return new TxPool(
            _ethereumEcdsa,
            new BlobTxStorage(),
            headInfo,
            txPoolConfig,
            new TxValidator(_specProvider.ChainId),
            new SpecChangeTxValidator(_specProvider.ChainId),
            _logManager,
            new TransactionComparerProvider(_specProvider, _blockTree).GetDefaultComparer(),
            TestFrameTxWidthLedger.For(txPoolConfig),
            ShouldGossip.Instance,
            incomingTxFilters: null,
            thereIsPriorityContract: false,
            frameTxPrefixSimulator);
    }

    /// <summary>Returns the externally generated artifact root; no machine-specific fallback is valid.</summary>
    private static string Groth16ArtifactRoot()
    {
        string? root = Environment.GetEnvironmentVariable(Groth16ArtifactRootVariable);
        if (string.IsNullOrWhiteSpace(root))
        {
            Assert.Ignore($"{Groth16ArtifactRootVariable} is unset, so the Groth16 sweep artifacts cannot be "
                          + "located. Set it to the generated artifact directory; the privacy workload is the "
                          + "one this campaign exists to price, and skipping it silently is the failure mode "
                          + "that costs the most.");
        }

        return root!;
    }

    private static void Diagnostic(string line) => TestContext.Out.WriteLine($"DEBUG {line}");

    private static void Emit(string line)
    {
        string path = Environment.GetEnvironmentVariable("FRAME_MEMPOOL_DOS_OUT")
                      ?? Environment.GetEnvironmentVariable("FRAME_RETRY_OUT")
                      ?? Path.Combine(Path.GetTempPath(), "frame-mempool-dos.txt");
        string record = $"RESULT {line} max_verify_gas_const={Eip8141Constants.MaxVerifyGas}";
        TestContext.Out.WriteLine(record);
        File.AppendAllText(path, record + Environment.NewLine);
    }

    /// <summary>Times the real simulator without modifying production code.</summary>
    private sealed class TimingSimulator(IFrameTxPrefixSimulator inner, List<double> samples) : IFrameTxPrefixSimulator
    {
        public FrameTxSimulationResult Simulate(
            Transaction tx,
            bool proofsPreVerified = false,
            bool local = false,
            CancellationToken token = default,
            Func<bool>? preempt = null)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                return inner.Simulate(tx, proofsPreVerified: proofsPreVerified, local: local, token: token, preempt: preempt);
            }
            finally
            {
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            }
        }
    }

    /// <summary>Traces the outermost validation frame to record gas, instructions, calls, and termination.</summary>
    private sealed class FrameGasProbeTracer : TxTracer, IFrameTxPrefixTracer
    {
        public ulong MaxVerifyGas { get; set; } = Eip8141Constants.MaxVerifyGas;

        public void StartPrefixFrame(TxFrame frame, bool isDeployFrame, Address target) { }

        private int _depth;
        private ulong _entryGas;

        public FrameGasProbeTracer()
        {
            IsTracingActions = true;
            IsTracingInstructions = true;
        }

        public readonly Dictionary<Instruction, (int Count, long Gas)> Histogram = [];
        public readonly List<long> CallCosts = [];
        private Instruction? _pendingOp;
        private ulong _pendingGas;

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
        {
            if (_depth != 1) return;
            CloseOp(gas);
            _pendingOp = opcode;
            _pendingGas = gas;
        }

        private void CloseOp(ulong gas)
        {
            if (_pendingOp is null) return;
            (int Count, long Gas) prev = Histogram.TryGetValue(_pendingOp.Value, out (int Count, long Gas) v) ? v : (0, 0L);
            long cost = (long)_pendingGas - (long)gas;
            Histogram[_pendingOp.Value] = (prev.Count + 1, prev.Gas + cost);
            if (_pendingOp.Value == Instruction.STATICCALL) CallCosts.Add(cost);
            TopLevelOps++;
            _pendingOp = null;
        }

        public int TopLevelOps { get; private set; }

        public int TopLevelFrames { get; private set; }

        public ulong TopLevelFrameGas { get; private set; }

        public ulong TopLevelFrameGasAvailable { get; private set; }

        public byte[] TopLevelRevertOutput { get; private set; } = [];

        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
        {
            if (++_depth == 1)
            {
                TopLevelFrames++;
                _entryGas = gas;
                TopLevelFrameGasAvailable = gas;
            }
        }

        public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) => Leave(gas);

        public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode) => Leave(gas);

        public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output)
        {
            if (_depth == 1) TopLevelRevertOutput = output.ToArray();
            Leave(gas);
        }

        public override void ReportActionError(EvmExceptionType evmExceptionType) => Leave(0);

        private void Leave(ulong remainingGas)
        {
            if (_depth == 1) { CloseOp(remainingGas); TopLevelFrameGas = _entryGas - remainingGas; }
            if (_depth > 0) _depth--;
        }
    }
}
