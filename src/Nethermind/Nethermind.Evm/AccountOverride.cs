// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Evm;

[JsonConverter(typeof(AccountOverrideConverter))]
public class AccountOverride
{
    public ulong? Nonce { get; set; }
    public UInt256? Balance { get; set; }

    private byte[]? _code;
    private byte[]? _snapshot;

    /// <summary>The bytecode to install in place of the account's code.</summary>
    /// <remarks>Reading deserialized code for the first time gives this request its own mutable array.</remarks>
    public byte[]? Code
    {
        get => _code ??= (byte[]?)_snapshot?.Clone();
        set
        {
            _code = value;
            _snapshot = null;
        }
    }

    // JSON and execution can share immutable bytes. Once the caller has a writable array,
    // keep the snapshot used by the code hash and analysis separate from subsequent edits.
    internal byte[]? CodeSnapshot
    {
        get
        {
            if (_code is { } code && (_snapshot is null || !code.AsSpan().SequenceEqual(_snapshot)))
                _snapshot = OverrideCodeCache.Snapshot(code);

            return _snapshot;
        }
        set
        {
            _snapshot = value;
            _code = null;
        }
    }

    public Address? MovePrecompileToAddress { get; set; }

    /// <summary>
    ///     Storage for AccountOverrideState
    /// </summary>
    public Dictionary<UInt256, Hash256>? State { get; set; }

    /// <summary>
    ///     Storage difference for AccountOverrideStateDiff
    /// </summary>
    public Dictionary<UInt256, Hash256>? StateDiff { get; set; }

    /// <summary>
    /// Returns <see langword="true"/> if any account-state field is set (balance, nonce, code, state, or stateDiff).
    /// </summary>
    [JsonIgnore]
    public bool HasStateChanges => Balance is not null || Nonce is not null || _code is not null
        || _snapshot is not null || State is not null || StateDiff is not null;
}
