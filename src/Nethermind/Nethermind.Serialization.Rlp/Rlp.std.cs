// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp.Eip2930;
using Nethermind.Serialization.Rlp.Eip7928;

namespace Nethermind.Serialization.Rlp;

public partial class Rlp
{
    private static readonly Dictionary<RlpDecoderKey, IRlpDecoder> _decoderBuilder = [];
    private static readonly Lock _decoderLock = new();

    private static ILogger _logger = Static.LogManager.GetClassLogger(typeof(Rlp));

    // A field initializer rather than a static constructor keeps the type beforefieldinit, so static methods
    // that read no static field (e.g. LengthOf) need no type initialization check on every call. Declared after
    // every other initialized static field: registration constructs decoders, which may read them.
    private static readonly bool _defaultDecodersRegistered = RegisterDefaultDecoders();

    /// <summary>Writes <paramref name="hash"/> to the 32 bytes at <paramref name="destination"/>.</summary>
    /// <remarks>See <c>Rlp.zkevm.cs</c> for the guest form.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHash(ref byte destination, Hash256 hash) =>
        Unsafe.As<byte, ValueHash256>(ref destination) = hash.ValueHash256;

    private static FrozenDictionary<RlpDecoderKey, IRlpDecoder>? _decodersSnapshot;

    public static FrozenDictionary<RlpDecoderKey, IRlpDecoder> Decoders
    {
        get
        {
            FrozenDictionary<RlpDecoderKey, IRlpDecoder>? snapshot = Volatile.Read(ref _decodersSnapshot);
            return snapshot ?? CreateDecodersSnapshot();
        }
    }

    private static FrozenDictionary<RlpDecoderKey, IRlpDecoder> CreateDecodersSnapshot()
    {
        using Lock.Scope _ = _decoderLock.EnterScope();
        FrozenDictionary<RlpDecoderKey, IRlpDecoder>? snapshot = _decodersSnapshot;
        if (snapshot is null)
        {
            snapshot = _decoderBuilder.ToFrozenDictionary();
            Volatile.Write(ref _decodersSnapshot, snapshot);
        }

        return snapshot;
    }

    static partial void RegisterFlavourDecoders()
    {
        RegisterDecoder(typeof(AccessList), AccessListDecoder.Instance);
        RegisterDecoder(typeof(GeneratedTransaction), new GeneratedTxDecoder());
        RegisterDecoder(typeof(SystemTransaction), new SystemTxDecoder());
        RegisterDecoder(typeof(TxFrame), TxFrameDecoder.Instance);
        RegisterDecoder(typeof(TxFrameSignature), TxFrameSignatureDecoder.Instance);
        RegisterDecoder(typeof(UInt256), UInt256Decoder.Instance);
        RegisterDecoder(typeof(byte), new ByteStreamDecoder());
        RegisterDecoder(typeof(short), new ShortStreamDecoder());
        RegisterDecoder(typeof(ushort), new UShortStreamDecoder());
        RegisterDecoder(typeof(int), new IntStreamDecoder());
        RegisterDecoder(typeof(uint), new UIntStreamDecoder());
        RegisterDecoder(typeof(ulong), new ULongStreamDecoder());
    }

    [RequiresUnreferencedCode("Discovers decoders by reflection over the exported types of the assembly, which trimming can remove.")]
    public static partial void RegisterDecoders(Assembly assembly, bool canOverrideExistingDecoders)
    {
        foreach (Type? type in assembly.GetExportedTypes())
        {
            if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition)
            {
                continue;
            }

            if (type.GetCustomAttribute<SkipGlobalRegistration>() is not null)
            {
                continue;
            }

            Type[]? implementedInterfaces = type.GetInterfaces();
            foreach (Type? implementedInterface in implementedInterfaces)
            {
                if (!implementedInterface.IsGenericType)
                {
                    continue;
                }

                Type? interfaceGenericDefinition = implementedInterface.GetGenericTypeDefinition();
                if (interfaceGenericDefinition == typeof(IRlpDecoder<>).GetGenericTypeDefinition())
                {
                    bool isSetForAnyAttribute = false;
                    IRlpDecoder? instance = null;

                    foreach (DecoderAttribute rlpDecoderAttr in type.GetCustomAttributes<DecoderAttribute>())
                    {
                        RlpDecoderKey key = new(implementedInterface.GenericTypeArguments[0], rlpDecoderAttr.Key);
                        AddEncoder(key);

                        isSetForAnyAttribute = true;
                    }

                    if (!isSetForAnyAttribute)
                    {
                        AddEncoder(new(implementedInterface.GenericTypeArguments[0]));
                    }

                    void AddEncoder(RlpDecoderKey key)
                    {
                        using Lock.Scope _ = _decoderLock.EnterScope();
                        if (!_decoderBuilder.TryGetValue(key, out IRlpDecoder? value) || canOverrideExistingDecoders)
                        {
                            try
                            {
                                object? decoder = type.GetConstructor(Type.EmptyTypes) is not null
                                    ? Activator.CreateInstance(type)
                                    : Activator.CreateInstance(type, BindingFlags.CreateInstance | BindingFlags.OptionalParamBinding, null, [Type.Missing], null);
                                _decoderBuilder[key] = instance ??= (IRlpDecoder)(decoder
                                    ?? throw new InvalidOperationException($"Could not create decoder {type}."));
                            }
                            catch (Exception e)
                            {
                                throw new ArgumentException($"Unable to create decoder {type} for {key}.", e);
                            }
                        }
                        else
                        {
                            throw new InvalidOperationException($"Unable to override decoder for {key}, because the following decoder is already set: {value}.");
                        }
                    }
                }
            }
        }

        Volatile.Write(ref _decodersSnapshot, null);
    }
}

public readonly partial struct RlpDecoderKey
{
    public override int GetHashCode() => HashCode.Combine(_type, MemoryMarshal.AsBytes(_key.AsSpan()).FastHash());
}
