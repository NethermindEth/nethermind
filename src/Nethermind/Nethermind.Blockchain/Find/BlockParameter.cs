// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Find
{
    using Nethermind.JsonRpc.Data;

    public sealed class BlockParameterParseException(string message) : FormatException(message), IExceptionWithSafePublicMessage;

    [JsonConverter(typeof(BlockParameterConverter))]
    public class BlockParameter : IEquatable<BlockParameter>
    {
        public const string BlockHashAndBlockNumberError = "cannot specify both BlockHash and BlockNumber, choose one or the other";

        public static BlockParameter Earliest = new(BlockParameterType.Earliest);

        public static BlockParameter Pending = new(BlockParameterType.Pending);

        public static BlockParameter Latest = new(BlockParameterType.Latest);

        public static BlockParameter Finalized = new(BlockParameterType.Finalized);

        public static BlockParameter Safe = new(BlockParameterType.Safe);

        public BlockParameterType Type { get; }
        public ulong? BlockNumber { get; }

        public Hash256? BlockHash { get; }

        public bool RequireCanonical { get; }

        public BlockParameter(BlockParameterType type) => Type = type;

        public BlockParameter(ulong number)
        {
            RequireCanonical = true;
            Type = BlockParameterType.BlockNumber;
            BlockNumber = number;
        }

        public BlockParameter(Hash256 blockHash, bool requireCanonical = false)
        {
            ArgumentNullException.ThrowIfNull(blockHash);

            Type = BlockParameterType.BlockHash;
            BlockHash = blockHash;
            RequireCanonical = requireCanonical;
        }

        public override string ToString() => Type switch
        {
            BlockParameterType.BlockNumber => BlockNumber?.ToString() ?? "unknown",
            BlockParameterType.BlockHash => BlockHash?.ToString() ?? "unknown",
            _ => Type.ToString().ToLowerInvariant()
        };

        public bool Equals(BlockParameter? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            return Type == other.Type && BlockNumber == other.BlockNumber && BlockHash == other.BlockHash && other.RequireCanonical == RequireCanonical;
        }

        public override bool Equals(object? obj)
        {
            if (obj is null) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((BlockParameter)obj);
        }

        public override int GetHashCode() => HashCode.Combine(Type, BlockNumber, BlockHash, RequireCanonical);

        public static bool operator ==(BlockParameter? left, BlockParameter? right) => Equals(left, right);

        public static bool operator !=(BlockParameter? left, BlockParameter? right) => !Equals(left, right);
    }
}

namespace Nethermind.JsonRpc.Data
{
    using Nethermind.Blockchain.Find;
    using Nethermind.Core.Extensions;

    public class BlockParameterConverter : JsonConverter<BlockParameter>
    {
        private readonly bool? _strictQuantity;

        /// <summary>
        /// Used by the <see cref="System.Text.Json.Serialization.JsonConverterAttribute"/> on
        /// <see cref="BlockParameter"/>, which System.Text.Json instantiates itself and cannot pass arguments to.
        /// Strictness is then read from <see cref="EthereumJsonSerializer.StrictHexFormat"/> at parse time.
        /// </summary>
        public BlockParameterConverter()
        {
        }

        /// <summary>
        /// Pins strictness for this converter instead of consulting the process-global
        /// <see cref="EthereumJsonSerializer.StrictHexFormat"/>.
        /// </summary>
        /// <remarks>
        /// The global is written once at startup from <c>IJsonRpcConfig.StrictHexFormat</c>, which is correct for a
        /// running node but makes parsing depend on process-wide state: anything else that writes it changes how an
        /// unrelated, concurrent parse behaves. Registering an instance in
        /// <see cref="JsonSerializerOptions.Converters"/> - which takes precedence over the type attribute - gives a
        /// caller a strictness no other thread can change.
        /// </remarks>
        public BlockParameterConverter(bool strictQuantity) => _strictQuantity = strictQuantity;

        private bool StrictQuantity => _strictQuantity ?? EthereumJsonSerializer.StrictHexFormat;

        public override bool HandleNull => true;

        public override void Write(Utf8JsonWriter writer, BlockParameter value, JsonSerializerOptions options)
        {
            if (value.Type == BlockParameterType.BlockNumber)
            {
                TypeInfoJsonSerializer.Serialize(writer, value.BlockNumber, options);
                return;
            }

            if (value.Type == BlockParameterType.BlockHash)
            {
                if (value.RequireCanonical)
                {
                    writer.WriteStartObject();
                    writer.WriteBoolean("requireCanonical"u8, true);
                    writer.WritePropertyName("blockHash"u8);
                    TypeInfoJsonSerializer.Serialize(writer, value.BlockHash, options);
                    writer.WriteEndObject();
                }
                else
                {
                    TypeInfoJsonSerializer.Serialize(writer, value.BlockHash, options);
                }

                return;
            }

            writer.WriteStringValue(value.Type switch
            {
                BlockParameterType.Earliest => "earliest"u8,
                BlockParameterType.Latest => "latest"u8,
                BlockParameterType.Pending => "pending"u8,
                BlockParameterType.Finalized => "finalized"u8,
                BlockParameterType.Safe => "safe"u8,
                BlockParameterType.BlockNumber => throw new InvalidOperationException("block number should be handled separately"),
                BlockParameterType.BlockHash => throw new InvalidOperationException("block hash should be handled separately"),
                _ => throw new InvalidOperationException("unknown block parameter type")
            });
        }

        public override BlockParameter? Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Read(ref reader, options, nested: false);

        /// <param name="nested">Whether the value is the block number of an object, which can be neither an object nor
        /// a string that holds one, so a value nests at most once.</param>
        [SkipLocalsInit]
        private BlockParameter Read(ref Utf8JsonReader reader, JsonSerializerOptions options, bool nested) =>
            reader.TokenType switch
            {
                JsonTokenType.String => !reader.HasValueSequence ?
                                            reader.ValueSpan.Length <= 66 ?
                                                ReadStringFormat(reader.ValueSpan) :
                                                ReadStringComplex(ref reader, options, nested) :
                                            ReadStringFormatValueSequence(ref reader, options, nested),
                JsonTokenType.StartObject => nested
                    ? throw new BlockParameterParseException("unknown block parameter type")
                    : ReadObjectFormat(ref reader, options),
                JsonTokenType.Null => BlockParameter.Latest,
                JsonTokenType.Number when !StrictQuantity =>
                    reader.TryGetUInt64(out ulong parsed)
                        ? new BlockParameter(parsed)
                        : throw new JsonException("block number must be a non-negative integer"),
                _ => throw new FormatException("unknown block parameter type")
            };

        private BlockParameter ReadObjectFormat(ref Utf8JsonReader reader, JsonSerializerOptions options)
        {
            bool requireCanonical = false;
            Hash256? blockHash = null;
            BlockParameter? blockNumberParam = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    switch (reader)
                    {
                        case var _ when reader.ValueTextEquals("requireCanonical"u8):
                            reader.Read();
                            requireCanonical = reader.GetBoolean();
                            break;
                        case var _ when reader.ValueTextEquals("blockHash"u8):
                            reader.Read();
                            blockHash = TypeInfoJsonSerializer.Deserialize<Hash256>(ref reader, options);
                            break;
                        case var _ when reader.ValueTextEquals("blockNumber"u8):
                            reader.Read();
                            blockNumberParam = Read(ref reader, options, nested: true);
                            break;
                    }
                }
            }

            if (blockHash is not null && blockNumberParam is not null)
            {
                throw new BlockParameterParseException(BlockParameter.BlockHashAndBlockNumberError);
            }

            return (blockHash, blockNumberParam) switch
            {
                (blockHash: not null, blockNumberParam: null) => new BlockParameter(blockHash, requireCanonical),
                (blockHash: null, blockNumberParam: not null) => blockNumberParam,
                _ => throw new BlockParameterParseException("unknown block parameter type")
            };
        }

        private BlockParameter ReadStringFormat(ReadOnlySpan<byte> span)
        {
            int length = span.Length;
            // Creates a jmp table based on length
            switch (length)
            {
                case 0:
                    // Empty string => latest
                    return BlockParameter.Latest;
                case 4:
                    if (Ascii.EqualsIgnoreCase(span, "safe"u8))
                        return BlockParameter.Safe;
                    break;
                case 6:
                    if (Ascii.EqualsIgnoreCase(span, "latest"u8))
                        return BlockParameter.Latest;
                    break;
                case 7:
                    if (Ascii.EqualsIgnoreCase(span, "pending"u8))
                        return BlockParameter.Pending;
                    break;
                case 8:
                    if (Ascii.EqualsIgnoreCase(span, "earliest"u8))
                        return BlockParameter.Earliest;
                    break;
                case 9:
                    if (Ascii.EqualsIgnoreCase(span, "finalized"u8))
                        return BlockParameter.Finalized;
                    break;
            }

            // Unknown tag or 0x quantity etc
            return ReadStringFormatOther(span);
        }

        [SkipLocalsInit]
        private BlockParameter ReadStringFormatValueSequence(ref Utf8JsonReader reader, JsonSerializerOptions options, bool nested)
        {
            if (reader.ValueSequence.Length > 66)
            {
                return ReadStringComplex(ref reader, options, nested);
            }

            Span<byte> span = stackalloc byte[66];
            int hexLength = reader.CopyString(span);
            span = span[..hexLength];

            return ReadStringFormat(span);
        }

        /// <summary>Reads a long string: a hex value, or a block parameter object written as a JSON string.</summary>
        /// <remarks>The object is read once, with no further strings or objects nested in it, so a request cannot
        /// make the reads recurse.</remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private BlockParameter ReadStringComplex(ref Utf8JsonReader reader, JsonSerializerOptions options, bool nested)
        {
            if (!reader.HasValueSequence && !reader.ValueIsEscaped && reader.ValueSpan.StartsWith("0x"u8))
                return ReadStringFormatOther(reader.ValueSpan);

            if (nested)
                throw new BlockParameterParseException("unknown block parameter type");

            if (!reader.HasValueSequence && !reader.ValueIsEscaped)
                return ReadStringifiedObject(reader.ValueSpan, options);

            int length = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
            byte[]? rented = null;
            Span<byte> buffer = length <= 256 ? stackalloc byte[length] : (rented = ArrayPool<byte>.Shared.Rent(length));
            try
            {
                int written = reader.CopyString(buffer);
                return ReadStringifiedObject(buffer[..written], options);
            }
            finally
            {
                if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private BlockParameter ReadStringifiedObject(ReadOnlySpan<byte> utf8, JsonSerializerOptions options)
        {
            Utf8JsonReader objectReader = new(utf8,
                new JsonReaderOptions
                {
                    MaxDepth = options.MaxDepth,
                    AllowTrailingCommas = options.AllowTrailingCommas,
                    CommentHandling = options.ReadCommentHandling
                });
            if (!objectReader.Read() || objectReader.TokenType != JsonTokenType.StartObject)
                throw new BlockParameterParseException("unknown block parameter type");

            BlockParameter blockParameter = ReadObjectFormat(ref objectReader, options);
            if (objectReader.Read())
                throw new BlockParameterParseException("unknown block parameter type");

            return blockParameter;
        }

        private BlockParameter ReadStringFormatOther(ReadOnlySpan<byte> span)
        {
            // Try hex format
            if (span.Length >= 2 && span.StartsWith("0x"u8))
            {
                span = span[2..];

                // 64 hex chars = 32 bytes = Hash256
                if (span.Length == 64)
                {
                    byte[] bytes = Bytes.FromUtf8HexString(span);
                    return new BlockParameter(new Hash256(bytes));
                }

                if (StrictQuantity)
                {
                    // EIP-1474 quantity: the empty "0x" is not a valid block number.
                    if (span.Length == 0)
                    {
                        throw new BlockParameterParseException($"hex string \"{Bytes.EmptyHexValue}\"");
                    }
                    // EIP-1474 quantity: no leading-zero digits (only "0x0" represents zero).
                    if (span.Length > 1 && span[0] == (byte)'0')
                    {
                        throw new BlockParameterParseException("hex number with leading zero digits");
                    }
                }

                if (span.Length > sizeof(ulong) * 2)
                {
                    throw new BlockParameterParseException("hex number > 64 bits");
                }

                // Parse as block number
                ulong value = ParseHexNumber(span);
                return new BlockParameter(value);
            }

            // Try decimal format (if not strict)
            if (!StrictQuantity && Utf8Parser.TryParse(span, out ulong decimalValue, out _))
            {
                return new BlockParameter(decimalValue);
            }

            ThrowInvalidFormatting();
            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ParseHexNumber(ReadOnlySpan<byte> span)
        {
            int oddMod = span.Length % 2;
            int length = (span.Length >> 1) + oddMod;
            ulong value = 0;

            Span<byte> output = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1));
            Bytes.FromUtf8HexString(span, output[(sizeof(ulong) - length)..]);

            return BinaryPrimitives.ReverseEndianness(value);
        }

        [DoesNotReturn, StackTraceHidden]
        private static void ThrowInvalidFormatting()
            => throw new FormatException("unknown block parameter type");

        public static BlockParameter GetBlockParameter(string? value) => value switch
        {
            null => BlockParameter.Latest,
            not null when string.IsNullOrWhiteSpace(value) => BlockParameter.Latest,
            not null when value.Equals("latest", StringComparison.OrdinalIgnoreCase) => BlockParameter.Latest,
            not null when value.Equals("earliest", StringComparison.OrdinalIgnoreCase) => BlockParameter.Earliest,
            not null when value.Equals("pending", StringComparison.OrdinalIgnoreCase) => BlockParameter.Pending,
            not null when value.Equals("finalized", StringComparison.OrdinalIgnoreCase) => BlockParameter.Finalized,
            not null when value.Equals("safe", StringComparison.OrdinalIgnoreCase) => BlockParameter.Safe,
            { Length: 66 } when value.StartsWith("0x") => new BlockParameter(new Hash256(value)),
            _ => new BlockParameter(ULongConverter.FromString(value))
        };
    }
}
