// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.Api;
using Nethermind.BeaconChain.Test.Engine;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.SszRest;

namespace Nethermind.BeaconChain.Test.DataAvailability;

public class CustodySamplingAvailabilityTests
{
    private static readonly Hash256 NodeId = new([.. Enumerable.Repeat((byte)0x37, 32)]);

    private static NodeColumnCustody BaseCustody() => new(NodeId, Eip7594DasConstants.CustodyRequirement);

    [TestCase(false, TestName = "A_block_without_blob_commitments_is_available_without_identity_or_columns")]
    [TestCase(true, TestName = "Below_the_availability_window_a_blob_block_is_available_without_identity_or_columns")]
    public void Columns_are_not_requested_when_the_block_requires_no_available_data(bool belowWindow)
    {
        ImportableBlobBlock chain = belowWindow ? ImportableBlobBlock.Create() : ImportableBlobBlock.CreateWithoutBlobs();
        RecordingColumnSource columns = new(chain, []);
        ulong epoch = belowWindow ? Eip7594DasConstants.MinEpochsForDataColumnSidecarsRequests + 1 : 0;
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(null), columns, chain.ClockAtEpoch(epoch));

        bool available = rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(available, Is.True, belowWindow ? "the network no longer guarantees to serve this epoch's columns, so none can be demanded" : null);
        Assert.That(columns.Requested, Is.Empty, belowWindow ? "the window is decided before any column is looked up" : "nothing to retrieve for a block that committed to no blobs");
    }

    [Test]
    public void Fails_closed_while_the_node_identity_is_unknown()
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(null), new RecordingColumnSource(chain, All()), chain.ClockAtEpoch(0));

        Assert.That(rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec), Is.False);
    }

    [Test]
    public void Available_once_every_custody_and_sampled_column_is_held_and_asks_for_exactly_those()
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        NodeColumnCustody custody = BaseCustody();
        RecordingColumnSource columns = new(chain, custody.SampledColumns);
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(custody), columns, chain.ClockAtEpoch(0));

        bool available = rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(available, Is.True);
        Assert.That(columns.Requested.Select(r => r.Column).Distinct(), Is.EquivalentTo(custody.SampledColumns),
            "the rule demands this node's own sample (which contains its custody), never the whole matrix");
        Assert.That(columns.Requested.Select(r => r.BlockRoot), Is.All.EqualTo(chain.BlockRoot), "columns are looked up for this block, not by index alone");
        Assert.That(columns.Requested, Has.Count.EqualTo(custody.SampledColumns.Count), "each column is retrieved and verified once, although it may sit in both sets");
    }

    [Test]
    public void Unavailable_when_one_required_column_is_missing([Values] bool sampledOnly, [Values] bool tamperedFirst)
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        NodeColumnCustody custody = BaseCustody();
        ulong missing = sampledOnly ? custody.SampledColumns.First(c => !custody.CustodyColumns.Contains(c)) : custody.CustodyColumns[^1];
        if (tamperedFirst) TamperCell(chain.Columns[(int)custody.CustodyColumns[0]]);
        RecordingColumnSource columns = new(chain, custody.SampledColumns.Where(c => c != missing));
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(custody), columns, chain.ClockAtEpoch(0));

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec), Is.False,
            sampledOnly ? "das-core: sampling succeeds only if every selected column is retrieved" : null);
        Assert.That(columns.Requested.Select(r => r.Column), Does.Contain(missing), "presence is checked before cryptographic verification of the first column");
    }

    [Test]
    public void A_held_column_with_a_tampered_cell_does_not_count([Values] bool first)
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        NodeColumnCustody custody = new(NodeId, Eip7594DasConstants.NumberOfCustodyGroups);
        int index = (int)(first ? custody.SampledColumns[0] : custody.SampledColumns[^1]);
        DataColumnSidecar sidecar = chain.Columns[index];
        SszBlobCell original = sidecar.Column![0];
        TamperCell(sidecar);
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(custody), new RecordingColumnSource(chain, custody.SampledColumns), chain.ClockAtEpoch(0));

        Assert.That(rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec), Is.False, "the source only says it holds a column; the rule must still prove it");
        sidecar.Column[0] = original;
        Assert.That(rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec), Is.True);
    }

    [Test]
    public void A_held_column_claiming_different_commitments_does_not_count()
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        NodeColumnCustody custody = BaseCustody();
        // The block's two commitments in the other order: the held column's inclusion and cell proofs
        // still verify against its own header, so only the per-index cross-check can reject it.
        SszKzgCommitment[] blockCommitments = chain.Block.Message!.Body!.BlobKzgCommitments!;
        chain.Block.Message.Body.BlobKzgCommitments = [blockCommitments[1], blockCommitments[0]];
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(custody), new RecordingColumnSource(chain, custody.SampledColumns), chain.ClockAtEpoch(0));

        Assert.That(rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec), Is.False);
    }

    [Test]
    public void The_window_follows_the_wall_clock_at_every_check()
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        ManualTimestamper timestamper = new(DateTimeOffset.FromUnixTimeSeconds((long)chain.Spec.GenesisTime).UtcDateTime);
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(null), new RecordingColumnSource(chain, []), new SlotClock(chain.Spec, timestamper));
        TimeSpan epoch = TimeSpan.FromSeconds(chain.Spec.SlotsPerEpoch * chain.Spec.SecondsPerSlot);

        bool atGenesis = rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec);
        timestamper.Add(epoch * Eip7594DasConstants.MinEpochsForDataColumnSidecarsRequests);
        bool atTheWindowEdge = rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec);
        timestamper.Add(epoch);
        bool oneEpochPast = rule.IsDataAvailable(chain.Block.Message!, chain.BlockRoot, chain.Spec);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(atGenesis, Is.False, "inside the window, with no identity, the rule fails closed");
        Assert.That(atTheWindowEdge, Is.False, "epoch 0 is the window's first epoch when the clock reads exactly the window width");
        Assert.That(oneEpochPast, Is.True, "one epoch later the same instance sees the block leave the window");
    }

    // Pre-Fulu blocks need blob sidecars, not columns, inside the retention window (deneb/fork-choice.md).
    [TestCase(0UL, false)]
    [TestCase(4096UL, false)]
    [TestCase(4096UL + 1, true)]
    public void A_pre_fulu_blob_block_is_unavailable_inside_the_blob_sidecar_window(ulong epochsSinceBlock, bool expected)
    {
        BeaconChainSpec spec = BeaconChainSpec.Mainnet;
        ulong blockEpoch = spec.FuluForkEpoch - 1;
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        BeaconBlock electraBlock = TestChain.CreateBlock(blockEpoch * spec.SlotsPerEpoch, Hash256.Zero).Message!;
        electraBlock.Body!.BlobKzgCommitments = chain.Block.Message!.Body!.BlobKzgCommitments;
        RecordingColumnSource columns = new(chain, All());
        ulong currentEpoch = blockEpoch + epochsSinceBlock;
        SlotClock clock = new(spec, new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)(spec.GenesisTime + currentEpoch * spec.SlotsPerEpoch * spec.SecondsPerSlot)).UtcDateTime));
        CustodySamplingAvailability rule = new(new TestEngineDriver.FixedCustodySource(BaseCustody()), columns, clock);

        bool available = rule.IsDataAvailable(electraBlock, SszRoots.HashTreeRoot(electraBlock), spec);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(available, Is.EqualTo(expected));
        Assert.That(columns.Requested, Is.Empty, "a pre-Fulu block has blob sidecars, not columns");
    }

    [Test]
    public void A_block_not_after_the_anchor_finalized_slot_is_refused_before_availability_is_asked()
    {
        ImportableBlobBlock chain = ImportableBlobBlock.Create();
        RecordingRule rule = new();
        BlockImporter importer = new(chain.Spec, BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>()), chain.Pubkeys, new NoOpEngineDriver(),
            new BeaconChainConfig(), LimboLogs.Instance, rule, static (_, _) => true, chain.ClockAtEpoch(1), new ForkedBeaconState.OfFulu(chain.AnchorState), new ForkedSignedBeaconBlock.OfFulu(chain.AnchorBlock), chain.AnchorRoot);

        BlockImportResult child = importer.Import(new ForkedSignedBeaconBlock.OfFulu(chain.Block), chain.BlockRoot, verifySignatures: true);
        int askedForChild = rule.Asked;
        BeaconBlock atFinalizedSlot = chain.Block.Message!;
        atFinalizedSlot.Slot = chain.AnchorBlock.Message!.Slot;
        BlockImportResult old = importer.Import(new ForkedSignedBeaconBlock.OfFulu(chain.Block), SszRoots.HashTreeRoot(atFinalizedSlot), verifySignatures: true);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((child, askedForChild), Is.EqualTo((BlockImportResult.DataUnavailable, 1)), "a block after the anchor is asked");
        Assert.That((old, rule.Asked), Is.EqualTo((BlockImportResult.Invalid, 1)), "a block at the finalized slot is refused unasked");
    }

    private static IEnumerable<ulong> All() => Enumerable.Range(0, Eip7594DasConstants.NumberOfColumns).Select(c => (ulong)c);

    private static void TamperCell(DataColumnSidecar sidecar)
    {
        byte[] cell = sidecar.Column![0].AsSpan().ToArray();
        cell[^1] ^= 0x01;
        sidecar.Column[0] = SszBlobCell.FromSpan(cell);
    }

    private sealed class RecordingRule : IDataAvailabilityRule
    {
        public int Asked { get; private set; }

        public bool IsDataAvailable(BeaconBlock block, Hash256 blockRoot, BeaconChainSpec spec)
        {
            Asked++;
            return false;
        }
    }

    private sealed class RecordingColumnSource(ImportableBlobBlock chain, IEnumerable<ulong> held) : IDataColumnSource
    {
        private readonly HashSet<ulong> _held = [.. held];

        public List<(Hash256 BlockRoot, ulong Column)> Requested { get; } = [];

        public bool TryGetColumn(Hash256 blockRoot, ulong columnIndex, [NotNullWhen(true)] out DataColumnSidecar? sidecar)
        {
            Requested.Add((blockRoot, columnIndex));
            sidecar = blockRoot == chain.BlockRoot && _held.Contains(columnIndex) ? chain.Columns[(int)columnIndex] : null;
            return sidecar is not null;
        }
    }
}
