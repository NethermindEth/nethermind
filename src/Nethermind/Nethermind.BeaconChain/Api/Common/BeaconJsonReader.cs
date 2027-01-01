// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Globalization;
using System.Text.Json;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;

namespace Nethermind.BeaconChain.Api.Common;

/// <summary>
/// Reads beacon containers from the beacon-api JSON representation <see cref="BeaconJsonWriter"/> writes: uints as decimal strings, byte
/// vectors and lists as 0x-prefixed hex, bitlists with their length sentinel, field names in snake_case.
/// </summary>
/// <remarks>
/// Every field is required and checked for its type and byte length; list limits are left to the SSZ codec of the container read.
/// A malformed document throws <see cref="FormatException"/>, or the <see cref="KeyNotFoundException"/> or <see cref="InvalidOperationException"/>
/// of <see cref="JsonElement"/> for a missing field or one of the wrong JSON kind.
/// </remarks>
public static class BeaconJsonReader
{
    /// <summary>Reads the signed block of a Fulu <c>SignedBlockContents</c>, whose blobs <see cref="ReadBlobs"/> reads.</summary>
    public static SignedBeaconBlock ReadSignedBlock(JsonElement json) => SignedBlock(json.GetProperty("signed_block"));

    /// <summary>Reads the <c>kzg_proofs</c> and <c>blobs</c> that accompany a block or an envelope.</summary>
    public static (byte[][] KzgProofs, byte[][] Blobs) ReadBlobs(JsonElement json) => (List(json, "kzg_proofs", HexValue), List(json, "blobs", HexValue));

    /// <summary>Reads a Gloas <c>SignedBeaconBlock</c>.</summary>
    public static SignedBeaconBlockGloas ReadSignedGloasBlock(JsonElement json)
    {
        JsonElement message = json.GetProperty("message");
        return new SignedBeaconBlockGloas
        {
            Message = new BeaconBlockGloas
            {
                Slot = UInt(message, "slot"),
                ProposerIndex = UInt(message, "proposer_index"),
                ParentRoot = Hash(message, "parent_root"),
                StateRoot = Hash(message, "state_root"),
                Body = GloasBody(message.GetProperty("body")),
            },
            Signature = Signature(json, "signature"),
        };
    }

    /// <summary>Reads a Gloas <c>SignedExecutionPayloadEnvelope</c>.</summary>
    public static SignedExecutionPayloadEnvelope ReadSignedExecutionPayloadEnvelope(JsonElement json)
    {
        JsonElement message = json.GetProperty("message");
        return new SignedExecutionPayloadEnvelope
        {
            Message = new ExecutionPayloadEnvelope
            {
                Payload = GloasExecutionPayload(message.GetProperty("payload")),
                ExecutionRequests = GloasExecutionRequests(message.GetProperty("execution_requests")),
                BuilderIndex = UInt(message, "builder_index"),
                BeaconBlockRoot = Hash(message, "beacon_block_root"),
                ParentBeaconBlockRoot = Hash(message, "parent_beacon_block_root"),
            },
            Signature = Signature(json, "signature"),
        };
    }

    private static SignedBeaconBlock SignedBlock(JsonElement json) => new() { Message = Block(json.GetProperty("message")), Signature = Signature(json, "signature") };

    private static BeaconBlock Block(JsonElement json) => new()
    {
        Slot = UInt(json, "slot"),
        ProposerIndex = UInt(json, "proposer_index"),
        ParentRoot = Hash(json, "parent_root"),
        StateRoot = Hash(json, "state_root"),
        Body = Body(json.GetProperty("body")),
    };

    private static BeaconBlockBody Body(JsonElement json) => new()
    {
        RandaoReveal = Signature(json, "randao_reveal"),
        Eth1Data = Eth1Data(json.GetProperty("eth1_data")),
        Graffiti = Hash(json, "graffiti"),
        ProposerSlashings = List(json, "proposer_slashings", ProposerSlashing),
        AttesterSlashings = List(json, "attester_slashings", static slashing => new AttesterSlashing
        {
            Attestation1 = IndexedAttestation(slashing.GetProperty("attestation_1")),
            Attestation2 = IndexedAttestation(slashing.GetProperty("attestation_2")),
        }),
        Attestations = List(json, "attestations", Attestation),
        Deposits = List(json, "deposits", static deposit => new Deposit
        {
            Proof = List(deposit, "proof", static proof => new Hash256(FixedHex(proof, Hash256.Size))),
            Data = DepositData(deposit.GetProperty("data")),
        }),
        VoluntaryExits = List(json, "voluntary_exits", VoluntaryExit),
        SyncAggregate = SyncAggregate(json.GetProperty("sync_aggregate")),
        ExecutionPayload = ExecutionPayload(json.GetProperty("execution_payload")),
        BlsToExecutionChanges = List(json, "bls_to_execution_changes", BlsToExecutionChange),
        BlobKzgCommitments = List(json, "blob_kzg_commitments", KzgCommitment),
        ExecutionRequests = ExecutionRequests(json.GetProperty("execution_requests")),
    };

    private static ProposerSlashing ProposerSlashing(JsonElement slashing) => new()
    {
        SignedHeader1 = SignedHeader(slashing.GetProperty("signed_header_1")),
        SignedHeader2 = SignedHeader(slashing.GetProperty("signed_header_2")),
    };

    private static SignedVoluntaryExit VoluntaryExit(JsonElement exit) => new()
    {
        Message = new VoluntaryExit { Epoch = UInt(exit.GetProperty("message"), "epoch"), ValidatorIndex = UInt(exit.GetProperty("message"), "validator_index") },
        Signature = Signature(exit, "signature"),
    };

    private static SignedBlsToExecutionChange BlsToExecutionChange(JsonElement change) => new()
    {
        Message = new BlsToExecutionChange
        {
            ValidatorIndex = UInt(change.GetProperty("message"), "validator_index"),
            FromBlsPubkey = Pubkey(change.GetProperty("message"), "from_bls_pubkey"),
            ToExecutionAddress = Address(change.GetProperty("message"), "to_execution_address"),
        },
        Signature = Signature(change, "signature"),
    };

    private static Attestation Attestation(JsonElement attestation) => new()
    {
        AggregationBits = BitList(attestation, "aggregation_bits", (int)Presets.MaxValidatorsPerSlot),
        Data = AttestationData(attestation.GetProperty("data")),
        Signature = Signature(attestation, "signature"),
        CommitteeBits = BitVector(attestation, "committee_bits", Presets.MaxCommitteesPerSlot),
    };

    private static SyncAggregate SyncAggregate(JsonElement json) => new()
    {
        SyncCommitteeBits = BitVector(json, "sync_committee_bits", Presets.SyncCommitteeSize),
        SyncCommitteeSignature = Signature(json, "sync_committee_signature"),
    };

    private static SszWithdrawal Withdrawal(JsonElement withdrawal) => new()
    {
        Index = UInt(withdrawal, "index"),
        ValidatorIndex = UInt(withdrawal, "validator_index"),
        Address = Address(withdrawal, "address"),
        Amount = UInt(withdrawal, "amount"),
    };

    private static BeaconBlockBodyGloas GloasBody(JsonElement json) => new()
    {
        RandaoReveal = Signature(json, "randao_reveal"),
        Eth1Data = Eth1Data(json.GetProperty("eth1_data")),
        Graffiti = Hash(json, "graffiti"),
        ProposerSlashings = List(json, "proposer_slashings", ProposerSlashing),
        AttesterSlashings = List(json, "attester_slashings", static slashing => new AttesterSlashingGloas
        {
            Attestation1 = GloasIndexedAttestation(slashing.GetProperty("attestation_1")),
            Attestation2 = GloasIndexedAttestation(slashing.GetProperty("attestation_2")),
        }),
        Attestations = List(json, "attestations", static attestation => AttestationGloas.From(Attestation(attestation))),
        // EIP-6110 retired deposits: a Gloas block with one is invalid.
        Deposits = List<Deposit>(json, "deposits", static _ => throw new FormatException("A Gloas block carries no deposits.")),
        VoluntaryExits = List(json, "voluntary_exits", VoluntaryExit),
        SyncAggregate = SyncAggregate(json.GetProperty("sync_aggregate")),
        BlsToExecutionChanges = List(json, "bls_to_execution_changes", BlsToExecutionChange),
        SignedExecutionPayloadBid = new SignedExecutionPayloadBid
        {
            Message = Bid(json.GetProperty("signed_execution_payload_bid").GetProperty("message")),
            Signature = Signature(json.GetProperty("signed_execution_payload_bid"), "signature"),
        },
        PayloadAttestations = List(json, "payload_attestations", static attestation => new PayloadAttestation
        {
            AggregationBits = BitVector(attestation, "aggregation_bits", (int)Presets.PtcSize),
            Data = PayloadAttestationData(attestation.GetProperty("data")),
            Signature = Signature(attestation, "signature"),
        }),
        ParentExecutionRequests = GloasExecutionRequests(json.GetProperty("parent_execution_requests")),
    };

    private static ExecutionPayloadBid Bid(JsonElement json) => new()
    {
        ParentBlockHash = Hash(json, "parent_block_hash"),
        ParentBlockRoot = Hash(json, "parent_block_root"),
        BlockHash = Hash(json, "block_hash"),
        PrevRandao = Hash(json, "prev_randao"),
        FeeRecipient = Address(json, "fee_recipient"),
        GasLimit = UInt(json, "gas_limit"),
        BuilderIndex = UInt(json, "builder_index"),
        Slot = UInt(json, "slot"),
        Value = UInt(json, "value"),
        ExecutionPayment = UInt(json, "execution_payment"),
        BlobKzgCommitments = List(json, "blob_kzg_commitments", KzgCommitment),
        ExecutionRequestsRoot = Hash(json, "execution_requests_root"),
    };

    private static PayloadAttestationData PayloadAttestationData(JsonElement json) => new()
    {
        BeaconBlockRoot = Hash(json, "beacon_block_root"),
        Slot = UInt(json, "slot"),
        PayloadPresent = json.GetProperty("payload_present").GetBoolean(),
        BlobDataAvailable = json.GetProperty("blob_data_available").GetBoolean(),
    };

    private static ExecutionPayloadGloas GloasExecutionPayload(JsonElement json)
    {
        Types.ExecutionPayload payload = ExecutionPayload(json);
        return new ExecutionPayloadGloas
        {
            ParentHash = payload.ParentHash,
            FeeRecipient = payload.FeeRecipient,
            StateRoot = payload.StateRoot,
            ReceiptsRoot = payload.ReceiptsRoot,
            LogsBloom = payload.LogsBloom,
            PrevRandao = payload.PrevRandao,
            BlockNumber = payload.BlockNumber,
            GasLimit = payload.GasLimit,
            GasUsed = payload.GasUsed,
            Timestamp = payload.Timestamp,
            ExtraData = payload.ExtraData,
            BaseFeePerGas = payload.BaseFeePerGas,
            BlockHash = payload.BlockHash,
            Transactions = List(json, "transactions", static transaction => new TransactionGloas { Bytes = HexValue(transaction) }),
            Withdrawals = payload.Withdrawals,
            BlobGasUsed = payload.BlobGasUsed,
            ExcessBlobGas = payload.ExcessBlobGas,
            BlockAccessList = HexValue(json.GetProperty("block_access_list")),
            SlotNumber = UInt(json, "slot_number"),
        };
    }

    private static ExecutionRequestsGloas GloasExecutionRequests(JsonElement json)
    {
        ExecutionRequests requests = ExecutionRequests(json);
        return new ExecutionRequestsGloas
        {
            Deposits = requests.Deposits,
            Withdrawals = requests.Withdrawals,
            Consolidations = requests.Consolidations,
            BuilderDeposits = List(json, "builder_deposits", static deposit => new BuilderDepositRequest
            {
                Pubkey = Pubkey(deposit, "pubkey"),
                WithdrawalCredentials = Hash(deposit, "withdrawal_credentials"),
                Amount = UInt(deposit, "amount"),
                Signature = Signature(deposit, "signature"),
            }),
            BuilderExits = List(json, "builder_exits", static exit => new BuilderExitRequest { SourceAddress = Address(exit, "source_address"), Pubkey = Pubkey(exit, "pubkey") }),
        };
    }

    private static Types.ExecutionPayload ExecutionPayload(JsonElement json) => new()
    {
        ParentHash = Hash(json, "parent_hash"),
        FeeRecipient = Address(json, "fee_recipient"),
        StateRoot = Hash(json, "state_root"),
        ReceiptsRoot = Hash(json, "receipts_root"),
        LogsBloom = new Bloom(FixedHex(json.GetProperty("logs_bloom"), Bloom.ByteLength)),
        PrevRandao = Hash(json, "prev_randao"),
        BlockNumber = UInt(json, "block_number"),
        GasLimit = UInt(json, "gas_limit"),
        GasUsed = UInt(json, "gas_used"),
        Timestamp = UInt(json, "timestamp"),
        ExtraData = HexValue(json.GetProperty("extra_data")),
        BaseFeePerGas = UInt256.Parse(Text(json.GetProperty("base_fee_per_gas")), NumberStyles.None),
        BlockHash = Hash(json, "block_hash"),
        Transactions = List(json, "transactions", static transaction => new SszTransaction { Bytes = HexValue(transaction) }),
        Withdrawals = List(json, "withdrawals", Withdrawal),
        BlobGasUsed = UInt(json, "blob_gas_used"),
        ExcessBlobGas = UInt(json, "excess_blob_gas"),
    };

    private static ExecutionRequests ExecutionRequests(JsonElement json) => new()
    {
        Deposits = List(json, "deposits", static deposit => new DepositRequest
        {
            Pubkey = Pubkey(deposit, "pubkey"),
            WithdrawalCredentials = Hash(deposit, "withdrawal_credentials"),
            Amount = UInt(deposit, "amount"),
            Signature = Signature(deposit, "signature"),
            Index = UInt(deposit, "index"),
        }),
        Withdrawals = List(json, "withdrawals", static withdrawal => new WithdrawalRequest
        {
            SourceAddress = Address(withdrawal, "source_address"),
            ValidatorPubkey = Pubkey(withdrawal, "validator_pubkey"),
            Amount = UInt(withdrawal, "amount"),
        }),
        Consolidations = List(json, "consolidations", static consolidation => new ConsolidationRequest
        {
            SourceAddress = Address(consolidation, "source_address"),
            SourcePubkey = Pubkey(consolidation, "source_pubkey"),
            TargetPubkey = Pubkey(consolidation, "target_pubkey"),
        }),
    };

    private static Eth1Data Eth1Data(JsonElement json) => new() { DepositRoot = Hash(json, "deposit_root"), DepositCount = UInt(json, "deposit_count"), BlockHash = Hash(json, "block_hash") };

    private static SignedBeaconBlockHeader SignedHeader(JsonElement json)
    {
        JsonElement header = json.GetProperty("message");
        return new SignedBeaconBlockHeader
        {
            Message = new BeaconBlockHeader
            {
                Slot = UInt(header, "slot"),
                ProposerIndex = UInt(header, "proposer_index"),
                ParentRoot = Hash(header, "parent_root"),
                StateRoot = Hash(header, "state_root"),
                BodyRoot = Hash(header, "body_root"),
            },
            Signature = Signature(json, "signature"),
        };
    }

    private static IndexedAttestation IndexedAttestation(JsonElement json) => new()
    {
        AttestingIndices = List(json, "attesting_indices", static index => UIntValue(index)),
        Data = AttestationData(json.GetProperty("data")),
        Signature = Signature(json, "signature"),
    };

    private static IndexedAttestationGloas GloasIndexedAttestation(JsonElement json)
    {
        IndexedAttestation attestation = IndexedAttestation(json);
        return new IndexedAttestationGloas { AttestingIndices = attestation.AttestingIndices, Data = attestation.Data, Signature = attestation.Signature };
    }

    private static AttestationData AttestationData(JsonElement json) => new()
    {
        Slot = UInt(json, "slot"),
        Index = UInt(json, "index"),
        BeaconBlockRoot = Hash(json, "beacon_block_root"),
        Source = Checkpoint(json.GetProperty("source")),
        Target = Checkpoint(json.GetProperty("target")),
    };

    private static Checkpoint Checkpoint(JsonElement json) => new() { Epoch = UInt(json, "epoch"), Root = Hash(json, "root") };

    private static DepositData DepositData(JsonElement json) => new()
    {
        Pubkey = Pubkey(json, "pubkey"),
        WithdrawalCredentials = Hash(json, "withdrawal_credentials"),
        Amount = UInt(json, "amount"),
        Signature = Signature(json, "signature"),
    };

    private static T[] List<T>(JsonElement json, string name, Func<JsonElement, T> read)
    {
        JsonElement array = json.GetProperty(name);
        T[] items = new T[array.GetArrayLength()];
        int i = 0;
        foreach (JsonElement item in array.EnumerateArray()) items[i++] = read(item);
        return items;
    }

    private static ulong UInt(JsonElement json, string name) => UIntValue(json.GetProperty(name));

    private static ulong UIntValue(JsonElement json) =>
        ulong.TryParse(Text(json), NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ? value : throw new FormatException($"'{json}' is not a decimal uint64.");

    private static Hash256 Hash(JsonElement json, string name) => new(FixedHex(json.GetProperty(name), Hash256.Size));

    private static BlsSignature Signature(JsonElement json, string name) => new(FixedHex(json.GetProperty(name), BlsSignature.Length));

    private static BlsPublicKey Pubkey(JsonElement json, string name) => new(FixedHex(json.GetProperty(name), BlsPublicKey.Length));

    private static Address Address(JsonElement json, string name) => new(FixedHex(json.GetProperty(name), Core.Address.Size));

    private static BitArray BitList(JsonElement json, string name, int limit) =>
        HexConvert.TryParseBitList(Text(json.GetProperty(name)), limit, out BitArray? bits) ? bits : throw new FormatException($"{name} is not a bitlist of at most {limit} bits.");

    private static BitArray BitVector(JsonElement json, string name, int length) =>
        HexConvert.TryParseBitVector(Text(json.GetProperty(name)), length, out BitArray? bits) ? bits : throw new FormatException($"{name} is not a bitvector of {length} bits.");

    private static SszKzgCommitment KzgCommitment(JsonElement json) => SszKzgCommitment.FromSpan(FixedHex(json, SszKzgCommitment.KzgCommitmentLength));

    private static byte[] FixedHex(JsonElement json, int length)
    {
        byte[] bytes = HexValue(json);
        return bytes.Length == length ? bytes : throw new FormatException($"'{json}' is not {length} bytes long.");
    }

    private static byte[] HexValue(JsonElement json) =>
        Text(json) is var hex && hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && hex.Length % 2 == 0 ? Bytes.FromHexString(hex) : throw new FormatException($"'{hex}' is not 0x-prefixed hex.");

    private static string Text(JsonElement json) => json.GetString() ?? throw new FormatException("A field is null.");
}
