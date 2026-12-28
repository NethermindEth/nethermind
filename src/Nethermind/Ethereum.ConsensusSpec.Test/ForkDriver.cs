// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;
using Ethereum.Ssz.Test;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Legacy;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Hashing;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Ethereum.ConsensusSpec.Test;

public abstract class ForkDriver
{
    public static readonly IReadOnlyDictionary<string, ForkDriver> ByName = new Dictionary<string, ForkDriver>(StringComparer.Ordinal)
    {
        ["electra"] = new Electra(),
        ["fulu"] = new Fulu(),
        ["gloas"] = new Gloas(),
    };

    public abstract string Fork { get; }

    private sealed class Fulu : ForkDriver<BeaconStateFulu>
    {
        public override string Fork => "fulu";
        public override BeaconStateFulu DecodePre(string path) => FuluDriverSupport.DecodeState(path);

        public override (object State, Hash256 Root) DecodePost(string path)
        {
            BeaconStateFulu post = FuluDriverSupport.DecodeState(path);
            return (post, FuluDriverSupport.StateRoot(post));
        }

        public override Hash256 StateRoot(BeaconStateFulu state) => FuluDriverSupport.StateRoot(state);
        public override object ForDiff(BeaconStateFulu state) => state;
        public override EpochCache NewCache() => new() { Hasher = new DifferentialBeaconStateHasher(), SigningSpec = FuluDriverSupport.FuluSpec };
        public override Hash256 CachedRoot(BeaconStateFulu state, EpochCache cache) => cache.Hasher.HashTreeRoot(state);
        public override ulong SlotOf(BeaconStateFulu state) => state.Slot;
        public override Validator[] ValidatorsOf(BeaconStateFulu state) => state.Validators!;

        public override void ProcessSlots(BeaconStateFulu state, ulong targetSlot, EpochCache cache) =>
            SlotProcessing.ProcessSlots(state, targetSlot, cache);

        public override void ApplyBlock(BeaconStateFulu state, byte[] signedBlockSsz, BeaconChainSpec spec, EpochCache cache, PubkeyCache pubkeys, INewPayloadNotifier notifier, bool verifySignatures)
        {
            SignedBeaconBlock.Decode(signedBlockSsz, out SignedBeaconBlock signedBlock);
            StateTransition.Apply(state, signedBlock, cache, pubkeys, notifier, spec, validateResult: true, verifySignatures);
        }
    }

    /// <summary>Runs Electra using a Fulu working state, hashing it with the generated Electra codec.</summary>
    private sealed class Electra : ForkDriver<BeaconStateFulu>
    {
        public override string Fork => "electra";

        public override BeaconStateFulu DecodePre(string path) => NewTransition(FuluDriverSupport.DefaultSpec).DecodeState(SszConsensusTestLoader.ReadSszSnappy(path));

        public override (object State, Hash256 Root) DecodePost(string path)
        {
            BeaconStateElectra post = DecodeElectra(path);
            return (post, ElectraRoot(post));
        }

        public override Hash256 StateRoot(BeaconStateFulu state) => ElectraRoot(state);

        public override object ForDiff(BeaconStateFulu state)
        {
            BeaconStateElectra electra = new();
            CopyElectraFields(state, electra);
            return electra;
        }

        public override EpochCache NewCache() => new() { Hasher = new ElectraShapeHasher(), SigningSpec = FuluDriverSupport.DefaultSpec with { FuluForkEpoch = Presets.FarFutureEpoch } };
        public override ulong SlotOf(BeaconStateFulu state) => state.Slot;
        public override Validator[] ValidatorsOf(BeaconStateFulu state) => state.Validators!;

        public override void ProcessSlots(BeaconStateFulu state, ulong targetSlot, EpochCache cache) =>
            NewTransition(FuluDriverSupport.DefaultSpec).ProcessSlots(state, targetSlot, cache);

        public override void ApplyBlock(BeaconStateFulu state, byte[] signedBlockSsz, BeaconChainSpec spec, EpochCache cache, PubkeyCache pubkeys, INewPayloadNotifier notifier, bool verifySignatures)
        {
            Nethermind.BeaconChain.Legacy.Electra.Transition transition = NewTransition(spec);
            LegacyBlock block = transition.DecodeBlock(signedBlockSsz);
            transition.ProcessSlots(state, block.Message.Slot, cache);
            transition.Apply(state, block, cache, pubkeys, notifier, verifySignatures);
        }

        private static Nethermind.BeaconChain.Legacy.Electra.Transition NewTransition(BeaconChainSpec spec) =>
            new(spec with { FuluForkEpoch = Presets.FarFutureEpoch });

        private static BeaconStateElectra DecodeElectra(string path)
        {
            BeaconStateElectra.Decode(SszConsensusTestLoader.ReadSszSnappy(path), out BeaconStateElectra state);
            return state;
        }

        private sealed class ElectraShapeHasher : IBeaconStateHasher
        {
            public Hash256 HashTreeRoot(BeaconStateFulu state) => ElectraRoot(state);
        }
    }

    private sealed class Gloas : ForkDriver<BeaconStateGloas>
    {
        public override string Fork => "gloas";
        public override BeaconStateGloas DecodePre(string path) => DecodeGloas(path);

        public override (object State, Hash256 Root) DecodePost(string path)
        {
            BeaconStateGloas post = DecodeGloas(path);
            return (post, SszRoots.HashTreeRoot(post));
        }

        public override Hash256 StateRoot(BeaconStateGloas state) => SszRoots.HashTreeRoot(state);

        // Re-decoded from its own encoding so the diff compares serialized values rather than a null against its zero default.
        public override object ForDiff(BeaconStateGloas state)
        {
            BeaconStateGloas.Decode(BeaconStateGloas.Encode(state), out BeaconStateGloas roundTripped);
            return roundTripped;
        }

        public override EpochCache NewCache() => new() { Hasher = new DifferentialBeaconStateHasher() };
        public override Hash256 CachedRoot(BeaconStateGloas state, EpochCache cache) => cache.Hasher.HashTreeRoot(state);
        public override ulong SlotOf(BeaconStateGloas state) => state.Slot;
        public override Validator[] ValidatorsOf(BeaconStateGloas state) => state.Validators!;

        public override void ProcessSlots(BeaconStateGloas state, ulong targetSlot, EpochCache cache) =>
            GloasSlotProcessing.ProcessSlots(state, targetSlot, cache);

        // Spec state_transition statement for statement, so a same-slot block fails process_slots as the spec asserts.
        public override void ApplyBlock(BeaconStateGloas state, byte[] signedBlockSsz, BeaconChainSpec spec, EpochCache cache, PubkeyCache pubkeys, INewPayloadNotifier notifier, bool verifySignatures)
        {
            SignedBeaconBlockGloas.Decode(signedBlockSsz, out SignedBeaconBlockGloas signedBlock);
            BeaconBlockGloas block = signedBlock.Message!;
            cache.SigningSpec = spec;
            ProcessSlots(state, block.Slot, cache);

            if (verifySignatures && !GloasBlockProcessing.VerifyProposerSignature(state, signedBlock, pubkeys))
                throw new ProposerSignatureException($"Invalid proposer signature for the block at slot {block.Slot}");

            GloasBlockProcessing.ProcessBlock(state, block, cache, pubkeys, notifier, spec, verifySignatures);

            if (block.StateRoot != CachedRoot(state, cache))
                throw new BeaconStateException($"Block state root {block.StateRoot} does not match the post-state root");
        }

        private static BeaconStateGloas DecodeGloas(string path)
        {
            BeaconStateGloas.Decode(SszConsensusTestLoader.ReadSszSnappy(path), out BeaconStateGloas state);
            return state;
        }
    }

    private static readonly PropertyInfo[] ElectraFields = typeof(BeaconStateElectra).GetProperties(BindingFlags.Public | BindingFlags.Instance);

    internal static void CopyElectraFields(BeaconStateElectra from, BeaconStateElectra to)
    {
        foreach (PropertyInfo field in ElectraFields)
            field.SetValue(to, field.GetValue(from));
    }

    /// <summary>Hashes only Electra-declared fields, excluding the Fulu working state's lookahead.</summary>
    internal static Hash256 ElectraRoot(BeaconStateElectra state)
    {
        BeaconStateElectra.Merkleize(state, out UInt256 root);
        return new Hash256(root.ToLittleEndian());
    }

    /// <summary>Uses an out-of-range proposer sentinel for an empty active epoch, deferring rejection until Electra actually reads a proposer.</summary>
    internal const ulong NoProposer = ulong.MaxValue;

    internal static void RefillProposerLookahead(BeaconStateFulu state)
    {
        ulong epoch = state.GetCurrentEpoch();
        ulong[] lookahead = new ulong[Presets.ProposerLookaheadSlots];
        for (ulong i = 0; i <= Presets.MinSeedLookahead; i++)
        {
            int offset = (int)(i * Presets.SlotsPerEpoch);
            if (state.GetActiveValidatorIndices(epoch + i).Length == 0)
                Array.Fill(lookahead, NoProposer, offset, (int)Presets.SlotsPerEpoch);
            else
                state.ComputeProposerIndices(epoch + i).CopyTo(lookahead, offset);
        }
        state.ProposerLookahead = lookahead;
    }
}

public abstract class ForkDriver<TState> : ForkDriver where TState : class
{
    public abstract TState DecodePre(string path);
    public abstract (object State, Hash256 Root) DecodePost(string path);
    public abstract Hash256 StateRoot(TState state);
    public abstract object ForDiff(TState state);
    public abstract EpochCache NewCache();
    public virtual Hash256 CachedRoot(TState state, EpochCache cache) => StateRoot(state);
    public abstract ulong SlotOf(TState state);
    public abstract Validator[] ValidatorsOf(TState state);
    public abstract void ProcessSlots(TState state, ulong targetSlot, EpochCache cache);
    public abstract void ApplyBlock(TState state, byte[] signedBlockSsz, BeaconChainSpec spec, EpochCache cache, PubkeyCache pubkeys, INewPayloadNotifier notifier, bool verifySignatures);
}
