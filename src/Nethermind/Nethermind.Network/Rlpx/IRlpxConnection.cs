// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;

namespace Nethermind.Network.Rlpx;

/// <summary>
/// The connection to a peer that a session runs on.
/// </summary>
public interface IRlpxConnection
{
    /// <summary>
    /// Gets whether the connection can take more outgoing data: false while too much is waiting to be sent, and once the connection has closed.
    /// </summary>
    bool IsWritable { get; }

    /// <summary>
    /// Gets how many times the connection has become writable again after too much was waiting to be sent.
    /// </summary>
    /// <remarks>
    /// The count changes when a connection drains between two reads of <see cref="IsWritable"/>, which tells a slow
    /// connection apart from one that does not drain at all. The default never changes, so a connection that does not
    /// count is judged by <see cref="IsWritable"/> alone.
    /// </remarks>
    long WritableTransitions => 0;

    /// <summary>
    /// Compresses the messages sent and decompresses the messages received from now on with Snappy.
    /// </summary>
    void EnableSnappy();

    /// <summary>
    /// Closes the connection.
    /// </summary>
    /// <remarks>
    /// It takes no cancellation token because closing must always release the connection.
    /// </remarks>
    Task DisconnectAsync();
}
