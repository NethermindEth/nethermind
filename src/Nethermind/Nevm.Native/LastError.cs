// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Nevm.Native;

/// <summary>The per-thread message that <c>nevm_last_error</c> returns.</summary>
/// <remarks>
/// The message lives in a pinned array held by a thread-static field, so its address is stable until the next
/// message replaces it, and it is collected with the thread.
/// </remarks>
internal static unsafe class LastError
{
    [ThreadStatic] private static byte[]? _buffer;
    [ThreadStatic] private static byte* _message;

    public static byte* Message => _message;

    /// <summary>Describes <paramref name="exception"/> as the message of the calling thread; never throws, so it is safe in the catch-all of an export.</summary>
    public static void Set(NevmStatus status, Exception exception)
    {
        try
        {
            string message = Describe(status, exception);
            int length = Encoding.UTF8.GetByteCount(message);
            byte[] buffer = GC.AllocateUninitializedArray<byte>(length + 1, pinned: true);
            Encoding.UTF8.GetBytes(message, buffer);
            buffer[length] = 0;
            _buffer = buffer;
            _message = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(buffer));
        }
        catch (OutOfMemoryException)
        {
            SetLiteral("out of memory\0"u8);
        }
        catch (Exception)
        {
            // Only a faulty Message getter gets here; the status still tells what failed.
            SetLiteral("the error message could not be built\0"u8);
        }
    }

    private static string Describe(NevmStatus status, Exception exception)
    {
        if (exception is not NativeLibraryUnavailableException missing)
            return status == NevmStatus.Internal ? $"{exception.GetType().Name}: {exception.Message}" : exception.Message;

        string message = missing.Libraries.Count > 0
            ? $"{missing.Message} [libraries: {string.Join(", ", missing.Libraries)}]"
            : missing.Message;
        return LibraryDirectory.Failure is { } failure
            ? $"{message} libnevm could not find its own directory: {failure.GetType().Name}: {failure.Message}"
            : message;
    }

    /// <remarks>A u8 literal lives in the image's read-only data, so its address stays valid.</remarks>
    private static void SetLiteral(ReadOnlySpan<byte> message)
    {
        _buffer = null;
        _message = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(message));
    }
}
