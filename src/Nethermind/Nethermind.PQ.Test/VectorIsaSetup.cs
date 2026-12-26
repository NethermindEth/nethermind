// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Test;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

/// <summary>
/// Fails this assembly's run when it was pinned to an instruction set it did not get.
/// </summary>
/// <remarks>
/// The hash kernels and the code that feeds them choose their batches by vector width, so each run covers one width only.
/// </remarks>
[SetUpFixture]
public class VectorIsaSetup
{
    [OneTimeSetUp]
    public void Check_instruction_set_expectations() => VectorIsaExpectations.AssertPinnedInstructionSet();
}
