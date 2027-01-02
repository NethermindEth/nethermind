// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Abi;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Serialization.Ssz;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Stateless.Execution;
using Nethermind.Stateless.Execution.IO;
using Nethermind.StatelessInputGen;
using Nethermind.Trie.PruningTrieStore;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Stateless;

public class StatelessInputGeneratorTests
{
    [Test]
    public void Zisk_frame_gives_back_its_data_and_rejects_what_ziskemu_does()
    {
        byte[] data = [1, 2];
        byte[] frame = ZiskFrame.Wrap(data);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ZiskFrame.Unwrap(frame).ToArray(), Is.EqualTo(data));
            Assert.That(() => ZiskFrame.Unwrap(frame.AsSpan(0, frame.Length - 6)).Length, Throws.InstanceOf<InvalidDataException>(), "padding cut off");
            Assert.That(() => ZiskFrame.Unwrap(frame.AsSpan(0, sizeof(ulong))).Length, Throws.InstanceOf<InvalidDataException>(), "data cut off");
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Encoded_execution_checks_reconstructed_header_hash(
        [Values] bool amsterdam, [Values("valid", "hash", "transactions", "withdrawals", "requests")] string mutation)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam, currentChainActivation: true);
        using (witness)
        {
            byte[] encoded = (await InputGenerator.EncodeInput(block, witness, specProvider))!;
            if (amsterdam) Mutate<SszExecutionPayloadAmsterdam>();
            else Mutate<SszExecutionPayload>();

            StatelessValidationResult.Decode(StatelessExecutor.Execute(encoded), out StatelessValidationResult result);
            Assert.That(result.IsSuccess, Is.EqualTo(mutation == "valid"));

            void Mutate<TPayload>() where TPayload : SszExecutionPayload, ISszCodec<TPayload>, new()
            {
                StatelessInput<TPayload>.Decode(encoded.AsSpan(sizeof(ushort)), out StatelessInput<TPayload> input);
                TPayload payload = input.NewPayloadRequest.ExecutionPayload;
                switch (mutation)
                {
                    case "hash": payload.BlockHash = TestItem.KeccakA; break;
                    case "transactions": payload.AsExecutionPayload().Transactions[0][^1] ^= 1; break;
                    case "withdrawals":
                        payload.Withdrawals = [new SszWithdrawal { Address = TestItem.PrivateKeyA.Address, Amount = 0 }];
                        break;
                    case "requests":
                        SszExecutionRequests requests = input.NewPayloadRequest.ExecutionRequests;
                        requests.Deposits = [];
                        input.NewPayloadRequest.ExecutionRequests = requests;
                        payload.BlockHash = input.NewPayloadRequest.ToBlock(requestsEnabled: true, systemItemAllowance: false)!.Header.CalculateHash();
                        break;
                }
                Block reconstructed = input.NewPayloadRequest.ToBlock(requestsEnabled: true, systemItemAllowance: false)!;
                Assert.That(HeaderValidator.ValidateHash(reconstructed.Header), Is.EqualTo(mutation is "valid" or "requests"));
                encoded = Reencode(encoded, input);
            }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Tracing_reports_the_system_calls_apart_from_the_transactions_and_keeps_what_they_return([Values] bool amsterdam)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam, currentChainActivation: true);
        using (witness)
        {
            byte[] encoded = (await InputGenerator.EncodeInput(block, witness, specProvider))!;
            CalledContracts called = new();
            // A valid block has the requests its system calls returned.
            Assert.That(StatelessExecutor.Trace(encoded, new TransactionsOnly(), called), Is.True);

            IReleaseSpec spec = specProvider.GetSpec(block.Header);
            // Not the deposit contract, which a transaction calls.
            Address?[] expected =
            [
                spec.Eip7002ContractAddress, spec.Eip7251ContractAddress,
                .. amsterdam ? (Address[])[Eip8282Constants.BuilderDepositRequestPredeployAddress, Eip8282Constants.BuilderExitRequestPredeployAddress] : []
            ];
            Assert.That(called.Contracts, Is.EquivalentTo(expected));
        }
    }

    private sealed class CalledContracts : TxTracer
    {
        public CalledContracts() => IsTracingInstructions = true;

        public HashSet<Address> Contracts { get; } = [];

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) =>
            Contracts.Add(env.ExecutingAccount);
    }

    /// <summary>Takes no trace without a transaction, as block tracers that do not trace rewards may.</summary>
    private sealed class TransactionsOnly : BlockTracer
    {
        public override ITxTracer StartNewTxTrace(Transaction? tx)
        {
            ArgumentNullException.ThrowIfNull(tx);
            return NullTxTracer.Instance;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Encoded_input_holds_its_witness_offset_where_the_decoder_reads_it([Values] bool amsterdam)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam, currentChainActivation: true);
        using (witness)
        {
            byte[] encoded = (await InputGenerator.EncodeInput(block, witness, specProvider))!;
            ReadOnlySpan<byte> data = encoded.AsSpan(sizeof(ushort));
            int offset = BinaryPrimitives.ReadInt32LittleEndian(data[InputDecoder.WitnessOffsetPosition..]);
            ExecutionWitness decoded = amsterdam ? DecodeWitness<SszExecutionPayloadAmsterdam>(data) : DecodeWitness<SszExecutionPayload>(data);

            Assert.That(data[offset..].ToArray(), Is.EqualTo(ExecutionWitness.Encode(decoded)));
            int stateList = offset + BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
            int firstNode = stateList + BinaryPrimitives.ReadInt32LittleEndian(data[stateList..]);
            Assert.That(data[firstNode..].StartsWith(decoded.State[0].Node.AsSpan()), Is.True);
        }

        static ExecutionWitness DecodeWitness<TPayload>(ReadOnlySpan<byte> data) where TPayload : SszExecutionPayload, ISszCodec<TPayload>, new()
        {
            StatelessInput<TPayload>.Decode(data, out StatelessInput<TPayload> input);
            return input.Witness;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Encoded_execution_rejects_an_empty_transaction_entry()
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam: false, currentChainActivation: true);
        using (witness)
        {
            byte[] encoded = (await InputGenerator.EncodeInput(block, witness, specProvider))!;
            StatelessInput<SszExecutionPayload>.Decode(encoded.AsSpan(sizeof(ushort)), out StatelessInput<SszExecutionPayload> input);
            // Through the SSZ view: the payload caches the wrapped transaction array, so a write to the
            // inner byte[][] would not survive the re-encode.
            input.NewPayloadRequest.ExecutionPayload.Transactions[0] = new SszProgressiveBytes { Bytes = [] };
            byte[] modified = Reencode(encoded, input);

            // The declared block hash no longer matches either, so only the decode step pins the empty-entry rule.
            StatelessInput<SszExecutionPayload>.Decode(modified.AsSpan(sizeof(ushort)), out StatelessInput<SszExecutionPayload> decoded);
            Assert.That(() => decoded.NewPayloadRequest.ToBlock(requestsEnabled: true, systemItemAllowance: false), Throws.InvalidOperationException);

            StatelessValidationResult.Decode(StatelessExecutor.Execute(modified), out StatelessValidationResult result);
            Assert.That(result.IsSuccess, Is.False);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Encoded_execution_reports_the_sentinel_for_an_unsupported_schema([Values(0x1101, 0x1502, 0x0000)] int schemaId)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam: false, currentChainActivation: true);
        using (witness)
        {
            byte[] encoded = (await InputGenerator.EncodeInput(block, witness, specProvider))!;
            BinaryPrimitives.WriteUInt16BigEndian(encoded, (ushort)schemaId);

            StatelessValidationResult.Decode(StatelessExecutor.Execute(encoded), out StatelessValidationResult result);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.SchemaId, Is.Zero);
                Assert.That(result.NewPayloadRequestRoot, Is.EqualTo(Hash256.Zero));
            }
        }
    }

    /// <summary>
    /// An ancestor the witness does not carry must fail the block rather than resolve to zero, which is what
    /// the stateless spec achieves by indexing its block-hash list out of range.
    /// </summary>
    [Test]
    public void Blockhash_of_an_ancestor_missing_from_the_witness_fails_the_block()
    {
        BlockHeader grandparent = Build.A.BlockHeader.WithNumber(99).TestObject;
        BlockHeader parent = Build.A.BlockHeader.WithNumber(100).WithParent(grandparent).TestObject;
        BlockHeader current = Build.A.BlockHeader.WithNumber(101).WithParent(parent).TestObject;
        StatelessBlockTree blockTree = new([grandparent, parent]);
        BlockhashProvider provider = new(blockTree, NullLogManager.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBlockhash(current, 99, Cancun.Instance), Is.EqualTo(grandparent.Hash));
            Assert.That(() => provider.GetBlockhash(current, 98, Cancun.Instance), Throws.TypeOf<InvalidDataException>());
        }
    }

    [Test]
    public void Direct_execution_validates_body_roots([Values("valid", "transactions", "withdrawals", "uncles", "hash")] string mutation)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam: false);
        using (witness)
        {
            switch (mutation)
            {
                case "transactions": block.Header.TxRoot = TestItem.KeccakA; break;
                case "withdrawals": block.Header.WithdrawalsRoot = TestItem.KeccakA; break;
                case "uncles": block.Header.UnclesHash = TestItem.KeccakA; break;
            }
            block.Header.Hash = mutation == "hash" ? TestItem.KeccakA : block.Header.CalculateHash();

            Assert.That(StatelessExecutor.Execute(block, witness, specProvider), Is.EqualTo(mutation == "valid"));
        }
    }

    [Test]
    public void Direct_execution_rejects_the_AuRa_withdrawal_contract_spec([Values] bool auRa)
    {
        (Block block, Witness witness, ISpecProvider supported) = CreateBlock(amsterdam: false);
        using (witness)
        {
            ISpecProvider specProvider = auRa ? new AuRaTestSpecProvider(supported.GetSpec(block.Header)) : supported;
            Assert.That(StatelessExecutor.Execute(block, witness, specProvider), Is.EqualTo(!auRa));
        }
    }

    [Test]
    public void Trusted_execution_support_matches_the_guest_for_an_AuRa_withdrawal_chain([Values] bool gnosis)
    {
        ulong chainId = gnosis ? BlockchainIds.Gnosis : BlockchainIds.Mainnet;
        (Block block, Witness witness, ISpecProvider supported) = CreateBlock(amsterdam: false, currentChainActivation: true,
            requests: !gnosis, chainId: chainId);
        using (witness)
        {
            Assert.That(StatelessExecutor.Execute(block, witness, supported), Is.True);

            byte[] input = TrustedInput.Write(chainId, block, witness);
            StatelessValidationResult.Decode(StatelessExecutor.ExecuteTrusted(input), out StatelessValidationResult result);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(StatelessExecutor.SupportsTrustedExecution(input), Is.EqualTo(!gnosis));
                Assert.That(result.IsSuccess, Is.EqualTo(!gnosis));
            }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Encoded_execution_rejects_an_AuRa_withdrawal_chain_with_its_metadata([Values] bool gnosis)
    {
        ulong chainId = gnosis ? BlockchainIds.Gnosis : BlockchainIds.Mainnet;
        (Block block, Witness witness, ISpecProvider supported) = CreateBlock(amsterdam: false, currentChainActivation: true,
            requests: !gnosis, chainId: chainId);
        using (witness)
        {
            byte[] encoded = (await InputGenerator.EncodeInput(block, witness, supported))!;
            StatelessValidationResult.Decode(StatelessExecutor.Execute(encoded), out StatelessValidationResult result);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsSuccess, Is.EqualTo(!gnosis));
                Assert.That(result.ChainId, Is.EqualTo(chainId));
                Assert.That(result.NewPayloadRequestRoot, Is.Not.EqualTo(Hash256.Zero));
            }
        }
    }

    private sealed class AuRaTestSpecProvider(IReleaseSpec spec) : TestSpecProvider(spec), ISpecProvider
    {
        public string SealEngine => SealEngineType.AuRa;
    }

    [Test]
    public void Direct_execution_rejects_missing_or_unrelated_parent([Values] bool unrelatedParent)
    {
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).TestObject;
        using Witness witness = EmptyWitness(unrelatedParent ? [Rlp.Encode(Build.A.BlockHeader.TestObject)] : []);

        Assert.That(StatelessExecutor.Execute(block, witness, new TestSpecProvider(Osaka.Instance)), Is.False);
    }

    [Test]
    public void Direct_execution_rejects_an_invalid_suggested_block()
    {
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        Block block = Build.A.Block.WithParent(parent).TestObject;
        block.Header.TxRoot = TestItem.KeccakA;
        using Witness witness = EmptyWitness([Rlp.Encode(parent)]);

        Assert.That(StatelessExecutor.Execute(block, witness, new TestSpecProvider(Osaka.Instance)), Is.False);
    }

    [Test]
    public void Malformed_input_returns_failure([Values(0, 1, 2, 3)] int length)
    {
        byte[] output = StatelessExecutor.Execute(new byte[length]);
        StatelessValidationResult.Decode(output, out StatelessValidationResult result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.SchemaId, Is.Zero);
            Assert.That(result.NewPayloadRequestRoot, Is.EqualTo(Hash256.Zero));
        }
    }

    [Test]
    public async Task Raw_block_input_recovers_requests([Values] bool amsterdam)
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam);
        using (witness)
        {
            byte[][] expectedRequests = block.ExecutionRequests!;
            Block rawBlock = Rlp.Decode<Block>(Rlp.Encode(block))!;
            Assert.That(rawBlock.ExecutionRequests, Is.Null);

            Block restored;
            byte[]? encoded = await InputGenerator.EncodeInput(rawBlock, witness, specProvider);
#pragma warning disable NUnit2045 // The successful prerequisite is required before accessing its result.
            Assert.That(encoded, Is.Not.Null);
#pragma warning restore NUnit2045
            Assert.That(BinaryPrimitives.ReadUInt16BigEndian(encoded),
                Is.EqualTo((amsterdam ? ProtocolFork.Amsterdam : ProtocolFork.Current).ToRevision1SchemaId()));
            if (amsterdam)
            {
                StatelessInput<SszExecutionPayloadAmsterdam>.Decode(encoded.AsSpan(sizeof(ushort)), out StatelessInput<SszExecutionPayloadAmsterdam> input);
                restored = input.NewPayloadRequest.ToBlock(requestsEnabled: true, systemItemAllowance: false)!;
            }
            else
            {
                StatelessInput<SszExecutionPayload>.Decode(encoded.AsSpan(sizeof(ushort)), out StatelessInput<SszExecutionPayload> input);
                restored = input.NewPayloadRequest.ToBlock(requestsEnabled: true, systemItemAllowance: false)!;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rawBlock.ExecutionRequests, Is.EqualTo(expectedRequests));
                Assert.That(restored.Header.RequestsHash, Is.EqualTo(block.Header.RequestsHash));
                Assert.That(restored.Header.CalculateHash(), Is.EqualTo(block.Hash));
            }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Raw_block_input_recovers_the_access_list_without_requests()
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam: true, currentChainActivation: true, requests: false);
        using (witness)
        {
            Block rawBlock = Rlp.Decode<Block>(Rlp.Encode(block))!;
            Assert.That(rawBlock.EncodedBlockAccessList, Is.Null);

            byte[] encoded = (await InputGenerator.EncodeInput(rawBlock, witness, specProvider))!;
            StatelessInput<SszExecutionPayloadAmsterdam>.Decode(encoded.AsSpan(sizeof(ushort)), out StatelessInput<SszExecutionPayloadAmsterdam> input);
            StatelessValidationResult.Decode(StatelessExecutor.Execute(encoded), out StatelessValidationResult result);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(input.NewPayloadRequest.ToBlock(requestsEnabled: true, systemItemAllowance: false)!.Header.CalculateHash(), Is.EqualTo(block.Hash));
                Assert.That(result.IsSuccess, Is.True);
            }
        }
    }

    [Test]
    public async Task Empty_or_pre_request_block_needs_no_replay([Values] bool requestsEnabled)
    {
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).WithWithdrawals([]).TestObject;
        block.Header.RequestsHash = requestsEnabled ? ExecutionRequestExtensions.EmptyRequestsHash : null;
        using Witness witness = EmptyWitness();

        byte[]? encoded = await InputGenerator.EncodeInput(block, witness,
            new TestSpecProvider(requestsEnabled ? Osaka.Instance : Cancun.Instance));
#pragma warning disable NUnit2045 // The successful prerequisite is required before accessing its result.
        Assert.That(encoded, Is.Not.Null);
#pragma warning restore NUnit2045
        Assert.That(BinaryPrimitives.ReadUInt16BigEndian(encoded), Is.EqualTo(ProtocolFork.Current.ToRevision1SchemaId()));
        StatelessInput<SszExecutionPayload>.Decode(encoded.AsSpan(sizeof(ushort)), out StatelessInput<SszExecutionPayload> input);

        Block restored = input.NewPayloadRequest.ToBlock(requestsEnabled, systemItemAllowance: false)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Header.RequestsHash, Is.EqualTo(block.Header.RequestsHash));
            Assert.That(input.NewPayloadRequest.ExecutionPayload.AsExecutionPayload().ExecutionRequests, requestsEnabled ? Is.Empty : Is.Null);
        }
    }

    [Test]
    public void Single_request_group_keeps_its_requests_hash([Values] ExecutionRequestType type)
    {
        byte[] requests = new byte[1 + type switch
        {
            ExecutionRequestType.Deposit => ExecutionRequestExtensions.DepositRequestsBytesSize,
            ExecutionRequestType.WithdrawalRequest => ExecutionRequestExtensions.WithdrawalRequestsBytesSize,
            ExecutionRequestType.ConsolidationRequest => ExecutionRequestExtensions.ConsolidationRequestsBytesSize,
            ExecutionRequestType.BuilderDepositRequest => ExecutionRequestExtensions.BuilderDepositRequestsBytesSize,
            _ => ExecutionRequestExtensions.BuilderExitRequestsBytesSize
        }];
        requests[0] = (byte)type;
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).WithWithdrawals([]).TestObject;
        block.ExecutionRequests = [requests];
        block.Header.RequestsHash = ExecutionRequestExtensions.CalculateHashFromFlatEncodedRequests(block.ExecutionRequests);

        // The stateless input format has no EIP-8483 request groups yet, so it rejects them by name.
        if (type is ExecutionRequestType.PqValidatorRegistrationRequest or ExecutionRequestType.PqBuilderRegistrationRequest)
        {
            Assert.That(() => NewPayloadRequest<SszExecutionPayload>.From(block, SszExecutionPayload.From(block)),
                Throws.TypeOf<NotSupportedException>().With.Message.Contains("EIP-8483"));
            return;
        }

        byte[] encoded = NewPayloadRequest<SszExecutionPayload>.Encode(NewPayloadRequest<SszExecutionPayload>.From(block, SszExecutionPayload.From(block)));
        NewPayloadRequest<SszExecutionPayload>.Decode(encoded, out NewPayloadRequest<SszExecutionPayload> decoded);

        Assert.That(decoded.ToBlock(requestsEnabled: true, systemItemAllowance: false)!.Header.RequestsHash, Is.EqualTo(block.Header.RequestsHash));
    }

    /// <remarks>Four items at a gas limit that pays for three: over the EIP-7928 limit, within it with EIP-8483's system items.</remarks>
    [TestCase(false)]
    [TestCase(true)]
    public void Block_access_list_item_limit_includes_the_system_items_only_with_eip8483(bool systemItemAllowance)
    {
        ReadOnlyBlockAccessList blockAccessList = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).WithStorageReads(0, 1, 2).TestObject)
            .TestObject;
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).WithWithdrawals([]).WithSlotNumber(0)
            .WithGasLimit(3 * Eip7928Constants.ItemCost).WithEncodedBlockAccessList(BlockAccessListDecoder.EncodeToBytes(blockAccessList))
            .TestObject;
        byte[] encoded = NewPayloadRequest<SszExecutionPayloadAmsterdam>.Encode(
            NewPayloadRequest<SszExecutionPayloadAmsterdam>.From(block, SszExecutionPayloadAmsterdam.From(block)));
        NewPayloadRequest<SszExecutionPayloadAmsterdam>.Decode(encoded, out NewPayloadRequest<SszExecutionPayloadAmsterdam> decoded);

        if (systemItemAllowance)
            Assert.That(decoded.ToBlock(requestsEnabled: true, systemItemAllowance)!.EncodedBlockAccessList, Is.Not.Null);
        else
            Assert.That(() => decoded.ToBlock(requestsEnabled: true, systemItemAllowance),
                Throws.InvalidOperationException.With.Message.StartsWith("BlockAccessListGasLimitExceeded"));
    }

    [Test]
    public void Recovery_rejects_missing_or_unrelated_parent([Values] bool unrelatedParent)
    {
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).TestObject;
        block.Header.RequestsHash = TestItem.KeccakB;
        using Witness witness = EmptyWitness(unrelatedParent ? [Rlp.Encode(Build.A.BlockHeader.TestObject)] : []);

        Assert.That(async () => await InputGenerator.EncodeInput(block, witness,
            new TestSpecProvider(Osaka.Instance)), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Recovery_rejects_requests_disabled_by_the_configured_fork()
    {
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).TestObject;
        block.Header.RequestsHash = TestItem.KeccakB;
        using Witness witness = EmptyWitness();

        Assert.That(async () => await InputGenerator.EncodeInput(block, witness,
            new TestSpecProvider(Cancun.Instance)),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("Cancun does not enable execution requests"));
    }

    [Test]
    public void Recovery_rejects_a_mismatched_requests_hash()
    {
        (Block block, Witness witness, ISpecProvider specProvider) = CreateBlock(amsterdam: false);
        using (witness)
        {
            Block rawBlock = Rlp.Decode<Block>(Rlp.Encode(block))!;
            rawBlock.Header.RequestsHash = TestItem.KeccakB;
            rawBlock.Header.Hash = rawBlock.Header.CalculateHash();

            Assert.That(async () => await InputGenerator.EncodeInput(rawBlock, witness, specProvider),
                Throws.TypeOf<InvalidBlockException>());
        }
    }

    [Test]
    public void Recovery_observes_cancellation()
    {
        Block block = Build.A.Block.WithParentBeaconBlockRoot(TestItem.KeccakA).TestObject;
        block.Header.RequestsHash = TestItem.KeccakB;
        using Witness witness = EmptyWitness();

        Assert.That(async () => await InputGenerator.EncodeInput(block, witness,
            new TestSpecProvider(Osaka.Instance), new CancellationToken(canceled: true)), Throws.InstanceOf<OperationCanceledException>());
    }

    internal static (Block Block, Witness Witness, ISpecProvider SpecProvider) CreateBlock(bool amsterdam,
        bool currentChainActivation = false, bool requests = true, byte[]? recoveryCall = null, ulong chainId = BlockchainIds.Mainnet)
    {
        ulong parentNumber = currentChainActivation ? 30_000_000UL : 0;
        ulong parentTimestamp = currentChainActivation
            ? chainId == BlockchainIds.Gnosis ? GnosisSpecProvider.OsakaTimestamp : MainnetSpecProvider.OsakaBlockTimestamp
            : 1_000_000UL;
        ForkActivation activation = (parentNumber + 1, parentTimestamp + 12);
        IReleaseSpec spec = chainId == BlockchainIds.Gnosis
            ? StatelessSpecProvider.Create(chainId, ProtocolFork.Current, activation).GetSpec(activation)
            : amsterdam ? Amsterdam.Instance : Osaka.Instance;
        ISpecProvider specProvider = new TestSpecProvider(spec) { ChainId = chainId };
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(spec))
            // The witness is assembled from trie nodes persisted in StateDb.
            .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = false })
            .AddSingleton<IPruningConfig>(new PruningConfig { Mode = PruningMode.None })
            .Build();
        IWorldStateScopeProvider scopeProvider = container.Resolve<IWorldStateManager>().GlobalWorldState;
        using ILifetimeScope processingScope = container.BeginLifetimeScope(builder =>
            builder.RegisterInstance(scopeProvider).As<IWorldStateScopeProvider>().ExternallyOwned());
        IWorldState state = processingScope.Resolve<IWorldState>();
        BlockHeader parent;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether);
            byte[][] parts = TestItem.ExecutionRequestA.RequestDataParts!;
            byte[] depositLog = AbiCodec.Encode(new AbiSignature().With(AbiType.Bytes, AbiType.Bytes, AbiType.Bytes, AbiType.Bytes, AbiType.Bytes),
                (parts[0], parts[1], parts[2], parts[3], parts[4]));
            AddCode(spec.DepositContractAddress!, Prepare.EvmCode.StoreDataInMemory(0, depositLog)
                .Log(depositLog.Length, 0, [ExecutionRequestsProcessor.DepositEventAbi.Hash])
                .Op(Instruction.PREVRANDAO).PushData(0).Op(Instruction.SSTORE).Done);
            AddRequestsCode(spec.Eip7002ContractAddress!, TestItem.ExecutionRequestD.RequestData!);
            AddRequestsCode(spec.Eip7251ContractAddress!, TestItem.ExecutionRequestG.RequestData!);
            if (amsterdam)
            {
                AddRequestsCode(Eip8282Constants.BuilderDepositRequestPredeployAddress, new byte[ExecutionRequestExtensions.BuilderDepositRequestsBytesSize]);
                AddRequestsCode(Eip8282Constants.BuilderExitRequestPredeployAddress, new byte[ExecutionRequestExtensions.BuilderExitRequestsBytesSize]);
            }
            state.Commit(spec);
            state.CommitTree(0);
            parent = Build.A.BlockHeader.WithNumber(parentNumber)
                .WithTimestamp(parentTimestamp).WithStateRoot(state.StateRoot).TestObject;
        }

        using StableLockScope stableState = container.Resolve<MainPruningTrieStoreFactory>().PruningTrieStore.PrepareStableState(CancellationToken.None);
        IDbProvider dbProvider = container.Resolve<IDbProvider>();
        TrieNodeRlpCollector stateNodes = new();
        new PatriciaTree(new RawScopedTrieStore(container.Resolve<INodeStorage>()), NullLogManager.Instance).Accept(stateNodes, parent.StateRoot!);
        Witness witness = new()
        {
            Codes = new ArrayPoolList<byte[]>([.. dbProvider.CodeDb.GetAllValues()]),
            State = stateNodes.Nodes,
            Keys = ArrayPoolList<byte[]>.Empty(),
            Headers = new ArrayPoolList<byte[]>([Rlp.Encode(parent)])
        };
        try
        {
            Transaction tx = Build.A.Transaction.WithTo(requests ? spec.DepositContractAddress! : TestItem.AddressB).WithGasLimit(1_000_000)
                .WithGasPrice(1).SignedAndResolved(new EthereumEcdsa(specProvider.ChainId), TestItem.PrivateKeyA).TestObject;
            Transaction[] transactions = recoveryCall is null ? [tx] :
            [
                tx,
                Build.A.Transaction.WithTo(ECRecoverPrecompile.Address).WithData(recoveryCall).WithNonce(1).WithGasLimit(1_000_000)
                    .WithGasPrice(1).SignedAndResolved(new EthereumEcdsa(specProvider.ChainId), TestItem.PrivateKeyA).TestObject
            ];
            Block suggested = Build.A.Block.WithParent(parent).WithPostMergeRules()
                .WithTimestamp(parent.Timestamp + 12).WithBaseFeePerGas(0).WithBlobGasUsed(0).WithExcessBlobGas(0)
                .WithSlotNumber(amsterdam ? 1UL : null)
                .WithParentBeaconBlockRoot(TestItem.KeccakA).WithWithdrawals([]).WithTransactions(transactions).TestObject;
            StatelessBlockProcessingEnv env = new(witness, specProvider, Always.Valid, NullLogManager.Instance);
            using IDisposable scope = env.WorldState.BeginScope(parent);
            (Block block, _) = env.BlockProcessor.ProcessOne(suggested, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, spec);
            block.DisposeAccountChanges();
            Assert.That(block.ExecutionRequests, Has.Length.EqualTo(!requests ? 0 : amsterdam ? 5 : 3));
            return (block, witness, specProvider);
        }
        catch
        {
            witness.Dispose();
            throw;
        }

        void AddRequestsCode(Address address, byte[] data)
        {
            if (!requests) data = [];
            AddCode(address, Prepare.EvmCode.StoreDataInMemory(0, data).Return(data.Length, 0).Done);
        }

        void AddCode(Address address, byte[] code)
        {
            state.CreateAccount(address, 0);
            state.InsertCode(address, Keccak.Compute(code), code, spec);
        }
    }

    private static byte[] Reencode<TPayload>(byte[] encoded, StatelessInput<TPayload> input)
        where TPayload : SszExecutionPayload, ISszCodec<TPayload>, new()
    {
        byte[] body = StatelessInput<TPayload>.Encode(input);
        byte[] modified = new byte[body.Length + sizeof(ushort)];
        encoded.AsSpan(0, sizeof(ushort)).CopyTo(modified);
        body.CopyTo(modified, sizeof(ushort));
        return modified;
    }

    private static Witness EmptyWitness(byte[][]? headers = null) => new()
    {
        Codes = ArrayPoolList<byte[]>.Empty(),
        State = ArrayPoolList<byte[]>.Empty(),
        Keys = ArrayPoolList<byte[]>.Empty(),
        Headers = new ArrayPoolList<byte[]>(headers ?? [])
    };

    private sealed class TrieNodeRlpCollector : ITreeVisitor<TreePathContextWithStorage>
    {
        public ArrayPoolList<byte[]> Nodes { get; } = new(0);

        public bool IsFullDbScan => true;
        public bool ShouldVisit(in TreePathContextWithStorage nodeContext, in ValueHash256 nextNode) => true;

        public void VisitTree(in TreePathContextWithStorage nodeContext, in ValueHash256 rootHash)
        {
        }

        public void VisitMissingNode(in TreePathContextWithStorage nodeContext, in ValueHash256 nodeHash) =>
            Assert.Fail($"Missing trie node {nodeHash} at {nodeContext.Path}.");

        public void VisitBranch(in TreePathContextWithStorage nodeContext, TrieNode node) => Nodes.Add(node.FullRlp.AsSpan().ToArray());

        public void VisitExtension(in TreePathContextWithStorage nodeContext, TrieNode node) => Nodes.Add(node.FullRlp.AsSpan().ToArray());

        public void VisitLeaf(in TreePathContextWithStorage nodeContext, TrieNode node) => Nodes.Add(node.FullRlp.AsSpan().ToArray());

        public void VisitAccount(in TreePathContextWithStorage nodeContext, TrieNode node, in AccountStruct account)
        {
        }
    }
}
