// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network;

public interface IChannelFactory
{
    IStreamListener CreateStreamListener();

    IStreamSocket CreateStreamSocket();

    IDatagramSocket CreateDatagramSocket();
}
