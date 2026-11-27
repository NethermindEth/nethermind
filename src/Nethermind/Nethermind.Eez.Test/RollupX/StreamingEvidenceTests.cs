// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Proving;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class StreamingEvidenceTests
{
    /// <param name="imports">Each block's last imported L1 number, or 0 for a block without an import.</param>
    [TestCase(new ulong[] { 0, 0, 12 }, 14UL, "10-10,11-10,11-14", TestName = "L1Ranges_FirstBlockKeepsTheEndpointAndTerminalBridges")]
    [TestCase(new ulong[] { 11, 0, 13 }, 13UL, "10-11,12-11,12-13", TestName = "L1Ranges_LaterBlocksDropTheSharedEndpoint")]
    [TestCase(new ulong[] { 0 }, 10UL, "10-10", TestName = "L1Ranges_SingleBlockAtTheEndpoint")]
    public void L1Ranges_Span_PartitionsTheChainOnce(ulong[] imports, ulong through, string expected)
    {
        Block[] span = imports.Select(static last => last == 0 ? Importing() : Importing(last)).ToArray();

        string ranges = string.Join(',', StreamingEvidence.L1Ranges(10, span, through).Select(static r => $"{r.From}-{r.To}"));

        Assert.That(ranges, Is.EqualTo(expected));
    }

    [TestCase(9UL, 12UL, TestName = "L1Ranges_ImportBelowTheEndpoint_Throws")]
    [TestCase(12UL, 11UL, TestName = "L1Ranges_TargetBelowTheImport_Throws")]
    public void L1Ranges_Inconsistent_Throws(ulong import, ulong through) =>
        Assert.That(() => StreamingEvidence.L1Ranges(10, [Importing(import)], through), Throws.InvalidOperationException);

    private static Block Importing(params ulong[] last) => new(Build.A.BlockHeader.TestObject, last.Length == 0 ? [] :
        [new NativeHistoryTransaction(NativeHistoryEnvelope.CreateBlocks(1, [new NativeHistoryBlock(last[0], TestItem.KeccakA.ValueHash256)]))], []);
}
