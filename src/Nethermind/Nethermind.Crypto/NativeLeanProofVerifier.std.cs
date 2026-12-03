// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Ethereum.PostQuantum;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Crypto;

/// <summary>Verifies and proves EIP-8288 aggregates with leanVM's generic signature aggregation, from the
/// <c>Ethereum.LeanPq</c> package.</summary>
/// <remarks>A missing library, a protocol mismatch or an unsupported CPU throws <see cref="NativeLeanBackendException"/>
/// instead of returning a verdict: reporting it as a rejection would mark a valid block invalid.</remarks>
public sealed class NativeLeanProofVerifier : ILeanProofVerifier
{
    public static readonly NativeLeanProofVerifier Instance = new();

    private static readonly Lazy<Exception?> Backend = new(StartBackend, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<bool> WarmedUp = new(WarmUp, LazyThreadSafetyMode.ExecutionAndPublication);

    private NativeLeanProofVerifier() { }

    /// <inheritdoc/>
    /// <remarks>Starts leanVM's prover once per process, then proves one aggregate: the first proof compiles the aggregation
    /// program, which would otherwise delay the first block.</remarks>
    public void EnsureAvailable() => _ = WarmedUp.Value;

    /// <inheritdoc/>
    public bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims)
    {
        EnsureStarted();
        try
        {
            using Aggregate _ = Aggregate.FromBytes(proof, [], ToClaims(claims));
            return true;
        }
        // The bindings report bytes that are no proof of exactly these claims as a checked error.
        catch (LeanPqException)
        {
            return false;
        }
        catch (Exception e) when (IsUnavailable(e))
        {
            throw new NativeLeanBackendException("leanVM's aggregate verifier is unavailable", e);
        }
    }

    /// <inheritdoc/>
    public byte[] ProveAggregate(AggregationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Deps.Count != input.Witnesses.Count || input.RecursiveProofs.Count > LeanPq.MaxChildren || input.Claims.Count == 0)
            throw new ArgumentException("Invalid leanVM aggregation input", nameof(input));

        EnsureStarted();
        List<Aggregate> children = [with(input.RecursiveProofs.Count)];
        try
        {
            foreach (RecursiveProofInput child in input.RecursiveProofs)
                children.Add(Aggregate.FromBytes(child.Proof.Span, [], ToClaims(child.InnerDeps)));

            SignedMessage[] signatures = new SignedMessage[input.Deps.Count];
            for (int i = 0; i < signatures.Length; i++)
            {
                // Spans over the fields of a temporary copy may share one stack slot, so the copies are named.
                (ValueHash256 message, ValueHash256 publicKey) = input.Deps[i];
                signatures[i] = new SignedMessage(publicKey.Bytes, message.Bytes, input.Witnesses[i].Span);
            }

            using Aggregate aggregate = LeanPq.AggregateOnly(children, [], signatures, [], ToClaims(input.Claims));
            return aggregate.ToBytes();
        }
        catch (LeanPqException e)
        {
            throw new InvalidOperationException($"leanVM aggregation failed: {e.Message}", e);
        }
        catch (Exception e) when (IsUnavailable(e))
        {
            throw new NativeLeanBackendException("leanVM's prover is unavailable", e);
        }
        finally
        {
            foreach (Aggregate child in children) child.Dispose();
        }
    }

    private static SignatureClaim[] ToClaims(IReadOnlyList<AggregatedDependency> dependencies)
    {
        SignatureClaim[] claims = new SignatureClaim[dependencies.Count];
        for (int i = 0; i < claims.Length; i++)
        {
            (ValueHash256 message, ValueHash256 publicKey) = dependencies[i];
            claims[i] = new SignatureClaim(publicKey.Bytes, message.Bytes);
        }
        return claims;
    }

    private static void EnsureStarted()
    {
        if (Backend.Value is { } fault)
            throw new NativeLeanBackendException("EIP-8288 requires leanVM's native backend from the Ethereum.LeanPq package.", fault);
    }

    /// <returns>Why the backend cannot run, or <see langword="null"/> once its prover has started.</returns>
    private static Exception? StartBackend()
    {
        try
        {
            if (CpuLacksBackendFeatures()) return new PlatformNotSupportedException("leanVM's native backend needs AVX2 and PCLMULQDQ on x64.");
            uint version = LeanPq.ProtocolVersion;
            if (version != Eip8288Constants.LeanVmAggregationVersion)
                return new NotSupportedException($"leanVM protocol version {version}, expected {Eip8288Constants.LeanVmAggregationVersion}.");

            // One prover per process, with a thread per physical core.
            LeanPq.Setup(0);
            return null;
        }
        catch (Exception e) when (IsUnavailable(e) || e is LeanPqException)
        {
            return e;
        }
    }

    private static bool WarmUp()
    {
        EnsureStarted();
        byte[] message = new byte[LeanPq.MessageLength];
        using SphincsSecretKey key = SphincsSecretKey.FromSeed(new byte[LeanPq.SeedLength]);
        using Aggregate aggregate = LeanPq.Aggregate([], [], [new SignedMessage(key.GetPublicKey(), message, key.Sign(message))]);
        return true;
    }

    /// <remarks>Reads CPUID rather than <c>Avx2.IsSupported</c>, which follows the runtime's own intrinsic settings and not
    /// what the native library can execute.</remarks>
    private static bool CpuLacksBackendFeatures()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !X86Base.IsSupported) return false;
        const int PclmulqdqEcxBit = 1 << 1;
        const int Avx2EbxBit = 1 << 5;
        return (X86Base.CpuId(1, 0).Ecx & PclmulqdqEcxBit) == 0 || (X86Base.CpuId(7, 0).Ebx & Avx2EbxBit) == 0;
    }

    private static bool IsUnavailable(Exception e) =>
        e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or PlatformNotSupportedException;
}
