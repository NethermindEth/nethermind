// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using NUnit.Framework;

namespace Nethermind.Core.Test;

public class Eip7997ConstantsTests
{
    [Test]
    public void Factory_code_hash_is_the_hash_of_the_factory_code() =>
        Assert.That(ValueKeccak.Compute(Eip8141Constants.Eip7997FactoryCode), Is.EqualTo(new ValueHash256("0x2fa86add0aed31f33a762c9d88e807c475bd51d0f52bd0955754b2608f7e4989")));
}
