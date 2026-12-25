// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

/// <summary>EIP-8141 in-pool validation-prefix simulation over the node's own wiring.</summary>
/// <remarks>A deploy frame deposits code into the env's <see cref="ICodeCache"/>, and nothing journals a code
/// cache, so the deposit outlives the rollback that discards the prefix. What keeps that off the main
/// processing cache is the registration giving the simulator an env with its own cache; only a simulator
/// resolved from the container exercises it.</remarks>
[TestFixture]
public class FrameTxPrefixSimulatorCodeCacheTests
{
    private static readonly Address Factory = Eip8141Constants.Eip7997FactoryAddress;
    private static readonly byte[] Salt = new byte[32];

    [Test]
    public async Task A_simulated_deploy_frame_does_not_deposit_into_the_main_processing_code_cache()
    {
        // Marked so that a failure can only be this deployment's deposit, not another fixture's.
        byte[] deployedCode = Prepare.EvmCode
            .PushData(0x8141).Op(Instruction.POP)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        byte[] initCode = Prepare.EvmCode.ForInitOf(deployedCode).Done;
        Address deployed = ContractAddress.From(Factory, Salt, initCode);
        ValueHash256 depositedHash = Keccak.Compute(deployedCode).ValueHash256;

        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder =>
        {
            builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Eip8141Prototype.Instance));
            // Isolated from StaticCodeCache.Instance, whose contents no test in this assembly controls;
            // a shared-cache simulator would still deposit into this instance.
            builder.AddSingleton<ICodeCache>(new StaticCodeCache(Evm.MemoryAllowance.CodeCacheSize));
            // The first simulation runs cold and can overrun the default timeout on CI.
            builder.AddSingleton<ITxPoolConfig>(new TxPoolConfig { FrameTxSimulationTimeoutMs = 0 });
            builder.AddScoped<IGenesisPostProcessor, IWorldState, ISpecProvider>((worldState, specProvider) =>
                new FunctionalGenesisPostProcessor(_ =>
                {
                    worldState.CreateAccount(Factory, UInt256.Zero);
                    worldState.InsertCode(Factory, Eip8141Constants.Eip7997FactoryCode, specProvider.GenesisSpec);
                    worldState.CreateAccount(deployed, 10.Ether);
                    worldState.RecalculateStateRoot();
                }));
        });

        IFrameTxPrefixSimulator simulator = chain.Container.Resolve<IFrameTxPrefixSimulator>();
        ICodeCache mainCache = chain.Container.Resolve<ICodeCache>();

        FrameTxSimulationResult result = simulator.Simulate(DeployTx(deployed, initCode), local: true);

        using (Assert.EnterMultipleScope())
        {
            // Acceptance is what proves the create ran: the payer resolves only from the deployed code's APPROVE.
            Assert.That(result.Payer, Is.EqualTo(deployed), result.Reason);
            Assert.That(mainCache.Get(in depositedHash), Is.Null,
                "the simulated deployment reached the cache block processing reads");
        }
    }

    private static Transaction DeployTx(Address deployed, byte[] initCode) => new()
    {
        Type = TxType.FrameTx,
        ChainId = TestBlockchainIds.ChainId,
        Nonce = 0,
        SenderAddress = deployed,
        Frames =
        [
            new TxFrame(FrameMode.Default, FrameFlags.None, Factory, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, Bytes.Concat(Salt, initCode)),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default),
        ],
        GasPrice = 1.GWei,
        DecodedMaxFeePerGas = 1.GWei,
    };
}
