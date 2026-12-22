// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.Messages
{
    public class HelloMessageSerializer : IMessageSerializer<HelloMessage>
    {
        private static readonly RlpLimit ClientIdRlpLimit = RlpLimit.For<HelloMessage>(1_024, nameof(HelloMessage.ClientId));

        public int GetLength(HelloMessage msg) => Rlp.LengthOfSequence(GetLengths(msg).ContentLength);

        public int Serialize(Span<byte> destination, HelloMessage msg)
        {
            (int totalLength, int innerLength) = GetLengths(msg);
            RlpWriter writer = RlpWriter.ContentWriter(destination);
            RlpSequence sequence = writer.StartSequence(totalLength);
            writer.Encode(msg.P2PVersion);
            writer.Encode(msg.ClientId);
            RlpSequence capabilities = writer.StartSequence(innerLength);
            foreach (Capability? capability in msg.Capabilities.AsSpan())
            {
                string protocolCode = capability.ProtocolCode.ToLowerInvariant();
                int capabilityLength = Rlp.LengthOf(protocolCode);
                capabilityLength += Rlp.LengthOf(capability.Version);
                RlpSequence capabilitySequence = writer.StartSequence(capabilityLength);
                writer.Encode(protocolCode);
                writer.Encode(capability.Version);
                writer.EndSequence(capabilitySequence);
            }

            writer.EndSequence(capabilities);
            writer.Encode(msg.ListenPort);
            writer.Encode(msg.NodeId.Bytes);
            writer.EndSequence(sequence);
            return writer.Length;
        }

        private static (int ContentLength, int CapabilitiesLength) GetLengths(HelloMessage msg)
        {
            int contentLength = 0;
            contentLength += Rlp.LengthOf(msg.P2PVersion);
            contentLength += Rlp.LengthOf(msg.ClientId);
            int innerContentLength = 0;
            foreach (Capability? capability in msg.Capabilities.AsSpan())
            {
                int capabilityLength = Rlp.LengthOf(capability.ProtocolCode.ToLowerInvariant());
                capabilityLength += Rlp.LengthOf(capability.Version);
                innerContentLength += Rlp.LengthOfSequence(capabilityLength);
            }
            contentLength += Rlp.LengthOfSequence(innerContentLength);
            contentLength += Rlp.LengthOf(msg.ListenPort);
            contentLength += Rlp.LengthOf(msg.NodeId.Bytes);
            return (contentLength, innerContentLength);
        }

        public HelloMessage Deserialize(ReadOnlySpan<byte> msgBytes)
        {
            RlpReader reader = new(msgBytes);
            RlpReader ctx = reader.EnterSequence(out int itemLength);

            byte p2PVersion = ctx.DecodeByte();
            string clientId = ctx.DecodeString(ClientIdRlpLimit);

            ArrayPoolList<Capability> capabilities = ctx.DecodeNonNullArrayPoolList(static (ref RlpReader c) =>
            {
                RlpReader fields = c.EnterSequence(out int capabilityLength);

                ReadOnlySpan<byte> protocolSpan = fields.DecodeByteArraySpan(RlpLimit.L8);
                if (!Contract.P2P.ProtocolParser.TryGetProtocolCode(protocolSpan, out string? protocolCode))
                {
                    protocolCode = Encoding.UTF8.GetString(protocolSpan);
                }
                int version = fields.DecodeByte();

                c.ExitSequence(fields, capabilityLength);
                return new Capability(protocolCode, version);
            }, limit: RlpLimit.L64);

            try
            {
                int listenPort = ctx.ReadInteger<ushort>();

                ReadOnlySpan<byte> publicKeyBytes = ctx.DecodeByteArraySpan(RlpLimit.L64);
                if (publicKeyBytes.Length != PublicKey.LengthInBytes &&
                    publicKeyBytes.Length != PublicKey.PrefixedLengthInBytes)
                {
                    throw new NetworkingException(
                        $"Client {clientId} sent an invalid public key format " +
                        $"(length was {publicKeyBytes.Length})",
                        NetworkExceptionType.HandshakeOrInit);
                }

                PublicKey nodeId = new(publicKeyBytes);

                // EIP-8: later versions can append items.
                reader.ExitSequenceIgnoringRest(ctx, itemLength);
                return new HelloMessage
                {
                    P2PVersion = p2PVersion,
                    ClientId = clientId,
                    Capabilities = capabilities,
                    ListenPort = listenPort,
                    NodeId = nodeId
                };
            }
            catch
            {
                capabilities.Dispose();
                throw;
            }
        }
    }
}
