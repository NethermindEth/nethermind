// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.JsonRpc.Modules;

namespace Nethermind.JsonRpc;

internal interface IPostAcknowledgementResponse
{
    void ConfigureRental(IExclusiveRpcModulePool pool, Action<IRpcModule> returnRental);
    IPostAcknowledgementActivation TakeActivation();
}

internal interface IPostAcknowledgementActivation
{
    void Activate();
    void Abort();
}
