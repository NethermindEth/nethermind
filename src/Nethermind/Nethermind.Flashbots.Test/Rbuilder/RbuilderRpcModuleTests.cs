// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Flashbots.Modules.Rbuilder;
using Nethermind.Int256;
using Nethermind.JsonRpc.Test;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Evm.State;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.State;
using NUnit.Framework;
using Bytes = Nethermind.Core.Extensions.Bytes;

namespace Nethermind.Flashbots.Test.Rbuilder;

public class RbuilderRpcModuleTests
{
    private IRbuilderRpcModule _rbuilderRpcModule = null!;
    private IWorldStateManager _worldStateManager = null!;
    private IContainer _container = null!;

    [SetUp]
    public void Setup()
    {
        IBlockTree blockTree = Build.A.BlockTree()
            .OfChainLength(10)
            .TestObject;

        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddModule(new FlashbotsModule(new FlashbotsConfig(), new JsonRpcConfig()))
            .AddSingleton<IBlockTree>(blockTree)
            .AddSingleton<ISpecProvider>(MainnetSpecProvider.Instance)
            .Build();

        _worldStateManager = _container.Resolve<IWorldStateManager>();
        _rbuilderRpcModule = _container.Resolve<IRbuilderRpcModule>();
    }

    [TearDown]
    public async Task TearDown() =>
        await _container.DisposeAsync();

    [Test]
    public async Task Get_code_by_hash_is_independent_of_state_root_calculation(
        [Values] bool codeExists, [Values] bool calculateStateRootFirst)
    {
        string code = "01234567012345670123456701234567012345670123456701234567012345670123456701234567012345670123456701234567012345670123456701234567";
        byte[] codeBytes = Bytes.FromHexString(code);
        Hash256 hash = Keccak.Compute(codeBytes);

        if (codeExists)
        {
            IWorldState worldState = new WorldState(_worldStateManager.GlobalWorldState, LimboLogs.Instance);
            using (worldState.BeginScope(IWorldState.PreGenesis))
            {
                worldState.CreateAccount(TestItem.AddressA, 100000);
                worldState.InsertCode(TestItem.AddressA, codeBytes, London.Instance);
                worldState.Commit(London.Instance);
                worldState.CommitTree(0);
            }
        }

        if (calculateStateRootFirst)
        {
            Dictionary<Address, AccountChange> diff = new()
            {
                [TestItem.AddressB] = new AccountChange { CodeHash = hash }
            };
            string calculation = await RpcTest.TestSerializedRequest(_rbuilderRpcModule, "rbuilder_calculateStateRoot", "LATEST", diff);
            Assert.That(calculation, Does.Contain("\"result\":\"0x"));
        }

        string response = await RpcTest.TestSerializedRequest(_rbuilderRpcModule, "rbuilder_getCodeByHash", hash);
        Assert.That(response, Does.Contain(codeExists ? code : "null"));
    }

    [Test]
    public async Task Test_calculateStateRoot()
    {
        Dictionary<Address, AccountChange> accountDiff = new()
        {
            [TestItem.AddressA] = new AccountChange()
            {
                Nonce = 10,
                Balance = 20,
                SelfDestructed = true,
                ChangedSlots = new Dictionary<UInt256, UInt256>()
            {
                {0,0}
            }
            }
        };

        string response = await RpcTest.TestSerializedRequest(_rbuilderRpcModule, "rbuilder_calculateStateRoot", "LATEST", accountDiff);
        Assert.That(response, Does.Contain("0x1df26ab740de451d16a6a902ccd0510943e6e70fae9739e65cf1aa16d8862a34"));
    }
}
