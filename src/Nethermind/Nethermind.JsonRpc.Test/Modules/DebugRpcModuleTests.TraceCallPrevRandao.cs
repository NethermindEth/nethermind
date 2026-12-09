// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

public partial class DebugRpcModuleTests
{
    [TestCase(false, "DIFFICULTY", TestName = "Debug_traceCall_names_opcode_0x44_DIFFICULTY_before_merge")]
    [TestCase(true, "PREVRANDAO", TestName = "Debug_traceCall_names_opcode_0x44_PREVRANDAO_after_merge")]
    public async Task Debug_traceCall_names_opcode_0x44_by_merge_status(bool isPostMerge, string expectedOpcodeName)
    {
        IReleaseSpec fork = isPostMerge ? Paris.Instance : London.Instance;
        TestSpecProvider specProvider = new(fork) { AllowTestChainOverride = false };
        using Context ctx = await Context.Create(specProvider);

        Address target = TestItem.AddressC;
        LegacyTransactionForRpc call = new()
        {
            From = TestItem.AddressA,
            To = target,
            Gas = 100_000,
            GasPrice = UInt256.Zero,
        };

        object stateOverrides = new Dictionary<string, object>
        {
            [target.ToString()] = new { code = "0x4460005260206000f3" }
        };

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall", call, "latest",
            new { stateOverrides });

        JObject parsed = JObject.Parse(response);
        JArray? structLogs = (JArray?)parsed["result"]?["structLogs"];
        Assert.That(structLogs, Is.Not.Null, response);
        string? firstOp = (string?)structLogs![0]?["op"];
        Assert.That(firstOp, Is.EqualTo(expectedOpcodeName));
    }
}
