// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;

namespace Nevm.Native;

// The structs below mirror tools/Nevm/bindings/c/nevm.h field by field; change both together and bump the ABI version.

/// <summary><c>nevm_status</c>.</summary>
internal enum NevmStatus
{
    Ok = 0,
    InvalidArgument = 1,
    InvalidHandle = 2,
    Busy = 3,
    Callback = 4,
    Internal = 5,
    NativeLibrary = 6,
}

/// <summary><c>nevm_account</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAccount
{
    public ulong Nonce;
    public fixed byte Balance[32];
    public fixed byte CodeHash[32];
}

/// <summary><c>nevm_state_callbacks</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeStateCallbacks
{
    public void* Context;
    public delegate* unmanaged<void*, byte*, NativeAccount*, int> GetAccount;
    public delegate* unmanaged<void*, byte*, byte*, byte*, int> GetStorage;
    public delegate* unmanaged<void*, byte*, byte**, nuint*, int> GetCode;
}

/// <summary><c>nevm_options</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeOptions
{
    public const ulong SkipTransactionValidation = 0x1;
    public const ulong KnownFlags = SkipTransactionValidation;
    public const int ReservedLength = 4;

    public byte* Fork;
    public ulong ChainId;
    public ulong CodeCacheSize;
    public delegate* unmanaged<void*, ulong, byte*, int> BlockHash;
    public void* BlockHashContext;
    public ulong Flags;
    public fixed ulong Reserved[ReservedLength];
}

/// <summary><c>nevm_block</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeBlock
{
    public ulong Number;
    public ulong Timestamp;
    public ulong GasLimit;
    public ulong SlotNumber;
    public fixed byte BaseFee[32];
    public fixed byte PrevRandao[32];
    public fixed byte BlobBaseFee[32];
    public fixed byte Coinbase[20];
}

/// <summary><c>nevm_tx</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeTx
{
    public const uint Create = 0x1;
    public const uint Eip1559 = 0x2;
    public const uint KnownFlags = Create | Eip1559;

    public byte* Data;
    public nuint DataLength;
    public ulong Nonce;
    public ulong GasLimit;
    public fixed byte Sender[20];
    public fixed byte To[20];
    public fixed byte Value[32];
    public fixed byte GasPrice[32];
    public fixed byte MaxFeePerGas[32];
    public uint Flags;
}

/// <summary><c>nevm_result_info</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeResultInfo
{
    public byte* Output;
    public nuint OutputLength;
    public byte* Error;
    public ulong GasUsed;
    public ulong GasRefunded;
    public nuint LogCount;
    public int Status;
    public int HasCreatedAddress;
    public fixed byte CreatedAddress[20];
}

/// <summary><c>nevm_log</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeLog
{
    public byte* Topics;
    public nuint TopicCount;
    public byte* Data;
    public nuint DataLength;
    public fixed byte Address[20];
}
