// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Network;
using Nethermind.Network.P2P.Messages;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// <c>arkiv/1</c>: the state of one recent block, fetched by a node that joins the network. Snap carries the account trie,
/// which on Arkiv is neither the header's state root nor the state; this carries the rows the header's state root commits
/// to, as one file in chunks. Each message is an RLP list starting with a request id.
/// </summary>
public static class ArkivSyncProtocol
{
    public const string Code = "arkiv";
    public const byte Version = 1;

    public const int GetStateOffer = 0x00;
    public const int StateOffer = 0x01;
    public const int GetStateChunk = 0x02;
    public const int StateChunk = 0x03;

    /// <summary>
    /// The most bytes a chunk carries. Nethermind stops writing to a peer whose outbound buffer passes 3 MB and drops what
    /// it would send meanwhile, so a chunk, times the chunks a node keeps in flight, stays under that.
    /// </summary>
    public const int MaxChunk = 1024 * 1024;
}

public abstract class ArkivSyncMessage : P2PMessage
{
    public override string Protocol => ArkivSyncProtocol.Code;
    public long RequestId { get; set; } = Random.Shared.NextInt64();
}

/// <summary>Asks for the state of block <see cref="MinNumber"/> or a later one.</summary>
public sealed class GetStateOfferMessage : ArkivSyncMessage
{
    public override int PacketType => ArkivSyncProtocol.GetStateOffer;
    public ulong MinNumber { get; set; }
}

/// <summary>
/// The state the peer serves: its block and the size of its file. <see cref="Number"/> 0 means none late enough yet: ask
/// again shortly.
/// </summary>
public sealed class StateOfferMessage : ArkivSyncMessage
{
    public override int PacketType => ArkivSyncProtocol.StateOffer;
    public ulong Number { get; set; }
    public Hash256 Hash { get; set; } = Keccak.Zero;
    public long Bytes { get; set; }
}

/// <summary>Asks for <see cref="Length"/> bytes at <see cref="Offset"/> of the state file of block <see cref="Hash"/>.</summary>
public sealed class GetStateChunkMessage : ArkivSyncMessage
{
    public override int PacketType => ArkivSyncProtocol.GetStateChunk;
    public Hash256 Hash { get; set; } = Keccak.Zero;
    public long Offset { get; set; }
    public int Length { get; set; }
}

/// <summary>The bytes asked for; empty when the peer does not have them, or is too busy to read them now.</summary>
public sealed class StateChunkMessage : ArkivSyncMessage
{
    public override int PacketType => ArkivSyncProtocol.StateChunk;
    public byte[] Data { get; set; } = [];
}

public abstract class ArkivSyncSerializer<T> : IMessageSerializer<T> where T : ArkivSyncMessage
{
    public int GetLength(T message)
    {
        RlpWriter writer = RlpWriter.LengthWriter();
        writer.WriteSequence((this, message), WriteMessage);
        return writer.Length;
    }

    public int Serialize(Span<byte> destination, T message)
    {
        RlpWriter writer = RlpWriter.ContentWriter(destination);
        writer.WriteSequence((this, message), WriteMessage);
        return writer.Length;
    }

    public T Deserialize(ReadOnlySpan<byte> data)
    {
        RlpReader reader = new(data);
        T message = reader.ReadSequence(this, static (scoped ref RlpReader r, ArkivSyncSerializer<T> serializer) =>
        {
            long requestId = r.ReadInteger<long>();
            T read = serializer.Read(ref r);
            read.RequestId = requestId;
            return read;
        });
        if (reader.HasNext) throw new RlpReaderException($"{typeof(T).Name}: trailing bytes");
        return message;
    }

    private static void WriteMessage(ref RlpWriter writer, (ArkivSyncSerializer<T> Serializer, T Message) context)
    {
        writer.Write(context.Message.RequestId);
        context.Serializer.WriteBody(ref writer, context.Message);
    }

    /// <summary>Reads the fields after the request id.</summary>
    protected abstract T Read(scoped ref RlpReader reader);

    /// <summary>Writes the fields after the request id.</summary>
    protected abstract void WriteBody(ref RlpWriter writer, T message);
}

public sealed class GetStateOfferMessageSerializer : ArkivSyncSerializer<GetStateOfferMessage>
{
    protected override GetStateOfferMessage Read(scoped ref RlpReader reader) => new() { MinNumber = reader.ReadInteger<ulong>() };
    protected override void WriteBody(ref RlpWriter writer, GetStateOfferMessage message) => writer.Write(message.MinNumber);
}

public sealed class StateOfferMessageSerializer : ArkivSyncSerializer<StateOfferMessage>
{
    protected override StateOfferMessage Read(scoped ref RlpReader reader) => new()
    {
        Number = reader.ReadInteger<ulong>(),
        Hash = new Hash256(reader.ReadBytes(Hash256.Size)),
        Bytes = reader.ReadInteger<long>(),
    };

    protected override void WriteBody(ref RlpWriter writer, StateOfferMessage message)
    {
        writer.Write(message.Number);
        writer.Write(message.Hash.Bytes);
        writer.Write(message.Bytes);
    }
}

public sealed class GetStateChunkMessageSerializer : ArkivSyncSerializer<GetStateChunkMessage>
{
    protected override GetStateChunkMessage Read(scoped ref RlpReader reader) => new()
    {
        Hash = new Hash256(reader.ReadBytes(Hash256.Size)),
        Offset = reader.ReadInteger<long>(),
        Length = reader.ReadInteger<int>(),
    };

    protected override void WriteBody(ref RlpWriter writer, GetStateChunkMessage message)
    {
        writer.Write(message.Hash.Bytes);
        writer.Write(message.Offset);
        writer.Write(message.Length);
    }
}

public sealed class StateChunkMessageSerializer : ArkivSyncSerializer<StateChunkMessage>
{
    protected override StateChunkMessage Read(scoped ref RlpReader reader)
    {
        ReadOnlySpan<byte> data = reader.ReadBytes();
        if (data.Length > ArkivSyncProtocol.MaxChunk) throw new RlpLimitException($"a state chunk of {data.Length} bytes is over {ArkivSyncProtocol.MaxChunk}");
        return new StateChunkMessage { Data = data.ToArray() };
    }

    protected override void WriteBody(ref RlpWriter writer, StateChunkMessage message) => writer.Write(message.Data);
}
