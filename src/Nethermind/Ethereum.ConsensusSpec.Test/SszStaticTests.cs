// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Ethereum.Ssz.Test;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Int256;
using Nethermind.Serialization.Ssz;
using Legacy = Nethermind.BeaconChain.Legacy;

namespace Ethereum.ConsensusSpec.Test;

[TestFixture]
public class SszStaticTests
{
    private interface IHandler
    {
        void Run(byte[] ssz, UInt256 expectedRoot);

        bool Decodes(byte[] ssz, UInt256 expectedRoot);

        void AssertRejected(byte[] ssz);
    }

    private sealed class Handler<T>(Func<byte[], byte[]>? wireRoundTrip = null) : IHandler where T : ISszCodec<T>
    {
        public void Run(byte[] ssz, UInt256 expectedRoot)
        {
            T.Decode(ssz, out T decoded);
            byte[] reencoded = T.Encode(decoded);
            Assert.That(reencoded, Is.EqualTo(ssz), "re-encoded SSZ does not round-trip to the original bytes");
            if (wireRoundTrip is not null)
                Assert.That(wireRoundTrip(ssz), Is.EqualTo(ssz), "production light-client wire encoding differs from the vector");

            T.Merkleize(decoded, out UInt256 actual);
            Assert.That(actual, Is.EqualTo(expectedRoot), $"hash tree root mismatch: expected {expectedRoot}, actual {actual}");
        }

        public bool Decodes(byte[] ssz, UInt256 expectedRoot)
        {
            try
            {
                T.Decode(ssz, out T decoded);
                T.Merkleize(decoded, out UInt256 actual);
                return T.Encode(decoded).AsSpan().SequenceEqual(ssz) && actual == expectedRoot &&
                    (wireRoundTrip is null || wireRoundTrip(ssz).AsSpan().SequenceEqual(ssz));
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void AssertRejected(byte[] ssz) =>
            Assert.That(() => T.Decode(ssz, out T _), Throws.InstanceOf<InvalidDataException>(), "SSZ over a type limit decoded");
    }

    // Fork spans follow container shape changes; missing shapes are reported not-implemented.
    private static readonly string[] AllForks = ["phase0", "altair", "bellatrix", "capella", "deneb", "electra", "fulu", "gloas"];
    private static readonly string[] AltairPlus = ["altair", "bellatrix", "capella", "deneb", "electra", "fulu", "gloas"];
    private static readonly string[] CapellaPlus = ["capella", "deneb", "electra", "fulu", "gloas"];
    private static readonly string[] BeforeElectraForks = ["phase0", "altair", "bellatrix", "capella", "deneb"];
    private static readonly string[] DenebElectraFulu = ["deneb", "electra", "fulu"];
    private static readonly string[] ElectraPlus = ["electra", "fulu", "gloas"];
    private static readonly string[] ElectraFulu = ["electra", "fulu"];
    private static readonly string[] GloasOnly = ["gloas"];

    private readonly record struct Entry(IHandler Handler, bool PresetDependent);

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, Entry>> Registry = BuildRegistry();

    private static Dictionary<string, IReadOnlyDictionary<string, Entry>> BuildRegistry()
    {
        Dictionary<string, Dictionary<string, Entry>> r = [with(StringComparer.Ordinal)];

        // SSZ vector/list bounds must match the preset compiled into this assembly.
        void Map<T>(string name, IEnumerable<string> forks, bool presetDependent = false,
            Func<byte[], byte[]>? wireRoundTrip = null) where T : ISszCodec<T>
        {
            if (!r.TryGetValue(name, out Dictionary<string, Entry>? byFork))
                r[name] = byFork = [with(StringComparer.Ordinal)];
            foreach (string fork in forks)
                byFork[fork] = new Entry(new Handler<T>(wireRoundTrip), presetDependent);
        }

        void MapBlocks<TBody, TBlock, TSigned>(string fork, bool presetDependent)
            where TBody : ISszCodec<TBody>
            where TBlock : ISszCodec<TBlock>
            where TSigned : ISszCodec<TSigned>
        {
            Map<TBody>("BeaconBlockBody", [fork], presetDependent);
            Map<TBlock>("BeaconBlock", [fork], presetDependent);
            Map<TSigned>("SignedBeaconBlock", [fork], presetDependent);
        }

        void MapLightClient<TLegacy, TGloas>(string name, Func<byte[], BeaconChainSpec, byte[]> roundTrip)
            where TLegacy : ISszCodec<TLegacy>
            where TGloas : ISszCodec<TGloas>
        {
            BeaconChainSpec legacy = FuluDriverSupport.DefaultSpec with { GloasForkEpoch = ulong.MaxValue };
            BeaconChainSpec gloas = legacy with { GloasForkEpoch = 0 };
            Map<TLegacy>(name, ElectraFulu, presetDependent: true, wireRoundTrip: data => roundTrip(data, legacy));
            Map<TGloas>(name, GloasOnly, presetDependent: true, wireRoundTrip: data => roundTrip(data, gloas));
        }

        Map<Fork>("Fork", AllForks);
        Map<ForkData>("ForkData", AllForks);
        Map<Checkpoint>("Checkpoint", AllForks);
        Map<SigningData>("SigningData", AllForks);
        Map<BeaconBlockHeader>("BeaconBlockHeader", AllForks);
        Map<SignedBeaconBlockHeader>("SignedBeaconBlockHeader", AllForks);
        Map<Eth1Data>("Eth1Data", AllForks);
        Map<Validator>("Validator", AllForks);
        Map<DepositData>("DepositData", AllForks);
        Map<DepositMessage>("DepositMessage", AllForks);
        Map<Deposit>("Deposit", AllForks);
        Map<VoluntaryExit>("VoluntaryExit", AllForks);
        Map<SignedVoluntaryExit>("SignedVoluntaryExit", AllForks);
        Map<AttestationData>("AttestationData", AllForks);
        Map<ProposerSlashing>("ProposerSlashing", AllForks);

        Map<SyncCommittee>("SyncCommittee", AltairPlus, presetDependent: true);
        Map<SyncAggregate>("SyncAggregate", AltairPlus, presetDependent: true);
        Map<SyncCommitteeMessage>("SyncCommitteeMessage", AltairPlus);
        Map<SyncCommitteeContribution>("SyncCommitteeContribution", AltairPlus, presetDependent: true);
        Map<ContributionAndProof>("ContributionAndProof", AltairPlus, presetDependent: true);
        Map<SignedContributionAndProof>("SignedContributionAndProof", AltairPlus, presetDependent: true);
        Map<LightClientHeader>("LightClientHeader", ElectraFulu);
        Map<GloasLightClientHeader>("LightClientHeader", GloasOnly);
        MapLightClient<LightClientBootstrap, GloasLightClientBootstrap>("LightClientBootstrap",
            static (data, spec) => LightClientWireCodec.EncodeBootstrap(LightClientWireCodec.DecodeBootstrap(data, spec), spec));
        MapLightClient<LightClientUpdate, GloasLightClientUpdate>("LightClientUpdate",
            static (data, spec) => LightClientWireCodec.EncodeUpdate(LightClientWireCodec.DecodeUpdate(data, spec), spec));
        MapLightClient<LightClientFinalityUpdate, GloasLightClientFinalityUpdate>("LightClientFinalityUpdate",
            static (data, spec) => LightClientWireCodec.EncodeFinality(LightClientWireCodec.DecodeFinality(data, spec), spec));
        MapLightClient<LightClientOptimisticUpdate, GloasLightClientOptimisticUpdate>("LightClientOptimisticUpdate",
            static (data, spec) => LightClientWireCodec.EncodeOptimistic(LightClientWireCodec.DecodeOptimistic(data, spec), spec));

        Map<HistoricalSummary>("HistoricalSummary", CapellaPlus);
        Map<BlsToExecutionChange>("BLSToExecutionChange", CapellaPlus);
        Map<SignedBlsToExecutionChange>("SignedBLSToExecutionChange", CapellaPlus);
        Map<Nethermind.Merge.Plugin.SszRest.SszWithdrawal>("Withdrawal", CapellaPlus);

        // Header roots avoid preset-sized lists; full payloads embed them.
        Map<ExecutionPayloadHeader>("ExecutionPayloadHeader", DenebElectraFulu);
        Map<ExecutionPayload>("ExecutionPayload", DenebElectraFulu, presetDependent: true);
        Map<ExecutionPayloadGloas>("ExecutionPayload", GloasOnly);

        Map<DepositRequest>("DepositRequest", ElectraPlus);
        Map<WithdrawalRequest>("WithdrawalRequest", ElectraPlus);
        Map<ConsolidationRequest>("ConsolidationRequest", ElectraPlus);
        Map<PendingDeposit>("PendingDeposit", ElectraPlus);
        Map<PendingPartialWithdrawal>("PendingPartialWithdrawal", ElectraPlus);
        Map<PendingConsolidation>("PendingConsolidation", ElectraPlus);

        // Electra EIP-7549 shape; Gloas retypes attestation/execution-requests again for ePBS.
        // Attestation indices/bits use preset-scaled committee bounds.
        Map<SingleAttestation>("SingleAttestation", ElectraPlus);
        Map<IndexedAttestation>("IndexedAttestation", ElectraFulu, presetDependent: true);
        Map<IndexedAttestationGloas>("IndexedAttestation", GloasOnly);
        Map<Attestation>("Attestation", ElectraFulu, presetDependent: true);
        Map<AttestationGloas>("Attestation", GloasOnly, presetDependent: true);
        Map<AttesterSlashing>("AttesterSlashing", ElectraFulu, presetDependent: true);
        Map<AttesterSlashingGloas>("AttesterSlashing", GloasOnly);
        Map<ExecutionRequests>("ExecutionRequests", ElectraFulu);
        Map<ExecutionRequestsGloas>("ExecutionRequests", GloasOnly);
        Map<AggregateAndProof>("AggregateAndProof", ElectraFulu, presetDependent: true);
        Map<AggregateAndProofGloas>("AggregateAndProof", GloasOnly, presetDependent: true);
        Map<SignedAggregateAndProof>("SignedAggregateAndProof", ElectraFulu, presetDependent: true);
        Map<SignedAggregateAndProofGloas>("SignedAggregateAndProof", GloasOnly, presetDependent: true);
        Map<BeaconBlockBody>("BeaconBlockBody", ElectraFulu, presetDependent: true);
        Map<BeaconBlockBodyGloas>("BeaconBlockBody", GloasOnly, presetDependent: true);
        Map<BeaconBlock>("BeaconBlock", ElectraFulu, presetDependent: true);
        Map<BeaconBlockGloas>("BeaconBlock", GloasOnly, presetDependent: true);
        Map<SignedBeaconBlock>("SignedBeaconBlock", ElectraFulu, presetDependent: true);
        Map<SignedBeaconBlockGloas>("SignedBeaconBlock", GloasOnly, presetDependent: true);

        Map<Legacy.Attestation>("Attestation", BeforeElectraForks);
        Map<Legacy.IndexedAttestation>("IndexedAttestation", BeforeElectraForks);
        Map<Legacy.AttesterSlashing>("AttesterSlashing", BeforeElectraForks);
        Map<Legacy.Phase0.PendingAttestation>("PendingAttestation", ["phase0"]);
        Map<Legacy.Bellatrix.ExecutionPayload>("ExecutionPayload", ["bellatrix"]);
        Map<Legacy.Bellatrix.ExecutionPayloadHeader>("ExecutionPayloadHeader", ["bellatrix"]);
        Map<Legacy.Capella.ExecutionPayload>("ExecutionPayload", ["capella"], presetDependent: true);
        Map<Legacy.Capella.ExecutionPayloadHeader>("ExecutionPayloadHeader", ["capella"]);
        MapBlocks<Legacy.Phase0.BeaconBlockBody, Legacy.Phase0.BeaconBlock, Legacy.Phase0.SignedBeaconBlock>("phase0", presetDependent: false);
        MapBlocks<Legacy.Altair.BeaconBlockBody, Legacy.Altair.BeaconBlock, Legacy.Altair.SignedBeaconBlock>("altair", presetDependent: true);
        MapBlocks<Legacy.Bellatrix.BeaconBlockBody, Legacy.Bellatrix.BeaconBlock, Legacy.Bellatrix.SignedBeaconBlock>("bellatrix", presetDependent: true);
        MapBlocks<Legacy.Capella.BeaconBlockBody, Legacy.Capella.BeaconBlock, Legacy.Capella.SignedBeaconBlock>("capella", presetDependent: true);
        MapBlocks<Legacy.Deneb.BeaconBlockBody, Legacy.Deneb.BeaconBlock, Legacy.Deneb.SignedBeaconBlock>("deneb", presetDependent: true);

        // All modeled states embed preset-sized vectors and list bounds.
        Map<Legacy.Phase0.BeaconState>("BeaconState", ["phase0"], presetDependent: true);
        Map<Legacy.Altair.BeaconState>("BeaconState", ["altair"], presetDependent: true);
        Map<Legacy.Bellatrix.BeaconState>("BeaconState", ["bellatrix"], presetDependent: true);
        Map<Legacy.Capella.BeaconState>("BeaconState", ["capella"], presetDependent: true);
        Map<Legacy.Deneb.BeaconState>("BeaconState", ["deneb"], presetDependent: true);
        Map<BeaconStateElectra>("BeaconState", ["electra"], presetDependent: true);
        Map<BeaconStateFulu>("BeaconState", ["fulu"], presetDependent: true);
        Map<BeaconStateGloas>("BeaconState", GloasOnly, presetDependent: true);

        Map<Builder>("Builder", GloasOnly);
        Map<BuilderPendingWithdrawal>("BuilderPendingWithdrawal", GloasOnly);
        Map<BuilderPendingPayment>("BuilderPendingPayment", GloasOnly);
        Map<BuilderDepositRequest>("BuilderDepositRequest", GloasOnly);
        Map<BuilderExitRequest>("BuilderExitRequest", GloasOnly);
        Map<ExecutionPayloadBid>("ExecutionPayloadBid", GloasOnly);
        Map<SignedExecutionPayloadBid>("SignedExecutionPayloadBid", GloasOnly);
        Map<ExecutionPayloadEnvelope>("ExecutionPayloadEnvelope", GloasOnly);
        Map<SignedExecutionPayloadEnvelope>("SignedExecutionPayloadEnvelope", GloasOnly);
        Map<DataColumnSidecarGloas>("DataColumnSidecar", GloasOnly);
        Map<PayloadAttestationData>("PayloadAttestationData", GloasOnly);
        Map<PayloadAttestationMessage>("PayloadAttestationMessage", GloasOnly);
        Map<PayloadAttestation>("PayloadAttestation", GloasOnly, presetDependent: true);
        Map<IndexedPayloadAttestation>("IndexedPayloadAttestation", GloasOnly, presetDependent: true);

        Map<DataColumnSidecar>("DataColumnSidecar", ["fulu"]);
        Map<DataColumnsByRootIdentifier>("DataColumnsByRootIdentifier", ["fulu", "gloas"]);

        // A Container since v1.7.0-beta.2; it embeds the preset-dependent ExecutionPayload. No Bellatrix or Capella payload shape is modeled.
        Map<NewPayloadRequestDeneb>("NewPayloadRequest", ["deneb"], presetDependent: true);
        Map<NewPayloadRequest>("NewPayloadRequest", ElectraFulu, presetDependent: true);
        Map<NewPayloadRequestGloas>("NewPayloadRequest", GloasOnly);

        Dictionary<string, IReadOnlyDictionary<string, Entry>> result = [with(StringComparer.Ordinal)];
        foreach (KeyValuePair<string, Dictionary<string, Entry>> kv in r)
            result[kv.Key] = kv.Value;
        return result;
    }

    /// <summary>The forks each preset generates ssz_static vectors for at <see cref="ConsensusSpecArchive.Version"/>; no heze container is modeled.</summary>
    private static readonly string[] ArchiveForks = [.. AllForks, "heze"];

    private static readonly IReadOnlyDictionary<string, int> RegisteredContainerCounts = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["phase0"] = 23,
        ["altair"] = 28,
        ["bellatrix"] = 30,
        ["capella"] = 34,
        ["deneb"] = 35,
        ["electra"] = 50,
        ["fulu"] = 52,
        ["gloas"] = 64,
    };

    private const string BeforeElectra = "the fork is only replayed, and the container is not part of its blocks or states";
    private const string UnrunFork = "heze is not a fork this node runs";
    private const string LightClient = "light-client wire formats before Electra are not supported";
    private const string SyncCommitteeDuty = "sync aggregator selection data is not modeled";
    private const string PowChain = "the node has no eth1 data voting or proof-of-work block tracking";
    private const string BlobSidecars = "blob sidecars are not modeled; Fulu replaces them with data column sidecars";
    private const string PartialColumns = "partial data column messages and matrix entries are not modeled; no router handles them";
    private const string ProposerPreferences = "the node does not subscribe to proposer_preferences, so it never decodes them";
    private const string BareList = "the list is only modeled as a field; the vectors of the containers that hold it cover the same limit";

    private static readonly string[] BareLists =
    [
        "AggregationBits", "Attestations", "AttesterSlashings", "AttestingIndices", "BLSToExecutionChanges", "BlobKZGCommitments",
        "BuilderDepositRequests", "BuilderExitRequests", "CellsBitList", "ConsolidationRequests", "DataColumn", "Deposits", "KZGProofs",
        "PayloadAttestations", "ProposerSlashings", "Transactions", "VoluntaryExits", "WithdrawalRequests", "Withdrawals",
    ];

    private static readonly IReadOnlyDictionary<string, int> PinnedNotModeledCounts = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [BeforeElectra] = 15,
        [UnrunFork] = 94,
        [LightClient] = 20,
        [SyncCommitteeDuty] = 7,
        [PowChain] = 14,
        [BlobSidecars] = 4,
        [PartialColumns] = 9,
        [ProposerPreferences] = 2,
        [BareList] = 19,
    };

    private static string? NotModeledReason(string fork, string container) => container switch
    {
        _ when fork == "heze" => UnrunFork,
        _ when container.StartsWith("LightClient", StringComparison.Ordinal) => LightClient,
        "SyncAggregatorSelectionData" => SyncCommitteeDuty,
        "Eth1Block" or "PowBlock" => PowChain,
        "BlobSidecar" or "BlobIdentifier" => BlobSidecars,
        "MatrixEntry" or "PartialDataColumnGroupID" or "PartialDataColumnHeader" or "PartialDataColumnPartsMetadata" or "PartialDataColumnSidecar" => PartialColumns,
        "ProposerPreferences" or "SignedProposerPreferences" => ProposerPreferences,
        _ when BareLists.Contains(container) => BareList,
        _ when AllForks.Take(Array.IndexOf(AllForks, "electra")).Contains(fork) => BeforeElectra,
        _ => null,
    };

    [TestCaseSource(nameof(MinimalCases))]
    public void Vector(SszStaticCase testCase) => Execute(testCase);
    [TestCaseSource(nameof(MainnetCases))]
    public void Vector_mainnet(SszStaticCase testCase) => Execute(testCase);
    [Test]
    public void Every_fork_and_registered_container_has_vectors_in_the_archive([Values] ConsensusPreset preset)
    {
        List<SszStaticCase> cases = FuluDriverSupport.TestedCases<SszStaticCase>(preset, MinimalCases, MainnetCases, crossPreset: true);
        HashSet<string> enumerated = [.. cases.Select(static testCase => PairKey(testCase.Fork, testCase.ContainerName))];
        List<(string Fork, string Container)> registered = [.. Registry.SelectMany(static byName => byName.Value.Keys.Select(fork => (fork, byName.Key)))];
        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(cases.Select(static testCase => testCase.Fork).Distinct(), Is.EquivalentTo(ArchiveForks));
        Assert.That(registered.Select(static pair => PairKey(pair.Fork, pair.Container)).Where(pair => !enumerated.Contains(pair)), Is.Empty, "registered containers with no vectors");
        Assert.That(registered.GroupBy(static pair => pair.Fork).ToDictionary(static byFork => byFork.Key, static byFork => byFork.Count()), Is.EquivalentTo(RegisteredContainerCounts));
    }
    [Test]
    public void Every_container_without_a_model_is_pinned_with_a_reason([Values] ConsensusPreset preset)
    {
        List<SszStaticCase> cases = FuluDriverSupport.TestedCases<SszStaticCase>(preset, MinimalCases, MainnetCases, crossPreset: true);
        List<(string Fork, string Container)> unmodeled = [.. cases
            .Select(static testCase => (testCase.Fork, Container: testCase.ContainerName))
            .Distinct()
            .Where(static pair => !(Registry.TryGetValue(pair.Container, out IReadOnlyDictionary<string, Entry>? byFork) && byFork.ContainsKey(pair.Fork)))];
        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(unmodeled.Where(static pair => NotModeledReason(pair.Fork, pair.Container) is null), Is.Empty, "containers with neither a model nor a pinned reason");
        Assert.That(unmodeled.GroupBy(static pair => NotModeledReason(pair.Fork, pair.Container)!).ToDictionary(static g => g.Key, static g => g.Count()), Is.EquivalentTo(PinnedNotModeledCounts));
    }
    [Test]
    public void Every_registered_container_runs_a_mainnet_vector_rather_than_reporting_it_not_implemented() =>
        FuluDriverSupport.AssertEveryKeyRunsAVector(
            [.. FuluDriverSupport.TestedCases<SszStaticCase>(FuluDriverSupport.CompiledPreset, MinimalCases, MainnetCases, crossPreset: true)
                .Where(static testCase => Registry.TryGetValue(testCase.ContainerName, out IReadOnlyDictionary<string, Entry>? byFork) && byFork.ContainsKey(testCase.Fork))],
            static testCase => PairKey(testCase.Fork, testCase.ContainerName),
            Run);
    [Test]
    public void Every_preset_dependent_container_honors_the_compiled_preset()
    {
#if MINIMAL_PRESET
        FuluDriverSupport.AssertEveryKeyRunsAVector(
            [.. FuluDriverSupport.TestedCases<SszStaticCase>(ConsensusPreset.Minimal, MinimalCases, MainnetCases, crossPreset: true)
                .Where(static testCase => Registry.TryGetValue(testCase.ContainerName, out IReadOnlyDictionary<string, Entry>? byFork)
                    && byFork.TryGetValue(testCase.Fork, out Entry entry) && entry.PresetDependent)],
            static testCase => PairKey(testCase.Fork, testCase.ContainerName), Run);
#else
        List<SszStaticCase> minimal = FuluDriverSupport.TestedCases<SszStaticCase>(ConsensusPreset.Minimal, MinimalCases, static () => [], crossPreset: true);
        List<string> decodable = [];
        foreach (IGrouping<(string Fork, string ContainerName), SszStaticCase> pair in minimal.GroupBy(static c => (c.Fork, c.ContainerName)))
        {
            if (!Registry.TryGetValue(pair.Key.ContainerName, out IReadOnlyDictionary<string, Entry>? byFork) || !byFork.TryGetValue(pair.Key.Fork, out Entry entry) || !entry.PresetDependent)
                continue;

            if (pair.Where(static testCase => !testCase.IsLimitCase).All(testCase => Decodes(testCase, entry)))
                decodable.Add(PairKey(pair.Key.Fork, pair.Key.ContainerName));
        }

        Assert.That(decodable, Is.Empty, "preset-dependent containers whose minimal vectors all decode");
#endif
    }

    private static bool Decodes(SszStaticCase testCase, Entry entry) =>
        entry.Handler.Decodes(
            SszConsensusTestLoader.ReadSszSnappy(Path.Combine(testCase.CasePath, "serialized.ssz_snappy")),
            SszConsensusTestLoader.ParseRoot(Path.Combine(testCase.CasePath, "roots.yaml")));

    private static string PairKey(string fork, string container) => $"{fork}/{container}";

    private static void Execute(SszStaticCase testCase) =>
        ConsensusSpecTestSummary.RunAndRecord("ssz_static", testCase.Fork, testCase.Preset, testCase.VectorName, () => Run(testCase));

    private static void Run(SszStaticCase testCase)
    {
        if (!Registry.TryGetValue(testCase.ContainerName, out IReadOnlyDictionary<string, Entry>? byFork)
            || !byFork.TryGetValue(testCase.Fork, out Entry entry))
        {
            throw new NotImplementedInDriverException(
                $"No {testCase.ContainerName} container is modeled for fork '{testCase.Fork}' in this repo: {NotModeledReason(testCase.Fork, testCase.ContainerName) ?? "no reason is pinned"}.")
            { KnownUnsupported = NotModeledReason(testCase.Fork, testCase.ContainerName) is not null };
        }

        // The limits come from the preset, even where the container has no preset-sized field otherwise.
        if (entry.PresetDependent || testCase.IsLimitCase)
            FuluDriverSupport.RequireCompiledPreset(testCase.Preset);

        byte[] ssz = SszConsensusTestLoader.ReadSszSnappy(Path.Combine(testCase.CasePath, "serialized.ssz_snappy"));

        if (testCase.IsLimitCase && !bool.Parse(FuluDriverSupport.ParseFlowMap(Path.Combine(testCase.CasePath, "meta.yaml"))["valid"]))
        {
            entry.Handler.AssertRejected(ssz);
            return;
        }

        UInt256 expectedRoot = SszConsensusTestLoader.ParseRoot(Path.Combine(testCase.CasePath, "roots.yaml"));
        entry.Handler.Run(ssz, expectedRoot);
    }

    private static IEnumerable<TestCaseData> MinimalCases() => Cases(ConsensusPreset.Minimal);

    private static IEnumerable<TestCaseData> MainnetCases()
    {
        if (!ConsensusSpecArchive.MainnetEnabled)
            yield break;

        foreach (TestCaseData data in Cases(ConsensusPreset.Mainnet))
            yield return data;
    }

    private static IEnumerable<TestCaseData> Cases(ConsensusPreset preset)
    {
        if (!FuluDriverSupport.Enumerates(preset, crossPreset: true))
            yield break;
        string root = ConsensusSpecArchive.GetRoot(preset);
        string sszStaticGlobRoot = Path.Combine(root, "tests", ConsensusSpecArchive.PresetDirName(preset));
        if (!Directory.Exists(sszStaticGlobRoot))
            yield break;

        IEnumerable<string> forks = Directory.GetDirectories(sszStaticGlobRoot).Select(Path.GetFileName)!;
        foreach (TestCaseData testCase in FuluDriverSupport.HandlerCases(preset, forks, "ssz_static", "serialized.ssz_snappy",
                     static (p, fork, container, path, name) => new SszStaticCase(p.ToString(), fork, container, path, name),
                     strictHandlerDirectory: true, relativeNames: true, crossPreset: true))
            yield return testCase;
    }
}

public readonly record struct SszStaticCase(string Preset, string Fork, string ContainerName, string CasePath, string VectorName)
{
    /// <summary>Whether the vector is at or over a type limit; its meta.yaml says which (tests/formats/ssz_static/core.md).</summary>
    public bool IsLimitCase => VectorName.Contains("/ssz_limit/", StringComparison.Ordinal);

    public override string ToString() => VectorName;
}
