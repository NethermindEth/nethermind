// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Text;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nevm.Native;

/// <summary>An <see cref="ExecutionResult"/> behind a <c>nevm_result</c> handle, with its variable-length parts in native memory.</summary>
/// <remarks>
/// The output, the error and the topics and data of every log are copied into one native block when the result is
/// created, so the pointers the accessors return stay valid, unmoved by the GC, until <see cref="Free"/>.
/// </remarks>
internal sealed unsafe class NativeResult
{
    private readonly ExecutionResult _result;
    private readonly byte* _block;
    private readonly byte* _error;
    private readonly nuint[] _logOffsets;

    public NativeResult(ExecutionResult result)
    {
        _result = result;
        LogEntry[] logs = result.Logs;
        int errorLength = result.Error is null ? 0 : Encoding.UTF8.GetByteCount(result.Error) + 1;
        nuint size = (nuint)result.Output.Length + (nuint)errorLength;
        _logOffsets = logs.Length == 0 ? [] : new nuint[logs.Length];
        for (int i = 0; i < logs.Length; i++)
        {
            _logOffsets[i] = size;
            size += (nuint)(logs[i].Topics.Length * Hash256.Size + logs[i].Data.Length);
        }

        if (size == 0)
            return;

        _block = (byte*)NativeMemory.Alloc(size);
        result.Output.CopyTo(new Span<byte>(_block, result.Output.Length));
        if (result.Error is not null)
        {
            _error = _block + result.Output.Length;
            int written = Encoding.UTF8.GetBytes(result.Error, new Span<byte>(_error, errorLength - 1));
            _error[written] = 0;
        }

        for (int i = 0; i < logs.Length; i++)
        {
            byte* destination = _block + _logOffsets[i];
            foreach (Hash256 topic in logs[i].Topics)
            {
                topic.Bytes.CopyTo(new Span<byte>(destination, Hash256.Size));
                destination += Hash256.Size;
            }

            logs[i].Data.CopyTo(new Span<byte>(destination, logs[i].Data.Length));
        }
    }

    public void GetInfo(NativeResultInfo* info)
    {
        info->Output = _result.Output.Length == 0 ? null : _block;
        info->OutputLength = (nuint)_result.Output.Length;
        info->Error = _error;
        info->GasUsed = _result.GasUsed;
        info->GasRefunded = _result.GasRefunded;
        info->LogCount = (nuint)_result.Logs.Length;
        info->Status = (int)_result.Status;
        if (_result.CreatedAddress is { } created)
        {
            info->HasCreatedAddress = 1;
            created.Bytes.CopyTo(new Span<byte>(info->CreatedAddress, Address.Size));
        }
    }

    public bool TryGetLog(nuint index, NativeLog* log)
    {
        if (index >= (nuint)_result.Logs.Length)
            return false;

        LogEntry entry = _result.Logs[(int)index];
        byte* topics = _block + _logOffsets[index];
        log->Topics = entry.Topics.Length == 0 ? null : topics;
        log->TopicCount = (nuint)entry.Topics.Length;
        log->Data = entry.Data.Length == 0 ? null : topics + entry.Topics.Length * Hash256.Size;
        log->DataLength = (nuint)entry.Data.Length;
        entry.Address.Bytes.CopyTo(new Span<byte>(log->Address, Address.Size));
        return true;
    }

    public void Free() => NativeMemory.Free(_block);
}
