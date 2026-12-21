// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Facade.Proxy.Models
{
    public class PeerInfoModel
    {
        public required string ClientId { get; set; }
        public required string Host { get; set; }
        public int Port { get; set; }
        public required string Address { get; set; }
        public bool IsBootnode { get; set; }
        public bool IsTrusted { get; set; }
        public bool IsStatic { get; set; }
        public required string Enode { get; set; }

        // details

        public required string ClientType { get; set; }
        public required string EthDetails { get; set; }
        public required string LastSignal { get; set; }
    }
}
