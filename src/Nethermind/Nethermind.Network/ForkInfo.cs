// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Force.Crc32;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Synchronization;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nethermind.Network
{
    public class ForkInfo(ISpecProvider specProvider, ISyncServer syncServer) : IForkInfo
    {
        private readonly Lock _initLock = new();
        private bool _wasInitialized = false;
        private Dictionary<uint, Fork> DictForks { get; set; } = [];
        internal Fork[] Forks { get; set; } = [];
        private ForkActivation[] _activations = [];
        private bool _hasTimestampFork;

        internal void EnsureInitialized()
        {
            using Lock.Scope _ = _initLock.EnterScope();

            if (_wasInitialized) return;
            _wasInitialized = true;

            Hash256 genesisHash = syncServer.Genesis!.Hash!;

            _hasTimestampFork = specProvider.TimestampFork != ISpecProvider.TimestampForkNever;
            ForkActivation[] transitionActivations = _activations = GetForkActivations();
            DictForks = [];
            Forks = new Fork[transitionActivations.Length + 1];
            byte[] blockNumberBytes = new byte[8];
            uint crc = Crc32Algorithm.Append(0, genesisHash.ThreadStaticBytes());
            // genesis fork activation
            SetFork(0, crc, new((0, null), new ForkId(crc, transitionActivations.Length > 0 ? transitionActivations[0].Activation : 0)));
            for (int index = 0; index < transitionActivations.Length; index++)
            {
                ForkActivation forkActivation = transitionActivations[index];
                BinaryPrimitives.WriteUInt64BigEndian(blockNumberBytes, forkActivation.Activation);
                crc = Crc32Algorithm.Append(crc, blockNumberBytes);
                SetFork(index + 1, crc, new(forkActivation, new ForkId(crc, GetNextActivation(index, transitionActivations))));
            }
        }

        /// <summary>The forks, in ascending activation order, that the EIP-2124 checksum is built from.</summary>
        /// <remarks>
        /// Chains whose fork schedule is not fully described by the spec transitions - because a fork is gated
        /// on engine parameters rather than on a release spec - override this to contribute the missing entries.
        /// </remarks>
        protected virtual ForkActivation[] GetForkActivations() => specProvider.TransitionActivations;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetFork(int index, uint crc, Fork fork)
        {
            Forks[index] = fork;
            DictForks.Add(crc, fork);
        }

        private static ulong GetNextActivation(int index, ForkActivation[] transitionActivations)
        {
            static T? GetActivationPrimitive<T>(T? activation, T delta) where T : struct, INumber<T>, IMinMaxValue<T> =>
                activation is null ? default : activation < T.MaxValue - delta ? activation : T.Zero;

            static ulong GetActivation(ForkActivation forkActivation) =>
                GetActivationPrimitive(forkActivation.Timestamp, 4UL)
                ?? GetActivationPrimitive(forkActivation.BlockNumber, 4UL)
                ?? 0UL;

            index += 1;
            return index < transitionActivations.Length
                ? GetActivation(transitionActivations[index])
                : 0;
        }

        public ForkId GetForkId(ulong headNumber, ulong headTimestamp)
        {
            EnsureInitialized();

            return Forks.TryGetSearchedItem(
                new ForkActivation(headNumber, headTimestamp),
                CompareTransitionOnActivation, out Fork fork)
                ? fork.Id
                : throw new InvalidOperationException("Fork not found");
        }

        private static int CompareTransitionOnActivation(ForkActivation activation, Fork transition) =>
            activation.CompareTo(transition.Activation);

        /// <summary>
        /// Verify that the forkid from peer matches our forks.
        /// </summary>
        /// <param name="peerId"></param>
        /// <param name="head"></param>
        /// <returns></returns>
        public ValidationResult ValidateForkId(ForkId peerId, BlockHeader? head)
        {
            // Bit of a hack, if Next value is >= than genesis of oldest supported network it is timestamp.
            // Potentially we can parametrize it based on Spec provider, but not worth it for now
            // We support block forks up to 1,4 bln blocks
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static bool IsTimestamp(ulong next) => next >= MainnetSpecProvider.GenesisBlockTimestamp;

            EnsureInitialized();

            if (head is null) return ValidationResult.Valid;
            if (!DictForks.TryGetValue(peerId.ForkHash, out Fork found))
            {
                // Remote is on fork that does not exist for local. remote is incompatible or local is stale.
                return ValidationResult.IncompatibleOrStale;
            }

            bool forkIsLast = found.Id.Next == 0;
            bool peerForkIsLast = peerId.Next == 0;

            bool usingTimestamp = _hasTimestampFork
                                  && (forkIsLast || IsTimestamp(found.Id.Next)) &&
                                  (peerForkIsLast || IsTimestamp(peerId.Next));

            ulong headActivation = usingTimestamp ? head.Timestamp : head.Number;

            if (found.Id.Next != peerId.Next) // if the next fork is different
            {
                ulong localHeadActivation = _hasTimestampFork && IsTimestamp(found.Id.Next) ? head.Timestamp : head.Number;
                bool headPastLocalFork = localHeadActivation >= found.Id.Next;
                if (!forkIsLast && headPastLocalFork)
                {
                    // EIP-2124 rule 2: the remote fork hash is a past local fork, so the remote must announce
                    // exactly the fork local went through next. Anything else (none, or another activation) is stale.
                    return ValidationResult.RemoteStale;
                }

                bool headPastPeerFork = headActivation >= peerId.Next;
                if (!peerForkIsLast && headPastPeerFork)
                {
                    // remote is expecting a fork that we passed but did not go through. remote is incompatible or local is stale.
                    return ValidationResult.IncompatibleOrStale;
                }
            }

            return ValidationResult.Valid;
        }

        /// <inheritdoc/>
        public bool IsForkIdCompatible(ForkId peerId)
        {
            EnsureInitialized();

            if (!DictForks.TryGetValue(peerId.ForkHash, out Fork found))
            {
                return false;
            }

            // EIP-2124 uses next=0 when no following fork is known.
            return peerId.Next == 0 || found.Id.Next == 0 || peerId.Next == found.Id.Next;
        }

        public ForkActivationsSummary GetForkActivationsSummary(BlockHeader? head)
        {
            EnsureInitialized();

            ForkActivation headActivation = new(head?.Number ?? 0, head?.Number == 0 ? 0 : head?.Timestamp ?? 0);

            int indexOfActive = Forks.Length - 1;

            do
            {
                ForkActivation fork = Forks[indexOfActive].Activation;

                if (fork.Timestamp.HasValue ? fork.Timestamp <= headActivation.Timestamp : fork.BlockNumber <= headActivation.BlockNumber)
                {
                    break;
                }

                indexOfActive--;
            } while (indexOfActive != 0);

            // The fix for post-merge genesis
            Fork currentFork = Forks[indexOfActive];

            if (currentFork.Activation.BlockNumber is 0 && currentFork.Activation.Timestamp is null)
            {
                currentFork = new Fork(new ForkActivation(0, 0), currentFork.Id);
            }

            bool isNextPresent = GetNextActivation(indexOfActive - 1, _activations) is not 0;

            return new ForkActivationsSummary
            {
                Current = currentFork,
                Next = isNextPresent ? new Fork(Forks[indexOfActive + 1].Activation, Forks[indexOfActive + 1].Id) : null,
                Last = isNextPresent ? new Fork(Forks[^1].Activation, Forks[^1].Id) : null,
            };
        }

        public ReadOnlySpan<Fork> GetAllForks()
        {
            EnsureInitialized();
            return Forks;
        }
    }
}
