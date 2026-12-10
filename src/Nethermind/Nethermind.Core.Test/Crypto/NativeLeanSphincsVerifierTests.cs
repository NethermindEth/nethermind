// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Ethereum.PostQuantum;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

public class NativeLeanSphincsVerifierTests
{
    public enum Tamper { None, Signature, Message, PublicKey, Length }

    [Test]
    public void Verify_GivesTheBackendsVerdict([Values] Tamper tamper)
    {
        using SphincsSecretKey key = SphincsSecretKey.FromSeed(TestItem.KeccakA.BytesToArray());
        byte[] message = [.. TestItem.KeccakB.Bytes, 0, 0, 0, 0];
        byte[] signature = key.Sign(message);
        byte[] publicKey = key.GetPublicKey();
        switch (tamper)
        {
            case Tamper.Signature: signature[^1] ^= 1; break;
            case Tamper.Message: message[0] ^= 1; break;
            case Tamper.PublicKey: publicKey[0] ^= 1; break;
            case Tamper.Length: signature = signature[..^1]; break;
        }

        bool valid = NativeLeanSphincsVerifier.Instance.Verify(publicKey, message, signature);

        Assert.That(valid, Is.EqualTo(tamper == Tamper.None));
    }

    /// <remarks>Probing for a missing library costs about a millisecond per attempt, and every gossiped leanSPHINCS
    /// claim would pay it again.</remarks>
    [Test]
    public void Verify_WithoutTheNativeLibrary_ProbesForItOnce()
    {
        DllNotFoundException missing = new("lean_pq_native");
        int probes = 0;
        NativeLeanSphincsVerifier verifier = new(() =>
        {
            probes++;
            throw missing;
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FaultOf(verifier), Is.SameAs(missing));
            Assert.That(FaultOf(verifier), Is.SameAs(missing));
            Assert.That(probes, Is.EqualTo(1));
        }
    }

    [Test]
    public void Verify_WithAnotherProtocolVersion_IsANodeFault() =>
        Assert.That(FaultOf(new NativeLeanSphincsVerifier(static () => 2)), Is.TypeOf<NotSupportedException>());

    /// <remarks>On x64 the backend needs AVX2 and PCLMULQDQ; without them it must not be entered.</remarks>
    [Test]
    public void Verify_OnAnUnsupportedCpu_IsANodeFault()
    {
        PlatformNotSupportedException unsupported = new("AVX2");
        Assert.That(FaultOf(new NativeLeanSphincsVerifier(() => throw unsupported)), Is.SameAs(unsupported));
    }

    private static Exception? FaultOf(NativeLeanSphincsVerifier verifier)
    {
        try
        {
            verifier.Verify(new byte[Eip8141Constants.LeanSphincsPublicKeySize], new byte[Eip8141Constants.LeanSphincsMessageSize],
                new byte[Eip8141Constants.LeanSphincsSignatureSize]);
            return null;
        }
        catch (NativeLeanBackendException e)
        {
            return e.InnerException;
        }
    }
}
