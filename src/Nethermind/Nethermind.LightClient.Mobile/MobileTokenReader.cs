// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.LightClient.Rpc;

namespace Nethermind.LightClient.Mobile;

internal sealed class MobileTokenReader(EvmExecutor calls, Address account, TimeProvider clock)
{
    internal async Task<MobileTokenBalance> ReadAsync(MobileToken token, VerifiedHead head, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        byte[] input = new byte[36];
        BinaryPrimitives.WriteUInt32BigEndian(input, 0x70a08231); // balanceOf(address)
        account.Bytes.CopyTo(input.AsSpan(^Address.Size));
        LegacyTransactionForRpc request = new() { To = new Address(token.ContractAddress), Input = input, Gas = 500_000 };
        string result = await calls.ExecuteAsync(head, request, estimateGas: false, cancellationToken);
        if (result.Length != 66 || !result.StartsWith("0x", StringComparison.Ordinal))
            throw new InvalidDataException($"{token.Symbol} balanceOf returned an invalid uint256.");

        BigInteger units = new(Convert.FromHexString(result.AsSpan(2)), isUnsigned: true, isBigEndian: true);
        return new(token.Symbol, token.Decimals, units.ToString(CultureInfo.InvariantCulture), head.Number,
            head.BlockHash.ToString(), head.StateRoot.ToString(), clock.GetUtcNow(), Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
}
