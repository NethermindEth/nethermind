// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Proof;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// An Arkiv node builds no execution witness: a block's state root is GolemDB's commitment, which the account-trie walk
/// of a witness cannot prove. The witness methods are not advertised, and every way to a witness is refused with one
/// error that says so.
/// </summary>
[TestFixture]
public class ArkivWitnessTests
{
    private static readonly PrivateKey Sender = ArkivHost.Keys[0];
    private static readonly Address Recipient = ArkivHost.Keys[8].Address;

    /// <summary>
    /// <c>engine_exchangeCapabilities</c> lists no witness method or endpoint, the plain methods stay, and the block
    /// processor does not capture witnesses, which it does when the witness method is advertised.
    /// </summary>
    [Test]
    public async Task The_witness_methods_are_not_advertised_and_no_witness_is_captured()
    {
        await using ArkivHost host = await ArkivHost.Start();
        FrozenDictionary<string, RpcCapabilityOptions> capabilities = host.Container.Resolve<IRpcCapabilitiesProvider>().GetEngineCapabilities();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capabilities.Keys.Where(static c => c.Contains("witness", StringComparison.OrdinalIgnoreCase)), Is.Empty);
            Assert.That(capabilities[nameof(IEngineRpcModule.engine_newPayloadV4)].IsEnabled(), Is.True, "the plain method stays");
            Assert.That(host.Container.Resolve<IMainProcessingContext>().BlockProcessor, Is.Not.InstanceOf<WitnessCapturingBlockProcessor>());
        }
    }

    /// <summary>
    /// <c>engine_newPayloadWithWitnessV4</c> is refused for a payload the node holds, and for a new one, which the refusal
    /// leaves unprocessed: <c>engine_newPayloadV4</c> imports it as before.
    /// </summary>
    [TestCase(true, TestName = "The_engine_witness_method_is_refused(known payload)")]
    [TestCase(false, TestName = "The_engine_witness_method_is_refused(new payload)")]
    public async Task The_engine_witness_method_is_refused(bool known)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = known ? await host.ProduceAndImport(Transfer()) : await host.Produce(Transfer());

        using ResultWrapper<NewPayloadWithWitnessV1Result> answer = await host.Engine.engine_newPayloadWithWitnessV4(
            ExecutionPayloadV3.Create(block), [], block.ParentBeaconBlockRoot, block.ExecutionRequests ?? []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(answer.ErrorCode, Is.EqualTo(ErrorCodes.MethodNotFound));
            Assert.That(answer.Result.Error, Is.EqualTo(ArkivWitnessRefusal.Message));
            Assert.That(host.BlockTree.FindBlock(block.Hash!) is not null, Is.EqualTo(known), "a new payload is not processed");
        }
        if (!known) Assert.That((await host.NewPayload(block)).Status, Is.EqualTo(PayloadStatus.Valid), "the plain method imports it");
    }

    /// <summary>
    /// The other ways to a witness of an imported block are refused with the same code and message, which the JSON-RPC
    /// service answers an <see cref="RpcErrorException"/> with: <c>debug_executionWitness</c>, <c>proof_call</c>, and
    /// the witness builder of the Engine API's SSZ witness endpoints.
    /// </summary>
    [TestCase("debug_executionWitness")]
    [TestCase("proof_call")]
    [TestCase("payload witness builder")]
    public async Task Every_other_way_to_a_witness_is_refused(string path)
    {
        await using ArkivHost host = await ArkivHost.Start();
        Block block = await host.ProduceAndImport(Transfer());
        Action witness = path switch
        {
            "debug_executionWitness" => () => host.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create().debug_executionWitness(new BlockParameter(block.Number)),
            "proof_call" => () => host.Container.Resolve<IRpcModuleFactory<IProofRpcModule>>().Create()
                .proof_call(new LegacyTransactionForRpc { To = Recipient }, new BlockParameter(block.Number)).Dispose(),
            _ => () => host.Container.Resolve<BlockWitnessGenerator>().Generate(block),
        };

        RpcErrorException refusal = Assert.Throws<RpcErrorException>(() => witness())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.Code, Is.EqualTo(ErrorCodes.MethodNotFound));
            Assert.That(refusal.Message, Is.EqualTo(ArkivWitnessRefusal.Message));
        }
    }

    private static Transaction Transfer() => Build.A.Transaction
        .WithType(TxType.EIP1559)
        .WithChainId(ArkivHost.ChainId)
        .WithNonce(0)
        .WithTo(Recipient)
        .WithValue(5)
        .WithGasLimit(21_000)
        .WithMaxFeePerGas(10 * Unit.GWei)
        .WithMaxPriorityFeePerGas(Unit.GWei)
        .SignedAndResolved(ArkivHost.Ecdsa, Sender)
        .TestObject;
}
