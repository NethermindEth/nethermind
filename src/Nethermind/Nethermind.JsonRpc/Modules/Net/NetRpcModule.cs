// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using Nethermind.Core;

namespace Nethermind.JsonRpc.Modules.Net
{
    public class NetRpcModule(INetBridge netBridge) : INetRpcModule
    {
        private readonly string _netVersionString = netBridge.NetworkId.ToString();

        public ResultWrapper<Address> net_localAddress() => ResultWrapper<Address>.Success(netBridge.LocalAddress);

        public ResultWrapper<string> net_localEnode() => ResultWrapper<string>.Success(netBridge.LocalEnode);

        public ResultWrapper<string> net_version() => ResultWrapper<string>.Success(_netVersionString);

        public ResultWrapper<bool> net_listening() => ResultWrapper<bool>.Success(true);

        public ResultWrapper<long> net_peerCount() => ResultWrapper<long>.Success(netBridge.PeerCount);
    }
}
