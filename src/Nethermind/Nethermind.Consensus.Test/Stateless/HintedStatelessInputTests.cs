// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Buffers.Binary;
using System.Threading.Tasks;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Stateless.Execution;
using Nethermind.Stateless.Execution.IO;
using Nethermind.StatelessInputGen;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Stateless;

[NonParallelizable]
public class HintedStatelessInputTests
{
    [Test]
    public async Task Hinted_input_validates_to_the_result_of_its_stateless_input([Values] bool amsterdam)
    {
        (byte[] stateless, _) = await CreateInput(amsterdam);
        byte[] hinted = HintedStatelessInput.FromStatelessInput(stateless);

        byte[] expected = StatelessExecutor.Execute((byte[])stateless.Clone());
        StatelessValidationResult.Decode(expected, out StatelessValidationResult result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(StatelessExecutor.Execute(hinted), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task Split_returns_the_stateless_input_and_its_hints()
    {
        (byte[] stateless, Block block) = await CreateInput(amsterdam: false);
        byte[] hinted = HintedStatelessInput.FromStatelessInput(stateless);
        byte[] trusted = TrustedInput.FromStatelessInput(stateless);

        bool split = HintedStatelessInput.TrySplit(hinted, out ReadOnlySpan<byte> input, out ReadOnlySpan<byte> senderHints,
            out ReadOnlySpan<byte> recoveryHints);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(split, Is.True);
            Assert.That(input.ToArray(), Is.EqualTo(stateless));
            Assert.That(senderHints.Length, Is.EqualTo(block.Transactions.Length * TrustedInput.SenderHintLength));
            Assert.That(senderHints.ToArray(), Is.EqualTo(TrustedInput.SenderHintsOf(trusted).ToArray()));
            Assert.That(recoveryHints.ToArray(), Is.EqualTo(TrustedInput.RecoveryHintsOf(trusted).ToArray()));
        }
    }

    [Test]
    public async Task Incomplete_hint_columns_leave_the_plain_input_available([Values(12, 16)] int lengthField)
    {
        (byte[] stateless, _) = await CreateInput(amsterdam: false);
        byte[] hinted = HintedStatelessInput.FromStatelessInput(stateless);
        Array.Resize(ref hinted, hinted.Length + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(hinted.AsSpan(lengthField), 1);

        bool split = HintedStatelessInput.TrySplit(hinted, out ReadOnlySpan<byte> input, out ReadOnlySpan<byte> senders,
            out ReadOnlySpan<byte> recoveries);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(split, Is.True);
            Assert.That(input.SequenceEqual(stateless), Is.True);
            Assert.That(senders.IsEmpty && recoveries.IsEmpty, Is.True);
        }
    }

    [Test]
    public async Task Stateless_input_is_not_split()
    {
        (byte[] stateless, _) = await CreateInput(amsterdam: false);

        bool split = HintedStatelessInput.TrySplit(stateless, out ReadOnlySpan<byte> input, out ReadOnlySpan<byte> senderHints,
            out ReadOnlySpan<byte> recoveryHints);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(split, Is.False);
            Assert.That(input.ToArray(), Is.EqualTo(stateless));
            Assert.That(senderHints.IsEmpty && recoveryHints.IsEmpty, Is.True);
        }
    }

    [Test]
    public async Task Sections_past_the_input_fail_the_input([Values(8, 12, 16)] int lengthField)
    {
        (byte[] stateless, _) = await CreateInput(amsterdam: false);
        byte[] hinted = HintedStatelessInput.FromStatelessInput(stateless);
        BinaryPrimitives.WriteUInt32LittleEndian(hinted.AsSpan(lengthField), uint.MaxValue / 2);

        StatelessValidationResult.Decode(StatelessExecutor.Execute(hinted), out StatelessValidationResult result);

        Assert.That(result.IsSuccess, Is.False);
    }

    private static async Task<(byte[] Input, Block Block)> CreateInput(bool amsterdam)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = StatelessInputGeneratorTests.CreateBlock(amsterdam, currentChainActivation: true);
        using (witness)
        {
            return ((await InputGenerator.EncodeInput(block, witness, specProvider))!, block);
        }
    }
}
