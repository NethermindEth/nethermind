// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Serialization.Ssz;
using Nethermind.Zkvm.Abstractions;
using static Nethermind.Serialization.SszCodecHelpers;

namespace Nethermind.Stateless.Execution.IO;

internal static partial class InputDecoder
{
    /// <remarks>Only where <see cref="FirstTouchMemoryFlag"/> is on, which assumes the input lies in writable memory that
    /// outlives the run, as on SP1; on ZisK, whose input is read-only, the state list is kept for libziskos's tries
    /// instead (<see cref="KeepZiskStateList"/>), and decoding holds none of its nodes. The offset at
    /// <see cref="WitnessOffsetPosition"/> locates the witness, and the witness's first its state list.
    /// Decoding checks both before it decodes a node, so offsets out of range only leave the nodes copied.</remarks>
    static partial void PlaceWitnessNodesInInput(ReadOnlySpan<byte> data)
    {
        if (ZiskFlag.IsActive)
        {
            KeepZiskStateList(data);
            return;
        }

        if (!FirstTouchMemoryFlag.IsActive || data.Length < WitnessOffsetPosition + sizeof(uint))
            return;

        uint witness = BinaryPrimitives.ReadUInt32LittleEndian(data[WitnessOffsetPosition..]);
        if (witness > data.Length - sizeof(uint))
            return;

        ulong stateList = witness + (ulong)BinaryPrimitives.ReadUInt32LittleEndian(data[(int)witness..]);
        if (stateList <= (ulong)data.Length)
            WitnessNode.PlaceInInput(data, (int)stateList);
    }

    /// <summary>Where the input holds the SSZ list of the witness state nodes, whose nodes libziskos's tries copy and
    /// key; null until <see cref="KeepZiskStateList"/> finds it.</summary>
    internal static unsafe byte* ZiskStateList;

    /// <summary>The length of <see cref="ZiskStateList"/>, in bytes.</summary>
    internal static int ZiskStateListLength;

    /// <summary>Whether <see cref="KeepZiskStateList"/> has found the state list.</summary>
    internal static unsafe bool KeepsZiskStateList => ZiskStateList != null;

    /// <summary>Whether decoding has attached the nodes of <see cref="ZiskStateList"/> to libziskos's tries.</summary>
    internal static bool ZiskStateAttached;

    /// <summary>The bytes of the offsets and the chain id that start an encoded <c>StatelessInput</c>.</summary>
    private const int InputFixedLength = 2 * sizeof(uint) + sizeof(ulong);

    /// <summary>The bytes of the offsets of its three lists that start an encoded <c>ExecutionWitness</c>.</summary>
    private const int WitnessFixedLength = 3 * sizeof(uint);

    /// <remarks>
    /// On ZisK the input decodes as the generated code of <see cref="StatelessInput{TExecutionPayload}"/> and
    /// <see cref="ExecutionWitness"/> decodes it, in the same steps, but for the list of witness state nodes: libziskos's
    /// tries copy and key its nodes, and <see cref="Accelerators.ZiskMptAttach"/> checks the list as decoding does, so
    /// the guest pays for no node twice. Where the tries have no memory for the nodes, <paramref name="input"/> is left
    /// null and the generated code decodes the input.
    /// <para>
    /// It must accept and reject exactly the inputs the generated code does, so it changes with that code: a change to
    /// either container, or to the checks the generator emits for them, is made here too. The header limit is
    /// <see cref="ExecutionWitness.MaxHeaders"/>, the one the container declares.
    /// </para>
    /// </remarks>
    static partial void DecodeAttachingStateNodes<TExecutionPayload>(ReadOnlySpan<byte> data, ref StatelessInput<TExecutionPayload>? input)
        where TExecutionPayload : SszExecutionPayload, ISszCodec<TExecutionPayload>, new()
    {
        if (!ZiskFlag.IsActive)
            return;

        // Nothing is attached until the tries take this input's list, whatever an earlier decode attached.
        ZiskStateAttached = false;

        // StatelessInput: the offsets of its new payload request and of its witness, then its chain id.
        ValidateSszMinimumLength(data.Length, InputFixedLength, nameof(StatelessInput<TExecutionPayload>));
        int requestOffset = DecodeSszOffset(data.Slice(0, sizeof(uint)));
        int witnessOffset = DecodeSszOffset(data.Slice(sizeof(uint), sizeof(uint)));
        ulong chainId = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(2 * sizeof(uint), sizeof(ulong)));
        ValidateSszDynamicOffsets(data, InputFixedLength, nameof(StatelessInput<TExecutionPayload>), [requestOffset, witnessOffset]);

        // ExecutionWitness: the offsets of its state, code and header lists.
        ReadOnlySpan<byte> witness = data[witnessOffset..];
        ValidateSszMinimumLength(witness.Length, WitnessFixedLength, nameof(ExecutionWitness));
        int stateOffset = DecodeSszOffset(witness.Slice(0, sizeof(uint)));
        int codesOffset = DecodeSszOffset(witness.Slice(sizeof(uint), sizeof(uint)));
        int headersOffset = DecodeSszOffset(witness.Slice(2 * sizeof(uint), sizeof(uint)));
        ValidateSszDynamicOffsets(witness, WitnessFixedLength, nameof(ExecutionWitness), [stateOffset, codesOffset, headersOffset]);

        // An empty list attaches nothing, and the tries are attached, or not, as for any input.
        ReadOnlySpan<byte> state = witness.Slice(stateOffset, codesOffset - stateOffset);
        if (!state.IsEmpty)
        {
            if (!AttachesStateList)
                return;

            unsafe
            {
                switch (Accelerators.ZiskMptAttach((byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(state)), (uint)state.Length))
                {
                    case Accelerators.ZiskMptAttachResult.Attached:
                        break;
                    case Accelerators.ZiskMptAttachResult.NoMemory:
                        return;
                    default:
                        ThrowInvalidSszData(nameof(ExecutionWitness), "the state list is not a list of byte lists of at most 1024 bytes.");
                        break;
                }
            }
        }

        // Decoded only once the tries hold the nodes: where they have no memory, the generated code decodes the
        // request, and the guest, which frees nothing, would keep both.
        NewPayloadRequest<TExecutionPayload>.Decode(data.Slice(requestOffset, witnessOffset - requestOffset),
            out NewPayloadRequest<TExecutionPayload> newPayloadRequest);
        SszWitnessCodes.Decode(witness.Slice(codesOffset, headersOffset - codesOffset), out SszWitnessCodes[] codes);
        ReadOnlySpan<byte> headerList = witness[headersOffset..];
        if (headerList.Length >= sizeof(uint) && DecodeSszOffset(headerList) / sizeof(uint) > ExecutionWitness.MaxHeaders)
            ThrowInvalidSszData(nameof(ExecutionWitness), $"the header list holds more than {ExecutionWitness.MaxHeaders} headers.");
        SszWitnessHeader.Decode(headerList, out SszWitnessHeader[] headers);
        ValidateSszListLimit(headers.Length, ExecutionWitness.MaxHeaders, nameof(ExecutionWitness), nameof(ExecutionWitness.Headers));

        unsafe
        {
            ZiskStateList = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(state));
            ZiskStateListLength = state.Length;
        }

        ZiskStateAttached = !state.IsEmpty;
        input = new()
        {
            NewPayloadRequest = newPayloadRequest,
            // The nodes are libziskos's, read from the list where managed code needs them, which also counts them.
            Witness = new() { State = [], Codes = codes, Headers = headers },
            ChainId = chainId
        };
    }

    /// <summary>Whether decoding hands the state list to libziskos's tries. The guest CI builds with
    /// <c>no-memory.xml</c> stubs it false, so it decodes every input as where the tries have no memory for the nodes.</summary>
    private static bool AttachesStateList => true;

    /// <summary>Finds the witness state list in <paramref name="data"/>, the input of the ZisK guest, which lasts the
    /// whole run.</summary>
    /// <remarks>The witness starts with the offsets of its state list and of its code list, which follows the state
    /// list. Offsets out of range keep nothing: decoding then fails on them.</remarks>
    private static unsafe void KeepZiskStateList(ReadOnlySpan<byte> data)
    {
        // Only this input's list is kept, whatever an earlier decode kept.
        ZiskStateList = null;
        ZiskStateListLength = 0;
        if (data.Length < WitnessOffsetPosition + sizeof(uint))
            return;

        uint witness = BinaryPrimitives.ReadUInt32LittleEndian(data[WitnessOffsetPosition..]);
        if (witness > data.Length - 2 * sizeof(uint))
            return;

        ulong stateList = witness + (ulong)BinaryPrimitives.ReadUInt32LittleEndian(data[(int)witness..]);
        ulong codeList = witness + (ulong)BinaryPrimitives.ReadUInt32LittleEndian(data[((int)witness + sizeof(uint))..]);
        if (stateList > codeList || codeList > (ulong)data.Length)
            return;

        ZiskStateList = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(data)) + stateList;
        ZiskStateListLength = (int)(codeList - stateList);
    }
}
