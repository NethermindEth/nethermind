// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Extensions;
using Nethermind.Db.Rpc;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Db.Test.Rpc
{
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public class RpcDbTests
    {
        private IJsonSerializer _jsonSerializer = null!;
        private IJsonRpcClient _jsonRpcClient = null!;
        private IDb _recordDb = null!;
        private RpcDb _rpcDb = null!;

        [SetUp]
        public void SetUp()
        {
            _jsonSerializer = Substitute.For<IJsonSerializer>();
            _jsonRpcClient = Substitute.For<IJsonRpcClient>();
            _recordDb = new MemDb();
            _rpcDb = new RpcDb("Name", _jsonSerializer, _jsonRpcClient, LimboLogs.Instance, _recordDb);
        }

        [TearDown]
        public void TearDown()
        {
            _recordDb?.Dispose();
            _rpcDb?.Dispose();
        }

        [Test]
        public void gets_through_rpc()
        {
            string result = "0x0123";
            _jsonSerializer.Deserialize<JsonRpcSuccessResponse>(Arg.Any<string>()).Returns(new JsonRpcSuccessResponse() { Result = result });
            byte[] key = new byte[1];
            _ = _rpcDb[key];
            _jsonRpcClient.Received().Post("debug_getFromDb", "Name", key.ToHexString());
            Assert.That(_recordDb[key], Is.EqualTo(Bytes.FromHexString(result)));
        }

        [Test]
        public void returns_null_when_rpc_has_no_value()
        {
            _jsonSerializer.Deserialize<JsonRpcSuccessResponse>(Arg.Any<string>())
                .Returns(new JsonRpcSuccessResponse { Result = null });

            byte[]? value = _rpcDb[new byte[1]];

            Assert.That(value, Is.Null);
        }
    }
}
