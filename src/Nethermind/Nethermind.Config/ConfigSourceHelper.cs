// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Nethermind.Int256;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;

namespace Nethermind.Config
{
    public static class ConfigSourceHelper
    {
        /// <summary>Parses the text of a configuration value into <paramref name="valueType"/>.</summary>
        /// <remarks>
        /// The text <c>null</c>, in any letter case, is reserved for "no value": a reference or nullable type, an array
        /// and an item of a reference or nullable type all parse it to <see langword="null"/>. A JSON <c>null</c> and the
        /// JSON string <c>"null"</c> reach this method as the same text, so a literal string "null" cannot be configured.
        /// An array is read from a JSON array, where <c>[]</c> is empty, or else from comma-separated text, which keeps
        /// empty items: empty text is one empty item and a trailing comma adds one.
        /// </remarks>
        /// <exception cref="System.Configuration.ConfigurationErrorsException">The text is not a valid <paramref name="valueType"/>.</exception>
        public static object? ParseValue(Type valueType, string valueString, string? category, string name)
        {
            try
            {
                object? value;
                if (valueType.IsArray || (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
                {
                    if (IsNullString(valueString))
                    {
                        return null;
                    }

                    //supports Arrays, e.g int[] and generic IEnumerable<T>, IList<T>
                    Type itemType = (valueType.IsGenericType ? valueType.GetGenericArguments()[0] : valueType.GetElementType())!;

                    if (itemType == typeof(byte) && !valueString.AsSpan().TrimStart().StartsWith('['))
                    {
                        // hex encoded byte array
                        value = Bytes.FromHexString(valueString.Trim());
                    }
                    //In case of collection of objects (more complex config models) we parse entire collection
                    else if (itemType.IsClass && typeof(IConfigModel).IsAssignableFrom(itemType))
                    {
                        object? objCollection = JsonSerializer.Deserialize(valueString, valueType);
                        value = objCollection;
                    }
                    else
                    {
                        string[] valueItems = SplitArrayItems(valueString);
                        IList collection = (valueType.IsGenericType
                            ? (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType))!
                            : (IList)Activator.CreateInstance(valueType, valueItems.Length)!)!;

                        int i = 0;
                        foreach (string valueItem in valueItems)
                        {
                            object? itemValue = GetValue(itemType, valueItem);
                            if (valueType.IsGenericType)
                            {
                                collection.Add(itemValue);
                            }
                            else
                            {
                                collection[i] = itemValue;
                                i++;
                            }
                        }

                        value = collection;
                    }
                }
                else
                {
                    try
                    {
                        value = GetValue(valueType, valueString);
                    }
                    catch (InvalidCastException)
                    {
                        value = JsonSerializer.Deserialize(valueString, valueType);
                    }
                }

                return value;
            }
            catch (Exception e)
            {
                throw new System.Configuration.ConfigurationErrorsException($"Could not load value {category}.{name}. See inner exception for details.", e);
            }
        }

        private static string[] SplitArrayItems(string valueString)
        {
            valueString = valueString.Trim();
            if (valueString.StartsWith('[') && TryParseJsonArray(valueString, out string[]? jsonItems))
            {
                return jsonItems;
            }

            return valueString.RemoveStart('[').RemoveEnd(']').Split(',').Select(static s =>
            {
                string item = s.Trim();
                return item.Length >= 2 && item.StartsWith('"') && item.EndsWith('"') ? item[1..^1] : item;
            }).ToArray();
        }

        private static bool TryParseJsonArray(string valueString, [NotNullWhen(true)] out string[]? items)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(valueString);
                items = document.RootElement.EnumerateArray()
                    .Select(static e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText())
                    .ToArray();
                return true;
            }
            catch (JsonException)
            {
                items = null;
                return false;
            }
        }

        private static bool IsNullString(string valueString) =>
            valueString?.Equals("null", StringComparison.OrdinalIgnoreCase) ?? true;

        public static object? GetDefault(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;

        private static bool TryFromHex(Type type, string itemValue, out object? value)
        {
            if (!itemValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                value = null;
                return false;
            }

            if (typeof(IConvertible).IsAssignableFrom(type) && type != typeof(string))
            {
                // Each integer type is read at its own width, so a value with the top bit set is two's complement.
                value = Type.GetTypeCode(type) switch
                {
                    TypeCode.SByte => Convert.ToSByte(itemValue, 16),
                    TypeCode.Byte => Convert.ToByte(itemValue, 16),
                    TypeCode.Int16 => Convert.ToInt16(itemValue, 16),
                    TypeCode.UInt16 => Convert.ToUInt16(itemValue, 16),
                    TypeCode.Int32 => Convert.ToInt32(itemValue, 16),
                    TypeCode.UInt32 => Convert.ToUInt32(itemValue, 16),
                    TypeCode.UInt64 => Convert.ToUInt64(itemValue, 16),
                    _ => Convert.ChangeType(Convert.ToInt64(itemValue, 16), type)
                };
                return true;
            }

            value = null;
            return false;
        }

        private static object? GetValue(Type valueType, string itemValue)
        {
            if (Nullable.GetUnderlyingType(valueType) is { } nullableType)
            {
                return IsNullString(itemValue) ? null : GetValue(nullableType, itemValue);
            }

            if (!valueType.IsValueType && IsNullString(itemValue))
            {
                return null;
            }

            if (valueType == typeof(UInt256))
            {
                return UInt256.Parse(itemValue);
            }

            if (valueType == typeof(Address))
            {
                return Address.TryParse(itemValue, out Address? address)
                    ? address
                    : throw new FormatException($"Could not parse {itemValue} to {typeof(Address)}");
            }

            if (valueType == typeof(Hash256))
            {
                return new Hash256(itemValue);
            }

            if (valueType == typeof(NetworkNode))
            {
                return new NetworkNode(itemValue);
            }

            if (valueType.IsEnum)
            {
                return Enum.TryParse(valueType, itemValue, true, out object? enumValue)
                    ? enumValue
                    : throw new FormatException($"Cannot parse enum value: {itemValue}, type: {valueType.Name}");
            }

            return TryFromHex(valueType, itemValue, out object? value) ? value : Convert.ChangeType(itemValue, valueType);
        }
    }
}
