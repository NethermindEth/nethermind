// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NUnit.Framework;

namespace Nethermind.DocGen.Test;

public class NethermindAssembliesTests
{
    [Test]
    public void Version_is_the_release_without_build_metadata() =>
        Assert.That(NethermindAssemblies.Version, Does.Match(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$"));
}
