// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Threading.Tasks;
using CkzgLib;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

public class KzgPolynomialCommitmentsTests
{
    private delegate bool VerifyProof(ReadOnlySpan<byte> commitment, ReadOnlySpan<byte> z, ReadOnlySpan<byte> y, ReadOnlySpan<byte> proof);

    [Test]
    public void Commitment_hash_matches_versioned_sha256([Values(-16, 0, 1, 32, 48)] int destinationOffset)
    {
        const int inputOffset = 17;
        byte[] buffer = new byte[100];
        new Random(42).NextBytes(buffer);
        Span<byte> commitment = buffer.AsSpan(inputOffset, Ckzg.BytesPerCommitment);
        byte[] expected = (byte[])buffer.Clone();
        Span<byte> expectedHash = expected.AsSpan(inputOffset + destinationOffset, SHA256.HashSizeInBytes);
        SHA256.HashData(commitment, expectedHash);
        expectedHash[0] = 0x01;

        bool success = KzgPolynomialCommitments.TryComputeCommitmentHashV1(commitment,
            buffer.AsSpan(inputOffset + destinationOffset, SHA256.HashSizeInBytes));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.True);
            Assert.That(buffer, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Commitment_hash_rejects_invalid_input_before_checking_destination([Values(0, 47, 49)] int length)
    {
        byte[] destination = [0xab];

        bool success = KzgPolynomialCommitments.TryComputeCommitmentHashV1(new byte[length], destination);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.False);
            Assert.That(destination[0], Is.EqualTo(0xab));
        }
    }

    [Test]
    public void Commitment_hash_requires_exact_destination_length([Values(0, 31, 33)] int length) =>
        Assert.That(() => KzgPolynomialCommitments.TryComputeCommitmentHashV1(new byte[Ckzg.BytesPerCommitment], new byte[length]),
            Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo("hashBuffer"));

    [Test]
    public void Setup_waits_for_the_in_flight_load() => WithFreshSetupState(kzg =>
    {
        Task load = StartLoad(kzg, setupFilePath: null);
        nint setup = ReadSetup(kzg);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup, Is.Not.EqualTo(nint.Zero));
            Assert.That(load.IsCompletedSuccessfully, Is.True);
        }
    });

    [Test]
    public void Setup_read_before_initialization_throws() => WithFreshSetupState(kzg =>
        Assert.That(() => ReadSetup(kzg), Throws.InstanceOf<TargetInvocationException>()
            .With.InnerException.Matches<Exception>(IsSetupUnavailable)));

    [Test]
    public void Failed_load_is_not_reported_as_an_invalid_proof([Values] bool malformed) => WithFreshSetupState(kzg =>
    {
        using TempPath setupPath = TempPath.GetTempFile();
        if (malformed) File.WriteAllText(setupPath.Path, "2\nzz\nzz\n");

        Exception? failure = Assert.Catch(() => StartLoad(kzg, setupPath.Path).GetAwaiter().GetResult());
        Assert.That(failure, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsSetupUnavailable(failure!), Is.True);
            Assert.That(failure!.Message, Does.Contain(setupPath.Path));
            Assert.That(failure.InnerException, malformed ? Is.TypeOf<InvalidOperationException>() : Is.TypeOf<ArgumentException>());
            Assert.That(kzg.GetProperty(nameof(KzgPolynomialCommitments.IsInitialized))!.GetValue(null), Is.False);
        }

        VerifyProof verify = kzg.GetMethod(nameof(KzgPolynomialCommitments.VerifyProof))!.CreateDelegate<VerifyProof>();

        Assert.That(() => verify(new byte[Ckzg.BytesPerCommitment], new byte[Ckzg.BytesPerFieldElement],
                new byte[Ckzg.BytesPerFieldElement], new byte[Ckzg.BytesPerProof]),
            Throws.Exception.SameAs(failure));
    });

    [Test]
    public void Verification_uses_the_loaded_setup_regardless_of_layout([Values] bool alternateCeremony) => WithFreshSetupState(kzg =>
    {
        string[] lines = File.ReadAllLines(DefaultSetupPath);
        int g1Count = int.Parse(lines[0]);
        int g2Count = int.Parse(lines[1]);
        if (alternateCeremony)
        {
            // Replacing tau with -tau shifts the Lagrange basis by half the domain
            // and negates every odd monomial power in both groups.
            int half = g1Count / 2;
            for (int i = 2; i < 2 + half; i++)
                (lines[i], lines[i + half]) = (lines[i + half], lines[i]);
            NegateOddPowers(lines.AsSpan(2 + g1Count, g2Count));
            NegateOddPowers(lines.AsSpan(2 + g1Count + g2Count));
        }

        using TempPath setupPath = TempPath.GetTempFile();
        int tauG2Line = 3 + g1Count;
        lines[tauG2Line] = lines[tauG2Line].Insert(2, " ");
        File.WriteAllText(setupPath.Path, $"{lines[0]} {lines[1]}\n" + string.Concat(lines.Skip(2).Select((line, i) => i % 3 == 0 ? $"\n{line} " : $"\n\n{line}\n")));

        StartLoad(kzg, setupPath.Path).GetAwaiter().GetResult();

        Random random = new(42);
        Opening opening = CreateOpening(ReadSetup(kzg), RandomBlob(random), RandomFieldElement(random));
        VerifyProof verify = kzg.GetMethod(nameof(KzgPolynomialCommitments.VerifyProof))!.CreateDelegate<VerifyProof>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify(opening.Commitment, opening.Z, opening.Y, opening.Proof), Is.True);
            Assert.That(verify(opening.Commitment, opening.Z, Increment(opening.Y), opening.Proof), Is.False);
        }

        static void NegateOddPowers(Span<string> points)
        {
            for (int i = 1; i < points.Length; i += 2)
            {
                byte[] point = Convert.FromHexString(points[i]);
                point[0] ^= 0x20;
                points[i] = Convert.ToHexString(point);
            }
        }
    });

    [Test]
    public void Setup_with_tau_g2_not_matching_tau_g1_fails_to_load() => WithFreshSetupState(kzg =>
    {
        string[] lines = File.ReadAllLines(DefaultSetupPath);
        int firstG2Line = 2 + int.Parse(lines[0]);
        (lines[firstG2Line], lines[firstG2Line + 1]) = (lines[firstG2Line + 1], lines[firstG2Line]);
        using TempPath setupPath = TempPath.GetTempFile();
        File.WriteAllLines(setupPath.Path, lines);

        Exception? failure = Assert.Catch(() => StartLoad(kzg, setupPath.Path).GetAwaiter().GetResult());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(IsSetupUnavailable(failure), Is.True);
            Assert.That(failure?.InnerException, Is.TypeOf<InvalidOperationException>());
        }
    });

    private static string DefaultSetupPath => Path.Combine(AppContext.BaseDirectory, "kzg_trusted_setup.txt");

    /// <remarks>
    /// A fresh load context gives the static setup state its own copy, untouched by whatever earlier tests
    /// in this process initialized in the shared one. The native setup it loads is freed afterwards, since
    /// unloading the context does not release it.
    /// </remarks>
    private static void WithFreshSetupState(Action<Type> test)
    {
        AssemblyLoadContext context = new(nameof(KzgPolynomialCommitmentsTests), isCollectible: true);
        Type kzg = context.LoadFromAssemblyPath(typeof(KzgPolynomialCommitments).Assembly.Location)
            .GetType(typeof(KzgPolynomialCommitments).FullName!, throwOnError: true)!;
        try
        {
            test(kzg);
        }
        finally
        {
            FieldInfo setupField = kzg.GetField("_ckzgSetup", BindingFlags.NonPublic | BindingFlags.Static)!;
            nint setup = (nint)setupField.GetValue(null)!;
            if (setup != nint.Zero)
            {
                Ckzg.FreeTrustedSetup(setup);
                setupField.SetValue(null, nint.Zero);
            }

            context.Unload();
        }
    }

    // The isolated context has its own copy of the exception type, so it is matched by name.
    private static bool IsSetupUnavailable(Exception? exception) =>
        exception?.GetType().FullName == typeof(KzgSetupUnavailableException).FullName;

    private static Task StartLoad(Type kzg, string? setupFilePath) =>
        (Task)kzg.GetMethod(nameof(KzgPolynomialCommitments.InitializeAsync))!.Invoke(null, [default(ILogger), setupFilePath])!;

    private static nint ReadSetup(Type kzg) =>
        (nint)kzg.GetProperty(nameof(KzgPolynomialCommitments.CkzgSetup), BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [TestCaseSource(nameof(ProofVerificationCases))]
    public async Task Proof_verification_matches_ckzg(byte[] commitment, byte[] z, byte[] y, byte[] proof, bool expected)
    {
        await KzgPolynomialCommitments.InitializeAsync();

        bool ckzg;
        try
        {
            ckzg = Ckzg.VerifyKzgProof(commitment, z, y, proof, KzgPolynomialCommitments.CkzgSetup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException)
        {
            ckzg = false;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(KzgPolynomialCommitments.VerifyProof(commitment, z, y, proof), Is.EqualTo(expected));
            Assert.That(ckzg, Is.EqualTo(expected));
        }
    }

    private static IEnumerable<TestCaseData> ProofVerificationCases()
    {
        byte[] infinity = [0xc0, .. new byte[Ckzg.BytesPerCommitment - 1]];
        byte[] zero = new byte[Ckzg.BytesPerFieldElement];
        byte[] one = [.. new byte[Ckzg.BytesPerFieldElement - 1], 1];
        byte[] modulus = KzgPolynomialCommitments.BlsModulusBigEndian.ToArray();
        byte[] allOnes = Enumerable.Repeat((byte)0xff, Ckzg.BytesPerFieldElement).ToArray();
        byte[] offCurve = [0x80, .. new byte[Ckzg.BytesPerCommitment - 2], 1];
        byte[] outsideSubgroup = [0x80, .. new byte[Ckzg.BytesPerCommitment - 2], 4];
        byte[] uncompressedFlags = [0x00, .. new byte[Ckzg.BytesPerCommitment - 2], 1];

        nint setup = Ckzg.LoadTrustedSetup(Path.Combine(AppContext.BaseDirectory, "kzg_trusted_setup.txt"), 0);
        try
        {
            Random random = new(42);
            Opening[] openings = new Opening[8];
            for (int i = 0; i < openings.Length; i++)
                openings[i] = CreateOpening(setup, RandomBlob(random), i == 0 ? zero : RandomFieldElement(random));

            for (int i = 0; i < openings.Length; i++)
            {
                (byte[] c, byte[] z, byte[] y, byte[] proof) = openings[i];
                Opening other = openings[(i + 1) % openings.Length];
                yield return Case($"Valid opening {i}", c, z, y, proof, true);
                yield return Case($"Wrong claimed value {i}", c, z, Increment(y), proof, false);
                yield return Case($"Wrong evaluation point {i}", c, Increment(z), y, proof, false);
                yield return Case($"Proof of another opening {i}", c, z, y, other.Proof, false);
                yield return Case($"Commitment of another opening {i}", other.Commitment, z, y, proof, false);
                yield return Case($"Commitment and proof swapped {i}", proof, z, y, c, false);
            }

            (byte[] commitment, byte[] point, byte[] value, byte[] validProof) = openings[1];
            yield return Case("Evaluation point is the modulus", commitment, modulus, value, validProof, false);
            yield return Case("Claimed value is the modulus", commitment, point, modulus, validProof, false);
            yield return Case("Evaluation point above the modulus", commitment, allOnes, value, validProof, false);
            yield return Case("Claimed value above the modulus", commitment, point, allOnes, validProof, false);
            yield return Case("Commitment off the curve", offCurve, point, value, validProof, false);
            yield return Case("Commitment outside the subgroup", outsideSubgroup, point, value, validProof, false);
            yield return Case("Proof outside the subgroup", commitment, point, value, outsideSubgroup, false);
            yield return Case("Commitment with uncompressed flags", uncompressedFlags, point, value, validProof, false);
            yield return Case("Commitment at infinity", infinity, point, value, validProof, false);
            yield return Case("Proof at infinity", commitment, point, value, infinity, false);
            yield return Case("Short commitment", commitment[1..], point, value, validProof, false);
            yield return Case("Zero polynomial", infinity, point, zero, infinity, true);
            yield return Case("Zero polynomial with a non-zero value", infinity, point, one, infinity, false);
            yield return Case("Zero polynomial at a non-canonical point", infinity, modulus, zero, infinity, false);
            // C = [y]G1 - [z]π makes C - [y]G1 + [z]π the point at infinity while π is not
            yield return Case("Commitment cancelling the proof", CancellingCommitment(point, value, validProof), point, value, validProof, false);

            byte[] constantBlob = new byte[Ckzg.BytesPerBlob];
            byte[] constant = RandomFieldElement(random);
            for (int offset = 0; offset < constantBlob.Length; offset += Ckzg.BytesPerFieldElement)
                constant.CopyTo(constantBlob, offset);
            Opening constantOpening = CreateOpening(setup, constantBlob, point);
            yield return Case("Constant polynomial", constantOpening.Commitment, point, constantOpening.Y, constantOpening.Proof, true);
            yield return Case("Constant polynomial with a wrong value", constantOpening.Commitment, point, Increment(constantOpening.Y), constantOpening.Proof, false);
        }
        finally
        {
            Ckzg.FreeTrustedSetup(setup);
        }

        static TestCaseData Case(string name, byte[] commitment, byte[] z, byte[] y, byte[] proof, bool expected) =>
            new(commitment, z, y, proof, expected) { TestName = name };
    }

    private readonly record struct Opening(byte[] Commitment, byte[] Z, byte[] Y, byte[] Proof);

    private static Opening CreateOpening(nint setup, byte[] blob, byte[] z)
    {
        byte[] commitment = new byte[Ckzg.BytesPerCommitment];
        byte[] proof = new byte[Ckzg.BytesPerProof];
        byte[] y = new byte[Ckzg.BytesPerFieldElement];
        Ckzg.BlobToKzgCommitment(commitment, blob, setup);
        Ckzg.ComputeKzgProof(proof, y, blob, z, setup);
        return new(commitment, z, y, proof);
    }

    private static byte[] RandomBlob(Random random)
    {
        byte[] blob = new byte[Ckzg.BytesPerBlob];
        for (int offset = 0; offset < blob.Length; offset += Ckzg.BytesPerFieldElement)
            RandomFieldElement(random).CopyTo(blob, offset);
        return blob;
    }

    // a zero top byte keeps the element below the BLS modulus
    private static byte[] RandomFieldElement(Random random)
    {
        byte[] element = new byte[Ckzg.BytesPerFieldElement];
        random.NextBytes(element.AsSpan(1));
        return element;
    }

    private static byte[] Increment(byte[] bigEndian)
    {
        byte[] result = (byte[])bigEndian.Clone();
        for (int i = result.Length - 1; i >= 0 && ++result[i] == 0; i--)
        {
        }

        return result;
    }

    private static byte[] CancellingCommitment(byte[] z, byte[] y, byte[] proof)
    {
        Bls.P1 zProof = new Bls.P1(new Bls.P1Affine(proof)).Mult(Enumerable.Reverse(z).ToArray());
        return Bls.P1.Generator().Mult(Enumerable.Reverse(y).ToArray()).Add(zProof.Neg()).Compress();
    }
}
