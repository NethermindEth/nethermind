// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Nethermind.Core;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    /// <summary>
    /// A concrete transaction type that the converter of an abstract transaction base reads and writes for its <c>type</c>.
    /// </summary>
    /// <param name="Discriminators">The JSON names of the members the type declares that select it when reading.</param>
    private sealed record TxVariant(TxType TxType, Type Type, string Name, string? Chain, string[] Discriminators)
    {
        public string Code => FormatTxType(TxType);

        public string Label => Chain is null ? $"{Code} ({Name})" : $"{Code} ({Name}, {Chain} networks only)";
    }

    private sealed class TxMember(string name, Type type, Type? converter, bool canBeNull, bool canBeOmitted, bool isWriteOnly)
    {
        public string Name { get; } = name;
        public Type Type { get; } = type;
        public Type? Converter { get; } = converter;
        public bool CanBeNull { get; set; } = canBeNull;
        public bool CanBeOmitted { get; set; } = canBeOmitted;
        public bool IsWriteOnly { get; } = isWriteOnly;
        // The reader accepts null for it: a settable reference or Nullable<T> member, as the serializer does not respect nullable annotations
        public bool CanBeReadNull { get; init; }
        // The writer writes it on every call of the one transaction type
        public bool IsAlwaysWritten { get; init; }
        public List<TxVariant> Variants { get; } = [];
    }

    private static readonly Dictionary<Type, TxVariant[]> _txVariants = [];

    private static string FormatTxType(TxType txType) => $"`0x{(byte)txType:x}`";

    // TransactionJsonConverter and SignableTransactionJsonConverter read and write the concrete type registered for
    // the transaction's type, so neither base has members of its own beyond those every type shares
    private static bool IsPolymorphicTransaction(Type type) =>
        type == typeof(TransactionForRpc) || type == typeof(SignableTransactionForRpc);

    /// <summary>
    /// Gets the concrete transaction types assignable to <paramref name="baseType"/> that the Nethermind assemblies can
    /// register with the transaction converter, ordered by transaction type.
    /// </summary>
    private static TxVariant[] GetTxVariants(Type baseType)
    {
        if (_txVariants.TryGetValue(baseType, out TxVariant[]? variants))
            return variants;

        variants = [.. NethermindAssemblies.GetTypes()
            // RegisterTransactionType<T> requires T to be IFromTransaction<T>, which views of a registered type are not
            .Where(t => !t.IsAbstract && baseType.IsAssignableFrom(t) &&
                t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IFromTransaction<>) && i.GetGenericArguments()[0] == t))
            .Select(t => new TxVariant(
                // Each type declares its own static TxType, hiding the one it inherits
                (TxType)t.GetProperty(nameof(ITxTyped.TxType), BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)!.GetValue(null)!,
                t,
                t.Name.EndsWith(nameof(TransactionForRpc), StringComparison.Ordinal) ? t.Name[..^nameof(TransactionForRpc).Length] : t.Name,
                _chainAssemblies.GetValueOrDefault(t.Assembly.GetName().Name!),
                // TransactionJsonConverter.RegisterTransactionType takes the discriminators the type itself declares
                [.. (GetContract(t)?.Properties ?? [])
                    .Where(p => p.AttributeProvider is PropertyInfo property && property.DeclaringType == t &&
                        property.IsDefined(typeof(JsonDiscriminatorAttribute)))
                    .Select(p => p.Name)
                    .Order(StringComparer.Ordinal)]))
            .OrderBy(v => v.TxType)];

        _txVariants[baseType] = variants;

        return variants;
    }

    /// <summary>
    /// Gets the members of one concrete transaction type: those the serializer writes and, for input, those it only reads.
    /// </summary>
    private static IEnumerable<TxMember> GetTxVariantMembers(TxVariant variant, bool isInput)
    {
        IEnumerable<TxMember> written = GetSerializedMembers(variant.Type, null)
            .Select(m => new TxMember(m.Name, m.Type, m.Converter, m.CanBeNull, m.CanBeOmitted, false) { CanBeReadNull = isInput && m.CanBeReadNull, IsAlwaysWritten = m.IsAlwaysWritten });

        if (!isInput || GetContract(variant.Type) is not { Kind: JsonTypeInfoKind.Object } contract)
            return written;

        // A member with a setter but no public getter, such as the `data` alias of `input`, is read and never written
        return written
            .Concat(contract.Properties
                .Where(p => p.Get is null && p.Set is not null)
                .Select(p => new TxMember(p.Name, p.PropertyType, MemberConverter(p.AttributeProvider), false, true, true) { CanBeReadNull = AcceptsNull(p.AttributeProvider as MemberInfo, p.PropertyType) }))
            .OrderBy(m => m.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets the union of the members of every concrete transaction type of <paramref name="baseType"/>, each with the
    /// types that have it.
    /// </summary>
    private static IReadOnlyList<TxMember> GetTxMembers(Type baseType, bool isInput)
    {
        Dictionary<string, TxMember> members = [with(StringComparer.Ordinal)];

        foreach (TxVariant variant in GetTxVariants(baseType))
        {
            foreach (TxMember member in GetTxVariantMembers(variant, isInput))
            {
                if (members.TryGetValue(member.Name, out TxMember? existing))
                {
                    existing.CanBeNull |= member.CanBeNull;
                    existing.CanBeOmitted |= member.CanBeOmitted;
                }
                else
                    members[member.Name] = existing = member;

                existing.Variants.Add(variant);
            }
        }

        return [.. members.Values.OrderBy(m => m.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Describes which transaction types have a member, or <see langword="null"/> when every type has it.
    /// </summary>
    private static string? DescribeTxMemberTypes(Type baseType, TxMember member, bool isInput)
    {
        TxVariant[] variants = GetTxVariants(baseType);
        List<string> notes = [];

        // Names the smaller set: the types that have the member, or those that lack it
        if (member.Variants.Count != variants.Length)
        {
            TxVariant[] lacking = [.. variants.Except(member.Variants)];

            notes.Add(member.Variants.Count <= lacking.Length
                ? $"{(member.Variants.Count == 1 ? "type" : "types")} {JoinList(member.Variants.Select(v => v.Code))} only"
                : $"not in {(lacking.Length == 1 ? "type" : "types")} {JoinList(lacking.Select(v => v.Code), "or")}");
        }

        if (member.IsWriteOnly)
            notes.Add("input only, never written");

        if (member.Name.Equals("type", StringComparison.Ordinal))
            notes.Add(DescribeTxTypes(baseType, isInput));

        return notes.Count == 0 ? null : $"_({string.Join("; ", notes)})_";
    }

    /// <summary>
    /// Lists the transaction types of <paramref name="baseType"/> and, for input, how the converter selects one.
    /// </summary>
    /// <remarks>Mirrors <c>TransactionJsonConverter.DeriveTxType</c>.</remarks>
    private static string DescribeTxTypes(Type baseType, bool isInput)
    {
        TxVariant[] variants = GetTxVariants(baseType);
        string types = $"one of {JoinList(variants.Select(v => v.Label))}";

        if (!isInput)
            return types;

        string discriminators = string.Join("; ", variants
            .Where(v => v.Discriminators.Length != 0)
            .Select(v => $"{JoinList(v.Discriminators.Select(d => $"`{d}`"))} {(v.Discriminators.Length == 1 ? "selects" : "select")} {v.Code}"));

        return $"{types}. On input, a `type` above {FormatTxType(TxType.SetCode)} that is one of these selects it. A lower, unknown or absent `type` is ignored, " +
            $"and the non-null fields present select it: {discriminators}. When they select several types, the highest applies. " +
            "Each of these fields present must be a field of the applied type. " +
            $"Without any of them, `gasPrice` selects {FormatTxType(TxType.Legacy)}, else {FormatTxType(TxType.EIP1559)} applies. " +
            // DeriveTxType reads only the first non-null `type` and keeps every non-null occurrence of the other names
            "For a repeated key, the selection uses the first non-null `type` and every non-null occurrence of these fields and `gasPrice`, " +
            "even when a later duplicate is `null`, though the last value is the one read";
    }

    private static string JoinList(IEnumerable<string> items, string conjunction = "and")
    {
        string[] list = [.. items];

        return list.Length switch
        {
            0 => string.Empty,
            1 => list[0],
            2 => $"{list[0]} {conjunction} {list[1]}",
            _ => $"{string.Join(", ", list[..^1])}, {conjunction} {list[^1]}"
        };
    }
}
