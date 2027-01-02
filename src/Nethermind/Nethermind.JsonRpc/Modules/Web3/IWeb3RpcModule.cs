// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.JsonRpc.Data;

namespace Nethermind.JsonRpc.Modules.Web3
{
    [RpcModule(ModuleType.Web3)]
    public interface IWeb3RpcModule : IRpcModule
    {
        [JsonRpcMethod(Description = "Returns the current client version.", IsImplemented = true, ExampleResponse = "Nethermind/v1.10.75-0-310037468-20210717/X64-Linux/5.0.7")]
        ResultWrapper<string> web3_clientVersion();

        [JsonRpcMethod(Description = "Returns Keccak of the given data.", IsImplemented = true, ExampleResponse = "0x667d3611273365cfb6e64399d5af0bf332ec3e5d6986f76bc7d10839b680eb58")]
        ResultWrapper<Hash256> web3_sha3([JsonRpcParameter(ExampleValue = "[\"0x0123\"]", ConverterType = typeof(HexDataConverter))] byte[] data);
    }
}
