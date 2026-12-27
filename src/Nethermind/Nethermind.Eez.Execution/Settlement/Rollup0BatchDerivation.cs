// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>rollup0's DA: the EEZ stream in calldata, one bracket of flat actions per effect, rebuilt by <see cref="BatchDerivation"/>.</summary>
public sealed class Rollup0BatchDerivation(EezSettlementContext context, EezChainRules rules) : IBatchDerivation
{
    public DecodedBatch Decode(ReadOnlyMemory<byte> daStream)
    {
        DaPayload payload = DaPayloadCodec.Decode(daStream);
        return payload.RollupId == context.RollupId && payload.Span.BlockCount != 0
            ? new Decoded(payload, context, rules.Eezl2Address)
            : throw new EezSettlementException(EezSettlementFailure.InvalidDaPayload,
                $"the DA is for rollup {payload.RollupId} and covers {payload.Span.BlockCount} blocks");
    }

    private sealed class Decoded(DaPayload payload, EezSettlementContext context, Address eezl2) : DecodedBatch
    {
        public override ulong BlockCount => (ulong)payload.Span.BlockCount;

        public override DerivedBlock[] Derive(ProducingSlice applied, in DerivationInputs inputs)
        {
            if (applied.Take != 0 && inputs.AnchorSelector != ulong.MaxValue)
                throw new EezSettlementException("Native Rollup0 effects cannot settle outside a live L1 block.");
            return BatchDerivation.Derive(payload, applied, context.ChainId, context.RollupId, inputs.Settling.ParentHash, eezl2);
        }
    }
}
