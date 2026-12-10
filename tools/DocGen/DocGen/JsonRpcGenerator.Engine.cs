// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Merge.Plugin;

namespace Nethermind.DocGen;

internal static partial class JsonRpcGenerator
{
    private const string PayloadAttributesVersions =
        "The version of `payloadAttributes` is that of the newest field present: `withdrawals` 2, `parentBeaconBlockRoot` 3, " +
        "`slotNumber` or `targetGasLimit` 4, `inclusionListTransactions` 5, else 1. " +
        "It must be the version of the fork at its `timestamp` (1 Paris, 2 Shanghai, 3 Cancun to Osaka, 4 Amsterdam, 5 Bogota), " +
        "and every field of that version is required: `timestamp`, `prevRandao` and `suggestedFeeRecipient` in all of them.";

    private const string UnsupportedFork = "Otherwise it fails with `-38005` (Unsupported fork).";

    private const string NewPayloadErrors =
        "Wrong fields fail with `-32602` (Invalid params), and a block of another fork with `-38005` (Unsupported fork).";

    /// <summary>
    /// The fields each version of the Engine API methods that share one payload class accepts, as their handlers validate them.
    /// </summary>
    /// <remarks>
    /// From <c>PayloadAttributes.Validate</c>, <c>GetVersion</c> and <c>ExpectedPayloadAttributesVersion</c>;
    /// <c>ExecutionPayload.ValidateParams</c> and <c>ValidateForkOnNewPayload</c> with the overrides of
    /// <c>ExecutionPayloadV3</c> and <c>ExecutionPayloadV4</c>, <c>ExecutionPayloadParams.ValidateEngineApiVersionParams</c>
    /// and <c>ValidateInitialParams</c>; and the <c>ValidateFork</c> of each <c>GetPayloadV*Handler</c>.
    /// Chain-specific variants validate their own payload classes and get no note. <see cref="ValidateOverrides"/> requires a
    /// note for every shared version of each method named here.
    /// </remarks>
    private static readonly Dictionary<string, string> _engineVersionNotes = new(StringComparer.Ordinal)
    {
        [nameof(IEngineRpcModule.engine_forkchoiceUpdatedV1)] = $"{PayloadAttributesVersions} This method accepts version 1.",
        // IsSupportedFcuForkCombination: FCUv2 also accepts Paris (V1) attributes
        [nameof(IEngineRpcModule.engine_forkchoiceUpdatedV2)] = $"{PayloadAttributesVersions} This method accepts versions 1 and 2.",
        [nameof(IEngineRpcModule.engine_forkchoiceUpdatedV3)] = $"{PayloadAttributesVersions} This method accepts version 3.",
        [nameof(IEngineRpcModule.engine_forkchoiceUpdatedV4)] = $"{PayloadAttributesVersions} This method accepts version 4.",
        [nameof(IEngineRpcModule.engine_forkchoiceUpdatedV5)] = $"{PayloadAttributesVersions} This method accepts version 5, in which `inclusionListTransactions` may be empty.",

        [nameof(IEngineRpcModule.engine_newPayloadV1)] = "Accepts an `executionPayload` without `withdrawals`, `blobGasUsed`, `excessBlobGas` and `blockAccessList`, " +
            "for a block before Shanghai. Wrong fields and a block of another fork fail with `-32602` (Invalid params).",
        [nameof(IEngineRpcModule.engine_newPayloadV2)] = "Accepts an `executionPayload` for a block before Cancun: without `withdrawals` before Shanghai, " +
            "with `withdrawals` from Shanghai. `blobGasUsed`, `excessBlobGas` and `blockAccessList` must be absent. " + NewPayloadErrors,
        [nameof(IEngineRpcModule.engine_newPayloadV3)] = "The `executionPayload` needs `withdrawals`, `blobGasUsed` and `excessBlobGas`, each present and not `null`; " +
            "`blockAccessList` and `slotNumber` must be absent. `parentBeaconBlockRoot` must not be `null`. " +
            "For a block from Cancun and before Prague. " + NewPayloadErrors,
        [nameof(IEngineRpcModule.engine_newPayloadV4)] = "The `executionPayload` needs `withdrawals`, `blobGasUsed` and `excessBlobGas`, each present and not `null`; " +
            "`blockAccessList` may only be empty and `slotNumber` must be absent. `parentBeaconBlockRoot` must not be `null`, " +
            "and `executionRequests` is required. For a block from Prague and before Amsterdam. " + NewPayloadErrors,
        [nameof(IEngineRpcModule.engine_newPayloadV5)] = "The `executionPayload` needs `withdrawals`, `blobGasUsed`, `excessBlobGas`, `blockAccessList` and `slotNumber`, " +
            "each present and not `null`. `parentBeaconBlockRoot` must not be `null`, and `executionRequests` is required. " +
            "For a block from Amsterdam and before Bogota. " + NewPayloadErrors,
        [nameof(IEngineRpcModule.engine_newPayloadV6)] = "The `executionPayload` needs the fields of `engine_newPayloadV5`, for a block from Bogota. " + NewPayloadErrors,

        [nameof(IEngineRpcModule.engine_getPayloadV1)] = "Returns a payload built for a block before Cancun. " + UnsupportedFork,
        [nameof(IEngineRpcModule.engine_getPayloadV2)] = "Returns a payload built for a block before Cancun. " + UnsupportedFork,
        [nameof(IEngineRpcModule.engine_getPayloadV3)] = "Returns a payload built for a block from Cancun and before Prague. " + UnsupportedFork,
        [nameof(IEngineRpcModule.engine_getPayloadV4)] = "Returns a payload built for a block from Prague and before Osaka. " + UnsupportedFork,
        [nameof(IEngineRpcModule.engine_getPayloadV5)] = "Returns a payload built for a block from Osaka and before Amsterdam. " + UnsupportedFork,
        [nameof(IEngineRpcModule.engine_getPayloadV6)] = "Returns a payload built for a block from Amsterdam (EIP-7928 block-level access lists). " + UnsupportedFork,
        [nameof(IEngineRpcModule.engine_getPayloadV7)] = "Returns a payload built for a block with EIP-8369 active, with the omission claims of the build. " + UnsupportedFork,
    };

    /// <summary>
    /// Gets the per-version note of an Engine API method, if it has one.
    /// </summary>
    internal static string? GetVersionNote(RpcMethod method) =>
        method.Chain is null ? _engineVersionNotes.GetValueOrDefault(method.Name) : null;
}
