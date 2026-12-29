// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;

namespace Nethermind.Blockchain.Historical;

/// <summary>Bounds how many era files of one store hold an open handle.</summary>
/// <remarks>
/// Past the limit, opening a file closes an idle one that was not used since the last sweep reached it (the clock
/// algorithm). A file in use is skipped, so the limit can be exceeded while more files than it are in use at once.
/// Takes the open lock of a file while holding its own, so a file reports to it only outside that lock.
/// </remarks>
internal sealed class OpenFileLimit(int maxOpenFiles)
{
    private readonly Lock _lock = new();
    private readonly List<HistoricalEraFile> _openFiles = [];
    private int _hand;

    public void Opened(HistoricalEraFile file)
    {
        lock (_lock)
        {
            _openFiles.Add(file);
            // Two rounds: the first can only take away the marks of recent use.
            for (int checks = 2 * _openFiles.Count; _openFiles.Count > maxOpenFiles && checks > 0; checks--)
            {
                if (_hand >= _openFiles.Count) _hand = 0;
                HistoricalEraFile candidate = _openFiles[_hand];
                if (!candidate.TakeRecentUse() && candidate.TryCloseIdle()) RemoveAt(_hand);
                else _hand++;
            }
        }
    }

    public void Closed(HistoricalEraFile file)
    {
        lock (_lock)
        {
            int index = _openFiles.IndexOf(file);
            if (index >= 0) RemoveAt(index);
        }
    }

    private void RemoveAt(int index)
    {
        _openFiles[index] = _openFiles[^1];
        _openFiles.RemoveAt(_openFiles.Count - 1);
    }
}
