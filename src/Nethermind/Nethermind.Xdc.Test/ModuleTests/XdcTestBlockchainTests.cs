// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Precompiles;
using Nethermind.Evm;
using Nethermind.JsonRpc.Modules;
using Nethermind.State;
using Nethermind.Xdc.RPC;
using Nethermind.Xdc.Test.Helpers;
using NUnit.Framework;
using System;
using System.Threading.Tasks;
using static Nethermind.JsonRpc.Modules.RpcModuleProvider;

namespace Nethermind.Xdc.Test.ModuleTests;

internal class XdcTestBlockchainTests
{
    private XdcTestBlockchain _blockchain = null!;

    [SetUp]
    public async Task Setup() =>
        _blockchain = await XdcTestBlockchain.Create();

    [TearDown]
    public void TearDown() =>
        _blockchain?.Dispose();

    [Test]
    public void RpcModulesResolveFromTheContainer([Values(typeof(IXdcRpcModule), typeof(IXdcExtendedRpcModule), typeof(IXdcExtendedEthRpcModule), typeof(IXdcMasternodeEthRpcModule))] Type moduleType) =>
        Assert.That(_blockchain.Container.Resolve(moduleType), Is.Not.Null);

    /// <remarks>
    /// A JSON-RPC method name is a single global key and the provider keeps whichever module registered
    /// last, silently. The XDC overrides of core <c>eth_</c> methods only win because plugins register
    /// after the core modules, so this fails the moment that ordering changes rather than the node
    /// quietly serving the core client's answer on an XDC chain.
    /// </remarks>
    [Test]
    public void XdcOverridesTheCoreEthEndpoint([Values("eth_getAccountInfo", "eth_blobBaseFee")] string method)
    {
        IRpcModuleProvider provider = _blockchain.Container.Resolve<IRpcModuleProvider>();

        ResolvedMethodInfo? resolved = provider.Resolve(method);

        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved!.MethodInfo.DeclaringType, Is.EqualTo(typeof(IXdcExtendedEthRpcModule)));
    }

    [Test]
    public async Task FirstPragueBlockInstallsMulticall3()
    {
        _blockchain.ChangeReleaseSpec(spec => spec.IsEip2935Enabled = true);

        await _blockchain.AddBlock();

        BlockHeader head = _blockchain.BlockTree.Head!.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_blockchain.StateReader.GetCode(head, XdcMulticall3Installer.Address), Is.EqualTo(XdcMulticall3Installer.RuntimeCode));
            Assert.That(_blockchain.StateReader.GetNonce(head, XdcMulticall3Installer.Address), Is.EqualTo(1UL));
        }
    }

    [Test]
    public void PointEvaluationResolvesToTheStub() =>
        Assert.That(
            _blockchain.Container.Resolve<IPrecompileProvider>().GetPrecompiles()[PrecompiledAddresses.PointEvaluation].Precompile,
            Is.SameAs(XdcKzgStubPrecompile.Instance));

    [Test]
    public async Task SetupXdcChainAndValidateAllHeaders([Values(180, 91)] int count)
    {
        //Shorten the epoch length so we can run the test faster
        _blockchain.ChangeReleaseSpec((c) =>
        {
            c.EpochLength = 90UL;
            c.Gap = 45UL;
        });

        await _blockchain.AddBlocks(count);
        _blockchain.Timestamper.Set(DateTimeOffset.FromUnixTimeSeconds((long)_blockchain.BlockTree.Head!.Timestamp).UtcDateTime);
        IHeaderValidator headerValidator = _blockchain.Container.Resolve<IHeaderValidator>();
        BlockHeader parent = _blockchain.BlockTree.Genesis!;
        for (ulong i = 1; i < _blockchain.BlockTree.Head!.Number; i++)
        {
            Block? block = _blockchain.BlockTree.FindBlock(i, BlockTreeLookupOptions.None);
#pragma warning disable NUnit2045 // The block must exist before its header is validated.
            Assert.That(block, Is.Not.Null);
#pragma warning restore NUnit2045
            Assert.That(headerValidator.Validate(block!.Header, parent, false, out string? error), Is.True, "Header validation failed: " + error);
            parent = block.Header;
        }
    }
}
