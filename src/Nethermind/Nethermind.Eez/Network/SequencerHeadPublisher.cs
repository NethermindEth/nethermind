// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Follower;
using Nethermind.Logging;

namespace Nethermind.Eez.Network;

/// <summary>
/// Signs every change of the sequencer's head and publishes it on the EEZ overlay. Signing starts once the follower has
/// caught up, so a syncing node never signs a stale head; that moment is the run's version, and each signed head takes the
/// next counter, so followers prefer the newest head of the newest run. Rewinds are signed too. A head whose block cannot be
/// read is skipped without using a counter, and no failure here reaches the forkchoice.
/// </summary>
public sealed class SequencerHeadPublisher : IDisposable
{
    private const UnixFileMode OthersAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly SequencerHeadCodec _codec;
    private readonly Action<byte[]> _publish;
    private readonly IBlockTree _blockTree;
    private readonly PrivateKey _key;
    private readonly ulong _rollupId;
    private readonly ITimestamper _clock;
    private readonly ILogger _logger;
    private FollowerHeads? _heads;
    private ulong _epochMs;
    private ulong _counter;
    private Hash256? _signed;

    internal SequencerHeadPublisher(SequencerHeadCodec codec, Action<byte[]> publish, IBlockTree blockTree, PrivateKey key, ulong rollupId,
        ITimestamper clock, ILogManager logManager)
    {
        _codec = codec;
        _publish = publish;
        _blockTree = blockTree;
        _key = key;
        _rollupId = rollupId;
        _clock = clock;
        _logger = logManager.GetClassLogger<SequencerHeadPublisher>();
    }

    /// <summary>Reads the head signing key and checks that it belongs to the authorized sequencer signer.</summary>
    /// <exception cref="InvalidConfigurationException">The file does not hold the signer's private key.</exception>
    internal static PrivateKey ReadKey(string path, Address signer)
    {
        PrivateKey key;
        try
        {
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & OthersAccess) != 0)
            {
                throw new InvalidConfigurationException(
                    $"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} must be readable by its owner only (chmod 600).",
                    ExitCodes.ConflictingConfigurations);
            }

            key = new PrivateKey(File.ReadAllText(path).Trim());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            string reason = exception is IOException or UnauthorizedAccessException ? exception.Message : "it does not hold a hex private key";
            throw new InvalidConfigurationException($"{nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} cannot be used: {reason}.",
                ExitCodes.ConflictingConfigurations);
        }

        if (key.Address == signer) return key;
        key.Dispose();
        throw new InvalidConfigurationException(
            $"The key in {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerHeadKeyFile)} does not belong to {nameof(IEezConfig)}.{nameof(IEezConfig.SequencerP2PSigner)}.",
            ExitCodes.ConflictingConfigurations);
    }

    /// <summary>Starts signing with the current head; later calls do nothing.</summary>
    public void Enable(FollowerHeads heads)
    {
        if (_heads is not null) return;
        _heads = heads;
        _epochMs = (ulong)_clock.UtcNowOffset.ToUnixTimeMilliseconds();
        heads.HeadChanged += OnHead;
        OnHead(heads.Head);
    }

    private void OnHead(BlockHeader head)
    {
        if (head.Hash == _signed) return;
        byte[]? message;
        try
        {
            Block? block = _blockTree.FindBlock(head.Hash!, BlockTreeLookupOptions.None);
            if (block is null)
            {
                if (_logger.IsWarn) _logger.Warn($"EEZ head {head.ToString(BlockHeader.Format.Short)} is not readable; it is not signed.");
                return;
            }

            message = _codec.Encode(new SequencerHeadClaim(_rollupId, head.Number, head.Hash!, head.ParentHash!, _epochMs, _counter + 1), _key, block);
        }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error($"EEZ head {head.ToString(BlockHeader.Format.Short)} could not be signed.", exception);
            return;
        }

        _counter++;
        _signed = head.Hash;
        if (message is null)
        {
            if (_logger.IsWarn) _logger.Warn($"EEZ head {head.ToString(BlockHeader.Format.Short)} is not published: it exceeds {SequencerHeadCodec.MaxMessageSize} bytes.");
            return;
        }

        try
        {
            _publish(message);
        }
        catch (Exception exception)
        {
            if (_logger.IsWarn) _logger.Warn($"EEZ head {head.ToString(BlockHeader.Format.Short)} was not published: {exception.Message}");
        }
    }

    public void Dispose()
    {
        if (_heads is not null) _heads.HeadChanged -= OnHead;
        _key.Dispose();
    }
}
