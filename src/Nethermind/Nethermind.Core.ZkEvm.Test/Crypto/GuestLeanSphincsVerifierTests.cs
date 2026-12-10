// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using Nethermind.Core.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Core.ZkEvm.Test.Crypto;

/// <summary>Tests that the guest's <c>LEANSPHINCS_VERIFIER</c> reaches the host signer's verdict, with its Keccak on the
/// zkVM accelerator.</summary>
/// <remarks>The host cannot bind the accelerator, so a C Keccak-f[1600] built by <see cref="NativeStub"/> stands in for
/// it and counts its calls.</remarks>
[NonParallelizable]
public class GuestLeanSphincsVerifierTests
{
    private const string StubSource = """
        #include <stdint.h>

        static const uint64_t round_constants[24] = {
            0x0000000000000001, 0x0000000000008082, 0x800000000000808a, 0x8000000080008000,
            0x000000000000808b, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
            0x000000000000008a, 0x0000000000000088, 0x0000000080008009, 0x000000008000000a,
            0x000000008000808b, 0x800000000000008b, 0x8000000000008089, 0x8000000000008003,
            0x8000000000008002, 0x8000000000000080, 0x000000000000800a, 0x800000008000000a,
            0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
        };
        static const int rotations[24] = { 1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44 };
        static const int lanes[24] = { 10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1 };
        static long calls;

        static uint64_t rotl(uint64_t x, int n) { return (x << n) | (x >> (64 - n)); }

        __attribute__((visibility("default"))) void syscall_keccak_f(uint64_t *s)
        {
            uint64_t c[5], t;
            calls++;
            for (int round = 0; round < 24; round++)
            {
                for (int x = 0; x < 5; x++) c[x] = s[x] ^ s[x + 5] ^ s[x + 10] ^ s[x + 15] ^ s[x + 20];
                for (int x = 0; x < 5; x++)
                {
                    t = c[(x + 4) % 5] ^ rotl(c[(x + 1) % 5], 1);
                    for (int y = 0; y < 25; y += 5) s[y + x] ^= t;
                }
                t = s[1];
                for (int i = 0; i < 24; i++)
                {
                    c[0] = s[lanes[i]];
                    s[lanes[i]] = rotl(t, rotations[i]);
                    t = c[0];
                }
                for (int y = 0; y < 25; y += 5)
                {
                    for (int x = 0; x < 5; x++) c[x] = s[y + x];
                    for (int x = 0; x < 5; x++) s[y + x] ^= ~c[(x + 1) % 5] & c[(x + 2) % 5];
                }
                s[0] ^= round_constants[round];
            }
        }

        __attribute__((visibility("default"))) long keccak_f_call_count(void) { return calls; }
        """;

    /// <summary>829 for a signature that reaches the root, and one for <c>keccak256(pk)</c>.</summary>
    private const long PermutationsPerVerify = 830;

    private nint _stub;
    private string? _stubDirectory;

    [OneTimeSetUp]
    public void BuildStub()
    {
        _stubDirectory = Directory.CreateTempSubdirectory("keccak-f-stub").FullName;
        _stub = NativeStub.Bind(_stubDirectory, StubSource);
    }

    [OneTimeTearDown]
    public void DeleteStubDirectory()
    {
        // The library stays loaded: the resolver cannot be removed, and the bound import keeps its address.
        if (_stubDirectory is not null)
            Directory.Delete(_stubDirectory, recursive: true);
    }

    [Test]
    public void Accepts_a_signature_and_rejects_a_changed_one([Values] bool changed)
    {
        using LeanSphincsN18PrivateKey key = LeanSphincsN18PrivateKey.FromSeed(Keccak.Compute("guest"u8).Bytes);
        Hash256 msg = Keccak.Compute("message"u8);
        byte[] signature = new byte[LeanSphincsN18.SignatureSize];
        key.Sign([.. msg.Bytes, 0, 0, 0, 0], signature);
        byte[] input = [.. Keccak.Compute(key.PublicKey).Bytes, .. msg.Bytes, .. key.PublicKey, .. signature];
        if (changed) input[^1] ^= 1;
        long callsBefore = CallCount();

        bool verified = LeanSphincsProtocolVerifier.Instance.Run(input, Osaka.Instance).IsSuccess;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verified, Is.EqualTo(!changed));
            Assert.That(CallCount() - callsBefore, Is.EqualTo(PermutationsPerVerify), "Keccak-f calls on the accelerator");
        }
    }

    private unsafe long CallCount() =>
        ((delegate* unmanaged<long>)NativeLibrary.GetExport(_stub, "keccak_f_call_count"))();
}
