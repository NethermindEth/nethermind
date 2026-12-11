// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Extensions;
using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
public class StateOverridesTests
{
    private IWorldState _state = null!;
    private IOverridableCodeInfoRepository _codeRepo = null!;
    private IDisposable _stateScope = null!;

    [SetUp]
    public void SetUp()
    {
        _state = TestWorldStateFactory.CreateForTest();
        _stateScope = _state.BeginScope(IWorldState.PreGenesis);
        _codeRepo = Substitute.For<IOverridableCodeInfoRepository>();
    }

    [TearDown]
    public void TearDown() => _stateScope.Dispose();

    private static IEnumerable<TestCaseData> ValidNonceCases() =>
    [
        new TestCaseData(ulong.MaxValue).SetName("ulong_max"),
        new TestCaseData(ulong.MaxValue - 1).SetName("ulong_max_minus_one"),
        new TestCaseData(0ul).SetName("zero"),
    ];

    [TestCaseSource(nameof(ValidNonceCases))]
    public void nonce_override_within_uint64_range_does_not_throw(ulong nonce)
    {
        Dictionary<Address, AccountOverride> overrides = new()
        {
            { TestItem.AddressA, new AccountOverride { Nonce = nonce } }
        };

        Action act = () => _state.ApplyStateOverridesNoCommit(_codeRepo, overrides, Shanghai.Instance);

        Assert.That(act, Throws.Nothing);
    }

    [Test]
    public void override_with_no_state_fields_does_not_create_account()
    {
        // An override with no state-changing fields (e.g. movePrecompileToAddress only)
        // must not inject an empty account into the trie — that would alter the stateRoot.
        Dictionary<Address, AccountOverride> overrides = new()
        {
            { TestItem.AddressA, new AccountOverride() },
        };

        _state.ApplyStateOverridesNoCommit(_codeRepo, overrides, Shanghai.Instance);

        Assert.That(_state.TryGetAccount(TestItem.AddressA, out _), Is.False);
    }

    [Test]
    public void override_with_balance_creates_account_in_state()
    {
        Dictionary<Address, AccountOverride> overrides = new()
        {
            { TestItem.AddressA, new AccountOverride { Balance = 100 } },
        };

        _state.ApplyStateOverridesNoCommit(_codeRepo, overrides, Shanghai.Instance);

        Assert.That(_state.TryGetAccount(TestItem.AddressA, out _), Is.True);
    }

    [Test]
    public void storage_only_override_preserves_synthetic_account_on_commit()
    {
        UInt256 slot = 1;
        Dictionary<Address, AccountOverride> overrides = new()
        {
            {
                TestItem.AddressA,
                new AccountOverride
                {
                    StateDiff = new Dictionary<UInt256, Hash256>
                    {
                        [slot] = Hash256.FromBytesWithPadding([0x2a]),
                    },
                }
            },
        };

        _state.ApplyStateOverrides(_codeRepo, overrides, Shanghai.Instance, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_state.TryGetAccount(TestItem.AddressA, out _), Is.True);
            _state.Get(new StorageCell(TestItem.AddressA, slot), out UInt256 storageValue1);
            Assert.That(storageValue1.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x2a }));
        }
    }

    [Test]
    public void code_replaced_after_reading_is_applied_by_its_own_bytes()
    {
        AccountOverride accountOverride = new EthereumJsonSerializer().Deserialize<AccountOverride>("{\"code\":\"0x6001600201\"}");
        byte[] replacement = [0x60, 0x2a, 0x5b];
        accountOverride.Code = replacement;
        CodeInfo? applied = null;
        _codeRepo.When(static r => r.SetCodeOverride(Arg.Any<IReleaseSpec>(), TestItem.AddressA, Arg.Any<CodeInfo>()))
            .Do(call => applied = call.ArgAt<CodeInfo>(2));

        _state.ApplyStateOverridesNoCommit(_codeRepo, new Dictionary<Address, AccountOverride> { { TestItem.AddressA, accountOverride } }, Shanghai.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_state.GetCodeHash(TestItem.AddressA), Is.EqualTo(ValueKeccak.Compute(replacement)));
            Assert.That(applied!.CodeSpan.SequenceEqual(replacement), Is.True);
        }
    }
}
