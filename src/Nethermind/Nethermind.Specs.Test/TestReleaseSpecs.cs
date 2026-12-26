// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Specs;
using Nethermind.Specs.Forks;

namespace Nethermind.Specs.Test;

public static class TestReleaseSpecs
{
    public static IReleaseSpec FocilBogota => Eip7805Prototype.Instance;
}
