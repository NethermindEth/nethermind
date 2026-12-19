// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using Nethermind.Core.Cpu;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Core;

/// <summary>
/// A holder for BlockBody[] that must be explicitly disposed or there will be memory leak. May uses netty's buffer directly.
/// BlockBody may contain `Memory<byte>` that is explicitly managed. Reusing `BlockBody` from this object after Dispose
/// is likely to cause corrupted `BlockBody`.
/// </summary>
/// <remarks>
/// Bodies from the network stay encoded in pooled memory and are decoded on the first read of <see cref="Bodies"/>,
/// so a consumer that stores bodies without executing them can use <see cref="GetEncoded"/> and skip the decode.
/// </remarks>
public class OwnedBlockBodies : IDisposable, IReadOnlyList<BlockBody?>
{
    private BlockBody?[]? _bodies;
    private readonly int _count;

    private IMemoryOwner<byte>? _memoryOwner;
    private readonly Range[]? _encodedBodies;
    private readonly BlockBodyDecoder? _decoder;
    private byte[]?[]? _encodedOnRead;
    private bool _ownsPooledTransactions;

    /// <param name="bodies">Bodies whose lifetimes are managed by this owner.</param>
    /// <param name="ownsPooledTransactions">Whether disposal returns the exclusively owned transactions to the pool.</param>
    public OwnedBlockBodies(BlockBody?[] bodies, bool ownsPooledTransactions = false)
    {
        _bodies = bodies;
        _count = bodies.Length;
        _ownsPooledTransactions = ownsPooledTransactions;
    }

    /// <param name="memoryOwner">Memory that holds the encoded bodies, released on disposal or disowning.</param>
    /// <param name="encodedBodies">Where each encoded body, with its sequence prefix, is in <paramref name="memoryOwner"/>.</param>
    /// <param name="decoder">Decodes the bodies when <see cref="Bodies"/> is read.</param>
    public OwnedBlockBodies(IMemoryOwner<byte> memoryOwner, Range[] encodedBodies, BlockBodyDecoder decoder)
    {
        _memoryOwner = memoryOwner;
        _encodedBodies = encodedBodies;
        _count = encodedBodies.Length;
        _decoder = decoder;
    }

    /// <summary>Takes the bodies of encoded blocks without decoding them.</summary>
    /// <param name="blocks">Encoded blocks, each a sequence of the header and then the body items.</param>
    /// <exception cref="RlpReaderException">A block is not a sequence that starts with an item.</exception>
    public static OwnedBlockBodies FromEncodedBlocks(IReadOnlyList<ReadOnlyMemory<byte>> blocks)
    {
        // Holds where each body content is in its block until the copy loop replaces it with the place of the copy.
        Range[] encodedBodies = new Range[blocks.Count];
        int length = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            encodedBodies[i] = GetBodyContent(blocks[i].Span);
            length += Rlp.LengthOfSequence(encodedBodies[i].GetOffsetAndLength(blocks[i].Length).Length);
        }

        IMemoryOwner<byte> memory = MemoryPool<byte>.Shared.Rent(length);
        RlpWriter writer = RlpWriter.ContentWriter(memory.Memory.Span[..length]);
        for (int i = 0; i < blocks.Count; i++)
        {
            int start = writer.Length;
            ReadOnlySpan<byte> content = blocks[i].Span[encodedBodies[i]];
            RlpSequence sequence = writer.StartSequence(content.Length);
            writer.WriteEncoded(content);
            writer.EndSequence(sequence);
            encodedBodies[i] = new Range(start, writer.Length);
        }

        return new OwnedBlockBodies(memory, encodedBodies, BlockBodyDecoder.Instance);

        static Range GetBodyContent(ReadOnlySpan<byte> block)
        {
            RlpReader items = new RlpReader(block).EnterSequence(out _);
            items.SkipItem();
            int start = block.Length - items.Remaining;
            return new Range(start, start + items.ReadRaw(items.Remaining).Length);
        }
    }

    /// <summary>The bodies, decoded on the first read when they are held encoded.</summary>
    /// <remarks>
    /// A <see langword="null"/> body is one the peer did not have. The decoded bodies do not refer to the encoded
    /// memory, so the first read releases it.
    /// </remarks>
    /// <exception cref="RlpReaderException">An encoded body is not a valid body.</exception>
    /// <exception cref="ObjectDisposedException">The encoded bodies were released before the first read.</exception>
    public BlockBody?[] Bodies => _bodies ??= DecodeBodies();

    /// <summary>The encoded body at <paramref name="index"/> with its sequence prefix, encoded on the first call if it is held decoded.</summary>
    /// <remarks>
    /// An empty sequence is a body the peer did not have. The memory is valid until this owner is disposed or disowned,
    /// or until the first read of <see cref="Bodies"/>, the indexer or the enumerator releases the encoded bodies.
    /// </remarks>
    public Memory<byte> GetEncoded(int index)
    {
        if (_encodedBodies is not null && _memoryOwner is not null)
        {
            return _memoryOwner.Memory[_encodedBodies[index]];
        }

        _encodedOnRead ??= new byte[]?[_count];
        return _encodedOnRead[index] ??= Bodies[index] is { } body
            ? (_decoder ?? BlockBodyDecoder.Instance).Encode(body)
            : [Rlp.EmptyListByte];
    }

    /// <summary>
    /// The body at <paramref name="index"/> decoded by <see cref="BlockBodyDecoder.DecodeWithEncodedTransactions"/>,
    /// which keeps its transactions encoded. The transactions are valid until this owner is disposed or disowned, or
    /// until the first read of <see cref="Bodies"/>, the indexer or the enumerator releases the encoded bodies.
    /// </summary>
    /// <exception cref="RlpReaderException">The encoded body is not a valid body.</exception>
    public BlockBody? DecodeWithEncodedTransactions(int index) =>
        (_decoder ?? BlockBodyDecoder.Instance).DecodeWithEncodedTransactions(GetEncoded(index));

    /// <summary>Decodes each body alone, for a caller that judges each body on its own after a read of <see cref="Bodies"/> failed.</summary>
    /// <param name="wideVBodies">
    /// Which bodies hold a canonical legacy transaction whose <c>v</c> is too wide to decode, held with their
    /// transactions encoded so that their roots are those of the headers; <c>null</c> when no body is such.
    /// </param>
    /// <returns>
    /// The bodies, or <c>null</c> when a body fails for another reason. The caller owns their pooled transactions; those
    /// of a body with a wide <c>v</c> refer to the encoded memory, which is valid until this owner is disposed.
    /// </returns>
    public BlockBody?[]? DecodeEachAlone(out bool[]? wideVBodies)
    {
        BlockBody?[] bodies = new BlockBody?[_count];
        bool[]? wide = null;
        wideVBodies = null;
        bool decoded = false;
        try
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                try
                {
                    bodies[i] = DecodeAlone(i);
                }
                // Only a body that the decoder rejects for its bytes is judged by its transactions.
                catch (RlpReaderException)
                {
                    BlockBody? body = bodies[i] = DecodeWithEncodedTransactions(i);
                    if (body is null || !BlockBodyDecoder.HasCanonicalLegacyTransactionWithVTooWide(body)) return null;

                    (wide ??= new bool[bodies.Length])[i] = true;
                }
            }

            decoded = true;
            wideVBodies = wide;
            return bodies;
        }
        // Any other failure is in the bytes, as for a read of Bodies; it classifies no body.
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (!decoded) ReturnPooledTransactions(bodies);
        }
    }

    /// <summary>Whether the decoder rejects a body for its bytes: <c>true</c> only for an <see cref="RlpReaderException"/> that is not an <see cref="RlpLimitException"/> (a configurable limit does not make a body invalid) or is an <see cref="RlpFixedWidthException"/> (a field wider than its type is invalid on every network).</summary>
    public bool IsUndecodableByItsBytes(int index)
    {
        try
        {
            BlockBodyDecoder.ReturnTransactions(DecodeAlone(index));
            return false;
        }
        catch (RlpFixedWidthException)
        {
            return true;
        }
        catch (RlpLimitException)
        {
            return false;
        }
        catch (RlpReaderException)
        {
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private BlockBody? DecodeAlone(int index)
    {
        RlpReader reader = new(GetEncoded(index).Span);
        BlockBody? body = (_decoder ?? BlockBodyDecoder.Instance).Decode(ref reader);
        try
        {
            reader.CheckEnd();
            return body;
        }
        catch
        {
            BlockBodyDecoder.ReturnTransactions(body);
            throw;
        }
    }

    private BlockBody?[] DecodeBodies()
    {
        IMemoryOwner<byte> memory = _memoryOwner ?? throw new ObjectDisposedException(nameof(OwnedBlockBodies));

        BlockBody?[] bodies = new BlockBody?[_count];
        _ownsPooledTransactions = true;
        try
        {
            if (bodies.Length >= 4 && !RuntimeInformation.IsSingleProcessor)
            {
                Memory<byte> encodedMemory = memory.Memory;
                Range[] ranges = _encodedBodies!;
                BlockBodyDecoder decoder = _decoder!;
                ParallelUnbalancedWork.For(0, bodies.Length, RuntimeInformation.ParallelOptionsLogicalCores, i =>
                {
                    RlpReader reader = new(encodedMemory.Span[ranges[i]]);
                    bodies[i] = decoder.Decode(ref reader);
                    reader.CheckEnd();
                });
            }
            else
            {
                for (int i = 0; i < bodies.Length; i++)
                {
                    RlpReader reader = new(memory.Memory.Span[_encodedBodies![i]]);
                    bodies[i] = _decoder!.Decode(ref reader);
                    reader.CheckEnd();
                }
            }
        }
        catch
        {
            ReturnPooledTransactions(bodies);
            throw;
        }

        memory.Dispose();
        _memoryOwner = null;
        return bodies;
    }

    /// <summary>Gives the decoded bodies and their transactions to the caller, so that disposal does not return them to the pool.</summary>
    /// <remarks>Bodies not decoded yet by a read of <see cref="Bodies"/> are released.</remarks>
    public void Disown()
    {
        _ownsPooledTransactions = false;
        _memoryOwner?.Dispose();
        _memoryOwner = null;
    }

    public void Dispose()
    {
        if (_ownsPooledTransactions)
        {
            _ownsPooledTransactions = false;
            if (_bodies is not null) ReturnPooledTransactions(_bodies);
        }

        _memoryOwner?.Dispose();
        _memoryOwner = null;
    }

    private static void ReturnPooledTransactions(BlockBody?[] bodies)
    {
        foreach (BlockBody? blockBody in bodies) BlockBodyDecoder.ReturnTransactions(blockBody);
    }

    public IEnumerator<BlockBody?> GetEnumerator()
    {
        foreach (BlockBody? blockBody in Bodies)
        {
            yield return blockBody;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => Bodies.GetEnumerator();

    public int Count => _count;

    public BlockBody? this[int index] => Bodies[index];
}
