// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Frozen;
using Nethermind.Core;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Blockchain;
using Nethermind.Evm.State;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using System;
using Nethermind.State;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.Evm.Test;

[TestFixture, Parallelizable]
public class CodeInfoRepositoryTests
{
    private static readonly IReleaseSpec _releaseSpec;

    private static readonly byte[] _delegationTargetCode = new byte[32];

    static CodeInfoRepositoryTests()
    {
        _releaseSpec = ReleaseSpecSubstitute.Create();
        _releaseSpec.Precompiles.Returns(FrozenSet<AddressAsKey>.Empty);
        _releaseSpec.IsEip7702Enabled.Returns(true);
    }

    /// <summary>Precompile numbers a chain might register, including ones the index array cannot hold.</summary>
    /// <remarks>Ethereum's stop at 0x100 (RIP-7212), which is what the index array is sized against, but a
    /// plugin may register anywhere: Taiko's L1Sload and L1StaticCall sit at 0x10001 and 0x10002, and at
    /// 0x8000_0000 the number no longer fits an <see cref="int"/>, so it comes back negative. Indexing by
    /// precompile number is only sound if all of those are still resolved. The membership half of the same
    /// contract is covered against the real spec in <c>ReleaseSpecTests</c>; the substitute here answers
    /// <c>IsPrecompile</c> from its own arrangement, so it could not tell us anything about it.</remarks>
    private static readonly long[] PrecompileNumbers = [1, 2, 9, 0x11, 0x100, 0x101, 0x10001, 0x10002, 0x8000_0000];

    [TestCaseSource(nameof(PrecompileNumbers))]
    public void Precompile_is_resolved_whatever_its_number(long number)
    {
        Address address = Address.FromNumber((UInt256)(ulong)number);
        CodeInfo expected = new(Substitute.For<IPrecompile>());

        IPrecompileProvider provider = Substitute.For<IPrecompileProvider>();
        provider.GetPrecompiles().Returns(new Dictionary<AddressAsKey, CodeInfo>
        {
            [Address.FromNumber(UInt256.One)] = new(Substitute.For<IPrecompile>()),
            [address] = expected,
        }.ToFrozenDictionary());

        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.Precompiles.Returns(new AddressAsKey[] { Address.FromNumber(UInt256.One), address }.ToFrozenSet());

        CodeInfoRepository repository = new(Substitute.For<IWorldState>(), provider);

        Assert.That(repository.GetCachedCodeInfo(address, false, spec, out _), Is.SameAs(expected));
    }

    [Test]
    public void Delegated_precompile_records_its_account_and_returns_empty_code()
    {
        Address target = IdentityPrecompile.Address;
        IWorldState worldState = Substitute.For<IWorldState>();
        CodeInfoRepository repository = new(worldState, NoPrecompiles());

        Assert.That(repository.GetDelegatedCodeInfo(target, Prague.Instance), Is.SameAs(CodeInfo.Empty));
        worldState.Received(1).RecordAccountAccess(target);
        worldState.Received(1).AddAccountRead(target);
    }

    private static IPrecompileProvider NoPrecompiles()
    {
        IPrecompileProvider provider = Substitute.For<IPrecompileProvider>();
        provider.GetPrecompiles().Returns(FrozenDictionary<AddressAsKey, CodeInfo>.Empty);
        return provider;
    }

    /// <summary>Replacing an account's code must be visible immediately, not answered from the memo.</summary>
    /// <remarks>
    /// <see cref="CacheCodeInfoRepository"/> can hold both versions of the code. It must use the hash
    /// re-read from world state on every call, including after restoring a snapshot.
    /// </remarks>
    [Test]
    public void Changed_code_is_not_answered_from_the_last_resolved_code()
    {
        byte[] first = [(byte)Instruction.STOP];
        byte[] second = [(byte)Instruction.JUMPDEST, (byte)Instruction.STOP];

        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        CacheCodeInfoRepository repository = new(stateProvider, NoPrecompiles(), new StaticCodeCache(64));

        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, first, _releaseSpec);

        // Resolve twice so the second answer is the one the memo serves.
        Assert.That(repository.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(first));
        Assert.That(repository.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(first));

        Snapshot snapshot = stateProvider.TakeSnapshot();
        stateProvider.InsertCode(TestItem.AddressA, second, _releaseSpec);
        Assert.That(repository.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(second));

        stateProvider.Restore(snapshot);
        Assert.That(repository.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(first));
    }

    [Test]
    public void Alternating_contracts_refresh_the_shared_cache_independently()
    {
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        ICodeCache cache = Substitute.For<ICodeCache>();
        CacheCodeInfoRepository repository = new(state, NoPrecompiles(), cache);
        ValueHash256 first = AddCode(TestItem.AddressA, [(byte)Instruction.STOP]);
        ValueHash256 second = AddCode(TestItem.AddressB, [(byte)Instruction.JUMPDEST]);

        // Keep the two ticker refreshes one hit apart.
        const int RefreshInterval = 64;
        Resolve(TestItem.AddressA);
        for (int i = 1; i < RefreshInterval; i++)
        {
            Resolve(TestItem.AddressA);
            Resolve(TestItem.AddressB);
        }

        cache.Received(1).Get(in first);
        cache.Received(1).Get(in second);
        Resolve(TestItem.AddressA);
        Resolve(TestItem.AddressB);
        cache.Received(2).Get(in first);
        cache.Received(1).Get(in second);
        Resolve(TestItem.AddressB);
        cache.Received(2).Get(in second);

        void Resolve(Address address) => repository.GetCachedCodeInfo(address, false, _releaseSpec, out _);

        ValueHash256 AddCode(Address address, byte[] body)
        {
            state.CreateAccount(address, 0);
            state.InsertCode(address, body, _releaseSpec);
            ValueHash256 hash = state.GetCodeHash(address);
            CodeInfo code = new(body);
            code.StampCodeHash(in hash);
            cache.Get(in hash).Returns(code);
            return hash;
        }
    }

    /// <summary>Two accounts sharing a code hash share its body; a different one must not be confused.</summary>
    [Test]
    public void Different_accounts_resolve_their_own_code()
    {
        byte[] shared = [(byte)Instruction.STOP];
        byte[] other = [(byte)Instruction.JUMPDEST, (byte)Instruction.STOP];

        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        CacheCodeInfoRepository repository = new(stateProvider, NoPrecompiles(), new StaticCodeCache(64));

        foreach (Address address in (Address[])[TestItem.AddressA, TestItem.AddressB, TestItem.AddressC])
        {
            stateProvider.CreateAccount(address, 0);
        }

        stateProvider.InsertCode(TestItem.AddressA, shared, _releaseSpec);
        stateProvider.InsertCode(TestItem.AddressB, shared, _releaseSpec);
        stateProvider.InsertCode(TestItem.AddressC, other, _releaseSpec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(shared));
            Assert.That(repository.GetCachedCodeInfo(TestItem.AddressC, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(other));
            Assert.That(repository.GetCachedCodeInfo(TestItem.AddressB, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(shared));
            Assert.That(repository.GetCachedCodeInfo(TestItem.AddressC, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(other));
            Assert.That(repository.GetCachedCodeInfo(TestItem.AddressC, false, _releaseSpec, out _).CodeSpan, Is.SequenceEqualTo(other));
        }
    }

    /// <summary>A cached instance must not be re-pointed at a different code hash.</summary>
    /// <remarks>The last-resolved memo decides which bytecode executes from the stamped hash alone, so a
    /// stamp that is not the keccak of the body would serve the wrong contract with no diagnostic.</remarks>
    [Test]
    public void Cached_code_cannot_be_re_stamped_with_another_hash()
    {
        byte[] code = [(byte)Instruction.STOP];
        CodeInfo codeInfo = new(code);
        StaticCodeCache cache = new(64);

        cache.Set(ValueKeccak.Compute(code), codeInfo);

        Assert.That(() => cache.Set(ValueKeccak.Compute([(byte)Instruction.JUMPDEST]), codeInfo),
            Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public void Ordinary_address_is_not_taken_for_a_precompile()
    {
        // Sixteen leading zero bytes is what makes an address a candidate; this has none.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestItem.AddressA.CouldBePrecompile(), Is.False);
            Assert.That(_releaseSpec.IsPrecompile(TestItem.AddressA), Is.False);

            // Zero clears the shape guard — index 0 — so only the set can reject it.
            Assert.That(Address.Zero.CouldBePrecompile(), Is.True);
            Assert.That(_releaseSpec.IsPrecompile(Address.Zero), Is.False);
        }
    }

    public static IEnumerable<TestCaseData> NotDelegationCodeCases()
    {
        byte[] rndAddress = new byte[20];
        TestContext.CurrentContext.Random.NextBytes(rndAddress);
        //Change first byte of the delegation header
        byte[] code = [.. Eip7702Constants.DelegationHeader, .. rndAddress];
        code[0] = TestContext.CurrentContext.Random.NextByte(0xee);
        yield return new TestCaseData(code).SetName("Corrupted first byte of delegation header");
        //Change second byte of the delegation header
        code = [.. Eip7702Constants.DelegationHeader, .. rndAddress];
        code[1] = TestContext.CurrentContext.Random.NextByte(0x2, 0xff);
        yield return new TestCaseData(code).SetName("Corrupted second byte of delegation header");
        //Change third byte of the delegation header
        code = [.. Eip7702Constants.DelegationHeader, .. rndAddress];
        code[2] = TestContext.CurrentContext.Random.NextByte(0x1, 0xff);
        yield return new TestCaseData(code).SetName("Corrupted third byte of delegation header");
        code = [.. Eip7702Constants.DelegationHeader, .. new byte[21]];
        yield return new TestCaseData(code).SetName("Address too long (21 bytes)");
        code = [.. Eip7702Constants.DelegationHeader, .. new byte[19]];
        yield return new TestCaseData(code).SetName("Address too short (19 bytes)");
    }

    [TestCaseSource(nameof(NotDelegationCodeCases))]
    public void TryGetDelegation_CodeIsNotDelegation_ReturnsFalse(byte[] code)
    {
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable _scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, code, _releaseSpec);
        EthereumCodeInfoRepository sut = new(stateProvider);

        Assert.That(sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out _), Is.EqualTo(false));
    }

    [TestCase(false, TestName = "Missing account")]
    [TestCase(true, TestName = "Existing empty-code account")]
    public void TryGetDelegation_AccountWithoutCode_DoesNotLoadCodeInfo(bool createAccount)
    {
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        if (createAccount)
        {
            stateProvider.CreateAccount(TestItem.AddressA, 0);
        }

        LoadTrackingCodeInfoRepository sut = new(stateProvider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out _), Is.False);

            Assert.That(sut.LoadCalled, Is.False);
        }
    }

    public static IEnumerable<TestCaseData> DelegationCodeCases()
    {
        byte[] address = new byte[20];
        byte[] code = [.. Eip7702Constants.DelegationHeader, .. address];
        yield return new TestCaseData(code).SetName("Valid delegation with zero address");
        TestContext.CurrentContext.Random.NextBytes(address);
        code = [.. Eip7702Constants.DelegationHeader, .. address];
        yield return new TestCaseData(code).SetName("Valid delegation with random address");
    }

    [TestCaseSource(nameof(DelegationCodeCases))]
    public void TryGetDelegation_CodeTryGetDelegation_ReturnsTrue(byte[] code)
    {
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable _scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, code, _releaseSpec);
        EthereumCodeInfoRepository sut = new(stateProvider);

        Assert.That(sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out _), Is.EqualTo(true));
    }

    [TestCaseSource(nameof(DelegationCodeCases))]
    public void TryGetDelegation_CodeTryGetDelegation_CorrectDelegationAddressIsSet(byte[] code)
    {
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, code, _releaseSpec);
        EthereumCodeInfoRepository sut = new(stateProvider);

        sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out Address? result);

        Assert.That(result, Is.EqualTo(new Address(code.Slice(3, Address.Size))));
    }

    public static IEnumerable<TestCaseData> DelegationCodeBeforeAndAfterPragueCases()
    {
        foreach (TestCaseData testCase in DelegationCodeCases())
        {
            byte[] code = (byte[])testCase.Arguments[0]!;
            yield return new TestCaseData(code, Prague.Instance, true, _delegationTargetCode).SetName($"{testCase.TestName}, Prague");
            yield return new TestCaseData(code, Cancun.Instance, false, code).SetName($"{testCase.TestName}, Cancun");
        }

        byte[] toPrecompile = [.. Eip7702Constants.DelegationHeader, .. IdentityPrecompile.Address.Bytes];
        yield return new TestCaseData(toPrecompile, Prague.Instance, true, Array.Empty<byte>()).SetName("Valid delegation to a precompile holding code, Prague");
    }

    [TestCaseSource(nameof(DelegationCodeBeforeAndAfterPragueCases))]
    public void GetCachedCodeInfo_DelegatedCode_FollowsDelegationOnlyWhenEip7702Enabled(byte[] code, IReleaseSpec spec, bool followed, byte[] expectedCode)
    {
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, code, spec);
        Address delegationAddress = new(code.Slice(3, Address.Size));
        stateProvider.CreateAccount(delegationAddress, 0);
        stateProvider.InsertCode(delegationAddress, _delegationTargetCode, spec);
        EthereumCodeInfoRepository sut = new(stateProvider);

        CodeInfo result = sut.GetCachedCodeInfo(TestItem.AddressA, true, spec, out Address? delegated);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.CodeSpan, Is.SequenceEqualTo(expectedCode));
            Assert.That(result.IsPrecompile, Is.False);
            Assert.That(delegated, Is.EqualTo(followed ? delegationAddress : null));
        }
    }

    [Test]
    public void Cached_delegation_address_is_reused_and_tracks_code_replacement_and_restore()
    {
        Address firstTarget = TestItem.AddressB;
        Address secondTarget = TestItem.AddressC;
        byte[] firstDelegation = [.. Eip7702Constants.DelegationHeader, .. firstTarget.Bytes];
        byte[] secondDelegation = [.. Eip7702Constants.DelegationHeader, .. secondTarget.Bytes];
        byte[] ordinaryCode = [(byte)Instruction.STOP];

        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.CreateAccount(firstTarget, 0);
        stateProvider.CreateAccount(secondTarget, 0);
        stateProvider.InsertCode(TestItem.AddressA, firstDelegation, _releaseSpec);
        CacheCodeInfoRepository sut = new(stateProvider, NoPrecompiles(), new StaticCodeCache(64));

        CodeInfo first = sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? firstAddress);
        CodeInfo repeated = sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? repeatedAddress);
        bool firstTryHasDelegation = sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out Address? firstTryAddress);
        bool repeatedTryHasDelegation = sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out Address? repeatedTryAddress);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repeated, Is.SameAs(first));
            Assert.That(repeatedAddress, Is.SameAs(firstAddress));
            Assert.That(firstTryHasDelegation, Is.True);
            Assert.That(repeatedTryHasDelegation, Is.True);
            Assert.That(firstTryAddress, Is.SameAs(firstAddress));
            Assert.That(repeatedTryAddress, Is.SameAs(firstAddress));
            Assert.That(firstAddress, Is.EqualTo(firstTarget));
            Assert.That(first.CodeSpan, Is.SequenceEqualTo(firstDelegation));
        }

        Snapshot snapshot = stateProvider.TakeSnapshot();
        stateProvider.InsertCode(TestItem.AddressA, secondDelegation, _releaseSpec);
        sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? secondAddress);
        bool secondTryHasDelegation = sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out Address? secondTryAddress);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondTryHasDelegation, Is.True);
            Assert.That(secondTryAddress, Is.SameAs(secondAddress));
            Assert.That(secondAddress, Is.EqualTo(secondTarget));
            Assert.That(secondAddress, Is.Not.SameAs(firstAddress));
        }

        stateProvider.InsertCode(TestItem.AddressA, ordinaryCode, _releaseSpec);
        CodeInfo ordinary = sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? noAddress);
        bool ordinaryTryHasDelegation = sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out Address? ordinaryTryAddress);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordinaryTryHasDelegation, Is.False);
            Assert.That(ordinaryTryAddress, Is.Null);
            Assert.That(noAddress, Is.Null);
            Assert.That(ordinary.CodeSpan, Is.SequenceEqualTo(ordinaryCode));
        }

        stateProvider.Restore(snapshot);
        CodeInfo restored = sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? restoredAddress);
        bool restoredTryHasDelegation = sut.TryGetDelegation(TestItem.AddressA, _releaseSpec, out Address? restoredTryAddress);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored, Is.SameAs(first));
            Assert.That(restoredTryHasDelegation, Is.True);
            Assert.That(restoredTryAddress, Is.SameAs(restoredAddress));
            Assert.That(restoredTryAddress, Is.SameAs(firstAddress));
            Assert.That(restoredAddress, Is.SameAs(firstAddress));
            Assert.That(restoredAddress, Is.EqualTo(firstTarget));
        }
    }

    [Test]
    public void Noop_code_cache_resolves_delegation_code_from_world_state_each_time()
    {
        byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressB.Bytes];
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, delegation, _releaseSpec);
        CountingWorldState countingState = new(stateProvider);
        CacheCodeInfoRepository sut = new(countingState, NoPrecompiles(), NoopCodeCache.Instance);

        CodeInfo first = sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? firstAddress);
        CodeInfo second = sut.GetCachedCodeInfo(TestItem.AddressA, false, _releaseSpec, out Address? secondAddress);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(countingState.CodeReads, Is.EqualTo(2));
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(secondAddress, Is.Not.SameAs(firstAddress));
            Assert.That(secondAddress, Is.EqualTo(TestItem.AddressB));
        }
    }

    private sealed class CountingWorldState(IWorldState state) : WorldStateDecorator(state)
    {
        public int CodeReads { get; private set; }

        public override ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
        {
            CodeReads++;
            return base.GetCode(in codeHash);
        }
    }

    [Test]
    public void Code_miss_in_parallel_execution_runs_from_the_buffer_read_out_of_the_store()
    {
        // A cache-busting block misses on every call: the one copy out of the store must be the buffer execution
        // runs from, through the traced block-access-list state, and the account read must still be recorded.
        NativeTestMemDb codeDb = new();
        byte[] code = [0x60, 0x01, 0x00];
        IWorldState parent = TestWorldStateFactory.CreateForTest(codeDb: codeDb);
        Hash256 stateRoot;
        using (parent.BeginScope(IWorldState.PreGenesis))
        {
            parent.CreateAccount(TestItem.AddressA, 0);
            parent.InsertCode(TestItem.AddressA, code, Amsterdam.Instance);
            parent.Commit(Amsterdam.Instance, isGenesis: true);
            parent.CommitTree(0);
            stateRoot = parent.StateRoot;
        }

        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).TestObject)
            .TestObject;
        BlockAccessListBasedWorldState blockState = new(parent, LimboLogs.Instance);
        blockState.SetBlockAccessIndex(1);
        blockState.Setup(Build.A.Block.WithHeader(baseBlock).WithBlockAccessList(bal).TestObject);
        using IDisposable scope = parent.BeginScope(baseBlock);
        blockState.SetParentReader(parent);
        TracedAccessWorldState traced = new(blockState, parallel: true);
        BlockAccessListAtIndex generated = new() { Index = 1 };
        traced.SetGeneratingBlockAccessList(generated);

        CodeInfo codeInfo = new CodeInfoRepository(traced, NoPrecompiles())
            .GetCachedCodeInfo(TestItem.AddressA, followDelegation: false, Amsterdam.Instance, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeInfo.CodeSpan, Is.SequenceEqualTo(code));
            Assert.That(Unsafe.AreSame(ref MemoryMarshal.GetReference(codeInfo.CodeSpan), ref MemoryMarshal.GetReference(codeInfo.ExecutionCodeSpan)), Is.True,
                "execution must run from the buffer read out of the store, not a second copy");
            Assert.That(generated.HasAccount(TestItem.AddressA), Is.True);
        }
        codeDb.KeyWasReadWithFlags(ValueKeccak.Compute(code).ToByteArray(), ReadFlags.HintCacheMiss);
    }

    [TestCaseSource(nameof(NotDelegationCodeCases))]
    public void GetCachedCodeInfo_CodeIsNotDelegation_ReturnsCodeOfAddress(byte[] code)
    {
        IWorldState stateProvider = TestWorldStateFactory.CreateForTest();
        using IDisposable _ = stateProvider.BeginScope(IWorldState.PreGenesis);
        stateProvider.CreateAccount(TestItem.AddressA, 0);
        stateProvider.InsertCode(TestItem.AddressA, code, _releaseSpec);

        EthereumCodeInfoRepository sut = new(stateProvider);

        Assert.That(sut.GetCachedCodeInfo(TestItem.AddressA, _releaseSpec), Is.EqualTo(new CodeInfo(code)));
    }

    private sealed class LoadTrackingCodeInfoRepository(IWorldState worldState) : CodeInfoRepository(worldState, new EthereumPrecompileProvider())
    {
        public bool LoadCalled { get; private set; }

        protected override CodeInfo LoadCodeInfo(Address address, in ValueHash256 codeHash)
        {
            LoadCalled = true;
            return CodeInfo.Empty;
        }
    }
}
