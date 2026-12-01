// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Crypto;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

public class NativeLeanSphincsVerifierTests
{
    /// <remarks>Probing for a missing library costs about a millisecond per attempt, and every gossiped leanSPHINCS
    /// claim would pay it again.</remarks>
    [Test]
    public void Verify_WithoutTheNativeLibrary_ProbesForItOnce()
    {
        byte[] signature = new byte[Eip8141Constants.LeanSphincsSignatureSize];
        Exception? first = FaultOf(signature);
        Assume.That(first, Is.Not.Null, "the native backend is present here");

        Assert.That(FaultOf(signature), Is.SameAs(first));
    }

    private static Exception? FaultOf(byte[] signature)
    {
        try
        {
            NativeLeanSphincsVerifier.Instance.Verify(default, default, signature);
            return null;
        }
        catch (NativeLeanBackendException e)
        {
            return e.InnerException;
        }
    }
}
