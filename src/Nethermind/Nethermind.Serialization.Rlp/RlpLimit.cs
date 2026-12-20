// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Extensions;

namespace Nethermind.Serialization.Rlp;

public partial record struct RlpLimit
{
    // We shouldn't allocate any single array bigger than 4M
    public static readonly RlpLimit DefaultLimit = new();
    public static readonly RlpLimit Bloom = For<Bloom>(Core.Bloom.ByteLength);
    public static readonly RlpLimit L4 = new(4);
    public static readonly RlpLimit L8 = new(8);
    public static readonly RlpLimit L32 = new(32);
    public static readonly RlpLimit L64 = new(64);
    public static readonly RlpLimit L65 = new(65);

    private const ulong DefaultMaxBlockGas = 1_000_000_000;

    /// <remarks>
    /// Should not be captured in a static readonly field - the value is set from
    /// client configuration during startup, type initializers can run before.
    /// </remarks>
    public static ulong MaxBlockGas { get; private set; } = DefaultMaxBlockGas;

    /// <summary>Maximum number of logs a single receipt may carry.</summary>
    /// <remarks>
    /// A log costs at least <see cref="GasCostOf.Log"/> and a receipt's logs all come from one
    /// transaction, whose gas cannot exceed the block's, so <see cref="MaxBlockGas"/> bounds the count.
    /// Clamped because the configured ceiling is unbounded; one below <see cref="int.MaxValue"/> so
    /// that the <c>Limit + 1</c> peek idiom cannot wrap. Recomputed by <see cref="InitMaxBlockGas"/>
    /// rather than derived per read - receipt decoding is a hot path.
    /// </remarks>
    public static RlpLimit ReceiptLogs { get; private set; } = ForReceiptLogs(DefaultMaxBlockGas);

    /// <summary>Maximum number of transactions a single block body may carry.</summary>
    /// <remarks>
    /// Every transaction pays at least the cheaper of <see cref="GasCostOf.TransactionEip2780"/> and
    /// <see cref="Eip8141Constants.IntrinsicGasCost"/>, so <see cref="MaxBlockGas"/> bounds the count.
    /// Clamped three below <see cref="int.MaxValue"/> so that the block access list's <c>Limit + 2</c>
    /// and its <c>Limit + 1</c> peek cannot wrap. Recomputed by <see cref="InitMaxBlockGas"/>.
    /// </remarks>
    public static RlpLimit BlockTransactions { get; private set; } = ForBlockTransactions(DefaultMaxBlockGas);

    public static void InitMaxBlockGas(ulong maxBlockGas)
    {
        MaxBlockGas = maxBlockGas;
        ReceiptLogs = ForReceiptLogs(maxBlockGas);
        BlockTransactions = ForBlockTransactions(maxBlockGas);
    }

    private static RlpLimit ForBlockTransactions(ulong maxBlockGas) =>
        ForLocal<BlockBody>(
            (int)ulong.Min(maxBlockGas / ulong.Min(GasCostOf.TransactionEip2780, Eip8141Constants.IntrinsicGasCost) + 1, int.MaxValue - 3),
            nameof(BlockBody.Transactions));

    private static RlpLimit ForReceiptLogs(ulong maxBlockGas) =>
        For<TxReceipt>((int)ulong.Min(maxBlockGas / GasCostOf.Log + 1, int.MaxValue - 1), nameof(TxReceipt.Logs));

    public RlpLimit() : this((int)4.MiB) { }
}
