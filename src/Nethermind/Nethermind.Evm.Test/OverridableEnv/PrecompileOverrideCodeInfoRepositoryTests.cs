// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test.OverridableEnv;

[Parallelizable(ParallelScope.All)]
public class PrecompileOverrideCodeInfoRepositoryTests
{
    [Test]
    public void Retained_native_overrides_cache_dispatch_and_plain_code_views(
        [Values] bool movedRepository, [Values] bool dynamicAddress, [Values] bool designatorFirst)
    {
        IReleaseSpec spec = Prague.Instance;
        Address address = dynamicAddress ? TestItem.AddressB : IdentityPrecompile.Address;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        ICodeInfoRepository inner = dynamicAddress ? Substitute.For<ICodeInfoRepository>() : new EthereumCodeInfoRepository(worldState);
        if (dynamicAddress) inner.GetPrecompile(address, spec).Returns(IdentityPrecompile.Instance);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository repository = new(inner, worldState, overrides, new(disableOnAccountOverride: false));
        ICodeInfoRepository reader = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : repository;
        byte[] ordinary = [(byte)Instruction.STOP];
        byte[] designator = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressA.Bytes];

        foreach (byte[] code in designatorFirst ? new[] { designator, ordinary } : new[] { ordinary, designator })
        {
            worldState.ApplyStateOverridesNoCommit(repository, new() { [address] = new() { Code = code } }, spec);
            CodeInfo dispatch = reader.GetCachedCodeInfo(address, followDelegation: true, spec, out Address? delegated);
            CodeInfo plain = reader.GetDelegatedCodeInfo(address, spec);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(dispatch.Precompile, Is.SameAs(IdentityPrecompile.Instance));
                Assert.That(dispatch.CodeSpan, Is.SequenceEqualTo(code));
                Assert.That(delegated, Is.Null, "a native precompile does not follow its visible designator");
                Assert.That(plain.IsPrecompile, Is.False);
                Assert.That(plain.CodeSpan, Is.SequenceEqualTo(code));
                Assert.That(reader.GetPrecompile(address, spec), Is.SameAs(IdentityPrecompile.Instance));
                Assert.That(reader.GetCachedCodeInfo(address, followDelegation: false, spec, out _), Is.SameAs(dispatch));
                Assert.That(reader.GetDelegatedCodeInfo(address, spec), Is.SameAs(plain), "no per-lookup code-info allocation");
            }
        }
    }

    [Test]
    public void Retained_native_code_views_follow_code_writes_reverts_and_env_reset()
    {
        IReleaseSpec spec = Prague.Instance;
        Address address = IdentityPrecompile.Address;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        OverridableCodeInfoRepository repository = new(new EthereumCodeInfoRepository(worldState), worldState,
            precompileOverridePolicy: new(disableOnAccountOverride: false));
        Snapshot beforeOverride = worldState.TakeSnapshot();
        worldState.ApplyStateOverridesNoCommit(repository, new() { [address] = new() { Code = [(byte)Instruction.STOP] } }, spec);
        Snapshot beforeWrite = worldState.TakeSnapshot();
        worldState.InsertCode(address, new byte[] { (byte)Instruction.INVALID }, spec);
        CodeInfo changed = repository.GetCachedCodeInfo(address, spec);
        CodeInfo changedPlain = repository.GetDelegatedCodeInfo(address, spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed.Precompile, Is.SameAs(IdentityPrecompile.Instance));
            Assert.That(changed.CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.INVALID }));
            Assert.That(changedPlain.IsPrecompile, Is.False);
            Assert.That(changedPlain.CodeSpan.SequenceEqual(changed.CodeSpan), Is.True);
            Assert.That(repository.GetCachedCodeInfo(address, spec), Is.SameAs(changed));
            Assert.That(repository.GetDelegatedCodeInfo(address, spec), Is.SameAs(changedPlain));
        }

        worldState.Restore(beforeWrite);
        CodeInfo restored = repository.GetCachedCodeInfo(address, spec);
        CodeInfo restoredPlain = repository.GetDelegatedCodeInfo(address, spec);
        repository.ResetPrecompileOverrides(spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Precompile, Is.SameAs(IdentityPrecompile.Instance));
            Assert.That(restored.CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
            Assert.That(restoredPlain.IsPrecompile, Is.False);
            Assert.That(restoredPlain.CodeSpan.SequenceEqual(restored.CodeSpan), Is.True);
            Assert.That(repository.GetCachedCodeInfo(address, spec), Is.SameAs(restored));
            Assert.That(repository.GetDelegatedCodeInfo(address, spec), Is.SameAs(restoredPlain));
        }

        worldState.Restore(beforeOverride);
        repository.ResetOverrides();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.GetCachedCodeInfo(address, spec).Precompile, Is.SameAs(IdentityPrecompile.Instance));
            Assert.That(repository.GetCachedCodeInfo(address, spec).CodeSpan.IsEmpty, Is.True);
            Assert.That(repository.GetDelegatedCodeInfo(address, spec).CodeSpan.IsEmpty, Is.True);
        }
    }

    /// <summary>
    /// A code change after the override, here an EIP-7702 designator written to the overridden account, reaches both
    /// repositories, and a revert brings back the override's views.
    /// </summary>
    [Test]
    public void Overridden_views_follow_code_writes_in_both_repositories(
        [Values] bool movedRepository, [Values] bool dynamicAddress, [Values] bool retainNative)
    {
        IReleaseSpec spec = Prague.Instance;
        Address address = dynamicAddress ? TestItem.AddressB : IdentityPrecompile.Address;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        ICodeInfoRepository inner = dynamicAddress ? Substitute.For<ICodeInfoRepository>() : new EthereumCodeInfoRepository(worldState);
        if (dynamicAddress) inner.GetPrecompile(address, spec).Returns(IdentityPrecompile.Instance);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository repository = new(inner, worldState, overrides, new(disableOnAccountOverride: !retainNative));
        ICodeInfoRepository reader = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : repository;
        byte[] overridden = [(byte)Instruction.STOP];
        byte[] designator = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressA.Bytes];
        worldState.ApplyStateOverridesNoCommit(repository, new() { [address] = new() { Code = overridden } }, spec);
        bool native = retainNative;
        if (dynamicAddress && !native)
        {
            // A dynamic address that loses native dispatch is an ordinary account, which neither repository overrides.
            Assert.Pass();
        }

        Snapshot beforeWrite = worldState.TakeSnapshot();
        worldState.InsertCode(address, designator, spec);
        CodeInfo dispatch = reader.GetCachedCodeInfo(address, followDelegation: false, spec, out _);
        CodeInfo plain = reader.GetDelegatedCodeInfo(address, spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dispatch.IsPrecompile, Is.EqualTo(native));
            if (native) Assert.That(dispatch.Precompile, Is.SameAs(IdentityPrecompile.Instance));
            Assert.That(dispatch.CodeSpan, Is.SequenceEqualTo(designator));
            Assert.That(plain.IsPrecompile, Is.False);
            Assert.That(plain.CodeSpan, Is.SequenceEqualTo(designator), "delegating to the account executes its current code");
            if (movedRepository || native)
                Assert.That(reader.GetDelegatedCodeInfo(address, spec), Is.SameAs(plain), "the refreshed view is cached");
        }

        worldState.Restore(beforeWrite);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.GetCachedCodeInfo(address, followDelegation: false, spec, out _).CodeSpan, Is.SequenceEqualTo(overridden));
            Assert.That(reader.GetDelegatedCodeInfo(address, spec).CodeSpan, Is.SequenceEqualTo(overridden));
        }
    }

    [Test]
    public void Retained_native_views_survive_a_fork_activating_a_precompile([Values] bool movedRepository)
    {
        Address address = Address.FromNumber(0x0b);
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository inner = new(worldState);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository repository = new(inner, worldState, overrides, new(disableOnAccountOverride: false));
        worldState.ApplyStateOverridesNoCommit(repository, new() { [address] = new() { Code = [(byte)Instruction.STOP] } }, Cancun.Instance);

        repository.ResetPrecompileOverrides(Prague.Instance);
        ICodeInfoRepository reader = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : repository;
        CodeInfo dispatch = reader.GetCachedCodeInfo(address, Prague.Instance);
        CodeInfo plain = reader.GetDelegatedCodeInfo(address, Prague.Instance);
        repository.ResetPrecompileOverrides(Prague.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dispatch.IsPrecompile, Is.True);
            Assert.That(dispatch.CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
            Assert.That(plain.IsPrecompile, Is.False);
            Assert.That(plain.CodeSpan.SequenceEqual(dispatch.CodeSpan), Is.True);
            Assert.That(reader.GetCachedCodeInfo(address, Prague.Instance), Is.SameAs(dispatch));
            Assert.That(reader.GetDelegatedCodeInfo(address, Prague.Instance), Is.SameAs(plain));
        }
    }

    [Test]
    public void Explicit_move_keeps_origin_code_and_destination_native_code_views(
        [Values] bool preservePrecompiles, [Values] bool movedRepository)
    {
        IReleaseSpec spec = Prague.Instance;
        Address source = IdentityPrecompile.Address;
        Address destination = TestItem.AddressA;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository inner = new(worldState);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository repository = new(inner, worldState, overrides, new(disableOnAccountOverride: !preservePrecompiles));
        worldState.ApplyStateOverridesNoCommit(repository, new() { [destination] = new() { Code = [(byte)Instruction.STOP] } }, spec);
        if (preservePrecompiles)
            worldState.ApplyStateOverridesNoCommit(repository, new() { [source] = new() { Code = [(byte)Instruction.INVALID] } }, spec);
        worldState.ApplyStateOverridesNoCommit(repository, new()
        {
            [source] = new() { MovePrecompileToAddress = destination, Code = [(byte)Instruction.RETURN] }
        }, spec);
        ICodeInfoRepository reader = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : repository;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.GetCachedCodeInfo(source, spec).IsPrecompile, Is.False);
            Assert.That(reader.GetCachedCodeInfo(source, spec).CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.RETURN }));
            Assert.That(reader.GetPrecompile(source, spec), Is.Null);
            Assert.That(reader.GetCachedCodeInfo(destination, spec).Precompile, Is.SameAs(IdentityPrecompile.Instance));
            Assert.That(reader.GetCachedCodeInfo(destination, spec).CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
            Assert.That(reader.GetDelegatedCodeInfo(destination, spec).IsPrecompile, Is.False);
            Assert.That(reader.GetDelegatedCodeInfo(destination, spec).CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
        }
    }

    [Test]
    public void Account_overrides_preserve_native_dispatch_only_when_opted_in(
        [Values] bool preservePrecompiles,
        [Values("empty", "balance", "nonce", "code", "state", "stateDiff")] string field)
    {
        IReleaseSpec spec = Prague.Instance;
        Address address = IdentityPrecompile.Address;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository inner = new(worldState);
        OverridableCodeInfoRepository repository = preservePrecompiles
            ? new(inner, worldState, precompileOverridePolicy: new(disableOnAccountOverride: false))
            : new(inner, worldState);
        Dictionary<UInt256, Hash256> storage = new() { [UInt256.One] = Hash256.FromBytesWithPadding([2]) };
        AccountOverride accountOverride = field switch
        {
            "balance" => new() { Balance = 7 },
            "nonce" => new() { Nonce = 3 },
            "code" => new() { Code = [(byte)Instruction.STOP] },
            "state" => new() { State = storage },
            "stateDiff" => new() { StateDiff = storage },
            _ => new()
        };

        worldState.ApplyStateOverridesNoCommit(repository, new() { [address] = accountOverride }, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.GetCachedCodeInfo(address, spec).IsPrecompile, Is.EqualTo(preservePrecompiles));
            Assert.That(repository.GetPrecompile(address, spec), Is.EqualTo(preservePrecompiles ? IdentityPrecompile.Instance : null));
            if (field is "state" or "stateDiff")
            {
                worldState.Get(new StorageCell(address, UInt256.One), out UInt256 value);
                Assert.That(value, Is.EqualTo((UInt256)2));
            }
            if (field == "code") Assert.That(worldState.GetCode(address).Span, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
            if (field == "balance") Assert.That(worldState.GetBalance(address), Is.EqualTo((UInt256)7));
            if (field == "nonce") Assert.That(worldState.GetNonce(address), Is.EqualTo(3UL));
        }
    }

    [Test]
    public void Preserving_precompiles_does_not_block_ordinary_code_overrides([Values] bool preservePrecompiles)
    {
        IReleaseSpec spec = Prague.Instance;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        OverridableCodeInfoRepository repository = new(new EthereumCodeInfoRepository(worldState), worldState,
            precompileOverridePolicy: new(disableOnAccountOverride: !preservePrecompiles));

        worldState.ApplyStateOverridesNoCommit(repository, new()
        {
            [TestItem.AddressA] = new() { Code = [(byte)Instruction.STOP] }
        }, spec);

        Assert.That(repository.GetCachedCodeInfo(TestItem.AddressA, spec).CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
    }

    [Test]
    public void Explicit_moves_still_allow_code_at_the_removed_native_origin([Values] bool preservePrecompiles, [Values] bool dynamicAddress)
    {
        IReleaseSpec spec = Prague.Instance;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        Address source = dynamicAddress ? TestItem.AddressB : IdentityPrecompile.Address;
        ICodeInfoRepository inner = dynamicAddress ? Substitute.For<ICodeInfoRepository>() : new EthereumCodeInfoRepository(worldState);
        if (dynamicAddress)
        {
            inner.GetPrecompile(source, spec).Returns(IdentityPrecompile.Instance);
            inner.GetCachedCodeInfo(source, false, spec, out _).ReturnsForAnyArgs(new CodeInfo(IdentityPrecompile.Instance));
        }
        OverridableCodeInfoRepository repository = new(inner, worldState,
            precompileOverridePolicy: new(disableOnAccountOverride: !preservePrecompiles));

        worldState.ApplyStateOverridesNoCommit(repository, new()
        {
            [source] = new() { MovePrecompileToAddress = TestItem.AddressA, Code = [(byte)Instruction.STOP] }
        }, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.GetPrecompile(source, spec), Is.Null);
            Assert.That(repository.GetCachedCodeInfo(source, spec).CodeSpan, Is.SequenceEqualTo(new byte[] { (byte)Instruction.STOP }));
            Assert.That(repository.GetPrecompile(TestItem.AddressA, spec), Is.SameAs(IdentityPrecompile.Instance));
        }
    }

    /// <summary>
    /// After <see cref="IOverridableCodeInfoRepository.ResetPrecompileOverrides"/>, an EIP-7702 delegation to a restored
    /// fork precompile runs empty code even when an earlier override left bytecode in the state (#16464).
    /// </summary>
    [Test]
    public void GetDelegatedCodeInfo_of_restored_precompile_is_empty_despite_stale_state_code(
        [Values] bool movedRepository)
    {
        IReleaseSpec spec = Prague.Instance;
        Address address = IdentityPrecompile.Address;
        byte[] staleCode = [(byte)Instruction.STOP];
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository inner = new(worldState);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository repository = new(inner, worldState, overrides);
        worldState.ApplyStateOverridesNoCommit(repository, new() { [address] = new() { Code = staleCode } }, spec);
        Assert.That(repository.GetDelegatedCodeInfo(address, spec).CodeSpan, Is.SequenceEqualTo(staleCode));

        repository.ResetPrecompileOverrides(spec);
        ICodeInfoRepository reader = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : repository;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(worldState.GetCode(address).Span, Is.SequenceEqualTo(staleCode), "stale override bytecode stays in state");
            Assert.That(reader.GetCachedCodeInfo(address, spec).IsPrecompile, Is.True);
            Assert.That(reader.GetDelegatedCodeInfo(address, spec).CodeSpan.IsEmpty, Is.True);
        }
    }

    /// <summary>
    /// A top-level call that follows an authorization-set designator must also hit the restored-precompile empty path.
    /// Routing followDelegation through the inner repository used to skip that check (#16464).
    /// </summary>
    [Test]
    public void GetCachedCodeInfo_follow_delegation_to_restored_precompile_is_empty(
        [Values] bool movedRepository)
    {
        IReleaseSpec spec = Prague.Instance;
        Address precompile = IdentityPrecompile.Address;
        Address delegator = TestItem.AddressB;
        byte[] staleCode = [(byte)Instruction.STOP];
        byte[] designator = [.. Eip7702Constants.DelegationHeader, .. precompile.Bytes];
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository inner = new(worldState);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository repository = new(inner, worldState, overrides);
        worldState.ApplyStateOverridesNoCommit(repository, new() { [precompile] = new() { Code = staleCode } }, spec);
        repository.ResetPrecompileOverrides(spec);
        worldState.CreateAccount(delegator, 0);
        worldState.InsertCode(delegator, designator, spec);
        ICodeInfoRepository reader = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : repository;

        CodeInfo followed = reader.GetCachedCodeInfo(delegator, followDelegation: true, spec, out Address? delegated);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(delegated, Is.EqualTo(precompile));
            Assert.That(followed.CodeSpan.IsEmpty, Is.True);
            Assert.That(worldState.GetCode(precompile).Span, Is.SequenceEqualTo(staleCode), "stale override bytecode stays in state");
        }
    }

    /// <summary>
    /// A simulated block that crosses into a fork adding a precompile must dispatch it, even at an address whose code
    /// an earlier block overrode.
    /// </summary>
    [Test]
    public void ResetPrecompileOverrides_drops_code_override_at_address_the_next_spec_makes_a_precompile()
    {
        Address bls12G1Add = Address.FromNumber(0x0b);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Cancun.Instance.IsPrecompile(bls12G1Add), Is.False);
            Assert.That(Prague.Instance.IsPrecompile(bls12G1Add), Is.True);
        }

        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        OverridableCodeInfoRepository repository = new(new EthereumCodeInfoRepository(worldState), worldState);
        repository.SetCodeOverride(Cancun.Instance, bls12G1Add, new CodeInfo(new byte[] { 0x00 }));

        repository.ResetPrecompileOverrides(Prague.Instance);

        Assert.That(repository.GetCachedCodeInfo(bls12G1Add, Prague.Instance).IsPrecompile, Is.True);
    }

    /// <summary>A call to a move destination records the account in the EIP-7928 block access list.</summary>
    [Test]
    public void GetCachedCodeInfo_at_move_destination_records_the_account_access()
    {
        Address movedTo = Address.FromNumber(0x123456);
        IWorldState worldState = Substitute.For<IWorldState>();
        CodeOverrideStore overrides = new();
        overrides.Precompiles[movedTo] = new CodeInfo(IdentityPrecompile.Instance);
        MovedPrecompileCodeInfoRepository repository = new(Substitute.For<ICodeInfoRepository>(), worldState, overrides);

        CodeInfo codeInfo = repository.GetCachedCodeInfo(movedTo, followDelegation: false, Prague.Instance, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeInfo.IsPrecompile, Is.True);
            worldState.Received().AddAccountRead(movedTo);
            worldState.Received().RecordAccountAccess(movedTo);
        }
    }

    /// <summary>Before Prague a code override holding an EIP-7702 designator is ordinary code, as in geth.</summary>
    [Test]
    public void GetCachedCodeInfo_follows_overridden_delegation_only_when_eip7702_is_enabled([Values] bool movedPrecompileRepository, [Values] bool eip7702Enabled)
    {
        IReleaseSpec spec = eip7702Enabled ? Prague.Instance : Cancun.Instance;
        Address overridden = Address.FromNumber(1);
        Address target = TestItem.AddressB;
        byte[] designator = [.. Eip7702Constants.DelegationHeader, .. target.Bytes];
        byte[] targetCode = [(byte)Instruction.STOP];

        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        worldState.CreateAccount(target, 0);
        worldState.InsertCode(target, targetCode, spec);
        EthereumCodeInfoRepository inner = new(worldState);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository overridable = new(inner, worldState, overrides);
        overridable.SetCodeOverride(spec, overridden, new CodeInfo(designator));
        ICodeInfoRepository repository = movedPrecompileRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : overridable;

        CodeInfo codeInfo = repository.GetCachedCodeInfo(overridden, followDelegation: true, spec, out Address? delegation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeInfo.CodeSpan, Is.SequenceEqualTo(eip7702Enabled ? targetCode : designator));
            Assert.That(delegation, Is.EqualTo(eip7702Enabled ? target : null));
        }
    }

    [Test]
    public void GetCachedCodeInfo_follows_existing_delegation_to_precompile_with_or_without_override(
        [Values] bool movedRepository, [Values] bool overrideTarget)
    {
        IReleaseSpec spec = Prague.Instance;
        IWorldState worldState = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository inner = new(worldState);
        worldState.CreateAccount(TestItem.AddressA, 0);
        inner.SetDelegation(worldState, Precompile, TestItem.AddressA, spec);
        worldState.CreateAccount(Precompile, 0);
        worldState.InsertCode(Precompile, CodeA, spec);
        CodeOverrideStore overrides = new();
        OverridableCodeInfoRepository overridable = new(inner, worldState, overrides);
        if (overrideTarget) overridable.SetCodeOverride(spec, Precompile, new CodeInfo(CodeB));
        ICodeInfoRepository repository = movedRepository ? new MovedPrecompileCodeInfoRepository(inner, worldState, overrides) : overridable;

        CodeInfo codeInfo = repository.GetCachedCodeInfo(TestItem.AddressA, followDelegation: true, spec, out Address? delegationAddress);

        using (Assert.EnterMultipleScope())
        {
            // An active override still runs as code. With no override, a delegation to the precompile is empty
            // even when earlier bytecode is still stored at that address (#16464).
            Assert.That(codeInfo.CodeSpan, Is.SequenceEqualTo(overrideTarget ? CodeB : []));
            Assert.That(delegationAddress, Is.EqualTo(Precompile));
        }
    }

    private static readonly IReleaseSpec SetCodeFromSpec = new Amsterdam { IsEip8298Enabled = true };
    private static readonly Address Precompile = IdentityPrecompile.Address;
    private static readonly Address Destination = Address.FromNumber(0x123456);
    private static readonly byte[] CodeA = [0x60, 0x0a, 0x00];
    private static readonly byte[] CodeB = [0x60, 0x0b, 0x00];

    /// <summary>
    /// Code at an overridden precompile address can replace itself, with SETCODEFROM (EIP-8298) for example: a block
    /// access list worker serves the current code, the override's code again after a revert to its hash, and leaves the
    /// env's store as it is.
    /// </summary>
    [Test]
    public void GetCachedCodeInfo_at_overridden_precompile_address_follows_its_code_hash()
    {
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        CodeOverrideStore store = new();
        MovedPrecompileCodeInfoRepository repository = CreateWorkerRepository(state, store,
            new() { [Precompile] = new() { Code = CodeA } }, out TracedAccessWorldState worker, out _);
        (CodeInfo overrideCode, _, ValueHash256 overrideHash) = store.Code[Precompile];

        Assert.That(Lookup(), Is.SameAs(overrideCode), "override");
        Snapshot beforeAdoption = worker.TakeSnapshot();
        worker.AdoptCode(Precompile, ValueKeccak.Compute(CodeB), CodeB, SetCodeFromSpec);
        Assert.That(Lookup().Code.ToArray(), Is.EqualTo(CodeB), "adopted");
        Snapshot afterAdoption = worker.TakeSnapshot();
        worker.InsertCode(Precompile, ValueKeccak.OfAnEmptyString, ReadOnlyMemory<byte>.Empty, SetCodeFromSpec);
        Assert.That(Lookup(), Is.SameAs(CodeInfo.Empty), "emptied");
        worker.Restore(afterAdoption);
        Assert.That(Lookup().Code.ToArray(), Is.EqualTo(CodeB), "restored adoption");
        worker.Restore(beforeAdoption);
        Assert.That(Lookup(), Is.SameAs(overrideCode), "restored override");

        (CodeInfo storedCode, _, ValueHash256 storedHash) = store.Code[Precompile];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storedCode, Is.SameAs(overrideCode), "store entry: code");
            Assert.That(storedHash, Is.EqualTo(overrideHash), "store entry: hash");
        }

        CodeInfo Lookup() => repository.GetCachedCodeInfo(Precompile, followDelegation: true, SetCodeFromSpec, out _);
    }

    [Test]
    public void GetPrecompile_at_overridden_precompile_address_and_move_destination_records_no_access()
    {
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        CodeOverrideStore store = new();
        MovedPrecompileCodeInfoRepository repository = CreateWorkerRepository(state, store,
            new() { [Precompile] = new() { Code = CodeA, MovePrecompileToAddress = Destination } }, out _, out BlockAccessListAtIndex slice);

        AssertProbes("override");
        state.InsertCode(Precompile, CodeB, SetCodeFromSpec);
        AssertProbes("changed");

        repository.GetCachedCodeInfo(Precompile, followDelegation: true, SetCodeFromSpec, out _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slice.AccountCount, Is.EqualTo(1), "after a code lookup");
            Assert.That(slice.HasAccount(Precompile), Is.True, "after a code lookup");
        }

        void AssertProbes(string step)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(repository.GetPrecompile(Precompile, SetCodeFromSpec), Is.Null, $"{step}: overridden address");
                Assert.That(repository.GetPrecompile(Destination, SetCodeFromSpec), Is.SameAs(IdentityPrecompile.Instance), $"{step}: destination");
                Assert.That(slice.AccountCount, Is.Zero, $"{step}: recorded accounts");
            }
        }
    }

    /// <summary>
    /// With retained native dispatch the lookup records no access either: an overridden address that keeps its env's
    /// precompile answers with it, even when the worker's own repository has none there, and a code override at an
    /// ordinary address leaves the answer to the worker's repository.
    /// </summary>
    [Test]
    public void GetPrecompile_with_retained_native_dispatch_records_no_access()
    {
        Address dynamic = TestItem.AddressB;
        Address ordinary = TestItem.AddressC;
        IPrecompile workerPrecompile = Sha256Precompile.Instance;
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        ICodeInfoRepository envInner = Substitute.For<ICodeInfoRepository>();
        envInner.GetPrecompile(dynamic, SetCodeFromSpec).Returns(IdentityPrecompile.Instance);
        envInner.GetPrecompile(ordinary, SetCodeFromSpec).Returns((IPrecompile?)null);
        ICodeInfoRepository workerInner = Substitute.For<ICodeInfoRepository>();
        workerInner.GetPrecompile(dynamic, SetCodeFromSpec).Returns((IPrecompile?)null);
        workerInner.GetPrecompile(ordinary, SetCodeFromSpec).Returns(workerPrecompile);
        CodeOverrideStore store = new();
        state.ApplyStateOverridesNoCommit(new OverridableCodeInfoRepository(envInner, state, store, new(disableOnAccountOverride: false)),
            new() { [dynamic] = new() { Code = CodeA }, [ordinary] = new() { Code = CodeA } }, SetCodeFromSpec);
        // Written to the backing state, not through the worker, so the worker's slice starts empty.
        state.InsertCode(dynamic, CodeB, SetCodeFromSpec);
        MovedPrecompileCodeInfoRepository repository = CreateWorker(state, store, out _, out BlockAccessListAtIndex slice, workerInner);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.GetPrecompile(dynamic, SetCodeFromSpec), Is.SameAs(IdentityPrecompile.Instance), "retained native dispatch");
            Assert.That(repository.GetPrecompile(ordinary, SetCodeFromSpec), Is.SameAs(workerPrecompile), "ordinary address");
            Assert.That(slice.AccountCount, Is.Zero, "recorded accounts");
        }
    }

    /// <summary>
    /// Under a policy that retains native dispatch, a worker that rebuilt a view at an overridden precompile address
    /// answers each later override's dispatch in both lookups, though it sees the same code hash at each lookup.
    /// </summary>
    [Test]
    public void Worker_lookups_follow_each_override_dispatch_at_the_same_code_hash()
    {
        Address moveTarget = Sha256Precompile.Address;
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        CodeOverrideStore store = new();
        OverridableCodeInfoRepository env = new(new EthereumCodeInfoRepository(state), state, store, new(disableOnAccountOverride: false));
        MovedPrecompileCodeInfoRepository repository = CreateWorker(state, store, out _, out _);

        // The move target keeps its own native dispatch, so the move must win over its entry.
        Apply("retained", IdentityPrecompile.Instance, new() { [Precompile] = new() { Code = CodeA }, [moveTarget] = new() { Code = CodeA } });
        Apply("moved away", null, new() { [Precompile] = new() { Code = CodeA, MovePrecompileToAddress = moveTarget } });
        Assert.That(repository.GetPrecompile(moveTarget, SetCodeFromSpec), Is.SameAs(IdentityPrecompile.Instance), "move target");
        Apply("retained again", IdentityPrecompile.Instance, new() { [Precompile] = new() { Code = CodeA } });

        // Each application is followed by the same code write, so the worker sees the same code hash at each lookup.
        void Apply(string step, IPrecompile? expected, Dictionary<Address, AccountOverride> overrides)
        {
            state.ApplyStateOverridesNoCommit(env, overrides, SetCodeFromSpec);
            state.InsertCode(Precompile, CodeB, SetCodeFromSpec);
            CodeInfo codeInfo = repository.GetCachedCodeInfo(Precompile, followDelegation: false, SetCodeFromSpec, out _);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(repository.GetPrecompile(Precompile, SetCodeFromSpec), Is.SameAs(expected), $"{step}: lookup");
                Assert.That(codeInfo.Precompile, Is.SameAs(expected), $"{step}: code lookup");
                Assert.That(codeInfo.Code.ToArray(), Is.EqualTo(CodeB), $"{step}: code");
            }
        }
    }

    /// <summary>
    /// A reset that gives a retained override another precompile of the same type changes both lookups to it, though
    /// the worker had rebuilt a view at the same code hash with the first one.
    /// </summary>
    [Test]
    public void Worker_lookups_follow_a_reset_to_another_precompile_of_the_same_type()
    {
        IPrecompile first = Substitute.For<IPrecompile>();
        IPrecompile second = Substitute.For<IPrecompile>();
        IPrecompile active = first;
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        ICodeInfoRepository envInner = Substitute.For<ICodeInfoRepository>();
        envInner.GetPrecompile(Precompile, SetCodeFromSpec).Returns(_ => active);
        CodeOverrideStore store = new();
        OverridableCodeInfoRepository env = new(envInner, state, store, new(disableOnAccountOverride: false));
        MovedPrecompileCodeInfoRepository repository = CreateWorker(state, store, out _, out _);

        state.ApplyStateOverridesNoCommit(env, new() { [Precompile] = new() { Code = CodeA } }, SetCodeFromSpec);
        state.InsertCode(Precompile, CodeB, SetCodeFromSpec);
        Assert.That(Lookup().Precompile, Is.SameAs(first), "first");

        // The reset sees the installed code hash, so only the new precompile rebuilds the entry.
        state.InsertCode(Precompile, CodeA, SetCodeFromSpec);
        active = second;
        state.ApplyStateOverridesNoCommit(env, null, SetCodeFromSpec);
        state.InsertCode(Precompile, CodeB, SetCodeFromSpec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.GetType(), Is.SameAs(first.GetType()), "same runtime type");
            Assert.That(repository.GetPrecompile(Precompile, SetCodeFromSpec), Is.SameAs(second), "lookup");
            Assert.That(Lookup().Precompile, Is.SameAs(second), "code lookup");
        }

        CodeInfo Lookup() => repository.GetCachedCodeInfo(Precompile, followDelegation: false, SetCodeFromSpec, out _);
    }

    /// <summary>Applies <paramref name="overrides"/> as the RPC routes do and wraps a block access list worker over <paramref name="state"/>.</summary>
    private static MovedPrecompileCodeInfoRepository CreateWorkerRepository(IWorldState state, CodeOverrideStore store,
        Dictionary<Address, AccountOverride> overrides, out TracedAccessWorldState worker, out BlockAccessListAtIndex slice)
    {
        state.ApplyStateOverridesNoCommit(new OverridableCodeInfoRepository(new EthereumCodeInfoRepository(state), state, store), overrides, SetCodeFromSpec);
        return CreateWorker(state, store, out worker, out slice);
    }

    /// <summary>Wraps <paramref name="state"/> as a block access list worker over the env's <paramref name="store"/>.</summary>
    private static MovedPrecompileCodeInfoRepository CreateWorker(IWorldState state, CodeOverrideStore store,
        out TracedAccessWorldState worker, out BlockAccessListAtIndex slice, ICodeInfoRepository? inner = null)
    {
        worker = new TracedAccessWorldState(state, false);
        slice = new BlockAccessListAtIndex();
        worker.SetGeneratingBlockAccessList(slice);
        return new MovedPrecompileCodeInfoRepository(inner ?? new EthereumCodeInfoRepository(worker), worker, store);
    }
}
