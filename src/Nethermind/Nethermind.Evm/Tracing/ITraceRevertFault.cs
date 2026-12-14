// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>Opts into an instruction fault notification after a successfully executed REVERT.</summary>
public interface ITraceRevertFault : ITxTracer;

/// <summary>Receives outer-frame faults without tracing successful instructions.</summary>
internal interface ITraceInstructionFault : ITxTracer
{
    Instruction? FaultingOpcode { get; set; }
    int StackLength { get; set; }
}
