// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Consensus.Test;

public class AccountPreconditionTests
{
    public enum Kind { Missing, CreatedEmpty, Funded, Contract }

    // Not a WorldState, so the precondition reads each field on its own.
    private sealed class FieldByField(IWorldState state) : WorldStateDecorator(state);

    private const int Combined = (int)(AccountFields.Existence | AccountFields.Balance | AccountFields.Code);

    [Test]
    public void One_read_of_the_account_decides_as_reads_of_each_field(
        [Values] Kind kind, [Values(1, 2, 4, 8, 16, 32, Combined)] int field, [Values] bool held)
    {
        WorldState state = (WorldState)TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        Address address = TestItem.AddressA;
        switch (kind)
        {
            case Kind.CreatedEmpty:
                state.CreateAccount(address, 0);
                break;
            case Kind.Funded:
                state.CreateAccount(address, 5, 2);
                break;
            case Kind.Contract:
                byte[] code = [0x00];
                state.CreateAccount(address, 0);
                state.InsertCode(address, Keccak.Compute(code), code, Osaka.Instance);
                break;
        }

        IWorldState fieldByField = new FieldByField(state);
        UInt256 balance = fieldByField.GetBalance(address);
        // A failing combined case differs only in its code hash, so a check that stops at an earlier field fails.
        bool earlierFieldsHeld = held || field == Combined;
        AccountPrecondition precondition = new()
        {
            Address = address,
            Fields = (AccountFields)field,
            Exists = fieldByField.AccountExists(address) == earlierFieldsHeld,
            IsDead = fieldByField.IsDeadAccount(address) == held,
            Nonce = fieldByField.GetNonce(address) + (held ? 0UL : 1UL),
            Balance = earlierFieldsHeld ? balance : balance + 1,
            MinimumBalance = earlierFieldsHeld ? balance : balance + 1,
            CodeHash = held ? fieldByField.GetCodeHash(address) : TestItem.KeccakA.ValueHash256
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(precondition.IsMet(state), Is.EqualTo(held));
            Assert.That(precondition.IsMet(fieldByField), Is.EqualTo(held));
        }
    }
}
