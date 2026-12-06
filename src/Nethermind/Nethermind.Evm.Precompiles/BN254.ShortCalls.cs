// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.MclBindings;

namespace Nethermind.Evm.Precompiles;

internal static unsafe partial class BN254
{
    /// <summary>The short MCL exports of the BN254 paths, called without a GC transition.</summary>
    /// <remarks>
    /// The generated bindings switch the thread to preemptive mode around every call, which costs more than these calls
    /// do. Suppressing that switch is valid only for a call that is short, never blocks, takes no lock and never calls
    /// back into managed code, because a GC has to wait for it to return. Each export here converts one field element,
    /// checks a G1 curve equation, adds two G1 points or inverts one field element, all on fixed-size operands, and returns
    /// within a microsecond. The long calls (scalar multiplication, pairings, G2 checks) keep the bindings.
    /// The exports come from the library the bindings load, and each pointer type repeats the binding's native signature.
    /// Every operand is a <see langword="ref struct"/> and so lives on the stack, which the GC never moves.
    /// </remarks>
    private static class ShortCalls
    {
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnFp*, void*, nuint, nuint> FpDeserialize;
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnFp*, int, void> FpSetInt32;
        private static readonly delegate* unmanaged[SuppressGCTransition]<void*, nuint, mclBnFp*, nuint> FpGetLittleEndian;
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnFr*, void*, nuint, int> FrSetBigEndianMod;
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnFr*, int> FrIsValid;
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnG1*, int> G1IsValid;
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnG1*, mclBnG1*, mclBnG1*, void> G1Add;
        private static readonly delegate* unmanaged[SuppressGCTransition]<mclBnG1*, mclBnG1*, void> G1Normalize;

        static ShortCalls()
        {
            // The bindings register how their assembly resolves "mcl"; loading by that assembly finds the same library.
            RuntimeHelpers.RunClassConstructor(typeof(Mcl).TypeHandle);
            nint library = NativeLibrary.Load("mcl", typeof(Mcl).Assembly, null);
            FpDeserialize = (delegate* unmanaged[SuppressGCTransition]<mclBnFp*, void*, nuint, nuint>)NativeLibrary.GetExport(library, "mclBnFp_deserialize");
            FpSetInt32 = (delegate* unmanaged[SuppressGCTransition]<mclBnFp*, int, void>)NativeLibrary.GetExport(library, "mclBnFp_setInt32");
            FpGetLittleEndian = (delegate* unmanaged[SuppressGCTransition]<void*, nuint, mclBnFp*, nuint>)NativeLibrary.GetExport(library, "mclBnFp_getLittleEndian");
            FrSetBigEndianMod = (delegate* unmanaged[SuppressGCTransition]<mclBnFr*, void*, nuint, int>)NativeLibrary.GetExport(library, "mclBnFr_setBigEndianMod");
            FrIsValid = (delegate* unmanaged[SuppressGCTransition]<mclBnFr*, int>)NativeLibrary.GetExport(library, "mclBnFr_isValid");
            G1IsValid = (delegate* unmanaged[SuppressGCTransition]<mclBnG1*, int>)NativeLibrary.GetExport(library, "mclBnG1_isValid");
            G1Add = (delegate* unmanaged[SuppressGCTransition]<mclBnG1*, mclBnG1*, mclBnG1*, void>)NativeLibrary.GetExport(library, "mclBnG1_add");
            G1Normalize = (delegate* unmanaged[SuppressGCTransition]<mclBnG1*, mclBnG1*, void>)NativeLibrary.GetExport(library, "mclBnG1_normalize");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint mclBnFp_deserialize(ref mclBnFp x, void* buf, nuint bufSize)
        {
            fixed (mclBnFp* p = &x) return FpDeserialize(p, buf, bufSize);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void mclBnFp_setInt32(ref mclBnFp y, int x)
        {
            fixed (mclBnFp* p = &y) FpSetInt32(p, x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static nuint mclBnFp_getLittleEndian(void* buf, nuint maxBufSize, in mclBnFp x)
        {
            fixed (mclBnFp* p = &x) return FpGetLittleEndian(buf, maxBufSize, p);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int mclBnFr_setBigEndianMod(ref mclBnFr x, void* buf, nuint bufSize)
        {
            fixed (mclBnFr* p = &x) return FrSetBigEndianMod(p, buf, bufSize);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int mclBnFr_isValid(in mclBnFr x)
        {
            fixed (mclBnFr* p = &x) return FrIsValid(p);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int mclBnG1_isValid(in mclBnG1 x)
        {
            fixed (mclBnG1* p = &x) return G1IsValid(p);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void mclBnG1_add(ref mclBnG1 z, in mclBnG1 x, in mclBnG1 y)
        {
            fixed (mclBnG1* pz = &z)
            fixed (mclBnG1* px = &x)
            fixed (mclBnG1* py = &y)
                G1Add(pz, px, py);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void mclBnG1_normalize(ref mclBnG1 y, in mclBnG1 x)
        {
            fixed (mclBnG1* py = &y)
            fixed (mclBnG1* px = &x)
                G1Normalize(py, px);
        }
    }
}
