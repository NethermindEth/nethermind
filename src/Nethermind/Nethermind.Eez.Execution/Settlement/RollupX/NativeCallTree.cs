// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using SignedInt256 = Nethermind.Int256.Int256;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

internal sealed class NativeCallTree
{
    public List<Node> Calls { get; } = [];
    public List<int> Roots { get; } = [];

    public static NativeCallTree Read(StreamMessage[] messages, ref int index, ulong origin, ulong rollupId)
    {
        NativeCallTree tree = new();
        Stack<int> open = new();
        Stack<(int Depth, int First)> snapshots = new();
        while (index < messages.Length)
        {
            switch (messages[index++])
            {
                case StreamMessage.Call call:
                    tree.Push(open, origin, rollupId, call);
                    break;
                case StreamMessage.StaticCall call:
                    tree.Push(open, origin, rollupId, call);
                    break;
                case StreamMessage.Return result:
                    if (!open.TryPop(out int returned)) throw Invalid("return without an open call");
                    tree.Calls[returned].Result = result;
                    tree.Calls[returned].SubtreeEnd = tree.Calls.Count;
                    break;
                case StreamMessage.Snapshot:
                    snapshots.Push((open.Count, tree.Calls.Count));
                    break;
                case StreamMessage.Revert:
                    if (!snapshots.TryPop(out (int Depth, int First) snapshot) || snapshot.Depth != open.Count
                        || snapshot.First == tree.Calls.Count)
                    {
                        throw Invalid("invalid snapshot region");
                    }
                    tree.Calls[snapshot.First].RevertEnds.Add(tree.Calls.Count);
                    break;
                case StreamMessage.Finish:
                    if (open.Count != 0 || snapshots.Count != 0 || tree.Calls.Count == 0) throw Invalid("empty or unfinished transaction");
                    tree.Validate();
                    return tree;
                default:
                    throw Invalid("unexpected transaction boundary");
            }
        }

        throw Invalid("unfinished transaction");
    }

    private void Push(Stack<int> open, ulong origin, ulong rollupId, StreamMessage message)
    {
        if (open.Count >= NativeStream.MaxCallDepth - 1) throw Invalid("call depth exceeds the native stream limit");
        int parent = open.TryPeek(out int enclosing) ? enclosing : -1;
        ulong source = parent < 0 ? origin : Calls[parent].Target;
        (ulong target, ulong gas, CrossChainCall encoded) = message switch
        {
            StreamMessage.Call call => (call.ToChain, call.Gas,
                new CrossChainCall(0, false, call.Gas, call.From, source, call.To, call.Value, call.Data.ToArray())),
            StreamMessage.StaticCall call => (call.ToChain, call.Gas,
                new CrossChainCall(0, true, call.Gas, call.From, source, call.To, 0, call.Data.ToArray())),
            _ => throw Invalid("expected a call"),
        };
        if (gas != 0 || source == target || source != 0 && source != rollupId || target != 0 && target != rollupId)
        {
            throw Invalid("call gas or two-chain routing is invalid");
        }

        int index = Calls.Count;
        Calls.Add(new Node(index, parent, target, encoded));
        if (parent < 0) Roots.Add(index);
        else Calls[parent].Children.Add(index);
        open.Push(index);
    }

    private void Validate()
    {
        Stack<int> regions = new();
        foreach (Node call in Calls)
        {
            if (call.Encoded.IsStatic)
                foreach (int child in call.Children)
                    if (!Calls[child].Encoded.IsStatic) throw Invalid("a static call has a mutable descendant");

            while (regions.TryPeek(out int end) && end <= call.Index) regions.Pop();
            call.RevertEnds.Sort(static (left, right) => right.CompareTo(left));
            foreach (int revertEnd in call.RevertEnds)
            {
                if (regions.TryPeek(out int outer) && revertEnd > outer) throw Invalid("crossing revert regions");
                int cursor = call.Index;
                while (cursor < revertEnd)
                {
                    Node sibling = Calls[cursor];
                    if (sibling.Parent != call.Parent) throw Invalid("revert region crosses sibling levels");
                    cursor = sibling.SubtreeEnd;
                }
                if (cursor != revertEnd) throw Invalid("revert region ends inside a call");
                regions.Push(revertEnd);
            }
        }
    }

    internal static EezSettlementException Invalid(string reason) =>
        new(EezSettlementFailure.InvalidDaPayload, $"Invalid native call tree: {reason}.");

    internal sealed class Node(int index, int parent, ulong target, CrossChainCall encoded)
    {
        public int Index { get; } = index;
        public int Parent { get; } = parent;
        public ulong Target { get; } = target;
        public CrossChainCall Encoded { get; } = encoded;
        public List<int> Children { get; } = [];
        public StreamMessage.Return Result { get; set; } = null!;
        public int SubtreeEnd { get; set; }
        public List<int> RevertEnds { get; } = [];
        public int RevertEnd => RevertEnds.Count == 0 ? 0 : RevertEnds[0];
        public ValueHash256 Hash { get; } = CrossChainCallHash.Compute(encoded.IsStatic, encoded.SourceAddress,
            encoded.SourceRollupId, encoded.TargetAddress, target, encoded.Value, 0, encoded.Data);
    }
}

internal static class NativeValue
{
    private static readonly UInt256 MaxSigned = (UInt256.One << 255) - 1;
    private static readonly UInt256 NegativeLimit = UInt256.One << 191;

    public static UInt256 Funding(ReadOnlySpan<L2ExecutionEntry> entries)
    {
        UInt256 value = 0;
        foreach (L2ExecutionEntry entry in entries)
        {
            foreach (CrossChainCall call in entry.IncomingCalls) value = Add(value, call.Value);
            foreach (ExpectedCall row in entry.ExpectedOutgoingCalls)
                foreach (CrossChainCall call in row.Calls) value = Add(value, call.Value);
        }
        return value;
    }

    public static SignedInt256 Delta(NativeCallTree tree, NativeCallTree.Node? root = null)
    {
        UInt256 inflow = 0;
        UInt256 outflow = 0;
        Stack<(UInt256 Inflow, UInt256 Outflow, int End)> snapshots = new();
        int end = root?.SubtreeEnd ?? tree.Calls.Count;
        for (int index = root?.Index ?? 0; index < end; index++)
        {
            NativeCallTree.Node call = tree.Calls[index];
            foreach (int endAt in call.RevertEnds) snapshots.Push((inflow, outflow, endAt));
            if (!call.Result.Success && call.Children.Count != 0) snapshots.Push((inflow, outflow, call.SubtreeEnd));
            if (!call.Encoded.IsStatic)
            {
                bool incoming = call.Encoded.SourceRollupId == 0;
                UInt256 next = Add(incoming ? inflow : outflow, call.Encoded.Value);
                if (call.Result.Success)
                {
                    if (incoming) inflow = next;
                    else outflow = next;
                }
            }
            while (snapshots.TryPeek(out (UInt256 Inflow, UInt256 Outflow, int End) saved) && index + 1 == saved.End)
            {
                snapshots.Pop();
                (inflow, outflow) = (saved.Inflow, saved.Outflow);
            }
        }
        if (inflow > MaxSigned || outflow > MaxSigned) throw Invalid("value projection exceeds int256");
        if (inflow >= outflow)
        {
            UInt256.Subtract(inflow, outflow, out UInt256 credit);
            return EtherDelta.Credit(credit);
        }
        UInt256.Subtract(outflow, inflow, out UInt256 debit);
        if (debit > NegativeLimit) throw Invalid("value projection exceeds int192");
        SignedInt256.Subtract(SignedInt256.Zero, new SignedInt256(debit), out SignedInt256 delta);
        return delta;
    }

    private static UInt256 Add(in UInt256 left, in UInt256 right) =>
        UInt256.AddOverflow(left, right, out UInt256 sum) ? throw Invalid("value projection exceeds uint256") : sum;

    private static EezSettlementException Invalid(string reason) => NativeCallTree.Invalid(reason);
}
