// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.ProtocolHandlers
{
    public interface IP2PProtocolHandler : IProtocolHandler
    {
        public IReadOnlyList<Capability> AgreedCapabilities { get; }
        public IReadOnlyList<Capability> AvailableCapabilities { get; }
        void AddSupportedCapability(Capability capability);
        IReadOnlyList<Capability> GetCapabilities();

        /// <summary>
        /// Rejects a base protocol message whose ID and size alone make it unacceptable, starting a disconnect.
        /// </summary>
        /// <param name="packetType">The base protocol message ID.</param>
        /// <param name="size">The size of the uncompressed payload in bytes.</param>
        /// <returns><see langword="true"/> when the message was rejected and must not be handled.</returns>
        bool TryRejectMessage(int packetType, int size);
    }
}
