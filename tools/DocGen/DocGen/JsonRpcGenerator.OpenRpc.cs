// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Core.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Subscribe;
using Spectre.Console;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    private const string OpenRpcVersion = "1.3.2";

    // Patterns for the string forms the serializer writes for the common Ethereum types
    private static readonly Dictionary<string, string> _labelPatterns = new(StringComparer.Ordinal)
    {
        ["_string_ (address)"] = "^0x[0-9a-fA-F]{40}$",
        ["_string_ (hash)"] = "^0x[0-9a-fA-F]{64}$",
        // Whole bytes, as EIP-1474 DATA
        ["_string_ (hex data)"] = "^0x(?:[0-9a-fA-F]{2})*$",
        ["_string_ (hex integer)"] = "^0x(0|[1-9a-fA-F][0-9a-fA-F]*)$",
        ["_string_ (signed hex integer)"] = "^(0x0|-?0x[1-9a-fA-F][0-9a-fA-F]*)$",
        ["_string_ (32-byte hex data)"] = "^0x[0-9a-fA-F]{64}$",
        ["_string_ (8-byte hex data)"] = "^0x[0-9a-fA-F]{16}$",
        [BlobCellBitsLabel] = $"^0x[0-9a-fA-F]{{{2 * Nethermind.Core.BlobCellMask.FixedByteLength}}}$",
    };

    // String parameters a method parses as JSON itself: the binder passes any other JSON value as its raw text
    private static readonly HashSet<(string Method, string Parameter)> _rawJsonParameters =
    [
        // SubscriptionFactory parses it into the subscription's parameter: a Filter, TransactionsOption or TransactionHashesFilter
        (nameof(ISubscribeRpcModule.eth_subscribe), "args"),
    ];

    /// <summary>
    /// Writes an OpenRPC document of every JSON-RPC method to <c>static/openrpc/nethermind-{version}.json</c>.
    /// </summary>
    /// <remarks>
    /// OpenRPC requires unique method names, so a chain-specific declaration of a name already declared elsewhere
    /// is listed under the <c>x-nethermind-variants</c> extension of that method.
    /// </remarks>
    internal static void GenerateOpenRpc(string path)
    {
        path = Path.Join(path, "static", "openrpc");
        Directory.CreateDirectory(path);

        IReadOnlyList<RpcMethod> methods = GetMethods();
        ValidateOverrides(methods);
        SchemaBuilder schemas = new();
        JsonArray methodNodes = [];

        foreach (IGrouping<string, RpcMethod> group in methods.GroupBy(m => m.Name))
        {
            RpcMethod primary = group.First();
            JsonObject node = new()
            {
                ["name"] = primary.Name,
                ["tags"] = new JsonArray(_namespaceRequirements.TryGetValue(primary.Page, out (string Text, string? Link) requirement)
                    ? new JsonObject { ["name"] = primary.Module, ["description"] = requirement.Text }
                    : new JsonObject { ["name"] = primary.Module }),
            };

            // The authentication note of the Markdown reference, as the Engine API port serves only JsonRpc.EngineEnabledModules
            string? authenticationNote = primary.Attribute.RequiresAuthentication ? AuthenticationNote(primary.Module, "JWT") : null;
            string description = string.Join("\n\n", new[] { GetMethodDescription(primary.Attribute), _methodRequirements.GetValueOrDefault(primary.Name), authenticationNote, GetVersionNote(primary) }
                .Where(s => !string.IsNullOrWhiteSpace(s)));

            if (description.Length != 0)
                node["description"] = description;

            AddSignature(node, primary, schemas);

            if (!primary.Attribute.IsImplemented)
                node["x-nethermind-implemented"] = false;

            // The Engine API port of the preset configurations authenticates every request with a JWT; a method that HTTP
            // does not serve is called over WebSocket, on JsonRpc.WebSocketsPort
            bool requiresAuthentication = primary.Module.Equals("engine", StringComparison.Ordinal) || primary.Attribute.RequiresAuthentication;
            bool isHttp = primary.Attribute.Availability.HasFlag(RpcEndpoint.Http);

            if (requiresAuthentication || !isHttp)
            {
                node["servers"] = new JsonArray(new JsonObject
                {
                    ["name"] = requiresAuthentication ? "Engine API" : "JSON-RPC WebSocket",
                    ["url"] = $"{(isHttp ? "http" : "ws")}://localhost:{(requiresAuthentication ? 8551 : 8545)}",
                });
            }

            if (requiresAuthentication)
                node["x-nethermind-requires-authentication"] = true;

            if (primary.Attribute.Availability != RpcEndpoint.All)
                node["x-nethermind-transports"] = new JsonArray(new[] { (RpcEndpoint.Http, "http"), (RpcEndpoint.Ws, "ws"), (RpcEndpoint.IPC, "ipc") }
                    .Where(e => primary.Attribute.Availability.HasFlag(e.Item1))
                    .Select(e => (JsonNode)e.Item2).ToArray());

            if (primary.Chain is not null)
                node["x-nethermind-chain"] = primary.Chain;

            JsonArray variants = [];

            foreach (RpcMethod variant in group.Skip(1))
            {
                JsonObject variantNode = new() { ["x-nethermind-chain"] = variant.Chain };

                AddSignature(variantNode, variant, schemas);
                variants.Add(variantNode);
            }

            if (variants.Count != 0)
                node["x-nethermind-variants"] = variants;

            methodNodes.Add(node);
        }

        schemas.RemoveUnreferenced(methodNodes);

        JsonObject document = new()
        {
            ["openrpc"] = OpenRpcVersion,
            ["info"] = new JsonObject
            {
                ["title"] = "Nethermind JSON-RPC API",
                ["version"] = NethermindAssemblies.Version,
                ["description"] = $"The JSON-RPC methods declared by Nethermind {NethermindAssemblies.Version} and its bundled plugins. " +
                    "A method is served only when its module (the tag) is enabled for the endpoint; chain-specific methods only on the networks of that chain. " +
                    "Quantity schemas give the canonical EIP-1474 hex form, which responses use and every request may use; " +
                    $"Nethermind also reads other forms, such as JSON numbers when {Option(typeof(IJsonRpcConfig), nameof(IJsonRpcConfig.StrictHexFormat))} is `false`. " +
                    "Likewise, byte data schemas require whole bytes, as EIP-1474 DATA does, though some request members also read an odd number of hex digits.",
                ["license"] = new JsonObject { ["name"] = "LGPL-3.0-only" },
            },
            ["servers"] = new JsonArray(new JsonObject { ["name"] = "JSON-RPC", ["url"] = "http://localhost:8545" }),
            ["methods"] = methodNodes,
            ["components"] = new JsonObject { ["schemas"] = schemas.Components },
        };

        string fileName = Path.Join(path, $"nethermind-{NethermindAssemblies.Version}.json");

        using (FileStream stream = File.Create(fileName))
        {
            using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true }))
                document.WriteTo(writer);

            stream.WriteByte((byte)'\n');
        }

        AnsiConsole.MarkupLine($"[green]Generated[/] {fileName} with {methodNodes.Count} methods and {schemas.Components.Count} schemas");
    }

    private static void AddSignature(JsonObject node, RpcMethod method, SchemaBuilder schemas)
    {
        JsonArray parameters = [];

        foreach (ParameterInfo p in GetJsonParameters(method.Method))
        {
            JsonObject schema = _rawJsonParameters.Contains((method.Name, p.Name!))
                ? new JsonObject
                {
                    ["oneOf"] = new JsonArray(
                        new JsonObject { ["type"] = "object" },
                        new JsonObject { ["type"] = "boolean" },
                        new JsonObject { ["type"] = "string", ["description"] = "an object or boolean as JSON text" }),
                }
                : GetParameterLabel(method.Name, p) is { } label
                    ? SchemaBuilder.ForLabel(label)
                    : schemas.For(p.ParameterType, p.GetCustomAttribute<JsonRpcParameterAttribute>()?.ConverterType, isInput: true);

            // The binder maps an explicit null to null for a nullable parameter, else to the default of an optional one
            if (p.IsOptional || IsNullableParameter(p))
                schema = SchemaBuilder.OrNull(schema);

            if (p.IsOptional)
                schema["default"] = DefaultValueNode(p);

            JsonObject parameter = new()
            {
                ["name"] = p.Name,
                ["required"] = !p.IsOptional,
                ["schema"] = schema,
            };

            if (p.GetCustomAttribute<JsonRpcParameterAttribute>()?.Description is { Length: > 0 } description)
                parameter["description"] = description;

            parameters.Add(parameter);
        }

        node["paramStructure"] = "by-position";
        node["params"] = parameters;

        if (method.Method.ReturnType == typeof(void))
            return;

        JsonObject result = _knownResultLabels.TryGetValue(method.Name, out string? resultLabel)
            ? SchemaBuilder.ForLabel(resultLabel)
            : schemas.For(_knownResultTypes.GetValueOrDefault(method.Name) ?? GetReturnType(method.Method.ReturnType), isInput: false);

        if (_nullItemResults.ContainsKey(method.Name))
            result = SchemaBuilder.WithNullItems(result);

        if (ResultCanBeNull(method.Name, method.Attribute))
            result = SchemaBuilder.OrNull(result);

        JsonObject resultNode = new() { ["name"] = "result", ["schema"] = result };

        if (string.Join(" ", new[] { method.Attribute.ResponseDescription, _nullResults.GetValueOrDefault(method.Name), _nullItemResults.GetValueOrDefault(method.Name) }
            .Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } resultDescription)
            resultNode["description"] = resultDescription;

        node["result"] = resultNode;
    }

    // As RpcModuleProvider.IsNullableParameter decides it
    private static bool IsNullableParameter(ParameterInfo parameter) =>
        parameter.ParameterType.IsValueType
            ? Nullable.GetUnderlyingType(parameter.ParameterType) is not null
            : parameter.GetCustomAttribute<NullableAttribute>() is { NullableFlags: [2, ..] };

    /// <summary>
    /// Builds JSON Schemas from the same serializer contracts and labels the Markdown reference uses.
    /// </summary>
    /// <remarks>
    /// The reader accepts null in members the writer never writes as null, so a type whose request form differs
    /// has a separate <c>Input</c> component, and responses keep the writer's form.
    /// </remarks>
    private sealed class SchemaBuilder
    {
        private readonly Dictionary<string, string> _outputNames = [with(StringComparer.Ordinal)];
        private readonly Dictionary<string, string> _inputNames = [with(StringComparer.Ordinal)];

        private const string SchemaRef = "#/components/schemas/";

        public JsonObject Components { get; } = [];

        // A schema without a type or reference, such as a label-only union, already admits null
        public static JsonObject OrNull(JsonObject schema) =>
            schema.ContainsKey("type") || schema.ContainsKey("$ref") || schema.ContainsKey("oneOf") || schema.ContainsKey("anyOf")
                ? new() { ["oneOf"] = new JsonArray(schema, new JsonObject { ["type"] = "null" }) }
                : schema;

        // An array whose items may also be null; ValidateOverrides keeps null-item entries to arrays
        public static JsonObject WithNullItems(JsonObject schema)
        {
            JsonObject items = schema["items"] as JsonObject ?? throw new InvalidOperationException($"No array items to admit null in: {schema.ToJsonString()}");
            schema.Remove("items");
            schema["items"] = OrNull(items);

            return schema;
        }

        public JsonObject For(Type type, Type? converterType = null, bool isInput = false)
        {
            if (type.IsByRef && type.GetElementType() is { } elementType)
                type = elementType;

            type = Nullable.GetUnderlyingType(type) ?? type;

            if (type == typeof(TraceCallManyRequest))
                return ForTraceCallMany();

            if (type == typeof(BlockTransactions))
                return ForBlockTransactions(isInput);

            string label = GetJsonTypeName(type, converterType);

            if (!label.Equals(_objectTypeName, StringComparison.Ordinal))
            {
                bool hasOwnLabel = (converterType is not null && _knownConverterTypeNames.ContainsKey(converterType)) ||
                    _knownTypeNames.ContainsKey(type);

                if (!hasOwnLabel && TryGetEnumerableItemType(type, out Type? itemType, out bool isDictionary))
                {
                    // A converter on a collection of objects writes its items, as the Markdown reference reads it
                    Type? itemConverter = converterType is not null && ConverterValueType(converterType) == itemType ? converterType : null;

                    return isDictionary
                        ? new JsonObject { ["type"] = "object", ["additionalProperties"] = For(itemType!, itemConverter, isInput) }
                        : new JsonObject { ["type"] = "array", ["items"] = For(itemType!, itemConverter, isInput) };
                }

                return ForLabel(label);
            }

            if (IsOpaqueJson(type))
                return [];

            string objectName = GetObjectTypeName(type, converterType);
            JsonObject reference = new() { ["$ref"] = SchemaRef + GetComponent(type, converterType, objectName, isInput) };

            if (objectName.StartsWith("array of", StringComparison.Ordinal))
                return new JsonObject { ["type"] = "array", ["items"] = reference };

            // A one-value enum rather than const, which draft-04 validators ignore
            if (objectName.StartsWith("`false`", StringComparison.Ordinal))
                return new JsonObject { ["oneOf"] = new JsonArray(new JsonObject { ["enum"] = new JsonArray(false) }, reference) };

            if (GetShapeConverter(type, converterType) is { } shapeConverter && _anyValueConverters.Contains(shapeConverter))
                return new JsonObject { ["anyOf"] = new JsonArray(reference, new JsonObject()), ["description"] = PlainLabel(objectName) };

            return reference;
        }

        // BlockTransactionsConverter writes an array of hashes, or of the transactions when full transactions are requested
        private JsonObject ForBlockTransactions(bool isInput) => new()
        {
            ["anyOf"] = new JsonArray(
                new JsonObject { ["type"] = "array", ["items"] = For(typeof(Hash256)) },
                new JsonObject { ["type"] = "array", ["items"] = For(typeof(TransactionForRpc), isInput: isInput) }),
            ["description"] = PlainLabel(_knownTypeNames[typeof(BlockTransactions)]),
        };

        // TraceCallManyRequest.ReadJson reads an array of [transaction, trace types] pairs, or a string holding it as JSON
        private JsonObject ForTraceCallMany()
        {
            int maxCalls = (int)(typeof(TraceCallManyRequest).GetField("MaxCallCount", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new MissingFieldException(nameof(TraceCallManyRequest), "MaxCallCount")).GetRawConstantValue()!;
            JsonObject calls = new()
            {
                ["type"] = "array",
                ["maxItems"] = maxCalls,
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonArray(For(typeof(TransactionForRpc), isInput: true), new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }),
                    ["minItems"] = 2,
                    ["maxItems"] = 2,
                },
            };

            return new JsonObject
            {
                ["anyOf"] = new JsonArray(calls, new JsonObject { ["type"] = "string", ["description"] = "the same array as JSON text" }),
                ["description"] = $"array of up to {maxCalls} [transaction, array of trace types] pairs, or the same array as JSON text",
            };
        }

        private string GetComponent(Type type, Type? converterType, string objectName, bool isInput)
        {
            // A converter with its own members writes a different object than the type's, so it is its own schema
            Type keyType = converterType is not null && (_knownConverterMembers.ContainsKey(converterType) || _knownConverterWireTypes.ContainsKey(converterType))
                ? converterType
                : type;
            string key = keyType.FullName ?? keyType.Name;

            if ((isInput ? _inputNames : _outputNames).TryGetValue(key, out string? name))
                return name;

            if (!isInput)
            {
                name = UniqueName(keyType == type ? GetComponentName(type) : GetConverterComponentName(keyType));
                _outputNames[key] = name;
                BuildComponent(name, type, converterType, objectName, isInput: false);

                return name;
            }

            string outputName = GetComponent(type, converterType, objectName, isInput: false);
            string inputName = UniqueName($"{outputName}Input");
            _inputNames[key] = inputName;
            JsonObject input = BuildComponent(inputName, type, converterType, objectName, isInput: true);

            // Only a member reached through this component refers to it while it is built, which makes it differ
            // from the response form, so dropping an identical one leaves no reference behind
            input["title"] = outputName;

            if (JsonNode.DeepEquals(input, Components[outputName]))
            {
                Components.Remove(inputName);
                _inputNames[key] = outputName;

                return outputName;
            }

            input["title"] = inputName;

            return inputName;
        }

        /// <exception cref="InvalidOperationException">The converter has no component name.</exception>
        private static string GetConverterComponentName(Type converterType) =>
            _converterComponentNames.TryGetValue(converterType, out string? name)
                ? name
                : throw new InvalidOperationException($"No OpenRPC component name for the object {converterType.Name} writes: add one to _converterComponentNames");

        private string UniqueName(string name)
        {
            string unique = name;

            for (int i = 2; Components.ContainsKey(unique); i++)
                unique = $"{name}{i}";

            return unique;
        }

        private JsonObject BuildComponent(string name, Type type, Type? converterType, string objectName, bool isInput)
        {
            // Registered before its members, so a member that refers back to it gets the reference
            JsonObject schema = new() { ["title"] = name };
            Components[name] = schema;

            // The converter reads and writes the concrete type of the transaction, so the base is the union of them;
            // anyOf, as the types share members and an input may omit `type`
            if (IsPolymorphicTransaction(type))
            {
                schema["description"] = $"A transaction, {DescribeTxTypes(type, isInput)}.";
                schema["anyOf"] = new JsonArray([.. GetTxVariants(type).Select(v =>
                    (JsonNode)new JsonObject { ["$ref"] = SchemaRef + GetComponent(v.Type, null, _objectTypeName, isInput) })]);

                return schema;
            }

            schema["type"] = "object";

            TxVariant? variant = !type.IsAbstract && typeof(TransactionForRpc).IsAssignableFrom(type)
                ? GetTxVariants(typeof(TransactionForRpc)).FirstOrDefault(v => v.Type == type)
                : null;

            if (variant is not null)
            {
                schema["description"] = $"Transaction type {variant.Label}.";

                if (variant.Chain is not null)
                    schema["x-nethermind-chain"] = variant.Chain;
            }
            else if (!objectName.Equals(_objectTypeName, StringComparison.Ordinal) && !objectName.StartsWith("array of", StringComparison.Ordinal))
                schema["description"] = PlainLabel(objectName);

            JsonObject properties = [];

            IEnumerable<(string Name, Type Type, Type? Converter, bool CanBeNull, bool IsWriteOnly, bool IsAlwaysWritten)> members = variant is not null
                ? GetTxVariantMembers(variant, isInput).Select(m => (m.Name, m.Type, m.Converter, m.CanBeNull || m.CanBeReadNull, m.IsWriteOnly, m.IsAlwaysWritten))
                : GetSerializedMembers(type, converterType).Select(m => (m.Name, m.Type, m.Converter, m.CanBeNull || (isInput && m.CanBeReadNull), false, m.IsAlwaysWritten));
            JsonArray required = [];

            foreach ((string memberName, Type memberType, Type? memberConverter, bool canBeNull, bool isWriteOnly, bool isAlwaysWritten) in members)
            {
                JsonObject memberSchema = For(memberType, memberConverter, isInput);
                memberSchema = _nullItemMembers.Contains((type, memberName)) ? WithNullItems(memberSchema) : memberSchema;
                memberSchema = canBeNull ? OrNull(memberSchema) : memberSchema;

                // Read, such as the `data` alias of `input`, but never written
                if (isWriteOnly)
                    memberSchema["writeOnly"] = true;

                // A response states its own type, so a type without its fields matches no variant; input keeps the inference.
                // A one-value enum rather than const, which draft-04 validators ignore
                if (!isInput && variant is not null && memberName == "type")
                    memberSchema["enum"] = new JsonArray($"0x{(byte)variant.TxType:x}");

                properties[memberName] = memberSchema;

                // The reader takes an object without any of its members
                if (!isInput && isAlwaysWritten)
                    required.Add(memberName);
            }

            schema["properties"] = properties;

            if (required.Count != 0)
                schema["required"] = required;

            return schema;
        }

        /// <summary>
        /// Removes the response forms built only to compare request forms with, and names a request form whose response
        /// form is gone after its type.
        /// </summary>
        public void RemoveUnreferenced(JsonArray methods)
        {
            HashSet<string> referenced = [with(StringComparer.Ordinal)];
            Stack<JsonNode?> roots = new([methods]);

            while (roots.TryPop(out JsonNode? root))
            {
                foreach (JsonObject node in Objects(root))
                {
                    if (node["$ref"] is JsonValue reference && referenced.Add(reference.GetValue<string>()[SchemaRef.Length..]))
                        roots.Push(Components[reference.GetValue<string>()[SchemaRef.Length..]]);
                }
            }

            Dictionary<string, string> renames = [with(StringComparer.Ordinal)];

            foreach ((string key, string outputName) in _outputNames)
            {
                if (!referenced.Contains(outputName) && _inputNames.TryGetValue(key, out string? inputName) && inputName != outputName)
                    renames[inputName] = outputName;
            }

            KeyValuePair<string, JsonNode?>[] kept = [.. Components.Where(c => referenced.Contains(c.Key))];
            Components.Clear();

            foreach ((string name, JsonNode? schema) in kept)
            {
                string newName = renames.GetValueOrDefault(name, name);
                schema!["title"] = newName;
                Components[newName] = schema;
            }

            if (renames.Count == 0)
                return;

            foreach (JsonObject node in Objects(methods).Concat(Objects(Components)))
            {
                if (node["$ref"] is JsonValue reference && renames.TryGetValue(reference.GetValue<string>()[SchemaRef.Length..], out string? newName))
                    node["$ref"] = SchemaRef + newName;
            }
        }

        private static IEnumerable<JsonObject> Objects(JsonNode? root)
        {
            Stack<JsonNode?> pending = new([root]);

            while (pending.TryPop(out JsonNode? node))
            {
                if (node is JsonObject obj)
                {
                    yield return obj;

                    foreach (KeyValuePair<string, JsonNode?> property in obj)
                        pending.Push(property.Value);
                }
                else if (node is JsonArray array)
                {
                    foreach (JsonNode? item in array)
                        pending.Push(item);
                }
            }
        }

        private static string GetComponentName(Type type)
        {
            if (!type.IsGenericType)
                return type.Name;

            string name = type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)];

            return $"{name}Of{string.Join("And", type.GetGenericArguments().Select(GetComponentName))}";
        }

        internal static JsonObject ForLabel(string label)
        {
            if (_labelPatterns.TryGetValue(label, out string? pattern))
                return new JsonObject { ["type"] = "string", ["pattern"] = pattern, ["description"] = PlainLabel(label) };

            switch (label)
            {
                case "_string_":
                    return new JsonObject { ["type"] = "string" };
                case "_integer_":
                    return new JsonObject { ["type"] = "integer" };
                case "_number_":
                    return new JsonObject { ["type"] = "number" };
                case "_boolean_":
                    return new JsonObject { ["type"] = "boolean" };
            }

            // An array of one form, such as `array of _string_ (hash)`; a label that goes on is a union the description carries
            if (label.StartsWith("array of ", StringComparison.Ordinal) && label["array of ".Length..] is { } item &&
                !item.Contains(", ", StringComparison.Ordinal) && !item.Contains(" or ", StringComparison.Ordinal))
                return new JsonObject { ["type"] = "array", ["items"] = ForLabel(item), ["description"] = PlainLabel(label) };

            // A map of one form, such as `map of address to array of _string_ (32-byte hex data)`, its keys named by the label
            if (label.StartsWith("map of ", StringComparison.Ordinal) && MapValue(label["map of ".Length..]) is { } value && IsStructural(value))
                return new JsonObject { ["type"] = "object", ["additionalProperties"] = ForLabel(value), ["description"] = PlainLabel(label) };

            if (label.StartsWith(StateChangeLabel, StringComparison.Ordinal) && label[StateChangeLabel.Length..] is { } changed && IsExactForm(changed))
                return ForStateChange(changed, PlainLabel(label));

            // A single string form with a note, such as `_string_ (decimal integer)`
            if (label.StartsWith("_string_ (", StringComparison.Ordinal) && label.EndsWith(')') &&
                label.IndexOf('_', "_string_".Length) < 0)
                return new JsonObject { ["type"] = "string", ["description"] = PlainLabel(label) };

            // A union of two exact forms, such as `_integer_ or _string_ (hex integer)`
            if (label.Split(" or ") is [{ } first, { } second] && IsExactForm(first) && IsExactForm(second))
                return new JsonObject { ["anyOf"] = new JsonArray(ForLabel(first), ForLabel(second)), ["description"] = PlainLabel(label) };

            // A union or a composite form the label describes
            return new JsonObject { ["description"] = PlainLabel(label) };
        }

        private static string MapValue(string map)
        {
            int to = map.IndexOf(" to ", StringComparison.Ordinal);

            return to > 0 && map.AsSpan(0, to).IndexOfAny('_', '`') < 0 ? map[(to + " to ".Length)..] : map;
        }

        private static bool IsStructural(string label) =>
            IsExactForm(label) ||
            (label.StartsWith("array of ", StringComparison.Ordinal) && IsExactForm(label["array of ".Length..])) ||
            (label.StartsWith(StateChangeLabel, StringComparison.Ordinal) && IsExactForm(label[StateChangeLabel.Length..]));

        // ParityAccountStateChangeJsonConverter writes `"="`, or an object holding only the one change
        private static JsonObject ForStateChange(string value, string description)
        {
            static JsonObject Only(string name, JsonNode schema) => new()
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { [name] = schema },
                ["required"] = new JsonArray(name),
                ["additionalProperties"] = false,
            };

            JsonObject fromTo = new()
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["from"] = ForLabel(value), ["to"] = ForLabel(value) },
                ["required"] = new JsonArray("from", "to"),
                ["additionalProperties"] = false,
            };

            return new JsonObject
            {
                ["oneOf"] = new JsonArray(new JsonObject { ["enum"] = new JsonArray("=") }, Only("+", ForLabel(value)), Only("-", ForLabel(value)), Only("*", fromTo)),
                ["description"] = description,
            };
        }

        private static bool IsExactForm(string label) =>
            _labelPatterns.ContainsKey(label) || label is "_string_" or "_integer_" or "_number_" or "_boolean_";

        private static string PlainLabel(string label) => label
            .Replace("_string_", "string", StringComparison.Ordinal)
            .Replace("_integer_", "integer", StringComparison.Ordinal)
            .Replace("_number_", "number", StringComparison.Ordinal)
            .Replace("_boolean_", "boolean", StringComparison.Ordinal)
            .Replace("_object_", "object", StringComparison.Ordinal);
    }
}
