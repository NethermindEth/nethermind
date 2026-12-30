// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using NUnit.Framework;

namespace Nethermind.Core.Test;

public class Eip7997ConstantsTests
{
    [Test]
    public void Factory_code_hash_is_the_hash_of_the_factory_code() =>
        Assert.That(ValueKeccak.Compute(Eip7997Constants.FactoryCode.Span), Is.EqualTo(Eip7997Constants.FactoryCodeHash));
}
