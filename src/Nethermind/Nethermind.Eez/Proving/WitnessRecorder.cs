// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.Eez.Proving;

/// <summary>The witnesses the sequencer proves its blocks with.</summary>
public interface IWitnessRecorder
{
    void Capture(BlockHeader parent, Block block);

    /// <returns>The stored witness, or one generated now when it was not captured; the caller disposes it.</returns>
    Witness Get(BlockHeader parent, Block block);

    /// <summary>Drops the witnesses of every block at or below <paramref name="finalized"/>, which no batch settles again.</summary>
    void ForgetThrough(ulong finalized);
}

/// <summary>
/// Captures each block's witness when it is committed, so proving never depends on the state of past blocks still
/// being available, and generates one on demand for a block that was not captured, such as after a restart.
/// </summary>
/// <remarks>
/// The witness also holds the branch below each extension it holds. Reth-based provers keep an extension only with
/// that branch and blind its subtree otherwise, so they cannot tell a key below it is absent, while the minimal
/// witness leaves the branch out when every touched key leaves the extension.
/// </remarks>
public sealed class WitnessRecorder(IWitnessGeneratingBlockProcessingEnvFactory envFactory, IWitnessStore store, IWorldStateManager worldState)
    : IWitnessRecorder
{
    private const int BranchChildren = 16;

    public void Capture(BlockHeader parent, Block block)
    {
        using Witness witness = Generate(parent, block);
        store.Put(block.Header, witness);
    }

    public Witness Get(BlockHeader parent, Block block) => store.Find(block.Number, block.Hash!) ?? Generate(parent, block);

    public void ForgetThrough(ulong finalized) => store.PruneBelow(finalized + 1);

    private Witness Generate(BlockHeader parent, Block block)
    {
        Witness witness;
        using (IWitnessGeneratingBlockProcessingEnvScope scope = envFactory.CreateScope())
        {
            witness = scope.Env.CreateExistingBlockWitnessCollector().GetWitnessForExistingBlock(parent, block);
        }

        List<byte[]> missing;
        try
        {
            IReadOnlyTrieStore trieStore = worldState.CreateReadOnlyTrieStore();
            using (trieStore.BeginScope(parent))
            {
                List<(IScopedTrieStore, Hash256)> tries = [(trieStore.GetTrieStore(null), parent.StateRoot!)];
                foreach (byte[] key in witness.Keys)
                {
                    if (key.Length == Address.Size && worldState.GlobalStateReader.TryGetAccount(parent, new Address(key), out AccountStruct account)
                        && account.StorageRoot != Keccak.EmptyTreeHash.ValueHash256)
                    {
                        tries.Add((trieStore.GetTrieStore(new Address(key)), new Hash256(account.StorageRoot)));
                    }
                }

                missing = ExtensionChildren(witness.State, tries);
            }
        }
        catch
        {
            witness.Dispose();
            throw;
        }

        if (missing.Count == 0) return witness;
        ArrayPoolList<byte[]> state = new(witness.State.Count + missing.Count);
        state.AddRange(witness.State);
        state.AddRange(missing);
        state.AsSpan().Sort(Bytes.Comparer);
        witness.State.Dispose();
        return new Witness { Codes = witness.Codes, State = state, Keys = witness.Keys, Headers = witness.Headers };
    }

    /// <returns>The branches below the extensions in <paramref name="state"/> that it lacks, read from the tries.</returns>
    /// <param name="tries">Each trie the witness reaches, with its pre-state root.</param>
    internal static List<byte[]> ExtensionChildren(IReadOnlyList<byte[]> state, IEnumerable<(IScopedTrieStore Trie, Hash256 Root)> tries)
    {
        Dictionary<ValueHash256, byte[]> nodes = [with(state.Count)];
        foreach (byte[] node in state) nodes.TryAdd(ValueKeccak.Compute(node), node);

        List<byte[]> missing = [];
        Stack<(Hash256 Hash, TreePath Path)> pending = new();
        foreach ((IScopedTrieStore trie, Hash256 root) in tries)
        {
            pending.Push((root, TreePath.Empty));
            while (pending.TryPop(out (Hash256 Hash, TreePath Path) next))
            {
                if (!nodes.TryGetValue(next.Hash.ValueHash256, out byte[]? rlp)) continue;
                TrieNode node = new(NodeType.Unknown, rlp);
                node.ResolveNode(NullTrieNodeResolver.Instance, next.Path);
                if (node.IsBranch)
                {
                    for (int i = 0; i < BranchChildren; i++)
                    {
                        if (node.GetChildHash(i) is { } child) pending.Push((child, next.Path.Append(i)));
                    }
                }
                else if (node.IsExtension && node.GetChildHash(0) is { } child)
                {
                    TreePath childPath = next.Path.Append(node.Key);
                    if (nodes.ContainsKey(child.ValueHash256))
                    {
                        pending.Push((child, childPath));
                        continue;
                    }

                    TrieNode branch = trie.FindCachedOrUnknown(childPath, child);
                    branch.ResolveNode(trie, childPath);
                    byte[] branchRlp = branch.FullRlp.ToArray()!;
                    nodes.Add(child.ValueHash256, branchRlp);
                    missing.Add(branchRlp);
                }
            }
        }

        return missing;
    }
}
