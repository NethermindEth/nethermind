// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Eip2930;
using Nethermind.Int256;

namespace Nevm;

/// <summary>Builds the unsigned <see cref="Transaction"/>s that <see cref="NevmEngine"/> runs.</summary>
/// <remarks>
/// The transaction type follows from what is set: EIP-1559 when <see cref="WithFees"/> was called, EIP-2930 when only
/// an access list was set, legacy otherwise. Each <see cref="Build"/> returns a new transaction, so one builder can
/// produce several. For other transaction types, set the properties of <see cref="Transaction"/> directly.
/// </remarks>
public sealed class TxBuilder
{
    /// <summary>The default gas limit: the EIP-7825 cap on a transaction's gas limit.</summary>
    public const ulong DefaultGasLimit = 16_777_216;

    private Address? _sender;
    private Address? _to;
    private ReadOnlyMemory<byte> _data;
    private UInt256 _value;
    private ulong _nonce;
    private ulong _gasLimit = DefaultGasLimit;
    private UInt256 _gasPrice;
    private UInt256? _maxFeePerGas;
    private AccessList? _accessList;

    /// <summary>Sets the sender; the engine does not check signatures, so no key is needed.</summary>
    public TxBuilder WithSender(Address sender)
    {
        _sender = sender;
        return this;
    }

    /// <summary>Sets the recipient; <c>null</c>, the default, makes a contract creation with the data as init code.</summary>
    public TxBuilder WithTo(Address? to)
    {
        _to = to;
        return this;
    }

    /// <summary>Sets the call data, or the init code of a contract creation.</summary>
    public TxBuilder WithData(ReadOnlyMemory<byte> data)
    {
        _data = data;
        return this;
    }

    /// <summary>Sets the wei transferred to the recipient.</summary>
    public TxBuilder WithValue(in UInt256 value)
    {
        _value = value;
        return this;
    }

    /// <summary>Sets the nonce, which must equal the sender's nonce for <see cref="NevmEngine.Transact"/>.</summary>
    public TxBuilder WithNonce(ulong nonce)
    {
        _nonce = nonce;
        return this;
    }

    /// <summary>Sets the gas limit; defaults to <see cref="DefaultGasLimit"/>.</summary>
    public TxBuilder WithGasLimit(ulong gasLimit)
    {
        _gasLimit = gasLimit;
        return this;
    }

    /// <summary>Sets the legacy gas price in wei; defaults to zero.</summary>
    public TxBuilder WithGasPrice(in UInt256 gasPrice)
    {
        _gasPrice = gasPrice;
        _maxFeePerGas = null;
        return this;
    }

    /// <summary>Makes an EIP-1559 transaction with the given fee caps in wei.</summary>
    public TxBuilder WithFees(in UInt256 maxFeePerGas, in UInt256 maxPriorityFeePerGas)
    {
        _maxFeePerGas = maxFeePerGas;
        _gasPrice = maxPriorityFeePerGas;
        return this;
    }

    /// <summary>Sets the EIP-2930 access list.</summary>
    public TxBuilder WithAccessList(AccessList? accessList)
    {
        _accessList = accessList;
        return this;
    }

    /// <summary>Creates the transaction.</summary>
    /// <exception cref="InvalidOperationException">No sender was set.</exception>
    public Transaction Build() => new()
    {
        Type = _maxFeePerGas is not null ? TxType.EIP1559 : _accessList is not null ? TxType.AccessList : TxType.Legacy,
        SenderAddress = _sender ?? throw new InvalidOperationException($"Set the sender with {nameof(WithSender)}."),
        To = _to,
        Data = _data,
        Value = _value,
        Nonce = _nonce,
        GasLimit = _gasLimit,
        GasPrice = _gasPrice,
        DecodedMaxFeePerGas = _maxFeePerGas ?? UInt256.Zero,
        AccessList = _accessList,
    };
}
