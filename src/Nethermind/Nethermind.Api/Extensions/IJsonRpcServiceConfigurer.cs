// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;

namespace Nethermind.Api.Extensions
{
    /// <summary>Registers services used by a JSON-RPC web host.</summary>
    /// <remarks>
    /// <see cref="Configure(IServiceCollection)"/> is called once per JSON-RPC runner. When both public and
    /// authenticated hosts are configured, it runs for the public host; when only the authenticated host exists,
    /// it runs there. Implementations that need one registration per host can instead implement
    /// <see cref="IJsonRpcServiceConfigurerWithUrlCollection"/>.
    /// </remarks>
    public interface IJsonRpcServiceConfigurer
    {
        void Configure(IServiceCollection service);
    }
}
