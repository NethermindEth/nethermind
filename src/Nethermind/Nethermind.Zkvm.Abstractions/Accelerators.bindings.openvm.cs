// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;

namespace Nethermind.Zkvm.Abstractions;

public static partial class Accelerators
{
    // OpenVM's bigint, Keccak and SHA-2 extensions, which the zkVM standards do not cover.
    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_mul(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_add(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_sub(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_sll(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_srl(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_sra(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_slt(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_u256_sltu(ulong* result, ulong* a, ulong* b);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_keccak_xorin(ulong* buffer, byte* input, nuint len);

    // Same symbol as SP1's, with OpenVM's arguments.
    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static unsafe partial void zkvm_sha256_compress(ulong* state, ulong* input, ulong* output);
}
