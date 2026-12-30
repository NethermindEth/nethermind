// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Nethermind.JsonRpc;

namespace Nethermind.Api.Extensions;

/// <summary>Optionally scopes JSON-RPC service registration to the URLs served by one web host.</summary>
/// <remarks>
/// This additive interface preserves the source and binary contract of
/// <see cref="IJsonRpcServiceConfigurer"/> for external plugins. The runner invokes this overload instead of
/// <see cref="IJsonRpcServiceConfigurer.Configure(IServiceCollection)"/> when an implementation provides it.
/// </remarks>
public interface IJsonRpcServiceConfigurerWithUrlCollection
{
    /// <summary>Registers services for a single host and its filtered URL collection.</summary>
    /// <param name="services">The host's service collection.</param>
    /// <param name="urlCollection">Only the URLs listened to by this host.</param>
    void Configure(IServiceCollection services, IJsonRpcUrlCollection urlCollection);
}
