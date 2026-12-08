// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;

namespace Nethermind.Api.Extensions
{
    /// <summary>Registers services used by a JSON-RPC web host.</summary>
    /// <remarks>
    /// <see cref="Configure(IServiceCollection)"/> is called once for each JSON-RPC web host. Existing
    /// implementations remain compatible; implementations that need to distinguish the public and authenticated
    /// hosts can also implement <see cref="IJsonRpcServiceConfigurerWithUrlCollection"/>.
    /// </remarks>
    public interface IJsonRpcServiceConfigurer
    {
        void Configure(IServiceCollection service);
    }
}
