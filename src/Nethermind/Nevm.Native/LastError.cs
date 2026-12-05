// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Nevm.Native;

/// <summary>The per-thread message that <c>nevm_last_error</c> returns.</summary>
internal static unsafe class LastError
{
    [ThreadStatic] private static byte* _message;
    [ThreadStatic] private static bool _owned;

    public static byte* Message => _message;

    /// <summary>Replaces the message of the calling thread; never throws, so it is safe in the catch-all of an export.</summary>
    public static void Set(string message)
    {
        if (_owned)
            NativeMemory.Free(_message);

        try
        {
            int length = Encoding.UTF8.GetByteCount(message);
            byte* buffer = (byte*)NativeMemory.Alloc((nuint)length + 1);
            Encoding.UTF8.GetBytes(message, new Span<byte>(buffer, length));
            buffer[length] = 0;
            _message = buffer;
            _owned = true;
        }
        catch (OutOfMemoryException)
        {
            // A u8 literal lives in the image's read-only data, so its address stays valid.
            _message = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference("out of memory\0"u8));
            _owned = false;
        }
    }
}
