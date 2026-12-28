// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.JsonRpc.Modules.Subscribe
{
    public class JsonRpcSubscriptionResult
    {
        public required string Subscription { get; set; }

        public object? Result { get; set; }
    }

    public class JsonRpcSubscriptionResult<T>
    {
        public required string Subscription { get; set; }

        public T? Result { get; set; }
    }
}
