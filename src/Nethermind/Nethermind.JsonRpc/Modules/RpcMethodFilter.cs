// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using NonBlocking;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Nethermind.Logging;

[assembly: InternalsVisibleTo("Nethermind.JsonRpc.Test")]
[assembly: InternalsVisibleTo("Nethermind.JsonRpc.TraceStore")]
[assembly: InternalsVisibleTo("Nethermind.JsonRpc.TraceStore.Test")]
[assembly: InternalsVisibleTo("Nethermind.JsonRpc.Benchmark")]
[assembly: InternalsVisibleTo("Nethermind.Runner.Test")]
[assembly: InternalsVisibleTo("nethermind")]

namespace Nethermind.JsonRpc.Modules
{
    internal class RpcMethodFilter : IRpcMethodFilter
    {
        private readonly ILogger _logger;
        private readonly HashSet<string> _filters = [];

        private readonly ConcurrentDictionary<string, bool> _methodsCache
            = new();

        public RpcMethodFilter(string filePath, IFileSystem fileSystem, ILogger logger)
        {
            if (!fileSystem.File.Exists(filePath))
            {
                throw new ArgumentNullException(
                    $"{nameof(RpcMethodFilter)} cannot be initialized on a non-existing file {filePath}");
            }

            foreach (string line in fileSystem.File.ReadLines(filePath))
            {
                _filters.Add(line);
            }

            _logger = logger;
        }

        public bool AcceptMethod(string methodName)
        {
            if (!_methodsCache.TryGetValue(methodName, out bool value))
            {
                value = CheckMethod(methodName);
                _methodsCache[methodName] = value;
            }

            return value;
        }

        private bool CheckMethod(string methodName)
        {
            foreach (string filter in _filters)
            {
                if (Regex.IsMatch(methodName.ToLowerInvariant(), filter, RegexOptions.IgnoreCase))
                {
                    if (_logger.IsDebug)
                        _logger.Debug($"{JsonRpcRequest.EncodeLogText(methodName)} will be accepted by the JSON RPC filter because of {filter}.");
                    return true;
                }
            }

            if (_logger.IsDebug)
                _logger.Debug($"{JsonRpcRequest.EncodeLogText(methodName)} will not be accepted by the JSON RPC filter (no match).");

            return false;
        }
    }
}
