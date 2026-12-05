// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nevm.Test;

[Parallelizable(ParallelScope.All)]
public class NevmValidationTests
{
    private static readonly Address Sender = new("0x00000000000000000000000000000000000a11ce");
    private static readonly Address Recipient = new("0x0000000000000000000000000000000000000b0b");
    private static readonly UInt256 Balance = 1_000_000_000_000_000_000;

    // Of valid form: both values in range, and a V of 27 that carries no chain id.
    private static Signature WellFormedSignature => new(UInt256.One, UInt256.One, 27);

    private static NevmEngine Engine(InMemoryDb db, bool validate = true) =>
        NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance, ValidateTransactions = validate }, db);

    private static TxBuilder Transfer() => new TxBuilder().WithSender(Sender).WithTo(Recipient).WithValue(1);

    private static Transaction With(Transaction tx, Signature? signature = null, ulong? chainId = null)
    {
        tx.Signature = signature;
        tx.ChainId = chainId;
        return tx;
    }

    private static Transaction Blob(Address? to, byte version)
    {
        Transaction tx = Transfer().WithFees(1, 1).Build();
        tx.Type = TxType.Blob;
        tx.To = to;
        tx.MaxFeePerBlobGas = 1;
        byte[] versionedHash = new byte[32];
        versionedHash[0] = version;
        tx.BlobVersionedHashes = [versionedHash];
        return tx;
    }

    private static IEnumerable<TestCaseData> MalformedTransactions()
    {
        static TestCaseData Case(string name, Transaction tx, string error) => new TestCaseData(tx, error).SetArgDisplayNames(name);

        yield return Case("priority fee above the fee cap", Transfer().WithFees(1, 2).Build(), TxErrorMessages.InvalidMaxPriorityFeePerGas);
        yield return Case("gas limit above the EIP-7825 cap", Transfer().WithGasLimit(TxBuilder.DefaultGasLimit + 1).Build(),
            TxErrorMessages.TxGasLimitCapExceeded(TxBuilder.DefaultGasLimit + 1, TxBuilder.DefaultGasLimit));
        yield return Case("blob transaction creating a contract", Blob(to: null, version: 1), TxErrorMessages.TxMissingTo);
        yield return Case("blob versioned hash of another version", Blob(Recipient, version: 2), TxErrorMessages.InvalidBlobVersionedHashVersion);
        yield return Case("unsigned legacy, with a wrong chain id", With(Transfer().Build(), chainId: 5), TxErrorMessages.InvalidTxChainId(1, 5));
        yield return Case("unsigned, with a wrong chain id", With(Transfer().WithFees(1, 1).Build(), chainId: 5), TxErrorMessages.InvalidTxChainId(1, 5));
        yield return Case("signed, with a wrong chain id", With(Transfer().WithFees(1, 1).Build(), WellFormedSignature, chainId: 5),
            TxErrorMessages.InvalidTxChainId(1, 5));
        yield return Case("signed, with a zero s", With(Transfer().Build(), new Signature(UInt256.One, UInt256.Zero, 27)), TxErrorMessages.InvalidTxSignature);
        yield return Case("signed typed, with a V carrying a chain id", With(Transfer().WithFees(1, 1).Build(), new Signature(UInt256.One, UInt256.One, 37), chainId: 1),
            TxErrorMessages.InvalidTxSignature);
    }

    [TestCaseSource(nameof(MalformedTransactions))]
    public void Transact_rejects_a_malformed_transaction_without_running_it(Transaction tx, string expectedError)
    {
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Balance);

        ExecutionResult result = Engine(db).Transact(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Invalid));
            Assert.That(result.Error, Is.EqualTo(expectedError));
            Assert.That(result.GasUsed, Is.Zero);
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.Zero);
            Assert.That(db.GetAccount(Sender)?.Balance, Is.EqualTo(Balance));
            Assert.That(db.GetAccount(Recipient), Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> WellFormedTransactions()
    {
        static TestCaseData Case(string name, Transaction tx) => new TestCaseData(tx).SetArgDisplayNames(name);

        yield return Case("unsigned legacy, without a chain id", Transfer().Build());
        yield return Case("unsigned legacy, with the engine's chain id", With(Transfer().Build(), chainId: 1));
        yield return Case("unsigned, without a chain id", Transfer().WithFees(1, 1).Build());
        yield return Case("unsigned, with the engine's chain id", With(Transfer().WithFees(1, 1).Build(), chainId: 1));
        yield return Case("signed, with the engine's chain id", With(Transfer().WithFees(1, 1).Build(), WellFormedSignature, chainId: 1));
    }

    [TestCaseSource(nameof(WellFormedTransactions))]
    public void Transact_runs_a_well_formed_transaction(Transaction tx)
    {
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Balance);

        ExecutionResult result = Engine(db).Transact(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(db.GetAccount(Recipient)?.Balance, Is.EqualTo(UInt256.One));
        }
    }

    // Rules that only the stateless validation enforces: the processor runs both transactions.
    private static IEnumerable<TestCaseData> RejectedOnlyByValidation()
    {
        static TestCaseData Case(string name, Transaction tx) => new TestCaseData(tx).SetArgDisplayNames(name);

        yield return Case("gas limit above the EIP-7825 cap", Transfer().WithGasLimit(TxBuilder.DefaultGasLimit + 1).Build());
        yield return Case("signed, with a zero s", With(Transfer().Build(), new Signature(UInt256.One, UInt256.Zero, 27)));
    }

    [TestCaseSource(nameof(RejectedOnlyByValidation))]
    public void Transact_without_validation_runs_what_validation_rejects(Transaction tx)
    {
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Balance);

        ExecutionResult result = Engine(db, validate: false).Transact(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
            Assert.That(db.GetAccount(Recipient)?.Balance, Is.EqualTo(UInt256.One));
        }
    }

    [TestCaseSource(nameof(RejectedOnlyByValidation))]
    public void Call_does_not_validate(Transaction tx)
    {
        ExecutionResult result = Engine(new InMemoryDb().WithAccount(Sender, Balance)).Call(tx);

        Assert.That(result.Status, Is.EqualTo(ExecutionStatus.Success), result.Error);
    }
}
