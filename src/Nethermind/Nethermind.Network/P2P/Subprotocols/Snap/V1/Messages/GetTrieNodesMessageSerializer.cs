// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Collections;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Snap;

namespace Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages
{
    public class GetTrieNodesMessageSerializer : IOwningMessageSerializer<GetTrieNodesMessage>
    {
        public int Serialize(Span<byte> destination, GetTrieNodesMessage message)
        {
            RlpWriter writer = RlpWriter.ContentWriter(destination);

            RlpSequence sequence = writer.StartSequence(GetContentLength(message));

            writer.Encode(message.RequestId);
            writer.Encode(message.RootHash);

            if (message.Paths is null || message.Paths.Count == 0)
            {
                writer.EncodeNullObject();
            }
            else if (message.Paths is IRlpWrapper wrapper)
            {
                wrapper.Write(ref writer);
            }
            else
            {
                EncodePaths(ref writer, message.Paths);
            }

            writer.Encode(message.Bytes);

            writer.EndSequence(sequence);
            return writer.Length;
        }

        public int GetLength(GetTrieNodesMessage message) => Rlp.LengthOfSequence(GetContentLength(message));

        private static int GetContentLength(GetTrieNodesMessage message)
        {
            int pathsRlpLen;

            if (message.Paths is null || message.Paths.Count == 0)
            {
                pathsRlpLen = 1;
            }
            else if (message.Paths is IRlpWrapper rlpWrapper)
            {
                pathsRlpLen = rlpWrapper.RlpLength;
            }
            else
            {
                pathsRlpLen = GetPathsRlpLength(message.Paths);
            }

            return Rlp.LengthOf(message.RequestId)
                + Rlp.LengthOf(message.RootHash)
                + pathsRlpLen
                + Rlp.LengthOf(message.Bytes);
        }

        private static int GetPathsRlpLength(IOwnedReadOnlyList<PathGroup> paths)
        {
            int contentLength = 0;
            ReadOnlySpan<PathGroup> pathsSpan = paths.AsSpan();
            for (int i = 0; i < pathsSpan.Length; i++)
            {
                byte[][] group = pathsSpan[i].Group;
                int groupContentLength = 0;
                for (int j = 0; j < group.Length; j++)
                {
                    groupContentLength += Rlp.LengthOf(group[j]);
                }
                contentLength += Rlp.LengthOfSequence(groupContentLength);
            }
            return Rlp.LengthOfSequence(contentLength);
        }

        private static void EncodePaths(ref RlpWriter writer, IOwnedReadOnlyList<PathGroup> paths)
        {
            int contentLength = 0;
            ReadOnlySpan<PathGroup> pathsSpan = paths.AsSpan();
            for (int i = 0; i < pathsSpan.Length; i++)
            {
                byte[][] group = pathsSpan[i].Group;
                int groupContentLength = 0;
                for (int j = 0; j < group.Length; j++)
                {
                    groupContentLength += Rlp.LengthOf(group[j]);
                }
                contentLength += Rlp.LengthOfSequence(groupContentLength);
            }

            RlpSequence sequence = writer.StartSequence(contentLength);
            for (int i = 0; i < pathsSpan.Length; i++)
            {
                byte[][] group = pathsSpan[i].Group;
                int groupContentLength = 0;
                for (int j = 0; j < group.Length; j++)
                {
                    groupContentLength += Rlp.LengthOf(group[j]);
                }
                RlpSequence groupSequence = writer.StartSequence(groupContentLength);
                for (int j = 0; j < group.Length; j++)
                {
                    writer.Encode(group[j]);
                }

                writer.EndSequence(groupSequence);
            }

            writer.EndSequence(sequence);
        }

        /// <remarks>Copies <paramref name="data"/>, which the message would otherwise keep referencing.</remarks>
        public GetTrieNodesMessage Deserialize(ReadOnlySpan<byte> data) => Deserialize(OwnedMemory.Copy(data, out Memory<byte> memory), memory);

        public GetTrieNodesMessage Deserialize(IMemoryOwner<byte> owner, Memory<byte> data)
        {
            IMemoryOwner<byte>? memoryOwner = owner;
            GetTrieNodesMessage message = new();
            IRlpItemList? rawPaths = null;

            try
            {
                RlpReader outer = new(data.Span);
                RlpReader ctx = outer.EnterSequence(out int itemLength);
                message.RequestId = ctx.DecodeLong();
                message.RootHash = ctx.DecodeKeccak();

                RlpReader paths = ctx;
                rawPaths = RlpItemList.DecodeList(ref ctx, owner, data);
                memoryOwner = null;
                ValidatePathGroups(paths, rawPaths.Count);
                message.Paths = new RlpPathGroupList(rawPaths);
                rawPaths = null;

                message.Bytes = ctx.DecodeLong();
                outer.ExitSequence(ctx, itemLength);
                outer.CheckEnd();

                return message;
            }
            catch
            {
                rawPaths?.Dispose();
                message.Dispose();
                memoryOwner?.Dispose();
                throw;
            }
        }

        private static void ValidatePathGroups(RlpReader paths, int count)
        {
            if (count > SnapMessageLimits.GetTrieNodesPathGroupsRlpLimit.Limit)
            {
                ThrowPathGroupsLimitExceeded(count);
            }

            RlpReader groups = paths.EnterSequence(out _);
            while (groups.HasNext)
            {
                RlpReader group = groups.EnterSequence(out int groupLength);
                // Only the shape is checked: snap/1 answers a path no node can sit at, too long for any trie included,
                // with an empty node, which the server does. RlpPathGroupList does not copy one too long for any trie.
                int pathCount = 0;
                while (group.HasNext)
                {
                    if (++pathCount > SnapMessageLimits.GetTrieNodesPathsPerGroupRlpLimit.Limit)
                    {
                        ThrowPathsPerGroupLimitExceeded(pathCount);
                    }

                    group.ReadBytes();
                }

                groups.ExitSequence(in group, groupLength);
            }
        }

        [DoesNotReturn, StackTraceHidden]
        private static void ThrowPathGroupsLimitExceeded(int count)
            => throw new RlpLimitException($"Too many trie path groups in {nameof(GetTrieNodesMessage)}: {count}, max {SnapMessageLimits.GetTrieNodesPathGroupsRlpLimit.Limit}.");

        [DoesNotReturn, StackTraceHidden]
        private static void ThrowPathsPerGroupLimitExceeded(int count)
            => throw new RlpLimitException($"Too many trie paths in a single {nameof(GetTrieNodesMessage)} group: {count}, max {SnapMessageLimits.GetTrieNodesPathsPerGroupRlpLimit.Limit}.");
    }
}
