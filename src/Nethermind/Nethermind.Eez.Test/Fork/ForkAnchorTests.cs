// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkAnchorTests
{
    [Test]
    public void Timestamp_FirstEraBlock_IsS0()
    {
        ForkAnchor anchor = ForkChainFixture.Anchor;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anchor.Timestamp(anchor.FirstEraNumber), Is.EqualTo(ForkChainFixture.FirstEraTimestamp), "N carries S0, not F's timestamp plus 2");
            Assert.That(anchor.Timestamp(anchor.FirstEraNumber + 3), Is.EqualTo(ForkChainFixture.FirstEraTimestamp + 6), "N+k carries S0 + 2k");
            Assert.That(anchor.Timestamp(anchor.Number), Is.Null, "the fork block is not an era block");
        }
    }

    [Test]
    public void IsEraBlock_FirstEraBlock_IsAfterF()
    {
        ForkAnchor anchor = ForkChainFixture.Anchor;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anchor.IsEraBlock(anchor.Number), Is.False, "F follows the legacy rules");
            Assert.That(anchor.IsEraBlock(anchor.Number + 1), Is.True, "N = F + 1 follows the EEZ rules");
            Assert.That(anchor.UsesEraSpec(new ForkActivation(anchor.Number, ForkChainFixture.FirstEraTimestamp - 5)), Is.False, "F keeps its legacy spec");
            Assert.That(anchor.UsesEraSpec(new ForkActivation(anchor.Number + 1, ForkChainFixture.FirstEraTimestamp)), Is.True, "N runs under the era spec");
        }
    }

    [Test]
    public void IsSyncPosition_CountsFromFirstEraBlock()
    {
        ForkAnchor anchor = ForkChainFixture.Anchor;
        ulong n = anchor.FirstEraNumber;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anchor.IsSyncPosition(n), Is.True, "N is the first Sync position");
            for (ulong i = 1; i < 6; i++)
            {
                Assert.That(anchor.IsSyncPosition(n + i), Is.False, $"N+{i} is not a Sync position");
            }

            Assert.That(anchor.IsSyncPosition(n + 6), Is.True, "N+6 is the next Sync position");
            Assert.That(anchor.IsSyncPosition(anchor.Number), Is.False, "F is no era position");
        }
    }

    [Test]
    public void Timestamp_FormEqualsNumberForm()
    {
        ForkAnchor anchor = ForkChainFixture.Anchor;
        ulong l1SlotSeconds = new EezConfig().L1BlockTimeMs / 1000UL;

        using (Assert.EnterMultipleScope())
        {
            for (ulong n = anchor.FirstEraNumber; n < anchor.FirstEraNumber + 1000; n++)
            {
                ulong timestamp = anchor.Timestamp(n)!.Value;
                bool onL1Slot = (timestamp - ForkChainFixture.L1FinalizedTimestamp) % l1SlotSeconds == 0;
                Assert.That(onL1Slot, Is.EqualTo(anchor.IsSyncPosition(n)), $"block {n}: the timestamp form and the number form agree");
                Assert.That(anchor.NumberAt(timestamp), Is.EqualTo(n), $"block {n}: the timestamp maps back to the block");
            }
        }
    }

    [Test]
    public void NumberAt_OffGridOrBeforeS0_IsNull()
    {
        ForkAnchor anchor = ForkChainFixture.Anchor;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anchor.NumberAt(ForkChainFixture.FirstEraTimestamp - 2), Is.Null, "no era block is before S0");
            Assert.That(anchor.NumberAt(ForkChainFixture.FirstEraTimestamp + 1), Is.Null, "no era block is off the 2 s grid");
        }
    }

    [Test]
    public void Timestamp_Overflow_IsNull() =>
        Assert.That(ForkChainFixture.Anchor.Timestamp(ulong.MaxValue), Is.Null, "an overflowing timestamp is no timestamp");

    [Test]
    public void Load_ValidFile_ReadsBoundaryAndProfile()
    {
        EezChainRules rules = ForkChainFixture.Rules();
        ForkAnchor anchor = rules.Fork!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anchor.Number, Is.EqualTo(ForkChainFixture.ForkNumber), "fork number");
            Assert.That(anchor.Hash, Is.EqualTo(ForkChainFixture.Hash), "fork hash");
            Assert.That(anchor.Eezl2Nonce, Is.EqualTo(1UL), "predeploy nonce");
            Assert.That(anchor.Eezl2Code, Is.EqualTo(new byte[] { 0x60, 0x01 }), "predeploy code");
            Assert.That(anchor.Eezl2Storage, Has.Count.EqualTo(1), "predeploy storage");
            Assert.That(rules.FeeCollector, Is.EqualTo(new Address(ForkChainFixture.FeeCollector)), "the fee collector comes from the file");
            Assert.That(rules.Eezl2Address, Is.EqualTo(new Address(ForkChainFixture.Eezl2Address)), "the EEZL2 address comes from the file");
            Assert.That(rules.BaseFeeMaxChangeDenominator, Is.EqualTo(50UL), "the fork policy owns denominator 50");
            Assert.That(rules.CallsBeaconRootsContract, Is.False, "a fork calls no consensus contracts");
        }
    }

    [Test]
    public void WithoutConsensusLayerCalls_KeepsFork() =>
        Assert.That(ForkChainFixture.Rules().WithoutConsensusLayerCalls().Fork, Is.Not.Null, "copies of the rules carry the fork");

    [TestCase(null, "{\"code\":\"0x\"}", TestName = "EmptyCode")]
    [TestCase(null, "{\"nonce\":1}", TestName = "MissingCode")]
    [TestCase("""{ "eezProfile": "rollup0", "eezl2Address": "0xee50000000000000000000000000000000000000" }""", null, TestName = "ProfileWithoutFeeCollector")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92" }""", null, TestName = "ProfileWithoutEezl2Address")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "gasLimit": 17016600 }""", null, TestName = "GasLimitField")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "blockTimeSeconds": 2 }""", null, TestName = "BlockTimeField")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "rollup0NativeSystemTransactions": true }""", null, TestName = "NativeTransactionsField")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "skipConsensusLayerCalls": 1 }""", null, TestName = "NonBooleanSkip")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "skipConsensusLayerCalls": true, "callsBeaconRootsContract": true }""", null, TestName = "ContradictingConsensusLayerFlags")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "skipConsensusLayerCalls": false }""", null, TestName = "ConsensusLayerCallsRequested")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe", "eezl2Address": "0xee50000000000000000000000000000000000000" }""", null, TestName = "ShortFeeCollector")]
    [TestCase(null, "{\"code\":\"0x600\"}", TestName = "OddLengthCode")]
    public void Load_InvalidFile_Throws(string? config, string? eezl2)
    {
        using JsonDocument document = JsonDocument.Parse(ForkChainFixture.Json(config, eezl2: eezl2));
        Assert.Throws<InvalidDataException>(() => ForkAnchorFile.Read(document.RootElement));
    }

    [TestCase("\"firstEraTimestamp\": 1700012005", "\"firstEraTimestamp\": 0", TestName = "ZeroFirstEraTimestamp")]
    [TestCase("\"number\": 1000", "\"number\": 18446744073709551615", TestName = "NumberWithoutFirstEraBlock")]
    [TestCase(", \"nonce\": 1", "", TestName = "MissingNonce")]
    [TestCase("\"code\": \"0x6001\"", "\"code\": \"0x60zz\"", TestName = "BadHexCode")]
    [TestCase("\"code\": \"0x6001\"", "\"code\": \"6001\"", TestName = "CodeWithoutPrefix")]
    public void Load_InvalidForkSection_Throws(string field, string replacement)
    {
        string json = ForkChainFixture.Json();
        Assert.That(json, Does.Contain(field), "precondition: the fixture carries the field");
        using JsonDocument document = JsonDocument.Parse(json.Replace(field, replacement));

        Assert.Throws<InvalidDataException>(() => ForkAnchorFile.Read(document.RootElement));
    }

    [Test]
    public void Load_ShortHash_Throws()
    {
        string hash = ForkChainFixture.Hash.ToString();
        using JsonDocument document = JsonDocument.Parse(ForkChainFixture.Json().Replace(hash, hash[..^2]));

        Assert.Throws<InvalidDataException>(() => ForkAnchorFile.Read(document.RootElement), "a 31-byte hash is no block hash");
    }

    [Test]
    public void Load_LastNumberWithFirstEraBlock_Reads()
    {
        using JsonDocument document = JsonDocument.Parse(ForkChainFixture.Json().Replace("\"number\": 1000", "\"number\": 18446744073709551614"));

        Assert.That(ForkAnchorFile.Read(document.RootElement).Fork!.FirstEraNumber, Is.EqualTo(ulong.MaxValue), "the largest F still has a first era block");
    }

    [Test]
    public void Load_MissingHash_Throws()
    {
        string json = ForkChainFixture.Json().Replace("\"hash\"", "\"hashX\"");
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => ForkAnchorFile.Read(document.RootElement));
    }

    [TestCase("""{ "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000" }""", TestName = "NoProfile")]
    [TestCase("""{ "eezProfile": "rollupX", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "rollupX": {} }""", TestName = "RollupXProfile")]
    [TestCase("""{ "eezProfile": "rollup0", "feeCollector": "0x6BBe000000000000000000000000000000006A92", "eezl2Address": "0xee50000000000000000000000000000000000000", "rollupX": {} }""", TestName = "RollupXSection")]
    public void ForkAnchorFile_MissingEezProfile_Refuses(string config)
    {
        using JsonDocument document = JsonDocument.Parse(ForkChainFixture.Json(config));
        Assert.Throws<InvalidDataException>(() => ForkAnchorFile.Read(document.RootElement));
    }

    [Test]
    public void Load_CallsBeaconRootsContract_Refused()
    {
        using JsonDocument document = JsonDocument.Parse(ForkChainFixture.Json(ForkChainFixture.Config(""", "callsBeaconRootsContract": true""")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => ForkAnchorFile.Read(document.RootElement), Throws.TypeOf<InvalidDataException>().With.Message.Contains("callsBeaconRootsContract"),
                "era blocks call no consensus layer contracts, so they carry no requests");
            Assert.That(ForkChainFixture.Rules().CallsBeaconRootsContract, Is.False, "a fork file without the flag gives rules that make no such call");
        }
    }
}
