// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Merge.Plugin.SszRest;
using Nethermind.Serialization.Ssz;
using Nethermind.Serialization.Ssz.Merkleization;
using YamlDotNet.RepresentationModel;
using static Nethermind.BeaconChain.Test.StateTransition.GloasTestFixtures;

namespace Nethermind.BeaconChain.Test.Types;

// Independent roots: ethereum/ssz-specs using spec-declared fields, not production encoders. Named-field/root cases come from original consensus-spec ssz_static fixtures. Body round-trip alone is not an independent oracle.
public class GloasContainerTests
{
    [Test]
    public void Transaction_preserves_bare_encoding_and_progressive_root([Values(0, 1, 31, 32, 33, 160, 161)] int length)
    {
        byte[] bytes = Filled(length, 0x42);
        TransactionGloas transaction = new() { Bytes = bytes };
        byte[] encoded = TransactionGloas.Encode(transaction);
        TransactionGloas.Decode(encoded, out TransactionGloas decoded);
        Merkle.MerkleizeProgressive(out UInt256 expectedRoot, bytes.AsSpan());
        Merkle.MixIn(ref expectedRoot, length);
        TransactionGloas.Merkleize(decoded, out UInt256 actualRoot);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(encoded, Is.EqualTo(bytes));
        Assert.That(decoded.Bytes, Is.EqualTo(bytes));
        Assert.That(actualRoot, Is.EqualTo(expectedRoot));
    }

    private static IEnumerable<TestCaseData> IndependentRootCases()
    {
        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new Builder
        {
            Pubkey = Pubkey(0xA0),
            Version = 0,
            ExecutionAddress = new Address(Filled(Address.Size, 0xA1)),
            Balance = 32_000_000_000,
            DepositEpoch = 500_000,
            WithdrawableEpoch = ulong.MaxValue,
        }, "0x85b4caa9007afd4605ad383f45294c3efb78ae4ce35348da60ead199ae166463"))).SetName("Builder_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new BuilderPendingWithdrawal
        {
            FeeRecipient = new Address(Filled(Address.Size, 0xB0)),
            Amount = 1_000_000_000,
            BuilderIndex = 7,
        }, "0x807a2c0b918f9fdeaa0d8f84cc7b87aa441c8091c7b07abe50f81fc0a99bfbd6"))).SetName("BuilderPendingWithdrawal_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new BuilderPendingPayment
        {
            Weight = 123_456,
            Withdrawal = new BuilderPendingWithdrawal
            {
                FeeRecipient = new Address(Filled(Address.Size, 0xB0)),
                Amount = 1_000_000_000,
                BuilderIndex = 7,
            },
            ProposerIndex = 42,
        }, "0xfea1afeaba53f8ec3224a442a92ff2963fca55f27377fb0d3bfbc4d876c09469"))).SetName("BuilderPendingPayment_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new BuilderDepositRequest
        {
            Pubkey = Pubkey(0xC0),
            WithdrawalCredentials = Hash(0xC1),
            Amount = 32_000_000_000,
            Signature = Signature(0xC2),
        }, "0x9583b5073b93f6c43168ee4d30fb805338b6616184f318d9b5acd291ccccb4e5"))).SetName("BuilderDepositRequest_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new BuilderExitRequest
        {
            SourceAddress = new Address(Filled(Address.Size, 0xD0)),
            Pubkey = Pubkey(0xD1),
        }, "0xff55245250859ea9c1cc7a15a196a9bc37b1ee348fb71b6ae1c51d40eaa1feb0"))).SetName("BuilderExitRequest_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new PayloadAttestationData
        {
            BeaconBlockRoot = Hash(0xE0),
            Slot = 11_649_024,
            PayloadPresent = true,
            BlobDataAvailable = false,
        }, "0xfadac1fabeb7d8313dc7cd07feb19348bda5a2d662454db338c7043cdc4e5226"))).SetName("PayloadAttestationData_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new PayloadAttestationMessage
        {
            ValidatorIndex = 17,
            Data = new PayloadAttestationData
            {
                BeaconBlockRoot = Hash(0xE0),
                Slot = 11_649_024,
                PayloadPresent = true,
                BlobDataAvailable = false,
            },
            Signature = Signature(0xE1),
        }, "0xdddbeec88a8d1479ff53e12e675553f0bedbef6a503f8d43e1ce51f810e74c96"))).SetName("PayloadAttestationMessage_hash_tree_root_matches_an_independently_computed_value");

        yield return new TestCaseData((Action)(() => AssertRoundTripsAndMatchesRoot(new ExecutionPayloadBid(), "0x83b932ee5875c06aa35328e3c3e3c976c703f2f4b1bc98e32991ceabbb2e4b63")))
            .SetName("ExecutionPayloadBid_all_default_hash_tree_root_matches_an_independently_computed_value");
    }

    [TestCaseSource(nameof(IndependentRootCases))]
    public void Container_hash_tree_root_matches_an_independently_computed_value(Action check) => check();

    [Test]
    public void ExecutionPayloadBid_with_values_round_trips_with_a_stable_root()
    {
        ExecutionPayloadBid bid = new()
        {
            ParentBlockHash = Hash(0x01),
            ParentBlockRoot = Hash(0x02),
            BlockHash = Hash(0x03),
            PrevRandao = Hash(0x04),
            FeeRecipient = new Address(Filled(Address.Size, 0x05)),
            GasLimit = 36_000_000,
            BuilderIndex = 3,
            Slot = 11_649_024,
            Value = 32_000_000_000,
            ExecutionPayment = 1_000_000_000,
            BlobKzgCommitments = [SszKzgCommitmentOf(0x06)],
            ExecutionRequestsRoot = Hash(0x07),
        };

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        (ExecutionPayloadBid decoded, UInt256 root) = AssertRoundTrips(bid);
        Assert.That(root, Is.Not.EqualTo(UInt256.Zero));
        Assert.That(decoded.BlobKzgCommitments, Has.Length.EqualTo(1));
    }

    [Test]
    public void BeaconBlockBodyGloas_round_trips_with_a_stable_root()
    {
        BeaconBlockBodyGloas body = SignedBeaconBlockBuilders.CreateMinimalGloasBlock(123, bidParentRoot: Hash(0x46)).Message!.Body!;
        body.RandaoReveal = Signature(0x40);
        body.Eth1Data = new Eth1Data { DepositRoot = Hash(0x41), DepositCount = 1, BlockHash = Hash(0x42) };
        body.Graffiti = Hash(0x43);
        body.SyncAggregate!.SyncCommitteeSignature = Signature(0x44);
        SignedExecutionPayloadBid signedBid = body.SignedExecutionPayloadBid!;
        ExecutionPayloadBid bid = signedBid.Message!;
        bid.ParentBlockHash = Hash(0x45);
        bid.BlockHash = Hash(0x47);
        bid.PrevRandao = Hash(0x48);
        bid.FeeRecipient = new Address(Filled(Address.Size, 0x49));
        bid.GasLimit = 36_000_000;
        bid.ExecutionRequestsRoot = Hash(0x4A);
        signedBid.Signature = Signature(0x4B);

        AssertRoundTrips(body);
    }

    [Test]
    public void BeaconStateGloas_all_default_hash_tree_root_matches_an_independently_computed_value()
    {
        BeaconStateGloas state = new()
        {
            Fork = new Fork(),
            LatestBlockHeader = new BeaconBlockHeader(),
            Eth1Data = new Eth1Data(),
            PreviousJustifiedCheckpoint = new Checkpoint(),
            CurrentJustifiedCheckpoint = new Checkpoint(),
            FinalizedCheckpoint = new Checkpoint(),
            CurrentSyncCommittee = new SyncCommittee(),
            NextSyncCommittee = new SyncCommittee(),
            LatestBlockHash = Hash256.Zero,
            ExecutionPayloadAvailability = new BitArray(8192),
            BuilderPendingPayments = [.. Enumerable.Repeat(0, 64).Select(static _ => new BuilderPendingPayment { Withdrawal = new BuilderPendingWithdrawal() })],
            LatestExecutionPayloadBid = new ExecutionPayloadBid(),
            PtcWindow = [.. Enumerable.Repeat(0, 96).Select(static _ => new PayloadTimelinessCommittee())],
        };

        AssertRoundTripsAndMatchesRoot(state, "0x1971a1bc7e155511766c64b6a2121317d01fa040ffa6da5f93c3629f60fe3166");
    }

    [TestCaseSource(nameof(NamedFixtureCases))]
    public void Named_fields_and_root_match_the_consensus_spec_fixture(Action check) => check();

    private static IEnumerable<TestCaseData> NamedFixtureCases()
    {
        yield return new TestCaseData((Action)(() => AssertNamedFixture<SignedExecutionPayloadBid>("case_3", "0x0e731d14cea238f3dca8c9b1da6a20a6fcef9b4c37a5a076197e4425d9b8c3e3")))
            .SetName("SignedExecutionPayloadBid_hash_tree_root_matches_the_consensus_spec_fixture");
        yield return new TestCaseData((Action)(() => AssertNamedFixture<ExecutionPayloadEnvelope>("case_5", "0x09caa6a2dec1567e36ae944ae3c9fc3576486408c7e9e10b7f255c48d753b1a5")))
            .SetName("ExecutionPayloadEnvelope_hash_tree_root_matches_the_consensus_spec_fixture");
        yield return new TestCaseData((Action)(() => AssertNamedFixture<SignedExecutionPayloadEnvelope>("case_14", "0x1a363c68f62d0ab7077f116b74ad68e10bcfafad03e6fccc438a27c08a83ace7")))
            .SetName("SignedExecutionPayloadEnvelope_hash_tree_root_matches_the_consensus_spec_fixture");
        yield return new TestCaseData((Action)(() => AssertNamedFixture<PayloadAttestation>("case_2", "0xe77c4e19bf83c95dabd72815a4e56b150f177fac2349caa7356416c3989e26ce")))
            .SetName("PayloadAttestation_hash_tree_root_matches_the_consensus_spec_fixture");
        yield return new TestCaseData((Action)(() => AssertNamedFixture<IndexedPayloadAttestation>("case_4", "0x12cc133cdb17b32ac8a9c0a0faaa06b2a49d685ba98c8b929350c3bc7c657f9e")))
            .SetName("IndexedPayloadAttestation_hash_tree_root_matches_the_consensus_spec_fixture");
    }

    private static void AssertNamedFixture<T>(string caseName, string expectedRoot) where T : class, ISszCodec<T>
    {
        string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "Gloas", typeof(T).Name, caseName);
        using StreamReader reader = new(Path.Combine(path, "value.yaml"));
        YamlStream yaml = [];
        yaml.Load(reader);
        byte[] canonical = Snappier.Snappy.DecompressToArray(File.ReadAllBytes(Path.Combine(path, "serialized.ssz_snappy")));
        T.Decode(canonical, out T decoded);
        AssertNamedValue(decoded, yaml.Documents[0].RootNode, typeof(T).Name);
        Assert.That(T.Encode(decoded), Is.EqualTo(canonical));
        AssertRoundTripsAndMatchesRoot(decoded, expectedRoot);
    }

    private static void AssertNamedValue(object? actual, YamlNode expected, string path)
    {
        Assert.That(actual, Is.Not.Null, path);
        if (expected is YamlMappingNode mapping)
        {
            foreach (KeyValuePair<YamlNode, YamlNode> field in mapping.Children)
            {
                string name = ((YamlScalarNode)field.Key).Value!;
                PropertyInfo property = actual!.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Single(p => string.Equals(p.Name, name.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
                AssertNamedValue(property.GetValue(actual), field.Value, $"{path}.{name}");
            }
        }
        else if (expected is YamlSequenceNode sequence)
        {
            Array items = (Array)actual!;
            Assert.That(items.Length, Is.EqualTo(sequence.Children.Count), $"{path}.length");
            for (int i = 0; i < items.Length; i++)
                AssertNamedValue(items.GetValue(i), sequence.Children[i], $"{path}[{i}]");
        }
        else
        {
            string value = ((YamlScalarNode)expected).Value!;
            string actualText = actual switch
            {
                byte[] bytes => "0x" + Convert.ToHexString(bytes),
                TransactionGloas transaction => "0x" + Convert.ToHexString(transaction.Bytes!),
                SszKzgCommitment commitment => "0x" + Convert.ToHexString(commitment.AsSpan()),
                BitArray bits => BitText(bits),
                bool flag => flag ? "true" : "false",
                Bloom bloom => "0x" + Convert.ToHexString(bloom.ReadOnlyBytes),
                Hash256 or Address or BlsPublicKey or BlsSignature => actual.ToString()!,
                ulong number => number.ToString(CultureInfo.InvariantCulture),
                UInt256 number => number.ToString(),
                _ => throw new InvalidDataException($"{path}: unsupported named value {actual!.GetType().Name}"),
            };
            Assert.That(actualText, Is.EqualTo(value).IgnoreCase, path);
        }
    }

    private static string BitText(BitArray bits)
    {
        byte[] bytes = new byte[(bits.Length + 7) / 8];
        bits.CopyTo(bytes, 0);
        return "0x" + Convert.ToHexString(bytes);
    }

    private static void AssertRoundTripsAndMatchesRoot<T>(T value, string expectedRootHex) where T : class, ISszCodec<T>
    {
        AssertRoundTrips(value);
        Hash256 root = SszRoots.HashTreeRoot(value);
        Assert.That(root.ToString(), Is.EqualTo(expectedRootHex).IgnoreCase);
    }

    internal static (T Decoded, UInt256 Root) AssertRoundTrips<T>(T value) where T : class, ISszCodec<T>
    {
        byte[] encoded = T.Encode(value);
        T.Decode(encoded, out T decoded);
        byte[] reEncoded = T.Encode(decoded);
        T.Merkleize(value, out UInt256 originalRoot);
        T.Merkleize(decoded, out UInt256 decodedRoot);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(reEncoded, Is.EqualTo(encoded));
        Assert.That(decodedRoot, Is.EqualTo(originalRoot));
        return (decoded, originalRoot);
    }

    private static byte[] Filled(int length, byte value) => Enumerable.Repeat(value, length).ToArray();
    private static BlsSignature Signature(byte value) => new(Filled(BlsSignature.Length, value));

    private static Nethermind.Merge.Plugin.SszRest.SszKzgCommitment SszKzgCommitmentOf(byte value) =>
        Nethermind.Merge.Plugin.SszRest.SszKzgCommitment.FromSpan(Filled(Nethermind.Merge.Plugin.SszRest.SszKzgCommitment.KzgCommitmentLength, value));
}
