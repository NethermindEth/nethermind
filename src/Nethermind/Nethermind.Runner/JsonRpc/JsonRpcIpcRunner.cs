// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.WebSockets;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Sockets;

namespace Nethermind.Runner.JsonRpc
{
    public class JsonRpcIpcRunner(
        IJsonRpcProcessor jsonRpcProcessor,
        IConfigProvider configurationProvider,
        ILogManager logManager,
        IJsonRpcLocalStats jsonRpcLocalStats,
        IJsonSerializer jsonSerializer,
        IFileSystem fileSystem) : IDisposable
    {
        private const int OperationCancelledError = 125;
        private const int ListenBacklog = 128;
        private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);
        private readonly ILogger _logger = logManager.GetClassLogger<JsonRpcIpcRunner>();
        private readonly IJsonRpcLocalStats _jsonRpcLocalStats = jsonRpcLocalStats;
        private readonly IJsonSerializer _jsonSerializer = jsonSerializer;
        private readonly IFileSystem _fileSystem = fileSystem;
        private readonly IJsonRpcProcessor _jsonRpcProcessor = jsonRpcProcessor;
        private readonly IJsonRpcConfig _jsonRpcConfig = configurationProvider.GetConfig<IJsonRpcConfig>();

        private readonly Lock _lifecycle = new();
        private bool _disposed;
        private string? _path;
        private Socket? _server;

        public void Start(CancellationToken cancellationToken)
        {
            _path = _jsonRpcConfig.IpcUnixDomainSocketPath;

            if (!string.IsNullOrEmpty(_path))
            {
                _ = Task.Run(() => StartServer(_path, cancellationToken), cancellationToken);
            }
        }

        internal async Task StartServer(string path, CancellationToken cancellationToken)
        {
            try
            {
                lock (_lifecycle)
                {
                    if (_disposed || cancellationToken.IsCancellationRequested) return;
                    if (_logger.IsInfo) _logger.Info($"Starting the JSON-RPC over an IPC service: {path:hide}");

                    DeleteSocketFileIfExists(path);

                    _server = CreateListener(path, TryRestrictSocketPermissions);
                }
            }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error($"Failed to start IPC server at {path:hide}.", SensitiveLogMasking.Enabled ? null : ex);
                return;
            }

            try
            {
                await AcceptConnectionsAsync(_server.AcceptAsync, OnAccepted, _logger, cancellationToken);
            }
            catch (Exception ex)
            {
                // The task from Task.Run is discarded, so this is the only place the failure surfaces
                if (_logger.IsError) _logger.Error("IPC server stopped accepting connections.", ex);
            }

            void OnAccepted(Socket socket)
            {
                socket.ReceiveTimeout = _jsonRpcConfig.Timeout;
                socket.SendTimeout = _jsonRpcConfig.Timeout;

                _ = Task.Run(() => HandleIpcConnection(socket, cancellationToken), CancellationToken.None);
            }
        }

        /// <summary>
        /// Binds the IPC socket and starts listening on it.
        /// </summary>
        /// <param name="path">The Unix domain socket path.</param>
        /// <param name="onBound">Invoked after the socket file exists and before any client can connect.</param>
        /// <remarks>
        /// A Unix domain socket refuses a connection (<c>EAGAIN</c> for a non-blocking client) as soon as more than
        /// <c>backlog</c> connections wait to be accepted, so the backlog must cover clients that open several
        /// connections at once, e.g. a consensus client using separate eth and engine connections.
        /// </remarks>
        internal static Socket CreateListener(string path, Action<string>? onBound = null)
        {
            Socket server = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                server.Bind(new UnixDomainSocketEndPoint(path));
                onBound?.Invoke(path);
                server.Listen(ListenBacklog);
                return server;
            }
            catch
            {
                server.Dispose();
                throw;
            }
        }

        internal static async Task AcceptConnectionsAsync(
            Func<CancellationToken, ValueTask<Socket>> accept,
            Action<Socket> onAccepted,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            // Set while accept keeps failing, so a persistent error is logged once instead of on every retry
            SocketError? acceptError = null;
            while (true)
            {
                if (acceptError is null && logger.IsInfo) logger.Info($"Waiting for an IPC connection...");

                Socket socket;
                try
                {
                    socket = await accept(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                // The listener was disposed on shutdown
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException { SocketErrorCode: SocketError.OperationAborted })
                {
                    return;
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode != acceptError && logger.IsWarn) logger.Warn($"Failed to accept an IPC connection ({ex.SocketErrorCode}), retrying.");
                    acceptError = ex.SocketErrorCode;

                    // Avoids a busy loop while the error persists, e.g. when out of file descriptors
                    try
                    {
                        await Task.Delay(AcceptRetryDelay, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    continue;
                }

                acceptError = null;
                onAccepted(socket);
            }
        }

        private void TryRestrictSocketPermissions(string path)
        {
            if (!_jsonRpcConfig.RestrictIpcSocketPermissions)
            {
                if (_logger.IsWarn) _logger.Warn("IPC socket permission restriction is disabled by configuration. Any local user can connect to the IPC socket.");
                return;
            }

            try
            {
                if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    _fileSystem.File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); // 600 (rw-------)

                    if (_logger.IsTrace) _logger.Trace($"Restricted IPC socket permissions to 600 at {path:hide}.");
                }
                else if (OperatingSystem.IsWindows())
                {
                    if (_logger.IsTrace) _logger.Trace("IPC socket on Windows does not support Unix file permission bits; skipping permission restriction.");
                }
                else
                {
                    if (_logger.IsTrace) _logger.Trace("Unknown OS; skipping IPC socket permission restriction.");
                }
            }
            catch (Exception ex)
            {
                if (_logger.IsWarn) _logger.Warn($"Failed to set restrictive permissions on IPC socket at {path:hide}: {(SensitiveLogMasking.Enabled ? ex.GetType().Name : ex.ToString())}");
            }
        }


        internal async Task HandleIpcConnection(Socket socket, CancellationToken cancellationToken)
        {
            // The message stream does not own the socket, so the connection closes only here.
            using Socket connection = socket;
            JsonRpcUrl? url = _jsonRpcConfig.IpcEnabledModules is { Length: > 0 } enabledModules
                ? new("ipc", _jsonRpcConfig.IpcUnixDomainSocketPath!, 0, RpcEndpoint.IPC, isAuthenticated: true, enabledModules)
                : null;

            using JsonRpcSocketsClient<IpcSocketMessageStream>? socketsClient = new(
                string.Empty,
                new IpcSocketMessageStream(socket),
                RpcEndpoint.IPC,
                _jsonRpcProcessor,
                _jsonRpcLocalStats,
                _jsonSerializer,
                url,
                maxBatchResponseBodySize: _jsonRpcConfig.MaxBatchResponseBodySize,
                concurrency: JsonRpcProcessingConcurrency.ForModules(url is null ? _jsonRpcConfig.EnabledModules : url.EnabledModules, _jsonRpcConfig.IpcProcessingConcurrency));

            try
            {
                await socketsClient.ReceiveLoopAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                if (_logger.IsDebug) _logger.Debug("Connection was cancelled.");
            }
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.Shutdown or SocketError.ConnectionAborted })
            {
                if (_logger.IsDebug) _logger.Debug("IPC client disconnected.");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset || ex.ErrorCode == OperationCancelledError)
            {
                if (_logger.IsDebug) _logger.Debug("IPC client disconnected.");
            }
            catch (ObjectDisposedException ex) when (ex.ObjectName == typeof(IpcSocketMessageStream).FullName)
            {
                if (_logger.IsDebug) _logger.Debug("IPC client disconnected.");
            }
            catch (SocketException ex)
            {
                if (_logger.IsError) _logger.Error($"IPC server error {ex.ErrorCode}:", ex);
            }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error($"IPC server error:", ex);
            }
        }

        private void DeleteSocketFileIfExists(string? path)
        {
            try
            {
                if (_fileSystem.File.Exists(path))
                {
                    _fileSystem.File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                if (_logger.IsWarn) _logger.Warn($"Cannot delete Unix socket file at {path:hide}. {(SensitiveLogMasking.Enabled ? ex.GetType().Name : ex.Message)}");
            }
        }

        public void Dispose()
        {
            lock (_lifecycle)
            {
                if (_disposed) return;
                _disposed = true;
                _server?.Dispose();
                DeleteSocketFileIfExists(_path);
            }
            if (_logger.IsInfo) _logger.Info("IPC JSON RPC service stopped");
        }
    }
}
