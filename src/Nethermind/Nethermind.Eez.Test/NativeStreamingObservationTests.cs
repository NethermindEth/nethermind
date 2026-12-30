// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Prove.V2;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

[NonParallelizable]
public sealed class NativeStreamingObservationTests
{
    [TestCase("static-before-history.v2.protobuf")]
    [TestCase("static-before-ordinary.v2.protobuf")]
    [TestCase("static-correct.v2.protobuf")]
    [TestCase("lookup-before-history.v2.protobuf")]
    [TestCase("lookup-before-ordinary.v2.protobuf")]
    [TestCase("lookup-correct.v2.protobuf")]
    public async Task Finalize_UpstreamObservation_UsesItsExactTransactionPosition(string filename)
    {
        using NativeObservationSession session = await NativeObservationSession.Open(filename);
        SessionOperation operation = session.NextFinalize()!;
        Assert.That(operation, Is.Not.Null);
        try
        {
            if (!session.Selected.GetProperty("accept").GetBoolean())
            {
                RpcException? rejected = await Assert.ThrowsAsync<RpcException>(() => session.Finalizer.Finalize(operation, CancellationToken.None));
                Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCode.FailedPrecondition));
            }
            else
            {
                Proof proof = await session.Finalizer.Finalize(operation, CancellationToken.None);
                session.CompleteProof(operation, proof);
                ValueHash256 digest = new(session.Selected.GetProperty("public_inputs_hash").GetString()!);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(new ValueHash256(proof.PublicInputsHash.Span), Is.EqualTo(digest));
                    Assert.That(proof.Proof_.Length, Is.EqualTo(65));
                }
                Signature signature = new(proof.Proof_.Span[..64], proof.Proof_.Span[64] - 27);
                Assert.That(new EthereumEcdsa(0).RecoverAddress(signature, in digest), Is.EqualTo(session.Attester));
            }
        }
        finally { session.Finish(operation); }
        Assert.That(session.NextFinalize(), Is.Null, "the capture finalizes exactly once");
    }

    [Test]
    public async Task Finalize_MalformedCalldataAndWitness_ReportsTheCalldataFirst()
    {
        using NativeObservationSession session = await NativeObservationSession.Open("lookup-correct.v2.protobuf");
        SessionOperation operation = session.NextFinalize(static frame => frame.Finalize.Settlement.AbiCalldata = ByteString.CopyFrom(0x01, 0x02, 0x03))!;
        try
        {
            operation.NativeTerminal!.Witness.State.Clear();
            RpcException? rejected = await Assert.ThrowsAsync<RpcException>(() => session.Finalizer.Finalize(operation, CancellationToken.None));
            Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCode.InvalidArgument),
                "malformed settlement input is reported before the terminal witness is read");
        }
        finally { session.Finish(operation); }
    }
}
