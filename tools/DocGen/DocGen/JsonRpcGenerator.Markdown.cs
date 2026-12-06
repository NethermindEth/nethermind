// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Subscribe;
using Spectre.Console;
using System.Reflection;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    private static void WriteMarkdown(string path, string ns, IReadOnlyList<RpcMethod> methods, int sidebarIndex)
    {
        string fileName = Path.Join(path, $"{ns}.md");
        string description = $"Reference for the {ns} JSON-RPC namespace in Nethermind {NethermindAssemblies.Version}: methods, parameters, request examples, and response formats.";

        using FileStream stream = File.Open(fileName, FileMode.Create);
        using StreamWriter file = new(stream);
        file.NewLine = "\n";

        file.WriteLine($"""
            ---
            title: {ns} namespace
            sidebar_label: {ns}
            sidebar_position: {sidebarIndex}
            description: {MdxText.YamlString(description)}
            ---

            import Tabs from "@theme/Tabs";
            import TabItem from "@theme/TabItem";

            """);

        if (ns.Equals("engine", StringComparison.Ordinal))
            file.WriteLine($"""
                {EngineEndpointNote}

                """);

        if (_namespaceRequirements.TryGetValue(ns, out (string Text, string? Link) requirement))
            file.WriteLine($"""
                {requirement.Text}{(requirement.Link is null ? null : $" {requirement.Link}")}

                """);

        file.WriteLine("""
            Request examples show parameter names as placeholders: replace each with its JSON value. See [JSON-RPC recipes](../rpc-recipes.md) for complete requests.

            """);

        foreach (RpcMethod rpcMethod in methods)
        {
            MethodInfo method = rpcMethod.Method;
            JsonRpcMethodAttribute attr = rpcMethod.Attribute;

            if (method.DeclaringType == typeof(ISubscribeRpcModule))
            {
                WriteFromFile(file, Path.Join(path, $"{method.Name}.md"));

                continue;
            }

            file.WriteLine($"""
                ### {rpcMethod.Heading}

                """);

            WriteStatus(file, rpcMethod);

            if (GetMethodDescription(attr) is { Length: > 0 } methodDescription)
                file.WriteLine($"""
                    {MdxText.Escape(methodDescription)}

                    """);

            if (_methodRequirements.TryGetValue(rpcMethod.Name, out string? methodRequirement))
                file.WriteLine($"""
                    {methodRequirement}

                    """);

            if (GetVersionNote(rpcMethod) is { } versionNote)
                file.WriteLine($"""
                    {versionNote}

                    """);

            file.WriteLine("""
                <Tabs>
                """);

            WriteParameters(file, method);
            WriteRequest(file, method, rpcMethod.Module.Equals("engine", StringComparison.Ordinal) || attr.RequiresAuthentication);
            WriteResponse(file, method, attr);

            file.WriteLine($"""
                </Tabs>

                """);
        }

        file.Close();

        AnsiConsole.MarkupLine($"[green]Generated[/] {fileName}");
    }

    private static void WriteStatus(StreamWriter file, RpcMethod rpcMethod)
    {
        JsonRpcMethodAttribute attr = rpcMethod.Attribute;
        List<string> notes = [];

        if (rpcMethod.IsVariant)
            notes.Add($"The {rpcMethod.Chain} variant of [`{rpcMethod.Name}`](#{rpcMethod.Name.ToLowerInvariant()}), registered in its place on {rpcMethod.Chain} networks.");
        else if (rpcMethod.Chain is not null)
            notes.Add($"Available on {rpcMethod.Chain} networks only.");

        // JsonRpcContext authenticates IPC and JWT URLs: the engine URL serves EngineEnabledModules, JsonRpcUrl.Parse leaves
        // a `no-auth` entry unauthenticated, and JsonRpcUrlCollection skips an engine entry while the engine URL is set
        if (attr.RequiresAuthentication)
            notes.Add($"Requires an authenticated connection: the Engine API port with `{rpcMethod.Module}` added to `JsonRpc.EngineEnabledModules` and a [JWT](../engine-api.md#jwt), or IPC with `{rpcMethod.Module}` enabled. " +
                $"An `AdditionalRpcUrls` entry listing both `engine` and `{rpcMethod.Module}` also works with a JWT, unless it ends in `no-auth`; such an entry is skipped while `JsonRpc.EnginePort` is set and `JsonRpc.EngineHost` is not blank.");

        if (attr.Availability != RpcEndpoint.All)
            notes.Add($"Available over {DescribeEndpoints(attr.Availability)} only.");

        if (!attr.IsImplemented)
            file.WriteLine("""
                :::caution Not implemented
                Nethermind declares this method but marks it as not implemented.
                :::

                """);

        if (notes.Count != 0)
            file.WriteLine($"""
                _{string.Join(" ", notes)}_

                """);
    }

    internal static string DescribeEndpoints(RpcEndpoint endpoints) =>
        string.Join(" and ", new[] { (RpcEndpoint.Http, "HTTP"), (RpcEndpoint.Ws, "WebSocket"), (RpcEndpoint.IPC, "IPC") }
            .Where(e => endpoints.HasFlag(e.Item1))
            .Select(e => e.Item2));

    private static void WriteParameters(StreamWriter file, MethodInfo method)
    {
        ParameterInfo[] parameters = GetJsonParameters(method);

        if (parameters.Length == 0)
            return;

        file.WriteLine($"""
            <TabItem value="params" label="Parameters">

            """);

        int i = 1;

        foreach (ParameterInfo p in parameters)
        {
            JsonRpcParameterAttribute? attr = p.GetCustomAttribute<JsonRpcParameterAttribute>();

            file.Write($"{i++}. `{p.Name}`: ");

            if (GetParameterLabel(method.Name, p) is { } label)
                file.WriteLine(label);
            else
                WriteExpandedType(file, p.ParameterType, 2, converterType: attr?.ConverterType);

            string? description = string.IsNullOrWhiteSpace(attr?.Description) ? null : MdxText.Escape(attr.Description.Trim());
            // Some descriptions already state the default
            bool statesDefault = description?.Contains("default", StringComparison.OrdinalIgnoreCase) == true;
            string note = string.Join(" ", new[]
            {
                p.IsOptional && !statesDefault ? $"Optional, defaults to `{FormatDefaultValue(p)}`." : null,
                description,
            }.Where(s => s is not null));

            if (note.Length != 0)
                file.WriteLine($"""

                       {note}
                    """);

            file.WriteLine();
        }

        file.WriteLine("""

            </TabItem>
            """);
    }

    private static string FormatDefaultValue(ParameterInfo parameter) => DefaultValueNode(parameter)?.ToJsonString() ?? "null";

    private static void WriteRequest(StreamWriter file, MethodInfo method, bool authenticated)
    {
        string parameters = string.Join(", ", GetJsonParameters(method).Select(p => p.Name));
        // The Engine API endpoint of the preset configurations, which authenticates every request
        string endpoint = authenticated
            ? """
              localhost:8551 \
                -H "Authorization: Bearer $JWT" \
              """
            : "localhost:8545 \\";

        file.WriteLine($$"""
            <TabItem value="request" label="Request" default>

            ```bash
            curl {{endpoint}}
              -X POST \
              -H "Content-Type: application/json" \
              --data '{
                  "jsonrpc": "2.0",
                  "id": 0,
                  "method": "{{method.Name}}",
                  "params": [{{parameters}}]
                }'
            ```

            </TabItem>
            """);
    }

    private static void WriteResponse(StreamWriter file, MethodInfo method, JsonRpcMethodAttribute attr)
    {
        if (method.ReturnType == typeof(void))
            return;

        file.WriteLine("""
            <TabItem value="response" label="Response">

            """);

        if (!string.IsNullOrEmpty(attr.ResponseDescription))
            file.WriteLine($"""
                {attr.ResponseDescription}

                """);

        file.Write("""
            ```json
            {
              "jsonrpc": "2.0",
              "id": 0,
              "result": result
            }
            ```
            
            `result`: 
            """);

        if (_knownResultLabels.TryGetValue(method.Name, out string? resultLabel))
            file.WriteLine(resultLabel);
        else
            WriteExpandedType(file, _knownResultTypes.GetValueOrDefault(method.Name) ?? GetReturnType(method.ReturnType), documentNull: true);

        string nullNote = string.Join(" ", new[]
        {
            _nullResults.GetValueOrDefault(method.Name) ?? (attr.ResultCanBeNull ? "`result` may be `null` in a successful response." : null),
            _nullItemResults.GetValueOrDefault(method.Name),
        }.Where(s => s is not null));

        if (nullNote.Length != 0)
            file.WriteLine($"""

                {nullNote}
                """);

        file.WriteLine("""
            
            </TabItem>
            """);
    }

    private const string ArrayOf = "array of ";

    private static string WithNullItems(string arrayLabel) =>
        arrayLabel.StartsWith(ArrayOf, StringComparison.Ordinal) ? $"{ArrayOf}({arrayLabel[ArrayOf.Length..]} or `null`)" : arrayLabel;

    private static void WriteExpandedType(StreamWriter file, Type type, int indentation = 0, bool omitTypeName = false, IEnumerable<string?>? parentTypes = null, Type? converterType = null, bool documentNull = false)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        parentTypes ??= new List<string>();

        // A converter with its own members writes a different object than the type's, so it is its own node
        string? nodeName = converterType is not null && (_knownConverterMembers.ContainsKey(converterType) || _knownConverterWireTypes.ContainsKey(converterType))
            ? converterType.FullName
            : type.FullName;

        if (parentTypes.Any(a => nodeName?.Equals(a, StringComparison.Ordinal) ?? false))
        {
            file.WriteLine($"{Indent(indentation + 2)}<!--[circular ref]-->");

            return;
        }

        string jsonType = GetJsonTypeName(type);

        if (!jsonType.Equals(_objectTypeName, StringComparison.Ordinal))
        {
            if (TryGetEnumerableItemType(type, out Type? itemType, out bool isDictionary))
            {
                file.Write($"{(isDictionary ? "map" : "array")} of ");

                WriteExpandedType(file, itemType!, documentNull: documentNull);
            }
            else
                file.WriteLine(jsonType);

            return;
        }

        if (!omitTypeName)
            file.WriteLine(GetObjectTypeName(type, converterType));

        if (IsOpaqueJson(type))
            return;

        // A transaction base documents the members of every concrete type its converter reads or writes
        bool isInput = !documentNull;
        IEnumerable<(string Name, Type Type, Type? Converter, bool CanBeNull, bool CanBeOmitted, string? Note)> members = IsPolymorphicTransaction(type)
            ? GetTxMembers(type, isInput).Select(m => (m.Name, m.Type, m.Converter, m.CanBeNull, m.CanBeOmitted, DescribeTxMemberTypes(type, m, isInput)))
            : GetSerializedMembers(type, converterType).Select(m => (m.Name, m.Type, m.Converter, m.CanBeNull, m.CanBeOmitted, (string?)null));

        foreach ((string name, Type memberType, Type? memberConverter, bool canBeNull, bool canBeOmitted, string? note) in members)
        {
            string memberJsonType = GetJsonTypeName(memberType, memberConverter);
            bool isObject = memberJsonType.Equals(_objectTypeName, StringComparison.Ordinal);
            Type? itemType = null;
            bool isObjectCollection = !isObject && memberJsonType.Contains($" of {_objectTypeName}", StringComparison.Ordinal) &&
                TryGetEnumerableItemType(memberType, out itemType, out bool _);
            string memberTypeName = isObject ? GetObjectTypeName(memberType, memberConverter) : memberJsonType;

            if (isObjectCollection && memberJsonType.EndsWith(_objectTypeName, StringComparison.Ordinal))
                memberTypeName = memberJsonType[..^_objectTypeName.Length] + GetObjectTypeName(itemType!, memberConverter);

            if (_nullItemMembers.Contains((type, name)))
                memberTypeName = WithNullItems(memberTypeName);

            file.WriteLine($"{Indent(indentation + 2)}- `{name}`: {(documentNull && canBeOmitted ? "optional " : string.Empty)}{memberTypeName}{(documentNull && canBeNull ? " or `null`" : string.Empty)}");

            // Continues the item's paragraph, keeping its first line in the `name`: type form
            if (note is not null)
                file.WriteLine($"{Indent(indentation + 4)}{note}");

            if (isObject)
                WriteExpandedType(file, memberType, indentation + 2, true, parentTypes.Append(nodeName), memberConverter, documentNull);
            else if (isObjectCollection)
                // A converter on a collection of objects writes its items
                WriteExpandedType(file, itemType!, indentation + 2, true, parentTypes.Append(nodeName), memberConverter, documentNull);
        }
    }

    private static void WriteFromFile(StreamWriter file, string fileName)
    {
        file.Flush();

        using FileStream sourceFile = File.OpenRead(fileName);

        try
        {
            sourceFile.CopyTo(file.BaseStream);
        }
        catch (Exception)
        {
            AnsiConsole.WriteLine($"[red]Failed copying from[/] {fileName}");
        }
    }

    private static string Indent(int depth) => string.Empty.PadLeft(depth, ' ');
}
