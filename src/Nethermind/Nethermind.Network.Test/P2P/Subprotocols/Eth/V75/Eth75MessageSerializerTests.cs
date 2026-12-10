// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.P2P.Subprotocols.Eth.V75;
using Nethermind.Network.P2P.Subprotocols.Eth.V75.Messages;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V75;

[Parallelizable(ParallelScope.All)]
public class Eth75MessageSerializerTests
{
    // EIP-8437 assets/eip-8518/announcement-vectors.json, first entry, inside the message's list.
    private const string VectorEntry =
        "f867821ab5a07e314014534a27c16e5f31e4fbec40993d159bac1b70d5e588f48d9911875187a02faed12dd7050e508b2f040a88f3ea0c6eec6f0b87d63791c169d4dae4f5b9f4a0b81cee873c4f659f378597461e851c6fb36c2adcc027667c55338d56153394e401";

    [Test]
    public void Announcement_DecodesTheSpecVector_AndRoundTrips()
    {
        byte[] encoded = Bytes.FromHexString("f869" + VectorEntry);
        NewProofWrapperHashesMessageSerializer serializer = new();

        NewProofWrapperHashesMessage message = serializer.Deserialize(encoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.Announcements, Has.Count.EqualTo(1));
            Assert.That(message.Announcements[0].Length, Is.EqualTo(0x1ab5));
            Assert.That(message.Announcements[0].Hash, Is.EqualTo(new ValueHash256("0x7e314014534a27c16e5f31e4fbec40993d159bac1b70d5e588f48d9911875187")));
            Assert.That(message.Announcements[0].Flags, Is.EqualTo(ProofWrapperCodec.BlobsFlag));
            Assert.That(Serialize(serializer, message), Is.EqualTo(encoded));
        }
    }

    [Test]
    public void Announcement_AtTheMaximum_FitsItsByteBound()
    {
        List<WrapperAnnouncement> announcements = [];
        for (int i = 0; i < Eth75Protocol.MaxAnnouncedWrappers; i++)
        {
            announcements.Add(new WrapperAnnouncement(1 << 21, Keccak.Compute([(byte)i]).ValueHash256, TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256,
                ProofWrapperCodec.BlobsFlag));
        }

        announcements.Sort(static (left, right) => left.Hash.CompareTo(right.Hash));
        NewProofWrapperHashesMessageSerializer serializer = new();
        byte[] encoded = Serialize(serializer, new NewProofWrapperHashesMessage(announcements));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded, Has.Length.EqualTo(Eth75Protocol.MaxAnnouncementBytes));
            Assert.That(serializer.Deserialize(encoded).Announcements, Has.Count.EqualTo(Eth75Protocol.MaxAnnouncedWrappers));
        }
    }

    public enum Defect { Unordered, Repeated, TooMany, ZeroLength, TooLong, Empty, ReservedFlag }

    [TestCase(Defect.Unordered)]
    [TestCase(Defect.Repeated)]
    [TestCase(Defect.TooMany)]
    [TestCase(Defect.ZeroLength)]
    [TestCase(Defect.TooLong)]
    [TestCase(Defect.Empty)]
    [TestCase(Defect.ReservedFlag)]
    public void Announcement_TransportViolation_Throws(Defect defect)
    {
        int count = defect switch { Defect.TooMany => Eth75Protocol.MaxAnnouncedWrappers + 1, Defect.Empty => 0, _ => 2 };
        List<WrapperAnnouncement> announcements = [];
        for (int i = 0; i < count; i++)
        {
            int length = defect switch { Defect.ZeroLength => 0, Defect.TooLong => (1 << 21) + 1, _ => 100 };
            announcements.Add(new WrapperAnnouncement(length, Keccak.Compute([(byte)i]).ValueHash256, default, default,
                defect == Defect.ReservedFlag ? (byte)0x02 : (byte)0));
        }

        announcements.Sort(static (left, right) => left.Hash.CompareTo(right.Hash));
        if (defect == Defect.Unordered) announcements.Reverse();
        if (defect == Defect.Repeated) announcements[1] = announcements[0];
        NewProofWrapperHashesMessageSerializer serializer = new();
        byte[] encoded = Serialize(serializer, new NewProofWrapperHashesMessage(announcements));

        Assert.That(() => serializer.Deserialize(encoded), Throws.InstanceOf<RlpReaderException>());
    }

    [TestCase(true)]
    [TestCase(false)]
    public void GetProofWrappers_RoundTrips(bool compact)
    {
        GetProofWrappersMessageSerializer serializer = new();
        GetProofWrappersMessage message = new(7, [TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256], compact);

        GetProofWrappersMessage decoded = serializer.Deserialize(Serialize(serializer, message));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.RequestId, Is.EqualTo(7));
            Assert.That(decoded.Compact, Is.EqualTo(compact));
            Assert.That(decoded.Hashes, Is.EqualTo(message.Hashes));
        }
    }

    [Test]
    public void GetProofWrappers_RepeatedOrExcessHashes_Throw()
    {
        GetProofWrappersMessageSerializer serializer = new();
        ValueHash256[] tooMany = new ValueHash256[Eth75Protocol.MaxRequestedWrappers + 1];
        for (int i = 0; i < tooMany.Length; i++) tooMany[i] = Keccak.Compute([(byte)i]).ValueHash256;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => serializer.Deserialize(Serialize(serializer, new GetProofWrappersMessage(1, [TestItem.KeccakA.ValueHash256, TestItem.KeccakA.ValueHash256], true))),
                Throws.InstanceOf<RlpReaderException>());
            Assert.That(() => serializer.Deserialize(Serialize(serializer, new GetProofWrappersMessage(1, tooMany, true))), Throws.InstanceOf<RlpLimitException>());
        }
    }

    [Test]
    public void ProofWrappers_KeepTheEmbeddedItem()
    {
        ProofWrappersMessageSerializer serializer = new();
        byte[] item = Bytes.FromHexString("c3c0c080");
        ProofWrappersMessage message = new(3, [new ServedWrapper(TestItem.KeccakA.ValueHash256, item)]);

        ProofWrappersMessage decoded = serializer.Deserialize(Serialize(serializer, message));

        Assert.That(decoded.Wrappers[0].Item, Is.EqualTo(item));
    }

    [Test]
    public void Manifests_RoundTrip()
    {
        ProofWrapperManifestsMessageSerializer serializer = new();
        ProofWrapperManifestsMessage message = new(3, [new ServedManifest(TestItem.KeccakA.ValueHash256, [TestItem.KeccakB.ValueHash256, TestItem.KeccakC.ValueHash256])]);

        ProofWrapperManifestsMessage decoded = serializer.Deserialize(Serialize(serializer, message));

        Assert.That(decoded.Manifests[0].TransactionHashes, Is.EqualTo(message.Manifests[0].TransactionHashes));
    }

    private static byte[] Serialize<T>(IMessageSerializer<T> serializer, T message) where T : MessageBase
    {
        byte[] buffer = new byte[serializer.GetLength(message)];
        serializer.Serialize(buffer, message);
        return buffer;
    }
}
