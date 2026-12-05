// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Nethermind.Core.Collections;

namespace Nethermind.Core.Extensions;

public static class TypeExtensions
{
    [RequiresUnreferencedCode(TypeDiscovery.RequiresUnreferencedCodeMessage)]
    public static Type GetDirectInterfaceImplementation(this Type interfaceType)
    {
        if (!interfaceType.IsInterface)
        {
            throw new NotSupportedException($"GetDirectInterfaceImplementation method is only allowed to use on interface types, got {interfaceType} instead");
        }

        Type[] baseInterfaces = interfaceType.GetInterfaces();
        IEnumerable<Type> implementations = TypeDiscovery.FindNethermindBasedTypes(interfaceType).Where(i => i.IsClass);

        foreach (Type implementation in implementations)
        {
            Type[] allInterfaces = implementation.GetInterfaces();
            using ArrayPoolListRef<Type> interfaces = new(allInterfaces.Length);

            foreach (Type iface in allInterfaces)
            {
                if (!baseInterfaces.Contains(iface))
                {
                    interfaces.Add(iface);
                }
            }

            if (interfaces.Contains(interfaceType))
            {
                return implementation;
            }
        }

        throw new InvalidOperationException($"Couldn't find direct implementation of {interfaceType} interface");
    }

    private static readonly HashSet<Type> _valueTupleTypes =
    [
        typeof(ValueTuple<>),
        typeof(ValueTuple<,>),
        typeof(ValueTuple<,,>),
        typeof(ValueTuple<,,,>),
        typeof(ValueTuple<,,,,>),
        typeof(ValueTuple<,,,,,>),
        typeof(ValueTuple<,,,,,,>),
        typeof(ValueTuple<,,,,,,,>)
    ];

    public static bool IsValueTuple(this Type type) =>
        type.IsGenericType && _valueTupleTypes.Contains(type.GetGenericTypeDefinition());

    public static bool CanBeAssignedNull(this Type type) =>
        !type.IsValueType || Nullable.GetUnderlyingType(type) is not null;

    public static bool CannotBeAssignedNull(this Type type) => !CanBeAssignedNull(type);

    /// <summary>
    /// Returns the type name. If this is a generic type, appends
    /// the list of generic type arguments between angle brackets.
    /// (Does not account for embedded / inner generic arguments.)
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>System.String.</returns>
    public static string NameWithGenerics(this Type type) =>
        type.IsGenericType
            ? $"{type.Name[..type.Name.IndexOf("`", StringComparison.OrdinalIgnoreCase)]}<{string.Join(",", type.GetGenericArguments().Select(NameWithGenerics))}>"
            : type.Name;

    public static bool IsDictionary(this Type type) =>
        type.IsGenericType &&
        (type.GetGenericTypeDefinition().IsAssignableTo(typeof(IDictionary)) ||
         type.GetGenericTypeDefinition().IsAssignableTo(typeof(IDictionary<,>)));

    public static bool IsEnumerable(this Type t) => t.IsAssignableTo(typeof(IEnumerable));
}
