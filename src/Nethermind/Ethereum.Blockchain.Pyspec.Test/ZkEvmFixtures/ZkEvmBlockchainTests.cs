// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.Ssz;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.GnosisForks;
using Nethermind.Stateless.Execution;
using Nethermind.Stateless.Execution.IO;
using NUnit.Framework;

namespace Ethereum.Blockchain.Pyspec.Test.ZkEvmFixtures;

public class ZkEvmBlockchainTests : ZkEvmBlockchainTestFixture;

public abstract class ZkEvmBlockchainTestFixture : PyspecLinuxX64BlockchainFixture
{
    protected ZkEvmBlockchainTestFixture() : base(parallel: false, batchRead: false) { }

    private static readonly LoadPyspecTestsStrategy _strategy = new() { ArchiveVersion = Constants.ArchiveVersion, ArchiveName = Constants.ArchiveName };
    private const string TestsDir = "fixtures/blockchain_tests";

    [TestCaseSource(nameof(LoadWitnessTests))]
    public async Task WitnessMatchesFixture(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadZkEvmTest(testRef))).Pass, Is.True);

    // Execute publishes the process-wide StatelessExecutor.FailureOutput, and this fixture inherits
    // ParallelScope.All, so concurrent cases would otherwise overwrite each other's sentinel. (The
    // hash seed the decode installs is a no-op here: this assembly builds without EnableZkEvm.)
    [NonParallelizable]
    [TestCaseSource(nameof(LoadStatelessTests))]
    public void StatelessExecutorOutputMatchesFixture(PyspecStatelessRef testRef)
    {
        (string inputBytes, string expectedOutputBytes) = PyspecLoader.LoadZkEvmStatelessBytes(testRef);

        if (!inputBytes.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"StatelessInputBytes must be 0x-prefixed.");

        if (!expectedOutputBytes.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"StatelessOutputBytes must be 0x-prefixed.");

        byte[] actualOutput = StatelessExecutor.Execute(Convert.FromHexString(inputBytes[2..]));
        byte[] expectedOutput = Convert.FromHexString(expectedOutputBytes[2..]);

        Assert.That(actualOutput, Is.EqualTo(expectedOutput),
            $"Expected {expectedOutput.ToHexString(true)}, got {actualOutput.ToHexString(true)}");
    }

    /// <remarks>
    /// The trusted input carries the stateless input's block and witness but not its engine API envelope, the claimed
    /// block hash and the versioned hashes, so it must reach the same verdict unless the envelope alone decided it.
    /// </remarks>
    [NonParallelizable]
    [TestCaseSource(nameof(LoadStatelessTests))]
    public void TrustedInputVerdictMatchesFixture(PyspecStatelessRef testRef)
    {
        (string inputBytes, string expectedOutputBytes) = PyspecLoader.LoadZkEvmStatelessBytes(testRef);
        byte[] statelessInput = Convert.FromHexString(inputBytes[2..]);
        StatelessValidationResult.Decode(Convert.FromHexString(expectedOutputBytes[2..]), out StatelessValidationResult expected);

        byte[] trustedInput;
        Block block;
        StatelessPayload payload;
        try
        {
            payload = InputDecoder.Decode(statelessInput);
            block = payload.GetBlock();
            trustedInput = TrustedInput.FromStatelessInput(statelessInput);
        }
        catch (Exception) when (!expected.IsSuccess)
        {
            // A block that does not decode has no trusted input.
            return;
        }

        StatelessValidationResult.Decode(StatelessExecutor.ExecuteTrusted(trustedInput), out StatelessValidationResult actual);
        Hash256 headerHash = block.Header.CalculateHash();
        bool decidedByEnvelope = headerHash != block.Hash
            || !StatelessExecutor.BlobVersionedHashesMatch(block.Transactions, payload.VersionedHashes.Span);

        using (Assert.EnterMultipleScope())
        {
            if (expected.IsSuccess || !decidedByEnvelope) Assert.That(actual.IsSuccess, Is.EqualTo(expected.IsSuccess));
            Assert.That(actual.NewPayloadRequestRoot, Is.EqualTo(headerHash));
        }
    }

    private static IEnumerable<TestCaseData> LoadWitnessTests() =>
        PyspecLoader.LoadCases<BlockchainTest>(_strategy, TestsDir);

    private static IEnumerable<TestCaseData> LoadStatelessTests() =>
        PyspecLoader.LoadZkEvmStatelessCases(_strategy, TestsDir);
}

[TestFixture]
public class StatelessSchemaTests
{
    private const ulong ChainId = BlockchainIds.Mainnet;

    // Past every Mainnet fork activation, so the current-fork schema resolves to the newest known rules
    private const ulong BlockNumber = 30_000_000;
    private const ulong Timestamp = 2_000_000_000;

    [Test]
    public void Revision_1_schema_roundtrips([Values(InputDecoder.CurrentForkSchemaId, InputDecoder.AmsterdamSchemaId)] ushort schemaId)
    {
        byte[] encoded = schemaId == InputDecoder.AmsterdamSchemaId
            ? EncodeInput(new SszExecutionPayloadAmsterdam(), schemaId)
            : EncodeInput(new SszExecutionPayload(), schemaId);

        StatelessPayload payload = InputDecoder.Decode(encoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.SchemaId, Is.EqualTo(schemaId));
            Assert.That(payload.ChainId, Is.EqualTo(ChainId));
            Assert.That(payload.GetBlock().Header.RequestsHash, Is.EqualTo(ExecutionRequestExtensions.EmptyRequestsHash));
        }
    }

    /// <summary>
    /// Block reconstruction must stay out of <see cref="InputDecoder.Decode"/>: a throw before
    /// <see cref="StatelessExecutor.FailureOutput"/> is published reports the zero sentinel.
    /// </summary>
    [Test]
    public void Decoding_defers_block_reconstruction()
    {
        byte[] encoded = EncodeInput(new SszExecutionPayload(), InputDecoder.CurrentForkSchemaId, MalformedTransaction);

        StatelessPayload payload = InputDecoder.Decode(encoded);

        Assert.That(payload.GetBlock, Throws.InvalidOperationException);
    }

    [Test]
    public void Malformed_transaction_rlp_reports_the_decoded_metadata()
    {
        byte[] encoded = EncodeInput(new SszExecutionPayload(), InputDecoder.CurrentForkSchemaId, MalformedTransaction);
        byte[] expected = StatelessValidationResult.Encode(new StatelessValidationResult
        {
            NewPayloadRequestRoot = InputDecoder.Decode(encoded).NewPayloadRequestRoot,
            IsSuccess = false,
            ChainId = ChainId,
            SchemaId = InputDecoder.CurrentForkSchemaId
        });

        Assert.That(StatelessExecutor.Execute(encoded), Is.EqualTo(expected));
    }

    [TestCase(ProtocolFork.Cancun)]
    [TestCase(ProtocolFork.Prague)]
    [TestCase(ProtocolFork.Osaka)]
    [TestCase(ProtocolFork.BPO1)]
    [TestCase(ProtocolFork.BPO2)]
    [TestCase(ProtocolFork.Amsterdam)]
    public void Fork_name_roundtrips(ProtocolFork fork)
    {
        bool foundByName = ProtocolForkExtensions.TryGetByName(fork.GetName(), out ProtocolFork forkByName);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundByName, Is.True);
            Assert.That(forkByName, Is.EqualTo(fork));
        }
    }

    [TestCase((byte)ExecutionRequestType.Deposit, ExecutionRequestExtensions.DepositRequestsBytesSize)]
    [TestCase((byte)ExecutionRequestType.WithdrawalRequest, ExecutionRequestExtensions.WithdrawalRequestsBytesSize)]
    [TestCase((byte)ExecutionRequestType.ConsolidationRequest, ExecutionRequestExtensions.ConsolidationRequestsBytesSize)]
    [TestCase((byte)ExecutionRequestType.BuilderDepositRequest, ExecutionRequestExtensions.BuilderDepositRequestsBytesSize)]
    [TestCase((byte)ExecutionRequestType.BuilderExitRequest, ExecutionRequestExtensions.BuilderExitRequestsBytesSize)]
    public void Request_struct_conversion_roundtrips(byte requestType, int size)
    {
        byte[] data = new byte[size];

        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)i;

        ExecutionRequest request = new() { RequestType = requestType, RequestData = data };
        ExecutionRequest roundTripped = (ExecutionRequestType)requestType switch
        {
            ExecutionRequestType.Deposit => DepositRequest.From(request).ToExecutionRequest(),
            ExecutionRequestType.WithdrawalRequest => WithdrawalRequest.From(request).ToExecutionRequest(),
            ExecutionRequestType.ConsolidationRequest => ConsolidationRequest.From(request).ToExecutionRequest(),
            ExecutionRequestType.BuilderDepositRequest => BuilderDepositRequest.From(request).ToExecutionRequest(),
            ExecutionRequestType.BuilderExitRequest => BuilderExitRequest.From(request).ToExecutionRequest(),
            _ => throw new AssertionException($"Unsupported request type: {requestType}")
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(roundTripped.RequestType, Is.EqualTo(requestType));
            Assert.That(roundTripped.RequestData, Is.EqualTo(data));
        }
    }

    [Test]
    public void Schema_prefix_must_be_two_bytes([Values(0, 1)] int length)
    {
        byte[] encoded = new byte[length];

        Assert.That(() => InputDecoder.Decode(encoded), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Unsupported_schema_id_is_rejected([Values(0x0000, 0x0002, 0x1001, 0x1401, 0x1502, 0x1601)] int schemaId)
    {
        byte[] encoded = new byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16BigEndian(encoded, (ushort)schemaId);

        Assert.That(
            () => InputDecoder.Decode(encoded),
            Throws.TypeOf<ArgumentException>().With.Message.Contains($"0x{schemaId:x4}"));
    }

    [TestCase(BlockchainIds.Sepolia, false)]
    [TestCase(BlockchainIds.Gnosis, true)]
    [TestCase(BlockchainIds.Chiado, true)]
    public void Amsterdam_schema_uses_chain_appropriate_fork_catalog(ulong chainId, bool usesGnosisRules)
    {
        ForkActivation activation = new(1, 20);
        ISpecProvider provider = StatelessSpecProvider.Create(chainId, ProtocolFork.Amsterdam, activation);
        IReleaseSpec spec = provider.GetSpec(activation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.ChainId, Is.EqualTo(chainId));
            Assert.That(spec.Name, Is.EqualTo(Amsterdam.Instance.Name));
            Assert.That(spec, usesGnosisRules ? Is.InstanceOf<AmsterdamGnosis>() : Is.SameAs(Amsterdam.Instance));
            if (usesGnosisRules)
            {
                bool chiado = chainId == BlockchainIds.Chiado;
                Assert.That(spec.FeeCollector, Is.EqualTo(chiado ? ChiadoSpecProvider.FeeCollector : GnosisSpecProvider.FeeCollector));
                Assert.That(spec.DepositContractAddress, Is.EqualTo(chiado ? Eip6110Constants.ChiadoDepositContractAddress : Eip6110Constants.GnosisDepositContractAddress));
            }
        }
    }

    [Test]
    public void Current_fork_schema_takes_the_rules_from_the_chain_schedule([Values(BlockchainIds.Mainnet, BlockchainIds.Sepolia, BlockchainIds.Gnosis)] ulong chainId)
    {
        IForkAwareSpecProvider baseProvider = chainId switch
        {
            BlockchainIds.Mainnet => MainnetSpecProvider.Instance,
            BlockchainIds.Sepolia => SepoliaSpecProvider.Instance,
            BlockchainIds.Gnosis => GnosisSpecProvider.Instance,
            _ => throw new AssertionException($"Unsupported test chain: {chainId}")
        };
        ForkActivation activation = new(BlockNumber, Timestamp);
        ISpecProvider provider = StatelessSpecProvider.Create(chainId, ProtocolFork.Current, activation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.ChainId, Is.EqualTo(chainId));
            Assert.That(provider.GetSpec(activation).Name, Is.EqualTo(baseProvider.GetSpec(activation).Name));
        }
    }

    /// <remarks>The list is grown past the cap in the encoding itself, as the encoder refuses to write it.</remarks>
    [Test]
    public void Versioned_hashes_are_capped_at_the_blob_commitment_limit([Values(4096, 4097)] int count)
    {
        const int Cap = 4096;
        NewPayloadRequest<SszExecutionPayload> request = new()
        {
            ExecutionPayload = new SszExecutionPayload(),
            VersionedHashes = new Hash256[Cap],
            ParentBeaconBlockRoot = Hash256.Zero,
            ExecutionRequests = new() { Deposits = [], Withdrawals = [], Consolidations = [], BuilderDeposits = [], BuilderExits = [] }
        };
        Array.Fill(request.VersionedHashes, Hash256.Zero);
        byte[] encoded = NewPayloadRequest<SszExecutionPayload>.Encode(request);

        // The fixed part holds the payload's and the hashes' offsets, the parent beacon block root, then the requests' offset,
        // which is where the hashes end.
        const int RequestsOffsetPosition = 2 * sizeof(uint) + Hash256.Size;
        int hashesEnd = (int)BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(RequestsOffsetPosition));
        int extraBytes = (count - Cap) * Hash256.Size;
        byte[] grown = [.. encoded.AsSpan(0, hashesEnd), .. new byte[extraBytes], .. encoded.AsSpan(hashesEnd)];
        BinaryPrimitives.WriteUInt32LittleEndian(grown.AsSpan(RequestsOffsetPosition), (uint)(hashesEnd + extraBytes));

        Assert.That(() => NewPayloadRequest<SszExecutionPayload>.Decode(grown, out NewPayloadRequest<SszExecutionPayload> _),
            count > Cap ? Throws.TypeOf<InvalidDataException>() : Throws.Nothing);
    }

    [TestCaseSource(nameof(BlobVersionedHashCases))]
    public bool Blob_versioned_hashes_must_match_in_payload_order(Transaction[] transactions, Hash256[] expected) =>
        StatelessExecutor.BlobVersionedHashesMatch(transactions, expected);

    private static IEnumerable<TestCaseData> BlobVersionedHashCases()
    {
        yield return new TestCaseData(new[] { BlobTx(1, 2), BlobTx(3) }, Hashes(1, 2, 3))
            .Returns(true).SetName("Matching hashes in payload order");
        yield return new TestCaseData(new[] { new Transaction(), BlobTx(1), new Transaction() }, Hashes(1))
            .Returns(true).SetName("Non-blob transactions are skipped");
        yield return new TestCaseData(new[] { new Transaction() }, Hashes())
            .Returns(true).SetName("No blob transactions and no hashes");
        yield return new TestCaseData(new[] { BlobTx(1, 2), BlobTx(3) }, Hashes(1, 3, 2))
            .Returns(false).SetName("Hashes out of payload order");
        yield return new TestCaseData(new[] { BlobTx(1, 2) }, Hashes(1))
            .Returns(false).SetName("Fewer hashes than the payload commits to");
        yield return new TestCaseData(new[] { BlobTx(1) }, Hashes(1, 2))
            .Returns(false).SetName("More hashes than the payload commits to");
    }

    private static Transaction BlobTx(params byte[] ids)
    {
        byte[][] hashes = new byte[ids.Length][];

        for (int i = 0; i < ids.Length; i++)
            hashes[i] = HashBytes(ids[i]);

        return new Transaction { BlobVersionedHashes = hashes };
    }

    private static Hash256[] Hashes(params byte[] ids)
    {
        Hash256[] hashes = new Hash256[ids.Length];

        for (int i = 0; i < ids.Length; i++)
            hashes[i] = new Hash256(HashBytes(ids[i]));

        return hashes;
    }

    private static byte[] HashBytes(byte id)
    {
        byte[] bytes = new byte[Hash256.Size];

        bytes[^1] = id;

        return bytes;
    }

    /// <summary>Transaction payload that is well-formed SSZ but not decodable as transaction RLP.</summary>
    private static SszProgressiveBytes[] MalformedTransaction => [new() { Bytes = [0xff, 0xff] }];

    private static byte[] EncodeInput<TExecutionPayload>(
        TExecutionPayload executionPayload, ushort schemaId, SszProgressiveBytes[]? transactions = null)
        where TExecutionPayload : SszExecutionPayload, ISszCodec<TExecutionPayload>, new()
    {
        executionPayload.BlockNumber = BlockNumber;
        executionPayload.Timestamp = Timestamp;

        if (transactions is not null)
            executionPayload.Transactions = transactions;

        StatelessInput<TExecutionPayload> input = new()
        {
            NewPayloadRequest = new()
            {
                ExecutionPayload = executionPayload,
                VersionedHashes = [],
                ParentBeaconBlockRoot = Hash256.Zero,
                ExecutionRequests = new()
                {
                    Deposits = [],
                    Withdrawals = [],
                    Consolidations = [],
                    BuilderDeposits = [],
                    BuilderExits = []
                }
            },
            Witness = new()
            {
                State = [],
                Codes = [],
                Headers = []
            },
            ChainId = ChainId
        };
        byte[] payload = StatelessInput<TExecutionPayload>.Encode(input);
        byte[] encoded = new byte[sizeof(ushort) + payload.Length];

        BinaryPrimitives.WriteUInt16BigEndian(encoded, schemaId);
        payload.AsSpan().CopyTo(encoded.AsSpan(sizeof(ushort)));

        return encoded;
    }
}
