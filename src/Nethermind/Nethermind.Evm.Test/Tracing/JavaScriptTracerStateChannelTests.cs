// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

public class JavaScriptTracerStateChannelTests
{
    [Test]
    public void reads_storage_for_the_requested_address_and_slot()
    {
        UInt256 slot = new(42);
        UInt256 value = new(99);
        Address address = TestItem.AddressA;
        byte[] reply = new byte[32];
        value.ToBigEndian(reply);
        using MemoryStream clientInput = new(reply);
        using MemoryStream request = new();
        JavaScriptTracerStateChannel client = new(clientInput, request);
        UInt256 actual = client.GetStorage(address, slot);

        request.Position = 0;
        using MemoryStream response = new();
        IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
        StorageCell cell = new(address, slot);
        state.When(s => s.Get(cell, out Arg.Any<UInt256>())).Do(call => call[1] = value);
        new JavaScriptTracerStateChannel(request, response).ServeRead(new LocalJavaScriptTracerState(state));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(value));
            Assert.That(response.ToArray(), Is.EqualTo(reply));
        }
        state.Received(1).Get(cell, out Arg.Any<UInt256>());
    }

    [Test]
    public void rejects_a_code_reply_with_an_invalid_length()
    {
        using MemoryStream input = new([255, 255, 255, 255]);
        using MemoryStream output = new();
        JavaScriptTracerStateChannel client = new(input, output);
        Assert.That(() => client.GetCode(TestItem.AddressA), Throws.TypeOf<InvalidDataException>());
    }
}
