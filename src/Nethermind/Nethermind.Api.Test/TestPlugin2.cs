// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Api.Extensions;

namespace Nethermind.Api.Test
{
    public class TestPlugin2 : INethermindPlugin
    {
        public string Name { get; } = null!;
        public string Description { get; } = null!;
        public string Author { get; } = null!;

        public bool Enabled => true;
    }
}
