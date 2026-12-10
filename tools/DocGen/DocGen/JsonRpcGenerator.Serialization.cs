// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.JsonRpc.Modules;
using Nethermind.Serialization.Json;
using Spectre.Console;
using System.Buffers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    private const string _objectTypeName = "_object_";
    private static readonly SortedSet<string> _guessedTypeNames = [with(StringComparer.Ordinal)];
    private static readonly NullabilityInfoContext _nullabilityContext = new();
    private static readonly DefaultJsonTypeInfoResolver _metadataResolver = new();

    private static string GetJsonTypeName(Type type, Type? converterType = null)
    {
        if (type.IsByRef && type.GetElementType() is { } elementType)
            type = elementType;

        type = Nullable.GetUnderlyingType(type) ?? type;

        // Only explicit member converters: probing a type's default serialization is unsound for
        // value-dependent unions (e.g. `eth_syncing` returns `false` or an object).
        if (converterType is not null && TryProbeScalarKind(converterType, out JsonTokenType token))
        {
            if (token is JsonTokenType.Number)
                return IsFloatingPoint(type) ? "_number_" : "_integer_";
            if (token is JsonTokenType.True or JsonTokenType.False)
                return "_boolean_";
            // a string falls through to keep its flavour from the editorial mapping below
        }

        if (converterType is not null && _knownConverterTypeNames.TryGetValue(converterType, out string? converterName))
            return converterName;

        if (_knownTypeNames.TryGetValue(type, out string? knownName))
            return knownName;

        // An enum serializes as its numeric value unless a converter writes the member name instead
        if (type.IsEnum)
            return type.GetCustomAttribute<JsonConverterAttribute>() is null ? "_integer_" : "_string_";

        if (type.IsGenericType)
        {
            Type definition = type.GetGenericTypeDefinition();

            // Buffer wrappers are written by a converter: as hex when they hold bytes, else as their items
            if (definition == typeof(ArrayPoolList<>) || definition == typeof(CappedArray<>)
                || definition == typeof(Memory<>) || definition == typeof(ReadOnlyMemory<>))
            {
                Type bufferItemType = type.GetGenericArguments()[0];

                return bufferItemType == typeof(byte) ? "_string_ (hex data)" : $"array of {GetJsonTypeName(bufferItemType)}";
            }
        }

        if (TryGetEnumerableItemType(type, out Type? itemType, out bool isDictionary))
            return $"{(isDictionary ? "map" : "array")} of {GetJsonTypeName(itemType!)}";

        return _objectTypeName;
    }

    private static bool IsFloatingPoint(Type type) =>
        type == typeof(double) || type == typeof(float) || type == typeof(decimal);

    // Reads the JSON token the converter actually emits, so number/string/boolean comes from the
    // serializer rather than the CLR type.
    private static bool TryProbeScalarKind(Type converterType, out JsonTokenType token)
    {
        token = JsonTokenType.None;

        // Value type from the converter's own JsonConverter<T> base: nullable converters declare Write
        // against `T?`, and a JsonConverterFactory declares none (null here).
        Type? valueType = ConverterValueType(converterType);

        if (valueType is null)
            return false;

        try
        {
            // Non-null underlying value, else a nullable converter writes null
            object? sample = Activator.CreateInstance(Nullable.GetUnderlyingType(valueType) ?? valueType);

            if (sample is null)
                return false;

            ArrayBufferWriter<byte> buffer = new();

            using (Utf8JsonWriter writer = new(buffer))
                InvokeConverterWrite(converterType, valueType, sample, writer);

            Utf8JsonReader reader = new(buffer.WrittenSpan);
            reader.Read();
            token = reader.TokenType;

            return token is JsonTokenType.Number or JsonTokenType.String or JsonTokenType.True or JsonTokenType.False;
        }
        // Not a documentable scalar (uninstantiable, converter rejects the sample); fall back to the mapping
        catch (Exception)
        {
            return false;
        }
    }

    private static Type? ConverterValueType(Type converterType)
    {
        for (Type? t = converterType; t is not null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsonConverter<>))
                return t.GetGenericArguments()[0];

        return null;
    }

    private static void InvokeConverterWrite(Type converterType, Type valueType, object sample, Utf8JsonWriter writer)
    {
        JsonConverter converter = (JsonConverter)Activator.CreateInstance(converterType)!;
        MethodInfo write = converterType.GetMethod(
            nameof(JsonConverter<>.Write),
            [typeof(Utf8JsonWriter), valueType, typeof(JsonSerializerOptions)])!;

        write.Invoke(converter, [writer, sample, EthereumJsonSerializer.JsonOptions]);
    }

    /// <summary>
    /// Gets the JSON value that stands for a parameter default, as the parameter's converter or the serializer writes it.
    /// </summary>
    private static JsonNode? DefaultValueNode(ParameterInfo parameter)
    {
        if (parameter.DefaultValue is null or DBNull)
            return null;

        Type type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;

        if (parameter.GetCustomAttribute<JsonRpcParameterAttribute>()?.ConverterType is not { } converterType)
            return JsonSerializer.SerializeToNode(parameter.DefaultValue, type, EthereumJsonSerializer.JsonOptions);

        ArrayBufferWriter<byte> buffer = new();

        using (Utf8JsonWriter writer = new(buffer))
            InvokeConverterWrite(converterType, type, parameter.DefaultValue, writer);

        return JsonNode.Parse(buffer.WrittenSpan);
    }

    private static Type GetReturnType(Type type)
    {
        Type returnType = type.IsGenericType
            ? type.GetGenericTypeDefinition() == typeof(Task<>)
                ? type.GetGenericArguments()[0].GetGenericArguments()[0]
                : type.GetGenericArguments()[0]
            : type;

        return Nullable.GetUnderlyingType(returnType) ?? returnType;
    }

    private static bool IsOpaqueJson(Type type) =>
        typeof(JsonNode).IsAssignableFrom(type) || type == typeof(JsonElement) || type == typeof(JsonDocument) || type == typeof(object);

    private static readonly Dictionary<Type, JsonTypeInfo?> _contracts = [];

    private static JsonTypeInfo? GetContract(Type type, Type? converterType = null)
    {
        Type wireType = (converterType is null ? null : _knownConverterWireTypes.GetValueOrDefault(converterType))
            ?? _knownWireTypes.GetValueOrDefault(type) ?? type;

        if (_contracts.TryGetValue(wireType, out JsonTypeInfo? contract))
            return contract;

        try
        {
            contract = !EthereumJsonSerializer.JsonOptions.TryGetTypeInfo(wireType, out JsonTypeInfo? typeInfo)
                ? null
                // A [GenerateJsonWriter] writer writes exactly the type's metadata contract, which the reflection resolver still builds
                : typeInfo.Converter.GetType().GetInterface(GeneratedJsonWriterInterface) is null
                    ? typeInfo
                    : _metadataResolver.GetTypeInfo(wireType, EthereumJsonSerializer.JsonOptions);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Types the serializer refuses to model (by-ref, pointer, open generic, colliding member
            // names) throw instead of reporting false; each falls back to its CLR shape
            contract = null;
        }

        _contracts[wireType] = contract;

        return contract;
    }

    // The member's converter, else the type's own, decides the shape of the object
    private static Type? GetShapeConverter(Type type, Type? converterType) =>
        converterType ?? GetContract(Nullable.GetUnderlyingType(type) ?? type)?.Converter.GetType();

    private static string GetObjectTypeName(Type type, Type? converterType) =>
        GetShapeConverter(type, converterType) is { } shapeConverter &&
        _knownConverterObjectNames.TryGetValue(shapeConverter, out string? name)
            ? name
            : _objectTypeName;

    /// <summary>
    /// Gets the members of an object as the serializer writes them, whether the reader accepts null for each, and whether
    /// the writer writes it on every call.
    /// </summary>
    /// <remarks>
    /// Only a metadata contract states that: the hand-rolled converters of the hand-written members may write some of them
    /// in one case and others in another, and the CLR shape is a guess.
    /// </remarks>
    private static IEnumerable<(string Name, Type Type, Type? Converter, bool CanBeNull, bool CanBeOmitted, bool CanBeReadNull, bool IsAlwaysWritten)> GetSerializedMembers(Type type, Type? converterType)
    {
        JsonTypeInfo? contract = GetContract(type, converterType);
        Type? shapeConverter = GetShapeConverter(type, converterType);
        Type membersKey = shapeConverter is not null && _knownConverterMembers.ContainsKey(shapeConverter) ? shapeConverter : type;

        if (_knownConverterMembers.TryGetValue(membersKey, out (string Name, Type Type, Type? Converter)[]? members))
        {
            string[] nullMembers = _knownConverterNullMembers.GetValueOrDefault(membersKey, []);
            string[] omittedMembers = _knownConverterOmittedMembers.GetValueOrDefault(membersKey, []);

            return members.Select(m => (m.Name, m.Type, m.Converter, CanBeNull: nullMembers.Contains(m.Name),
                CanBeOmitted: omittedMembers.Contains(m.Name), CanBeReadNull: nullMembers.Contains(m.Name), IsAlwaysWritten: false));
        }

        if (contract?.Kind is JsonTypeInfoKind.Object)
            return contract.Properties
                .Where(p => p.Get is not null && !IsNullForSpecialization(type, p))
                .Select(p => (Property: p, Member: p.AttributeProvider as MemberInfo, Converter: MemberConverter(p.AttributeProvider)))
                .Select(m => (Name: m.Property.Name, Type: m.Property.PropertyType, m.Converter,
                    CanBeNull: (m.Property.IsGetNullable && IsWrittenWhenNull(m.Member) && !IsWrittenNonNull(m.Member)) ||
                        WritesDefaultAsNull(m.Property.PropertyType, m.Converter, m.Member),
                    CanBeOmitted: IsOmitted(m.Member, m.Property.IsGetNullable),
                    CanBeReadNull: (m.Property.Set is not null || m.Property.AssociatedParameter is not null) && AcceptsNull(m.Member, m.Property.PropertyType),
                    IsAlwaysWritten: IsAlwaysWritten(m.Member, m.Property.PropertyType)))
                .OrderBy(m => m.Name, StringComparer.Ordinal);

        // A hand-rolled converter exposes no contract members, leaving the CLR shape as the only guess
        _guessedTypeNames.Add($"{type.Namespace}.{type.Name}");

        const BindingFlags memberFlags = BindingFlags.Public | BindingFlags.Instance;

        // The serializer sets IncludeFields, so public fields reach the wire alongside properties
        return type.GetProperties(memberFlags).Select(p => (Member: (MemberInfo)p, Type: p.PropertyType, Settable: p.SetMethod?.IsPublic == true))
            .Concat(type.GetFields(memberFlags).Select(f => (Member: (MemberInfo)f, Type: f.FieldType, Settable: !f.IsInitOnly)))
            .Where(m => m.Member.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition is not JsonIgnoreCondition.Always)
            .Select(m => (m.Member, m.Type, m.Settable, Converter: MemberConverter(m.Member), IsNullable: IsNullable(m.Member)))
            .Select(m => (Name: GetFallbackName(m.Member), m.Type, m.Converter,
                CanBeNull: (m.IsNullable && IsWrittenWhenNull(m.Member)) || WritesDefaultAsNull(m.Type, m.Converter, m.Member),
                CanBeOmitted: IsOmitted(m.Member, m.IsNullable),
                CanBeReadNull: m.Settable && AcceptsNull(m.Member, m.Type),
                IsAlwaysWritten: false))
            .OrderBy(m => m.Name, StringComparer.Ordinal);
    }

    // The serializer reads null into any reference or Nullable<T> member, but a member declared non-null rejects it later,
    // so only a member declared nullable (or nullable-oblivious, as the serializer treats it) accepts null
    private static bool AcceptsNull(MemberInfo? member, Type type)
    {
        if (type.IsValueType)
            return Nullable.GetUnderlyingType(type) is not null;

        NullabilityInfo? info = member switch
        {
            PropertyInfo property => _nullabilityContext.Create(property),
            FieldInfo field => _nullabilityContext.Create(field),
            _ => null,
        };

        if (info is null)
            return true;

        return (info.WriteState is NullabilityState.Unknown ? info.ReadState : info.WriteState) is not NullabilityState.NotNull;
    }

    // Unknown (nullable-oblivious) counts as nullable, as the serializer's own contract treats it
    private static bool IsNullable(MemberInfo member) =>
        !IsWrittenNonNull(member) &&
        (member is PropertyInfo property ? _nullabilityContext.Create(property) : _nullabilityContext.Create((FieldInfo)member))
            .ReadState is not NullabilityState.NotNull;

    // Matched by the declaring type of the member's base definition, so an override in a concrete type matches too
    private static bool IsWrittenNonNull(MemberInfo? member) =>
        member is not null &&
        _writtenNonNullMembers.Contains((
            (member as PropertyInfo)?.GetMethod?.GetBaseDefinition().DeclaringType ?? member.DeclaringType!, member.Name));

    // A null member is omitted under WhenWritingNull (the serializer default) and only reaches the wire under Never or WhenReading
    private static bool IsWrittenWhenNull(MemberInfo? member) =>
        GetIgnoreCondition(member) is JsonIgnoreCondition.Never or JsonIgnoreCondition.WhenReading;

    // The writer omits a null reference or Nullable<T> member unless its condition is Never or WhenReading, so only those
    // conditions, a member every writer sets, or a value type not ignored as default write a member on every call
    private static bool IsAlwaysWritten(MemberInfo? member, Type type) =>
        IsWrittenWhenNull(member) || IsWrittenNonNull(member) ||
        (type.IsValueType && Nullable.GetUnderlyingType(type) is null && GetIgnoreCondition(member) is not JsonIgnoreCondition.WhenWritingDefault);

    private static bool IsOmitted(MemberInfo? member, bool isNullable) =>
        GetIgnoreCondition(member) switch
        {
            JsonIgnoreCondition.WhenWritingDefault => true,
            JsonIgnoreCondition.WhenWritingNull => isNullable,
            _ => false
        };

    private static JsonIgnoreCondition GetIgnoreCondition(MemberInfo? member) =>
        member?.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition ?? EthereumJsonSerializer.JsonOptions.DefaultIgnoreCondition;

    // The serializer never omits a struct as null, but some converters, such as those of Memory<byte> and CappedArray<T>,
    // write its default value as null
    private static bool WritesDefaultAsNull(Type type, Type? converterType, MemberInfo? member)
    {
        if (!type.IsValueType || Nullable.GetUnderlyingType(type) is not null ||
            GetIgnoreCondition(member) is JsonIgnoreCondition.WhenWritingDefault)
            return false;

        try
        {
            object sample = Activator.CreateInstance(type)!;
            ArrayBufferWriter<byte> buffer = new();

            using (Utf8JsonWriter writer = new(buffer))
            {
                if (converterType is null)
                    JsonSerializer.Serialize(writer, sample, type, EthereumJsonSerializer.JsonOptions);
                else
                    InvokeConverterWrite(converterType, type, sample, writer);
            }

            return buffer.WrittenSpan.SequenceEqual("null"u8);
        }
        // A struct the serializer or converter cannot write by default is not documented as null
        catch (Exception)
        {
            return false;
        }
    }

    // SimulateBlockResult<TTrace> returns null from one of these by its type argument, so the serializer never writes it
    private static bool IsNullForSpecialization(Type type, JsonPropertyInfo property) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(SimulateBlockResult<>) &&
        property.AttributeProvider is MemberInfo { Name: { } name } &&
        name == (type.GetGenericArguments()[0] == typeof(SimulateCallResult)
            ? nameof(SimulateBlockResult<>.Traces)
            : nameof(SimulateBlockResult<>.Calls));

    // The member's [JsonConverter], if any: lets two fields of the same type document different wire forms
    private static Type? MemberConverter(ICustomAttributeProvider? member) =>
        member?.GetCustomAttributes(typeof(JsonConverterAttribute), inherit: false) is [JsonConverterAttribute { ConverterType: { } converterType }]
            ? converterType
            : null;

    private static string GetFallbackName(MemberInfo member) =>
        member.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
            ?? JsonNamingPolicy.CamelCase.ConvertName(member.Name);

    private static bool TryGetEnumerableItemType(Type type, out Type? itemType, out bool isDictionary)
    {
        JsonTypeInfo? contract = GetContract(type);

        isDictionary = contract?.Kind is JsonTypeInfoKind.Dictionary;
        itemType = contract?.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary
            ? contract.ElementType
            : null;

        return itemType is not null;
    }
}
