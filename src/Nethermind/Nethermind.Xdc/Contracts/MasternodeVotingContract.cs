// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Abi;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Contracts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.State;
using Nethermind.Int256;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.Xdc.Contracts;

/// <param name="candidatesSlot">
/// The storage slot of the contract's <c>candidates</c> array, which differs between the mainnet and subnet
/// validator contracts.
/// </param>
internal class MasternodeVotingContract(
    Address contractAddress,
    IReadOnlyTxProcessingEnvFactory readOnlyTxProcessingEnvFactory,
    ulong candidatesSlot) : Contract(contractAddress ?? throw new ArgumentNullException(nameof(contractAddress))), IMasternodeVotingContract
{
    internal const ulong MainnetCandidatesSlot = (byte)CandidateContractSlots.Candidates;

    /// <remarks>
    /// The subnet validator contract has no <c>KYCString</c> mapping, so its later fields sit one slot lower, as
    /// XDC-Subnet's <c>slotValidatorMapping</c> records.
    /// </remarks>
    internal const ulong SubnetCandidatesSlot = MainnetCandidatesSlot - 1;

    internal static readonly ContractFunction<Address, UInt256> GetCandidateCapFunction = new AbiSignature("getCandidateCap").With(AbiType.Address).Returns(AbiType.UInt256);
    internal static readonly ContractFunction<Address, Address> GetCandidateOwnerFunction = new AbiSignature("getCandidateOwner").With(AbiType.Address).Returns(AbiType.Address);
    internal static readonly ContractFunction<ValueTuple, Address[]> GetCandidatesFunction = new AbiSignature("getCandidates").With().Returns(AbiType.Array(AbiType.Address));

    private readonly IReadOnlyTxProcessingEnvFactory readOnlyTxProcessingEnvFactory = readOnlyTxProcessingEnvFactory;

    public UInt256 GetCandidateStake(BlockHeader blockHeader, Address candidate) =>
        Call(blockHeader, GetCandidateCapFunction, candidate);

    public UInt256 GetCandidateStake(ITransactionProcessor transactionProcessor, BlockHeader blockHeader, Address candidate) =>
        Call(transactionProcessor, blockHeader, GetCandidateCapFunction, candidate);

    public Address GetCandidateOwner(BlockHeader blockHeader, Address candidate) =>
        Call(blockHeader, GetCandidateOwnerFunction, candidate);

    public Address GetCandidateOwner(IWorldState worldState, Address candidate) =>
        ReadAddress(worldState, ValidatorsStateSlot(candidate));

    public Address[] GetVoters(IWorldState worldState, Address candidate)
    {
        // mapping(address => address[]) voters: the length sits at the mapping slot, the entries at keccak of it.
        UInt256 arraySlot = MappingSlot(candidate, (UInt256)(byte)CandidateContractSlots.Voters);
        UInt256 length = ReadSlot(worldState, arraySlot);
        if (length.IsZero)
        {
            return [];
        }

        UInt256 entrySlot = ArrayEntriesSlot(arraySlot);

        Address[] voters = new Address[(ulong)length];
        for (int i = 0; i < voters.Length; i++)
        {
            voters[i] = ReadAddress(worldState, entrySlot);
            entrySlot += UInt256.One;
        }

        return voters;
    }

    public UInt256 GetVoterStake(IWorldState worldState, Address candidate, Address voter) =>
        // validatorsState[candidate].voters is the struct's third field, hence the +2 before the inner mapping.
        ReadSlot(worldState, MappingSlot(voter, ValidatorsStateSlot(candidate) + 2));

    private static UInt256 ValidatorsStateSlot(Address candidate) =>
        MappingSlot(candidate, (UInt256)(byte)CandidateContractSlots.ValidatorsState);

    /// <summary>Locates the first entry of a dynamic array whose length sits at <paramref name="arraySlot"/>.</summary>
    [SkipLocalsInit]
    private static UInt256 ArrayEntriesSlot(in UInt256 arraySlot)
    {
        EvmWord arraySlotWord = arraySlot.ToBigEndianWord();
        ReadOnlySpan<byte> arraySlotBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref arraySlotWord, 1));
        return new UInt256(ValueKeccak.Compute(arraySlotBytes).Bytes, isBigEndian: true);
    }

    /// <summary>Locates <c>mapping[key]</c> for a mapping rooted at <paramref name="mappingSlot"/>.</summary>
    private static UInt256 MappingSlot(Address key, in UInt256 mappingSlot)
    {
        Span<byte> input = stackalloc byte[64];
        input.Clear();
        key.Bytes.CopyTo(input.Slice(12, Address.Size));
        mappingSlot.ToBigEndian(input.Slice(32));
        return new UInt256(ValueKeccak.Compute(input).Bytes, isBigEndian: true);
    }

    private UInt256 ReadSlot(IWorldState worldState, in UInt256 slot)
    {
        worldState.Get(new StorageCell(ContractAddress!, slot), out UInt256 value);
        return value;
    }

    [SkipLocalsInit]
    private Address ReadAddress(IWorldState worldState, in UInt256 slot)
    {
        worldState.Get(new StorageCell(ContractAddress!, slot), out UInt256 value);
        if (value.IsZero) return Address.Zero;

        EvmWord word = value.ToBigEndianWord();
        ReadOnlySpan<byte> raw = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref word, 1));
        return new Address(raw.Slice(32 - Address.Size));
    }

    public Address[] GetCandidates(BlockHeader blockHeader) =>
        Call(blockHeader, GetCandidatesFunction, default);

    public Address[] GetCandidates(ITransactionProcessor transactionProcessor, BlockHeader blockHeader) =>
        Call(transactionProcessor, blockHeader, GetCandidatesFunction, default);

    private TResult Call<TArgs, TResult>(BlockHeader blockHeader, ContractFunction<TArgs, TResult> function, TArgs arguments)
    {
        using IReadOnlyTxProcessorSource source = readOnlyTxProcessingEnvFactory.Create();
        return GetConstant(source).Call(blockHeader, function, Address.SystemUser, arguments);
    }

    private TResult Call<TArgs, TResult>(ITransactionProcessor transactionProcessor, BlockHeader blockHeader, ContractFunction<TArgs, TResult> function, TArgs arguments)
    {
        Transaction transaction = GenerateTransaction<Transaction>(EncodeCallData(function, arguments), Address.SystemUser);
        byte[] result = CallCore(transactionProcessor, blockHeader, function.Signature.Name, transaction, callAndRestore: true);
        return DecodeReturnData(function, result);
    }

    /// <summary>Returns the candidates in the state after <paramref name="blockHeader"/>, sorted by stake.</summary>
    /// <remarks>
    /// Reads the <c>candidates</c> array and each candidate's cap straight from contract storage, as XDPoSChain's
    /// <c>UpdateM1</c> does. The array keeps the slots of resigned candidates, so it only grows, and a gas-capped
    /// <c>getCandidates()</c> call would eventually run out of gas where the reference client keeps going.
    /// </remarks>
    public Address[] GetCandidatesByStake(BlockHeader blockHeader)
    {
        using IReadOnlyTxProcessorSource source = readOnlyTxProcessingEnvFactory.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(blockHeader);
        IWorldState worldState = scope.WorldState;

        UInt256 arraySlot = candidatesSlot;
        ulong length = (ulong)ReadSlot(worldState, arraySlot);
        UInt256 entrySlot = ArrayEntriesSlot(arraySlot);

        using ArrayPoolList<CandidateStake> candidatesAndStake = new((int)Math.Min(length, 256UL));
        for (ulong i = 0; i < length; i++, entrySlot += UInt256.One)
        {
            Address candidate = ReadAddress(worldState, entrySlot);
            if (candidate == Address.Zero)
                continue;

            candidatesAndStake.Add(new CandidateStake()
            {
                Address = candidate,
                // validatorsState[candidate].cap: owner and isCandidate share the struct's first slot.
                Stake = ReadSlot(worldState, ValidatorsStateSlot(candidate) + 1)
            });
        }
        XdcSort.Slice(candidatesAndStake, (x, y) => x.Stake.CompareTo(y.Stake) >= 0);

        Address[] sortedCandidates = new Address[candidatesAndStake.Count];
        for (int i = 0; i < candidatesAndStake.Count; i++)
        {
            sortedCandidates[i] = candidatesAndStake[i].Address;
        }
        return sortedCandidates;
    }

    private enum CandidateContractSlots : byte
    {
        WithdrawsState,
        ValidatorsState,
        Voters,
        KYCString,
        InvalidKYCCount,
        HasVotedInvalid,
        OwnerToCandidate,
        Owners,
        Candidates,
        CandidateCount,
        OwnerCount,
        MinCandidateCap,
        MinVoterCap,
        MaxValidatorNumber,
        CandidateWithdrawDelay,
        VoterWithdrawDelay
    }
}
