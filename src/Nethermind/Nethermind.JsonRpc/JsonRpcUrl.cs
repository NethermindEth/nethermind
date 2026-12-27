// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using FastEnumUtility;
using Nethermind.Config;
using Nethermind.JsonRpc.Modules;
using Nethermind.Sockets;

namespace Nethermind.JsonRpc
{
    public class JsonRpcUrl(string scheme, string host, int port, RpcEndpoint rpcEndpoint, bool isAuthenticated, string[] enabledModules, long? maxRequestBodySize = null) : IEquatable<JsonRpcUrl>, ICloneable
    {
        public static JsonRpcUrl Parse(string packedUrlValue)
        {
            ArgumentNullException.ThrowIfNull(packedUrlValue);

            string[] parts = packedUrlValue.Split('|');
            if (parts.Length != 3 && parts.Length != 4)
                throw new FormatException("Packed url value must contain 3 or 4 parts delimited by '|'");

            string url = parts[0];
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                uri.Segments.Length > 1 ||
                uri.Port == 0)
                throw new FormatException("First part must be a valid url with the format: scheme://host:port");

            string[] endpointValues = parts[1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (endpointValues.Length == 0)
                throw new FormatException("Second part must contain at least one valid endpoint value delimited by ';'");

            RpcEndpoint endpoint = RpcEndpoint.None;
            foreach (string endpointValue in endpointValues)
            {
                if (FastEnum.TryParse(endpointValue, ignoreCase: true, out RpcEndpoint parsedEndpoint) &&
                    (parsedEndpoint == RpcEndpoint.Http || parsedEndpoint == RpcEndpoint.Ws))
                    endpoint |= parsedEndpoint;
            }

            if (endpoint == RpcEndpoint.None)
                throw new FormatException($"Second part must contain at least one valid endpoint value (http, https, ws, wss)");

            string[] enabledModules = parts[2].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (enabledModules.Length == 0)
                throw new FormatException("Third part must contain at least one module delimited by ';'");

            bool hasEngineApi = enabledModules.Contains(ModuleType.Engine, StringComparison.OrdinalIgnoreCase);
            bool isAuthenticated = hasEngineApi;

            // Check if authentication disabled for this url
            if (parts.Length == 4)
            {
                if (parts[3] != "no-auth")
                {
                    throw new FormatException("Fourth part should be \"no-auth\"");
                }

                isAuthenticated = false;
            }

            // Engine payloads exceed the public JSON-RPC body cap, so an engine-bearing URL needs the engine one.
            long? maxRequestBodySize = hasEngineApi ? SocketClient<WebSocketMessageStream>.MAX_REQUEST_BODY_SIZE_FOR_ENGINE_API : null;
            JsonRpcUrl result = new(uri.Scheme, uri.Host, uri.Port, endpoint, isAuthenticated, enabledModules, maxRequestBodySize);

            return result;
        }

        public long? MaxRequestBodySize { get; } = maxRequestBodySize;
        public bool IsAuthenticated { get; } = isAuthenticated;
        public string Scheme { get; set; } = scheme;
        public string Host { get; set; } = host;
        public int Port { get; set; } = port;
        public RpcEndpoint RpcEndpoint { get; set; } = rpcEndpoint;
        public IReadOnlySet<string> EnabledModules { get; set; } = new HashSet<string>(enabledModules, StringComparer.OrdinalIgnoreCase);

        public bool IsModuleEnabled(string moduleName) => EnabledModules.Contains(moduleName);

        public bool Equals(JsonRpcUrl? other)
        {
            if (other is null)
                return false;

            if (ReferenceEquals(this, other))
                return true;

            return string.Equals(Scheme, other.Scheme) &&
                   string.Equals(Host, other.Host) &&
                   Port == other.Port &&
                   RpcEndpoint == other.RpcEndpoint &&
                   IsAuthenticated == other.IsAuthenticated &&
                   EnabledModules.OrderBy(static t => t).SequenceEqual(other.EnabledModules.OrderBy(static t => t),
                       StringComparer.OrdinalIgnoreCase);
        }

        public override bool Equals(object? other)
        {
            if (other is null)
                return false;

            if (ReferenceEquals(this, other))
                return true;

            return other is JsonRpcUrl url && Equals(url);
        }

        public override int GetHashCode() => HashCode.Combine(Scheme, Host, Port, RpcEndpoint, EnabledModules as IStructuralEquatable);
        public object Clone() => new JsonRpcUrl(Scheme, Host, Port, RpcEndpoint, IsAuthenticated, EnabledModules.ToArray(), MaxRequestBodySize);
        public override string ToString() => $"{Scheme}://{Host}:{Port}";
    }
}

