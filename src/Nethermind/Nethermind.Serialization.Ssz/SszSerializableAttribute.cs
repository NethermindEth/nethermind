// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Serialization.Ssz;

/// <summary>
/// Marks a type as an SSZ container.
/// </summary>
/// <param name="isCollectionItself">
/// Whether a single collection property should be exposed as the type value itself.
/// </param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public class SszContainerAttribute(bool isCollectionItself = false) : Attribute
{
    public bool IsCollectionItself { get; } = isCollectionItself;
}

/// <summary>
/// Marks a type as an SSZ compatible union as defined by EIP-7916.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public class SszCompatibleUnionAttribute : Attribute;

/// <summary>
/// Assigns a stable field index to a progressive-container member.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public class SszFieldAttribute(int index) : Attribute
{
    public int Index { get; } = index;
}

[AttributeUsage(AttributeTargets.Property)]
public class SszListAttribute(ulong limit) : Attribute
{
    public ulong Limit { get; } = limit;
    public ulong AlternateLimit { get; set; }
}

/// <summary>
/// Marks a collection property as a progressive list. The optional limit bounds what decodes; it does not change the root.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public class SszProgressiveListAttribute : Attribute
{
    public SszProgressiveListAttribute() { }

    public SszProgressiveListAttribute(ulong limit) => Limit = limit;

    public ulong? Limit { get; }
    public ulong AlternateLimit { get; set; }
}

[AttributeUsage(AttributeTargets.Property)]
public class SszVectorAttribute(int length) : Attribute
{
    public int Length { get; } = length;
    public int AlternateLength { get; set; }
}

/// <summary>Selects alternate SSZ dimensions using a static boolean member, fixed before any codec is used.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public class SszPresetAttribute(Type selectorType, string selectorMember) : Attribute
{
    public Type SelectorType { get; } = selectorType;
    public string SelectorMember { get; } = selectorMember;
}

/// <summary>
/// Marks a <see cref="System.Collections.BitArray"/> property as a progressive bitlist. The optional limit bounds what decodes; it does not
/// change the root.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public class SszProgressiveBitlistAttribute : Attribute
{
    public SszProgressiveBitlistAttribute() { }

    public SszProgressiveBitlistAttribute(ulong limit) => Limit = limit;

    public ulong? Limit { get; }
    public ulong AlternateLimit { get; set; }
}

/// <summary>
/// Marks a property that the SSZ source generator should skip entirely.
/// Use this on domain properties whose type the generator cannot handle
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public class SszIgnoreAttribute : Attribute;
