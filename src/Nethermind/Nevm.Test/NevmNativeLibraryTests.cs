// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nevm.Test;

[Parallelizable(ParallelScope.All)]
public class NevmNativeLibraryTests
{
    private static readonly Address Sender = new("0x00000000000000000000000000000000000a11ce");
    private static readonly Address Contract = new("0x000000000000000000000000000000000000c0de");
    private static readonly Address Recipient = new("0x0000000000000000000000000000000000000b0b");
    private static readonly Address Missing = new("0x0000000000000000000000000000000000000123");
    private static readonly UInt256 Balance = 1_000_000_000_000_000_000;

    [Test]
    public void Create_throws_naming_each_library_the_fork_needs_and_cannot_load()
    {
        DllNotFoundException notFound = new("libfirst.so: cannot open shared object file");
        NativeLibraryProbe[] probes =
        [
            new("FirstLibrary", "the first precompile", new FailingPrecompile(notFound), [], ECRecoverPrecompile.Address),
            new("SecondLibrary", "the second precompile",
                new FailingPrecompile(new TypeInitializationException("Binding", new EntryPointNotFoundException("no export"))), [], BN254AddPrecompile.Address),
            new("UnusedLibrary", "a precompile after Berlin", new FailingPrecompile(notFound), [], SecP256r1Precompile.Address),
            new("HealthyLibrary", "a healthy precompile", new FailingPrecompile(null), [], ModExpPrecompile.Address),
        ];

        NativeLibraryUnavailableException? exception = Assert.Throws<NativeLibraryUnavailableException>(
            () => NevmEngine.Create(new NevmOptions { Spec = Berlin.Instance }, new InMemoryDb(), probes));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Libraries, Is.EqualTo(new[] { "FirstLibrary", "SecondLibrary" }));
            Assert.That(exception.Message, Does.Contain("FirstLibrary").And.Contain("SecondLibrary").And.Contain(notFound.Message).And.Contain("no export"));
            Assert.That(exception.Message, Does.Not.Contain("UnusedLibrary").And.Not.Contain("HealthyLibrary"));
            Assert.That(exception.InnerException, Is.SameAs(notFound));
        }
    }

    [Test]
    public void Load_failure_during_a_call_throws_and_leaves_the_engine_usable()
    {
        DllNotFoundException notFound = new("libmissing.so: cannot open shared object file");
        // STATICCALL the failing precompile, which takes the VM's direct precompile path, then return.
        byte[] code = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(Missing).PushData(100_000)
            .Op(Instruction.STATICCALL).Op(Instruction.POP).Done;
        InMemoryDb db = new InMemoryDb().WithAccount(Sender, Balance).WithCode(Contract, code);
        NevmEngine engine = NevmEngine.Create(new NevmOptions
        {
            Spec = Osaka.Instance,
            ExtraPrecompiles = new Dictionary<Address, IPrecompile> { [Missing] = new FailingPrecompile(notFound) },
        }, db);

        NativeLibraryUnavailableException? direct = Assert.Throws<NativeLibraryUnavailableException>(
            () => engine.Transact(new TxBuilder().WithSender(Sender).WithTo(Missing).WithFees(1, 1).Build()));
        NativeLibraryUnavailableException? nested = Assert.Throws<NativeLibraryUnavailableException>(
            () => engine.Call(new TxBuilder().WithSender(Sender).WithTo(Contract).Build()));
        ExecutionResult after = engine.Transact(new TxBuilder().WithSender(Sender).WithTo(Recipient).WithValue(1).Build());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(direct!.InnerException, Is.SameAs(notFound));
            Assert.That(direct.Message, Does.Contain(nameof(FailingPrecompile)).And.Contain(notFound.Message));
            Assert.That(direct.Libraries, Is.Empty, "every library of the default probes loads");
            Assert.That(nested!.InnerException, Is.SameAs(notFound));
            Assert.That(after.Status, Is.EqualTo(ExecutionStatus.Success), after.Error);
            Assert.That(db.GetAccount(Recipient)?.Balance, Is.EqualTo(UInt256.One));
            Assert.That(db.GetAccount(Sender)?.Nonce, Is.EqualTo(1UL), "only the last transaction counts");
            Assert.That(db.GetAccount(Sender)?.Balance, Is.EqualTo(Balance - 1), "the failed transaction paid no fee");
        }
    }

    /// <summary>Throws <paramref name="fault"/>, as a precompile whose native library cannot be loaded does, unless it is <c>null</c>.</summary>
    private sealed class FailingPrecompile(Exception? fault) : IPrecompile
    {
        public ulong BaseGasCost(IReleaseSpec releaseSpec) => 0;

        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => 0;

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => fault is null ? Array.Empty<byte>() : throw fault;
    }
}
