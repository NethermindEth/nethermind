// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Composer;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXWindowsTests
{
    private const ulong RollupId = 1;
    private const ulong SyncInterval = 6;
    private const ulong None = ulong.MaxValue;

    /// <summary>Twelve blocks of a 60 KB transaction each, with a 100 KB witness of ten items: 3 blobs per Sync interval.</summary>
    private static readonly PreparedWindow Window = BuildWindow();

    [TestCase(6UL, None, None, None, 12, TestName = "Fit_WithinEveryLimit_TakesTheWholeWindow")]
    [TestCase(5UL, None, None, None, 6, TestName = "Fit_BlobsBeyondTheL1Limit_EndsOnAnEarlierSyncBlock")]
    [TestCase(6UL, 2_000_000UL, None, None, 6, TestName = "Fit_BytesBeyondTheSessionLimit_EndsOnAnEarlierSyncBlock")]
    [TestCase(6UL, None, 100UL, None, 6, TestName = "Fit_WitnessItemsBeyondTheSessionLimit_EndsOnAnEarlierSyncBlock")]
    public void Fit_Limits_TakesTheLongestSyncPrefixThatFits(ulong blobLimit, ulong requestBytes, ulong witnessItems, ulong messageBytes, int expected)
    {
        (int count, byte[][] blobs) = RollupXWindows.Fit(Window, 0, blobLimit, new SessionLimits(None, requestBytes, witnessItems, messageBytes), RollupId, SyncInterval);

        Assert.That((count, blobs.Length <= (int)blobLimit), Is.EqualTo((expected, true)));
    }

    [TestCase(2UL, None, TestName = "Fit_OneSyncIntervalBeyondTheBlobLimit_Throws")]
    [TestCase(6UL, 150_000UL, TestName = "Fit_ABlockFrameBeyondTheMessageLimit_Throws")]
    public void Fit_NoSyncPrefixFits_Throws(ulong blobLimit, ulong messageBytes) =>
        Assert.That(() => RollupXWindows.Fit(Window, 0, blobLimit, SessionLimits.None with { MessageBytes = messageBytes }, RollupId, SyncInterval),
            Throws.TypeOf<EezSequencerException>());

    private static PreparedWindow BuildWindow()
    {
        Random random = new(1);
        Block[] blocks = new Block[12];
        for (int i = 0; i < blocks.Length; i++)
        {
            byte[] data = new byte[60_000];
            random.NextBytes(data);
            blocks[i] = Build.A.Block.WithNumber(i + 1).WithTransactions(Build.A.Transaction.WithData(data).WithNonce((ulong)i).SignedAndResolved().TestObject)
                .TestObject;
        }

        FrontWitness witness = new([.. Enumerable.Repeat(new byte[10_000], 10)], [], [], []);
        return new PreparedWindow(Build.A.BlockHeader.WithNumber(0).TestObject, blocks, [.. blocks.Select(static b => Rlp.Encode(b))],
            [.. blocks.Select(_ => witness)], 0);
    }
}
