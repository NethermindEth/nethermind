// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Evm.Tracing;

/// <summary>Observes the cost of successful contract verifiers during frame gas estimation.</summary>
public interface IContractProofTracer : ITxTracer
{
    /// <summary>Reports the gas consumed before charging the proof frame's full execution limit.</summary>
    void ReportContractProof(int frameIndex, ulong gasUsed);
}
