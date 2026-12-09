// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Subscribe;
using Spectre.Console;
using System.Reflection;
using System.Text.Json;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    internal const string GeneratedJsonWriterInterface = "Nethermind.Serialization.Json.IGeneratedJsonWriter";

    /// <summary>
    /// A JSON-RPC method as declared by an RPC module interface.
    /// </summary>
    /// <param name="Module">The module type, as enabled with <c>JsonRpc.EnabledModules</c>, lowercased.</param>
    /// <param name="Page">The namespace page the method is documented on.</param>
    /// <param name="Chain">The chain whose networks alone register the declaring module, if any.</param>
    /// <param name="IsVariant">Whether another module declares a method of the same name that is documented first.</param>
    internal sealed record RpcMethod(
        string Name,
        string Module,
        string Page,
        MethodInfo Method,
        JsonRpcMethodAttribute Attribute,
        string? Chain,
        bool IsVariant)
    {
        public string Heading => IsVariant ? $"{Name} ({Chain})" : Name;
    }

    /// <summary>
    /// Gets the methods of every RPC module interface in the Nethermind assemblies, with the declarations of a name
    /// outside chain-specific assemblies first.
    /// </summary>
    internal static IReadOnlyList<RpcMethod> GetMethods()
    {
        List<RpcMethod> declarations = [];

        foreach (Type type in NethermindAssemblies.GetTypes()
            .Where(t => t.IsInterface && typeof(IRpcModule).IsAssignableFrom(t)))
        {
            // The base module interfaces declare no module type
            if (type.GetCustomAttribute<RpcModuleAttribute>() is not { } moduleAttr)
                continue;

            string module = moduleAttr.ModuleType.ToLowerInvariant();
            // The subscription methods are documented with the `eth` methods they subscribe to
            string page = type == typeof(ISubscribeRpcModule) ? "eth" : module;
            string? chain = _chainAssemblies.GetValueOrDefault(type.Assembly.GetName().Name!);

            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public).Where(m => !m.IsSpecialName))
            {
                JsonRpcMethodAttribute? attr = method.GetCustomAttribute<JsonRpcMethodAttribute>();

                if (attr is null)
                    AnsiConsole.MarkupLine($"[yellow]{method.Name} has no JsonRpcMethod attribute[/]");

                declarations.Add(new(method.Name, module, page, method, attr ?? new JsonRpcMethodAttribute(), chain, false));
            }
        }

        return declarations
            .GroupBy(m => m.Name, StringComparer.Ordinal)
            .SelectMany(g => g
                .OrderBy(m => m.Chain is not null)
                .ThenBy(m => m.Chain, StringComparer.Ordinal)
                .ThenBy(m => m.Method.DeclaringType!.FullName, StringComparer.Ordinal)
                .Select((m, i) => m with { IsVariant = i > 0 }))
            .OrderBy(m => m.Page, StringComparer.Ordinal)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.IsVariant)
            .ToList();
    }

    /// <summary>
    /// Gets every method name the hand-written tables are keyed by, with the table.
    /// </summary>
    internal static IEnumerable<(string Table, string Method)> GetMethodOverrides() =>
    [
        .. _engineVersionNotes.Keys.Select(m => (nameof(_engineVersionNotes), m)),
        .. _pendingRejectingMethods.Select(m => (nameof(_pendingRejectingMethods), m)),
        .. _methodRequirements.Keys.Select(m => (nameof(_methodRequirements), m)),
        .. _knownResultTypes.Keys.Select(m => (nameof(_knownResultTypes), m)),
        .. _knownResultLabels.Keys.Select(m => (nameof(_knownResultLabels), m)),
        .. _nullResults.Keys.Select(m => (nameof(_nullResults), m)),
        .. _nullItemResults.Keys.Select(m => (nameof(_nullItemResults), m)),
        .. _nonNullItemResults.Select(m => (nameof(_nonNullItemResults), m)),
        .. _rawJsonParameters.Select(p => (nameof(_rawJsonParameters), p.Method)),
    ];

    /// <summary>
    /// Fails when an entry of the hand-written tables no longer matches what the Nethermind assemblies declare,
    /// so a renamed or removed method, parameter, namespace, assembly, member, or config option is not skipped silently,
    /// and when a method the tables must cover has no entry.
    /// </summary>
    internal static void ValidateOverrides(IReadOnlyList<RpcMethod> methods)
    {
        List<string> stale = [];
        Dictionary<string, RpcMethod> byName = methods.Where(m => !m.IsVariant).ToDictionary(m => m.Name, StringComparer.Ordinal);
        HashSet<string> pages = [.. methods.Select(m => m.Page)];
        HashSet<string> assemblies = [.. NethermindAssemblies.GetAssemblies().Select(a => a.GetName().Name!)];

        stale.AddRange(GetMethodOverrides().Where(o => !byName.ContainsKey(o.Method)).Select(o => $"{o.Table}: method {o.Method}"));

        // Chain-specific variants validate their own payload classes, so only the shared methods take a note
        HashSet<string> versionedFamilies = [.. _engineVersionNotes.Keys.Select(m => VersionSuffix().Replace(m, string.Empty))];

        foreach (RpcMethod method in byName.Values)
        {
            bool hasNote = _engineVersionNotes.ContainsKey(method.Name);

            if (hasNote && method.Chain is not null)
                stale.Add($"{nameof(_engineVersionNotes)}: {method.Name} is declared for {method.Chain} only");
            else if (!hasNote && method.Chain is null && VersionSuffix().IsMatch(method.Name) &&
                versionedFamilies.Contains(VersionSuffix().Replace(method.Name, string.Empty)))
                stale.Add($"{nameof(_engineVersionNotes)}: {method.Name} has no note");

            if (HasNullableResultItems(method.Method) && !_nullItemResults.ContainsKey(method.Name) && !_nonNullItemResults.Contains(method.Name))
                stale.Add($"{nameof(_nullItemResults)}: {method.Name} declares nullable result items without a note");
        }

        foreach (string method in _pendingRejectingMethods.Where(byName.ContainsKey))
        {
            if (!GetJsonParameters(byName[method].Method).Any(p => (Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType) == typeof(BlockParameter)))
                stale.Add($"{nameof(_pendingRejectingMethods)}: {method} has no block parameter");
        }

        foreach ((string method, string parameter) in _rawJsonParameters)
        {
            if (byName.TryGetValue(method, out RpcMethod? info) && !GetJsonParameters(info.Method).Any(p => p.Name == parameter && p.ParameterType == typeof(string)))
                stale.Add($"{nameof(_rawJsonParameters)}: {method}({parameter})");
        }

        // The result and parameter tables are keyed by name, so they apply to each chain-specific variant too, which must
        // keep the result or parameters they were written for
        ILookup<string, RpcMethod> variants = methods.Where(m => m.IsVariant).ToLookup(m => m.Name, StringComparer.Ordinal);
        HashSet<string> resultTables = [nameof(_knownResultTypes), nameof(_knownResultLabels), nameof(_nullResults), nameof(_nullItemResults), nameof(_nonNullItemResults)];
        HashSet<string> parameterTables = [nameof(_pendingRejectingMethods), nameof(_rawJsonParameters)];

        foreach ((string table, string method) in GetMethodOverrides().Where(o => byName.ContainsKey(o.Method)))
        {
            MethodInfo primary = byName[method].Method;

            foreach (RpcMethod variant in variants[method])
            {
                if (resultTables.Contains(table) && GetReturnType(variant.Method.ReturnType) != GetReturnType(primary.ReturnType))
                    stale.Add($"{table}: {method} has a {variant.Chain} variant with another result type");
                else if (parameterTables.Contains(table) &&
                    !GetJsonParameters(variant.Method).Select(p => (p.Name, p.ParameterType)).SequenceEqual(GetJsonParameters(primary).Select(p => (p.Name, p.ParameterType))))
                    stale.Add($"{table}: {method} has a {variant.Chain} variant with other parameters");
            }
        }

        // A null-item entry changes only an array, so one whose result or member is no longer an array would be dropped silently
        foreach (string method in _nullItemResults.Keys.Where(byName.ContainsKey))
        {
            string label = _knownResultLabels.GetValueOrDefault(method)
                ?? GetJsonTypeName(_knownResultTypes.GetValueOrDefault(method) ?? GetReturnType(byName[method].Method.ReturnType));

            if (!label.StartsWith(ArrayOf, StringComparison.Ordinal))
                stale.Add($"{nameof(_nullItemResults)}: {method} returns no array");
        }

        stale.AddRange(_nullItemMembers.Where(m => !IsArrayMember(m.Type, m.Member)).Select(m => $"{nameof(_nullItemMembers)}: {m.Type.Name}.{m.Member} is no array member"));

        stale.AddRange(_namespaceRequirements.Keys.Where(ns => !pages.Contains(ns)).Select(ns => $"{nameof(_namespaceRequirements)}: namespace {ns}"));
        stale.AddRange(_chainAssemblies.Keys.Where(a => !assemblies.Contains(a)).Select(a => $"{nameof(_chainAssemblies)}: assembly {a}"));
        stale.AddRange(_descriptionCorrections
            .Where(c => !methods.Any(m => m.Attribute.Description?.Contains(c.Sentence, StringComparison.Ordinal) == true))
            .Select(c => $"{nameof(_descriptionCorrections)}: \"{c.Sentence}\""));

        foreach ((string table, Dictionary<Type, string[]> members) in new[]
            { (nameof(_knownConverterNullMembers), _knownConverterNullMembers), (nameof(_knownConverterOmittedMembers), _knownConverterOmittedMembers) })
        {
            foreach ((Type key, string[] names) in members)
            {
                HashSet<string> known = [.. _knownConverterMembers.GetValueOrDefault(key, []).Select(m => m.Name)];
                stale.AddRange(names.Where(n => !known.Contains(n)).Select(n => $"{table}: {key.Name}.{n}"));
            }
        }

        // The probe names number and boolean output before the label is consulted, so such an entry never applies
        foreach ((Type converterType, string label) in _knownConverterTypeNames)
        {
            if (TryProbeScalarKind(converterType, out JsonTokenType token) && token is not JsonTokenType.String)
                stale.Add($"{nameof(_knownConverterTypeNames)}: {converterType.Name} = {label} is unreachable, the probe names it {token}");
        }

        // The Markdown reference states the other value through the object's label
        stale.AddRange(_anyValueConverters.Where(c => !_knownConverterObjectNames.ContainsKey(c)).Select(c => $"{nameof(_anyValueConverters)}: {c.Name} has no object label"));

        // Config options the hand-written notes name, such as `JsonRpc.EnginePort`
        Dictionary<string, Type> configs = NethermindAssemblies.GetExportedTypes()
            .Where(t => t.IsInterface && typeof(Nethermind.Config.IConfig).IsAssignableFrom(t) && t.Name.EndsWith("Config", StringComparison.Ordinal))
            .ToDictionary(t => t.Name[1..^"Config".Length], StringComparer.Ordinal);
        IEnumerable<string> notes = [
            EngineEndpointNote, _blockNumberIfNotStrict, OtsStoredTraces(string.Empty), AuthenticationNote(string.Empty, string.Empty),
            .. _namespaceRequirements.Values.Select(r => r.Text), .. _methodRequirements.Values, .. _engineVersionNotes.Values];

        foreach (System.Text.RegularExpressions.Match option in notes.SelectMany(n => ConfigOptionPattern().Matches(n)))
        {
            if (!configs.TryGetValue(option.Groups[1].Value, out Type? config) || config.GetProperty(option.Groups[2].Value) is null)
                stale.Add($"config option {option.Value}");
        }

        if (stale.Count != 0)
            throw new InvalidOperationException($"Stale DocGen overrides:{Environment.NewLine}{string.Join(Environment.NewLine, stale.Distinct())}");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"`([A-Z][A-Za-z]*)\.([A-Z][A-Za-z]*)`")]
    private static partial System.Text.RegularExpressions.Regex ConfigOptionPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"V[0-9]+$")]
    private static partial System.Text.RegularExpressions.Regex VersionSuffix();

    // Whether the declared result is a collection whose items are annotated nullable
    private static bool HasNullableResultItems(MethodInfo method)
    {
        NullabilityInfo result = _nullabilityContext.Create(method.ReturnParameter);

        while (result.Type.IsGenericType && (result.Type.GetGenericTypeDefinition() == typeof(Task<>) || result.Type.GetGenericTypeDefinition() == typeof(ResultWrapper<>)))
            result = result.GenericTypeArguments[0];

        NullabilityInfo? item = result.ElementType ?? (result.GenericTypeArguments is [{ } only] && TryGetEnumerableItemType(result.Type, out _, out bool isDictionary) && !isDictionary ? only : null);

        return item?.ReadState is NullabilityState.Nullable;
    }

    // Whether the type writes the member as an array
    internal static bool IsArrayMember(Type type, string member) =>
        GetSerializedMembers(type, null).Any(m => m.Name == member && GetJsonTypeName(m.Type, m.Converter).StartsWith(ArrayOf, StringComparison.Ordinal));

    internal static void Generate(string path)
    {
        path = Path.Join(path, "docs", "interacting", "json-rpc-ns");

        IReadOnlyList<RpcMethod> methods = GetMethods();
        ValidateOverrides(methods);

        foreach (string file in Directory.EnumerateFiles(path))
        {
            if (file.EndsWith(".md", StringComparison.Ordinal) &&
                // Skip eth_subscribe.md and eth_unsubscribe.md
                !file.EndsWith("subscribe.md", StringComparison.Ordinal))
            {
                File.Delete(file);
            }
        }

        int i = 0;

        foreach (IGrouping<string, RpcMethod> page in methods.GroupBy(m => m.Page))
            WriteMarkdown(path, page.Key, page.ToList(), i++);

        AnsiConsole.MarkupLine(
            $"[green]Documented[/] {methods.Count(m => !m.IsVariant)} methods and {methods.Count(m => m.IsVariant)} chain-specific variants in {i} namespaces");

        if (_guessedTypeNames.Count != 0)
            AnsiConsole.MarkupLine(
                $"[yellow]Documented from CLR shape, no serializer contract:[/] {string.Join(", ", _guessedTypeNames)}");
    }

    // The dispatcher supplies the trailing CancellationToken, so clients never send it.
    internal static ParameterInfo[] GetJsonParameters(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        return parameters is [.., { ParameterType: var lastType }] && lastType == typeof(CancellationToken) ? parameters[..^1] : parameters;
    }
}
