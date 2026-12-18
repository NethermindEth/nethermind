// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;

namespace Nethermind.Stateless.Execution.IO;

public partial struct ExecutionWitness
{
    private static partial IOwnedReadOnlyList<byte[]> StateNodes(SszWitnessState[] state) => new StateNodeList(state);
}
