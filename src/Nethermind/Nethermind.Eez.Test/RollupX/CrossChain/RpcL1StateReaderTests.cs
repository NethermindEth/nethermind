// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.CrossChain;
using Nethermind.JsonRpc.Client;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

public class RpcL1StateReaderTests
{
    [Test]
    public void Code_TransactionOverItsReadCap_IsPoison_TheNextTransactionReadsAgain()
    {
        IJsonRpcClient rpc = Substitute.For<IJsonRpcClient>();
        rpc.Post<byte[]?>("eth_getCode", Arg.Any<object?[]>()).Returns(Task.FromResult<byte[]?>([0x60]));
        RpcL1StateReader reader = new(rpc, Keccak.Zero, Keccak.EmptyTreeHash, 10, 2, TimeSpan.FromSeconds(1), CancellationToken.None);

        reader.Code(TestItem.AddressA);
        reader.Code(TestItem.AddressB);
        CrossChainPoisonException? poison = Assert.Throws<CrossChainPoisonException>(() => reader.Code(TestItem.AddressC));
        reader.BeginTransaction();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(poison!.Message, Is.EqualTo("the transaction needs more than 2 L1 state reads"));
            Assert.That(reader.Code(TestItem.AddressC), Is.EqualTo(new byte[] { 0x60 }), "the cap is per transaction, not per slot");
        }
    }

    [Test]
    public void Code_SlotDeadlinePasses_StopsTheWaitingRead()
    {
        IJsonRpcClient rpc = Substitute.For<IJsonRpcClient>();
        rpc.Post<byte[]?>("eth_getCode", Arg.Any<object?[]>()).Returns(new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously).Task);
        using CancellationTokenSource deadline = new(TimeSpan.FromMilliseconds(50));
        RpcL1StateReader reader = new(rpc, Keccak.Zero, Keccak.EmptyTreeHash, 10, 10, TimeSpan.FromMinutes(1), deadline.Token);

        Assert.Throws<OperationCanceledException>(() => reader.Code(TestItem.AddressA), "a read must not outlive the slot it was made for");
    }
}
