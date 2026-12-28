// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.State;

/// <summary>The calls of the native tries <see cref="AirbenderTrieScopeProvider"/> works on: libziskos's on ZisK,
/// libairbender's elsewhere.</summary>
/// <remarks>The two libraries give the same calls, with the same arguments and results, under their own names. ILC
/// folds the choice: a guest links the calls of its own library only.</remarks>
internal static unsafe class NativeTries
{
    /// <inheritdoc cref="Accelerators.AirbenderMptHasRoot"/>
    public static bool HasRoot(byte* root) =>
        ZiskFlag.IsActive ? Accelerators.ZiskMptHasRoot(root) : Accelerators.AirbenderMptHasRoot(root);

    /// <inheritdoc cref="Accelerators.AirbenderMptOpen"/>
    public static void* Open(byte* root) =>
        ZiskFlag.IsActive ? Accelerators.ZiskMptOpen(root) : Accelerators.AirbenderMptOpen(root);

    /// <inheritdoc cref="Accelerators.AirbenderMptClear"/>
    public static void Clear(void* trie)
    {
        if (ZiskFlag.IsActive) Accelerators.ZiskMptClear(trie);
        else Accelerators.AirbenderMptClear(trie);
    }

    /// <inheritdoc cref="Accelerators.AirbenderMptRoot"/>
    public static int Root(void* trie, byte* output) =>
        ZiskFlag.IsActive ? Accelerators.ZiskMptRoot(trie, output) : Accelerators.AirbenderMptRoot(trie, output);

    /// <inheritdoc cref="Accelerators.AirbenderMptSetAccount"/>
    public static int SetAccount(void* trie, byte* address, byte* value, uint length) =>
        ZiskFlag.IsActive
            ? Accelerators.ZiskMptSetAccount(trie, address, value, length)
            : Accelerators.AirbenderMptSetAccount(trie, address, value, length);

    /// <inheritdoc cref="Accelerators.AirbenderMptGetAccountFields"/>
    public static int GetAccountFields(void* trie, byte* address, uint* fields, byte** value, uint* length) =>
        ZiskFlag.IsActive
            ? Accelerators.ZiskMptGetAccountFields(trie, address, fields, value, length)
            : Accelerators.AirbenderMptGetAccountFields(trie, address, fields, value, length);

    /// <inheritdoc cref="Accelerators.AirbenderMptSetAccountFields"/>
    public static int SetAccountFields(void* trie, byte* address, uint* nonce, uint* balance, byte* storageRoot, byte* codeHash) =>
        ZiskFlag.IsActive
            ? Accelerators.ZiskMptSetAccountFields(trie, address, nonce, balance, storageRoot, codeHash)
            : Accelerators.AirbenderMptSetAccountFields(trie, address, nonce, balance, storageRoot, codeHash);

    /// <inheritdoc cref="Accelerators.AirbenderMptOpenStorage"/>
    public static void* OpenStorage(void* trie, byte* address, int* status) =>
        ZiskFlag.IsActive
            ? Accelerators.ZiskMptOpenStorage(trie, address, status)
            : Accelerators.AirbenderMptOpenStorage(trie, address, status);

    /// <inheritdoc cref="Accelerators.AirbenderMptGetSlot"/>
    public static int GetSlot(void* trie, uint* index, uint* value) =>
        ZiskFlag.IsActive ? Accelerators.ZiskMptGetSlot(trie, index, value) : Accelerators.AirbenderMptGetSlot(trie, index, value);

    /// <inheritdoc cref="Accelerators.AirbenderMptSetSlot"/>
    public static int SetSlot(void* trie, uint* index, uint* value) =>
        ZiskFlag.IsActive ? Accelerators.ZiskMptSetSlot(trie, index, value) : Accelerators.AirbenderMptSetSlot(trie, index, value);
}
