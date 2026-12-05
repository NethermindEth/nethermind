// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using System.Text;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nevm.Native;

/// <summary>The C entry points declared in <c>tools/Nevm/bindings/c/nevm.h</c>.</summary>
/// <remarks>
/// An exception must never reach the caller, which cannot unwind it, so every entry point that can fail catches all of
/// them, records the message for <c>nevm_last_error</c> and returns a <see cref="NevmStatus"/>.
/// </remarks>
internal static unsafe class Exports
{
    /// <summary><c>NEVM_ABI_VERSION</c>: bump it with every incompatible change to <c>nevm.h</c>.</summary>
    private const uint AbiVersionNumber = 2;

    private const int MaxForkNameLength = 63;

    /// <summary><c>NEVM_MAX_CODE_CACHE_SIZE</c>: the most entries the engine's code cache can hold.</summary>
    private const ulong MaxCodeCacheSize = 1 << 27;

    private const int Ok = (int)NevmStatus.Ok;

    [UnmanagedCallersOnly(EntryPoint = "nevm_abi_version")]
    internal static uint AbiVersion() => AbiVersionNumber;

    [UnmanagedCallersOnly(EntryPoint = "nevm_last_error")]
    private static byte* GetLastError() => LastError.Message;

    [UnmanagedCallersOnly(EntryPoint = "nevm_create")]
    private static int Create(NativeOptions* options, NativeStateCallbacks* callbacks, nint* engine)
    {
        try
        {
            Required(engine, nameof(engine));
            *engine = 0;
            NevmOptions nevmOptions = options is null ? new NevmOptions() : ToOptions(options);
            INativeState state = callbacks is null ? new InMemoryState() : new CallbackDb(*callbacks);
            *engine = HandleTable<NativeEngine>.Add(new NativeEngine(NevmEngine.Create(nevmOptions, state.Provider), state));
            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_destroy")]
    private static int Destroy(nint engine)
    {
        try
        {
            if (engine == 0)
                return Ok;

            // Never left: a call that looked the engine up before it was removed finds it busy.
            Enter(engine);
            HandleTable<NativeEngine>.TryRemove(engine, out _);
            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_set_block")]
    private static int SetBlock(nint engine, NativeBlock* block)
    {
        try
        {
            Required(block, nameof(block));
            NevmBlock nevmBlock = new()
            {
                Number = block->Number,
                Timestamp = block->Timestamp,
                GasLimit = block->GasLimit,
                SlotNumber = block->SlotNumber,
                BaseFee = ReadWord(block->BaseFee),
                PrevRandao = new Hash256(new ReadOnlySpan<byte>(block->PrevRandao, Hash256.Size)),
                BlobBaseFee = ReadWord(block->BlobBaseFee),
                Coinbase = new Address(new ReadOnlySpan<byte>(block->Coinbase, Address.Size)),
            };
            NativeEngine native = Enter(engine);
            try
            {
                native.Engine.Block = nevmBlock;
            }
            finally
            {
                native.Exit();
            }

            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_set_account")]
    private static int SetAccount(nint engine, byte* address, byte* balance, ulong nonce)
    {
        try
        {
            Address account = ReadAddress(address, nameof(address));
            Required(balance, nameof(balance));
            UInt256 value = ReadWord(balance);
            NativeEngine native = Enter(engine);
            try
            {
                native.State.SetAccount(account, value, nonce);
            }
            finally
            {
                native.Exit();
            }

            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_set_code")]
    private static int SetCode(nint engine, byte* address, byte* code, nuint codeLength)
    {
        try
        {
            Address account = ReadAddress(address, nameof(address));
            byte[] bytes = ReadBytes(code, codeLength, nameof(code)).ToArray();
            NativeEngine native = Enter(engine);
            try
            {
                native.State.SetCode(account, bytes);
            }
            finally
            {
                native.Exit();
            }

            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_set_storage")]
    private static int SetStorage(nint engine, byte* address, byte* key, byte* value)
    {
        try
        {
            Address account = ReadAddress(address, nameof(address));
            Required(key, nameof(key));
            Required(value, nameof(value));
            UInt256 index = ReadWord(key);
            UInt256 word = ReadWord(value);
            NativeEngine native = Enter(engine);
            try
            {
                native.State.SetStorage(account, index, word);
            }
            finally
            {
                native.Exit();
            }

            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_get_account")]
    private static int GetAccount(nint engine, byte* address, NativeAccount* account, int* exists)
    {
        try
        {
            // Outputs are cleared before anything is checked, so they are zero on every failure.
            if (account is not null)
                *account = default;
            if (exists is not null)
                *exists = 0;
            Required(account, nameof(account));
            Required(exists, nameof(exists));
            Address key = ReadAddress(address, nameof(address));
            NativeEngine native = Enter(engine);
            Account? found;
            try
            {
                found = native.State.GetAccount(key);
            }
            finally
            {
                native.Exit();
            }

            if (found is not null)
            {
                account->Nonce = found.Nonce;
                found.Balance.ToBigEndian(new Span<byte>(account->Balance, Hash256.Size));
                found.CodeHash.Bytes.CopyTo(new Span<byte>(account->CodeHash, Hash256.Size));
                *exists = 1;
            }

            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_get_storage")]
    private static int GetStorage(nint engine, byte* address, byte* key, byte* value)
    {
        try
        {
            Required(value, nameof(value));
            Span<byte> word = new(value, Hash256.Size);
            word.Clear();
            Address account = ReadAddress(address, nameof(address));
            Required(key, nameof(key));
            UInt256 index = ReadWord(key);
            NativeEngine native = Enter(engine);
            try
            {
                native.State.GetStorage(account, index).ToBigEndian(word);
            }
            finally
            {
                native.Exit();
            }

            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_call")]
    private static int Call(nint engine, NativeTx* tx, nint* result) => Execute(engine, tx, result, commit: false);

    [UnmanagedCallersOnly(EntryPoint = "nevm_transact")]
    private static int Transact(nint engine, NativeTx* tx, nint* result) => Execute(engine, tx, result, commit: true);

    [UnmanagedCallersOnly(EntryPoint = "nevm_result_get")]
    private static int ResultGet(nint result, NativeResultInfo* info)
    {
        try
        {
            Required(info, nameof(info));
            *info = default;
            GetResult(result).GetInfo(info);
            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_result_log")]
    private static int ResultLog(nint result, nuint index, NativeLog* log)
    {
        try
        {
            Required(log, nameof(log));
            *log = default;
            NativeResult native = GetResult(result);
            return native.TryGetLog(index, log) ? Ok : throw NativeException.InvalidArgument($"index {index} is past the last log of the result.");
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_free")]
    private static int Free(nint result)
    {
        try
        {
            if (result == 0)
                return Ok;
            if (!HandleTable<NativeResult>.TryRemove(result, out NativeResult? native))
                throw InvalidHandle("result", result);

            native.Free();
            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "nevm_keccak256")]
    private static int Keccak256(byte* data, nuint length, byte* hash)
    {
        try
        {
            Required(hash, nameof(hash));
            Span<byte> output = new(hash, Hash256.Size);
            output.Clear();
            ValueHash256 digest = ValueKeccak.Compute(ReadBytes(data, length, nameof(data)));
            digest.Bytes.CopyTo(output);
            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    private static int Execute(nint engine, NativeTx* tx, nint* result, bool commit)
    {
        try
        {
            Required(result, nameof(result));
            *result = 0;
            Required(tx, nameof(tx));
            Transaction transaction = ToTransaction(tx);
            NativeEngine native = Enter(engine);
            ExecutionResult executed;
            try
            {
                executed = commit ? native.Engine.Transact(transaction) : native.Engine.Call(transaction);
            }
            finally
            {
                native.Exit();
            }

            *result = HandleTable<NativeResult>.Add(new NativeResult(executed));
            return Ok;
        }
        catch (Exception exception)
        {
            return Fail(exception);
        }
    }

    private static int Fail(Exception exception)
    {
        NevmStatus status = exception switch
        {
            NativeException native => native.Status,
            NativeLibraryUnavailableException => NevmStatus.NativeLibrary,
            _ => NevmStatus.Internal,
        };
        LastError.Set(status, exception);
        return (int)status;
    }

    private static NativeEngine Enter(nint handle)
    {
        if (!HandleTable<NativeEngine>.TryGet(handle, out NativeEngine? engine))
            throw InvalidHandle("engine", handle);
        if (!engine.TryEnter())
            throw new NativeException(NevmStatus.Busy, "The engine is already running a call, on another thread or from one of its own callbacks.");

        return engine;
    }

    private static NativeResult GetResult(nint handle) =>
        HandleTable<NativeResult>.TryGet(handle, out NativeResult? result) ? result : throw InvalidHandle("result", handle);

    private static NativeException InvalidHandle(string kind, nint handle) =>
        new(NevmStatus.InvalidHandle, $"0x{handle:x} is not a live {kind} handle.");

    private static void Required(void* pointer, string name)
    {
        if (pointer is null)
            throw NativeException.InvalidArgument($"{name} is NULL.");
    }

    private static Address ReadAddress(byte* address, string name)
    {
        Required(address, name);
        return new Address(new ReadOnlySpan<byte>(address, Address.Size));
    }

    private static UInt256 ReadWord(byte* word) => new(new ReadOnlySpan<byte>(word, Hash256.Size), isBigEndian: true);

    private static ReadOnlySpan<byte> ReadBytes(byte* bytes, nuint length, string name)
    {
        if (length == 0)
            return [];
        if (bytes is null)
            throw NativeException.InvalidArgument($"{name} is NULL with length {length}.");
        if (length > (nuint)Array.MaxLength)
            throw NativeException.InvalidArgument($"{name} is {length} bytes long, more than the {Array.MaxLength} allowed.");

        return new ReadOnlySpan<byte>(bytes, (int)length);
    }

    private static NevmOptions ToOptions(NativeOptions* options)
    {
        ulong flags = options->Flags;
        if ((flags & ~NativeOptions.KnownFlags) != 0)
            throw NativeException.InvalidArgument($"options.flags 0x{flags:x} has unknown bits.");
        for (int i = 0; i < NativeOptions.ReservedLength; i++)
        {
            if (options->Reserved[i] != 0)
                throw NativeException.InvalidArgument($"options.reserved[{i}] is not zero.");
        }

        NevmOptions defaults = new();
        return new NevmOptions
        {
            ChainId = options->ChainId,
            Spec = options->Fork is null ? defaults.Spec : ParseFork(options->Fork),
            CodeCacheSize = options->CodeCacheSize switch
            {
                0 => defaults.CodeCacheSize,
                <= MaxCodeCacheSize => (int)options->CodeCacheSize,
                _ => throw NativeException.InvalidArgument($"options.code_cache_size {options->CodeCacheSize} is more than the {MaxCodeCacheSize} allowed."),
            },
            BlockhashCallback = options->BlockHash is null ? null : new BlockHashCallback(options->BlockHash, options->BlockHashContext).GetBlockHash,
            ValidateTransactions = (flags & NativeOptions.SkipTransactionValidation) == 0,
        };
    }

    private static IReleaseSpec ParseFork(byte* fork)
    {
        int length = 0;
        while (length <= MaxForkNameLength && fork[length] != 0)
            length++;
        if (length > MaxForkNameLength)
            throw NativeException.InvalidArgument($"options.fork is longer than {MaxForkNameLength} bytes, or not NUL-terminated.");

        string name = Encoding.UTF8.GetString(fork, length);
        try
        {
            return NevmOptions.GetFork(name);
        }
        catch (NotSupportedException exception)
        {
            throw NativeException.InvalidArgument($"options.fork: {exception.Message}");
        }
    }

    private static Transaction ToTransaction(NativeTx* tx)
    {
        uint flags = tx->Flags;
        if ((flags & ~NativeTx.KnownFlags) != 0)
            throw NativeException.InvalidArgument($"tx.flags 0x{flags:x} has unknown bits.");

        TxBuilder builder = new TxBuilder()
            .WithSender(new Address(new ReadOnlySpan<byte>(tx->Sender, Address.Size)))
            .WithTo((flags & NativeTx.Create) != 0 ? null : new Address(new ReadOnlySpan<byte>(tx->To, Address.Size)))
            .WithData(ReadBytes(tx->Data, tx->DataLength, "tx.data").ToArray())
            .WithValue(ReadWord(tx->Value))
            .WithNonce(tx->Nonce)
            .WithGasLimit(tx->GasLimit);
        builder = (flags & NativeTx.Eip1559) != 0
            ? builder.WithFees(ReadWord(tx->MaxFeePerGas), ReadWord(tx->GasPrice))
            : builder.WithGasPrice(ReadWord(tx->GasPrice));
        return builder.Build();
    }

    /// <summary>Serves <see cref="NevmOptions.BlockhashCallback"/> from the host's <c>nevm_block_hash_fn</c>.</summary>
    private sealed class BlockHashCallback(delegate* unmanaged<void*, ulong, byte*, int> function, void* context)
    {
        public Hash256? GetBlockHash(ulong number)
        {
            byte* hash = stackalloc byte[Hash256.Size];
            new Span<byte>(hash, Hash256.Size).Clear();
            int rc = function(context, number, hash);
            return rc switch
            {
                1 => new Hash256(new ReadOnlySpan<byte>(hash, Hash256.Size)),
                0 => null,
                _ => throw NativeException.Callback($"block_hash returned {rc} for block {number}."),
            };
        }
    }
}
