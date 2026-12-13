// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Memory;
using Nethermind.JsonRpc.Exceptions;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.State;
using Nethermind.Trie;
using static Nethermind.JsonRpc.Modules.RpcModuleProvider;
using static Nethermind.JsonRpc.Modules.RpcModuleProvider.ResolvedMethodInfo;

namespace Nethermind.JsonRpc;

public sealed class JsonRpcService(IRpcModuleProvider rpcModuleProvider, ILogManager logManager, IJsonRpcConfig jsonRpcConfig, GCKeeper gcKeeper) : IJsonRpcService
{
    private const int MaxPooledParameterCount = 8;
    private const int MaxLoggedExceptionChainDepth = 8;

    private readonly ILogger _logger = logManager.GetClassLogger<JsonRpcService>();
    private readonly IRpcModuleProvider _rpcModuleProvider = rpcModuleProvider;
    private readonly IJsonRpcConfig _jsonRpcConfig = jsonRpcConfig;
    private readonly HashSet<string> _methodsLoggingFiltering = [.. jsonRpcConfig.MethodsLoggingFiltering ?? []];

    public ValueTask<JsonRpcResponse> SendRequestAsync(JsonRpcRequest rpcRequest, JsonRpcContext context, CancellationToken cancellationToken = default)
    {
        if (context.IsAuthenticated && rpcRequest?.Method?.StartsWith("engine_newPayload", StringComparison.Ordinal) == true)
            gcKeeper.CancelPendingGC();

        (int? errorCode, string? errorMessage, string methodName, ResolvedMethodInfo? method, bool operatorActionable) = Validate(rpcRequest, context);
        if (errorCode.HasValue)
        {
            if (_logger.IsDebug) _logger.Debug($"Validation error when handling request: {DescribeRequestForLog(rpcRequest)}");
            JsonRpcErrorResponse errorResponse = GetErrorResponse(methodName, errorCode.Value, errorMessage, in rpcRequest.IdRef);
            if (operatorActionable && errorResponse.Error is not null)
            {
                errorResponse.Error.OperatorActionable = true;
            }

            return ValueTask.FromResult<JsonRpcResponse>(errorResponse);
        }

        try
        {
            ValueTask<JsonRpcResponse> responseTask = ExecuteAsync(rpcRequest, methodName, method!, context, cancellationToken);
            return responseTask.IsCompletedSuccessfully
                ? responseTask
                : AwaitRequestAsync(responseTask, rpcRequest, cancellationToken);
        }
        catch (Exception ex) when (!IsTransportCancellation(ex, cancellationToken))
        {
            return ValueTask.FromResult<JsonRpcResponse>(ReturnErrorResponse(rpcRequest, ex));
        }

        async ValueTask<JsonRpcResponse> AwaitRequestAsync(ValueTask<JsonRpcResponse> responseTask, JsonRpcRequest rpcRequest, CancellationToken cancellationToken)
        {
            try
            {
                return await responseTask;
            }
            catch (Exception ex) when (!IsTransportCancellation(ex, cancellationToken))
            {
                return ReturnErrorResponse(rpcRequest, ex);
            }
        }
    }

    /// <summary>Whether <paramref name="ex"/> is the caller abandoning the request, which is not answered: nobody is left to read the answer.</summary>
    private static bool IsTransportCancellation(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException canceled && cancellationToken.IsCancellationRequested && canceled.CancellationToken == cancellationToken;

    private JsonRpcErrorResponse ReturnErrorResponse(JsonRpcRequest rpcRequest, Exception ex)
    {
        // Unwrap reflection-wrapped exceptions so the switch below sees the real type.
        if (ex is TargetInvocationException { InnerException: { } inner })
        {
            ex = inner;
        }

        (int errorCode, string errorText, bool suppressWarning) = ex switch
        {
            // suppressWarning doubles as the overload-shedding marker: GetErrorResponse counts
            // suppressed LimitExceeded/ModuleTimeout responses in Metrics.JsonRpcOverloadRejections.
            LimitExceededException or ConcurrencyLimitReachedException => (ErrorCodes.LimitExceeded, "Too many requests", true),
            ModuleRentalTimeoutException => (ErrorCodes.ModuleTimeout, "Timeout", true),
            _ => (ErrorCodes.InternalError, "Internal error", false),
        };

        if (!suppressWarning)
        {
            if (_logger.IsError) _logger.Error($"Error during method execution, request: {DescribeRequestForLog(rpcRequest)}, exception: {ex.GetType().Name}{DiagnosticStackTrace(ex)}");
            LogInternalErrorCause(rpcRequest, ex);
        }

        return GetErrorResponse(rpcRequest.Method, errorCode, errorText, in rpcRequest.IdRef, suppressWarning: suppressWarning);
    }

    private static string DescribeRequestForLog(JsonRpcRequest? request) => request?.ToString() ?? "null";

    private static string DiagnosticStackTrace(Exception ex) =>
        SensitiveLogMasking.Enabled || ex.StackTrace is not { } stack ? string.Empty : Environment.NewLine + stack;

    /// <summary>
    /// Logs the type and message of each exception behind an internal error. Neither the response nor the Error
    /// line carries them, so without this line the cause of a -32603 is recorded nowhere.
    /// </summary>
    /// <remarks>
    /// Messages are free-form and can repeat values from the request, so the chain stays at Debug, below the
    /// default level, and is marked <c>:hide</c> so that <c>Init.MaskSensitiveData</c> replaces it as a whole.
    /// </remarks>
    private void LogInternalErrorCause(JsonRpcRequest? request, Exception ex)
    {
        if (_logger.IsDebug) _logger.Debug($"Internal error cause, request: {DescribeRequestForLog(request)}, exception chain: {ex.DescribeChain(MaxLoggedExceptionChainDepth):hide}");
    }

    private async ValueTask<JsonRpcResponse> ExecuteAsync(JsonRpcRequest request, string methodName, ResolvedMethodInfo method, JsonRpcContext context, CancellationToken cancellationToken)
    {
        const string GetLogsMethodName = "eth_getLogs";

        LogRequest(methodName);

        if (request.ParamsKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array))
        {
            return GetErrorResponse(methodName, ErrorCodes.InvalidParams, "non-array args", in request.IdRef);
        }

        // Exclusive pools rent before decoding. Shared Engine payloads can arrive with arguments already bound.
        IRpcModule rpcModule = await _rpcModuleProvider.Rent(method, cancellationToken);
        if (rpcModule is IContextAwareRpcModule contextAwareModule)
        {
            contextAwareModule.Context = context;
        }
        bool returnImmediately = methodName != GetLogsMethodName;
        Action? returnAction = returnImmediately ? null : CreateReturnAction(method, rpcModule);
        IResultWrapper? resultWrapper = null;
        long requestId = ExternalRequest.NewId();
        CancellationTokenSource? methodCancellation = null;
        CancellationTokenRegistration abortRegistration = default;
        try
        {
            JsonRpcErrorResponse? value;
            object?[]? parameters;
            int parameterCount;
            bool returnParametersToPool;
            if (method.HasCancellationToken)
            {
                // A rented timeout source rather than a linked one, so a request costs no new source.
                methodCancellation = _jsonRpcConfig.BuildTimeoutCancellationToken();
                abortRegistration = cancellationToken.UnsafeRegister(static source => ((CancellationTokenSource)source!).Cancel(), methodCancellation);
            }

            try
            {
                value = PrepareParameters(
                    request,
                    methodName,
                    method,
                    methodCancellation,
                    out parameters,
                    out parameterCount,
                    out returnParametersToPool);
            }
            catch (Exception ex)
            {
                // Binding failures are answered inside; anything escaping is a node fault, not an invocation error.
                returnImmediately = true;
                return ReturnErrorResponse(request, ex);
            }

            if (value is not null)
            {
                returnImmediately = true;
                return value;
            }

            object? invocationResult = Invoke(method, rpcModule, parameters, parameterCount, context, requestId);
            ReturnParameters(parameters, returnParametersToPool);

            switch (invocationResult)
            {
                case IResultWrapper wrapper:
                    resultWrapper = wrapper;
                    break;
                case Task task:
                    await task;
                    resultWrapper = method.ReadTaskResult(task);
                    break;
                default:
                    break;
            }

            // Streamed traces and lazy buffered call bundles use the module's world state during serialization.
            if (returnImmediately && resultWrapper is JsonRpcResponse invocationResponse &&
                (invocationResponse.RequiresModuleDuringSerialization || invocationResponse.TryGetStreamableResult(out _)))
            {
                returnImmediately = false;
                returnAction = CreateReturnAction(method, rpcModule);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is OperationCanceledException or { InnerException: OperationCanceledException })
        {
            // Nobody is left to read an answer, so the request ends unanswered, like one abandoned in the module queue.
            returnImmediately = true;
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            return HandleInvocationException(ex, methodName, request, returnAction);
        }
        finally
        {
            if (methodCancellation is not null)
            {
                abortRegistration.Dispose();
                JsonRpcConfigExtension.ReturnTimeoutCancellationToken(methodCancellation);
            }

            if (returnImmediately)
            {
                _rpcModuleProvider.Return(method, rpcModule);
            }
        }

        if (resultWrapper is null)
        {
            return HandleMissingResultWrapper(request, methodName, returnAction);
        }

        if (resultWrapper is JsonRpcResponse response)
        {
            response = response.WithResponseContext(in request.IdRef, returnAction);
            response.RequestId = requestId;
            if (response.TryGetStreamableResult(out IStreamableResult? streamable) && streamable is IDeferredExecutionResult)
            {
                response.Streaming = new StreamingContext(this, request, methodName);
            }
            return response;
        }

        return HandleUnsupportedResultWrapper(request, methodName, returnAction);
    }

    /// <summary>
    /// Invokes the method with <paramref name="context"/> as <see cref="JsonRpcContext.Current"/>, and as the request
    /// <paramref name="requestId"/> (<see cref="ExternalRequest"/>), until it returns or yields.
    /// </summary>
    private static object? Invoke(ResolvedMethodInfo method, IRpcModule rpcModule, object?[]? parameters, int parameterCount, JsonRpcContext context, long requestId)
    {
        JsonRpcContext? outerContext = JsonRpcContext.Current;
        JsonRpcContext.Current = context;
        using ExternalRequest.Scope request = ExternalRequest.Enter(requestId);
        try
        {
            return parameterCount switch
            {
                0 when method.DirectNoParameterInvoker is { } directInvoker => directInvoker(rpcModule),
                > 0 when method.DirectParameterInvoker is { } directInvoker => directInvoker(rpcModule, parameters!),
                _ => method.Invoker.Invoke(rpcModule, parameters.AsSpan(0, parameterCount)),
            };
        }
        finally
        {
            JsonRpcContext.Current = outerContext;
        }
    }

    // Kept out of ExecuteAsync so its state machine does not hoist the captured locals into a closure on every call.
    private Action CreateReturnAction(ResolvedMethodInfo method, IRpcModule rpcModule) =>
        () => _rpcModuleProvider.Return(method, rpcModule);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsonRpcResponse HandleMissingResultWrapper(JsonRpcRequest request, string methodName, Action? returnAction)
    {
        string errorMessage = $"Method {methodName} execution result does not implement IResultWrapper";
        if (_logger.IsError) _logger.Error(errorMessage);
        return GetErrorResponse(methodName, ErrorCodes.InternalError, errorMessage, in request.IdRef, returnAction);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private JsonRpcResponse HandleUnsupportedResultWrapper(JsonRpcRequest request, string methodName, Action? returnAction)
    {
        string errorMessage = $"Method {methodName} execution result implements IResultWrapper but not JsonRpcResponse";
        if (_logger.IsError) _logger.Error(errorMessage);
        return GetErrorResponse(methodName, ErrorCodes.InternalError, errorMessage, in request.IdRef, returnAction);
    }

    private static void ReturnParameters(object?[]? parameters, bool returnToPool)
    {
        if (returnToPool && parameters is not null)
        {
            ArrayPool<object?>.Shared.Return(parameters, clearArray: true);
        }
    }

    private JsonRpcErrorResponse? PrepareParameters(
        JsonRpcRequest request,
        string methodName,
        ResolvedMethodInfo method,
        CancellationTokenSource? methodCancellation,
        out object?[]? parameters,
        out int parameterCount,
        out bool returnParametersToPool)
    {
        parameters = null;
        parameterCount = 0;
        returnParametersToPool = false;
        if (request is PayloadRequest payload && ReferenceEquals(payload.Target, method))
        {
            parameters = payload.Arguments;
            parameterCount = parameters.Length;
            return null;
        }
        int reservedParameterCount = methodCancellation is null ? 0 : 1;
        ReadOnlyMemory<byte> providedParametersUtf8 = request.ParamsUtf8;
        ExpectedParameter[] expectedParameters = method.ExpectedParameters;
        bool useUtf8Parameters = CanDeserializeParametersFromUtf8(request, expectedParameters);
        JsonElement providedParameters = useUtf8Parameters ? default : request.Params;

        JsonRpcErrorResponse? error = expectedParameters.Length == 0
            ? PrepareNoParameters(
                request,
                methodName,
                useUtf8Parameters,
                providedParametersUtf8,
                providedParameters,
                reservedParameterCount,
                out parameters)
            : PrepareNonEmptyParameters(
                request,
                methodName,
                expectedParameters,
                useUtf8Parameters,
                providedParametersUtf8,
                providedParameters,
                reservedParameterCount,
                out parameters,
                out parameterCount,
                out returnParametersToPool);
        if (error is null && methodCancellation is not null)
        {
            parameters![parameterCount++] = methodCancellation.Token;
        }

        return error;
    }

    internal sealed class PayloadRequest(ResolvedMethodInfo method, object?[] parameters) : JsonRpcRequest
    {
        internal ResolvedMethodInfo Target => method;
        internal object?[] Arguments => parameters;
    }

    /// <summary>Reads the common, fully specified Engine request while the envelope reader is already on its params.</summary>
    internal PayloadRequest? TryReadPayload(string name, JsonRpcContext context, ref Utf8JsonReader reader)
    {
        // Exclusive modules must still be rented before decoding. Validation and dispatch recheck the resolved method.
        if (name is not ("engine_newPayloadV3" or "engine_newPayloadV4" or "engine_newPayloadV5" or "engine_newPayloadV6") ||
            _rpcModuleProvider.Check(name, context, out _, out ResolvedMethodInfo? method) != ModuleResolution.Enabled ||
            method is not { ModuleType: ModuleType.Engine, ReadOnly: true, HasCancellationToken: false }) return null;

        gcKeeper.CancelPendingGC();
        ExpectedParameter[] expected = method.ExpectedParameters;
        Utf8JsonReader probe = reader;
        object?[] arguments = new object?[expected.Length];
        try
        {
            for (int i = 0; i < expected.Length; i++)
            {
                if (!probe.Read() || probe.TokenType == JsonTokenType.EndArray || IsMissingParameterMarker(in probe)
                    || expected[i].ValueReader is null || expected[i].Kind == ParameterKind.JsonElement) return null;
                arguments[i] = DeserializeParameter(ref probe, expected[i]);
            }
            if (!probe.Read() || probe.TokenType != JsonTokenType.EndArray) return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Let the regular binder distinguish malformed JSON, argument errors and invalid envelopes.
            return null;
        }

        reader = probe;
        return new PayloadRequest(method, arguments);
    }

    private JsonRpcErrorResponse? PrepareNoParameters(
        JsonRpcRequest request,
        string methodName,
        bool useUtf8Parameters,
        ReadOnlyMemory<byte> providedParametersUtf8,
        JsonElement providedParameters,
        int reservedParameterCount,
        out object?[] parameters)
    {
        parameters = reservedParameterCount == 0 ? [] : new object?[reservedParameterCount];
        if (HasUnexpectedZeroParameterArray(useUtf8Parameters, providedParametersUtf8, providedParameters))
        {
            return GetErrorResponse(methodName, ErrorCodes.InvalidParams, TooManyArguments(0), in request.IdRef);
        }

        return null;
    }

    private JsonRpcErrorResponse? PrepareNonEmptyParameters(
        JsonRpcRequest request,
        string methodName,
        ExpectedParameter[] expectedParameters,
        bool useUtf8Parameters,
        ReadOnlyMemory<byte> providedParametersUtf8,
        JsonElement providedParameters,
        int reservedParameterCount,
        out object?[]? parameters,
        out int parameterCount,
        out bool returnParametersToPool)
    {
        parameters = null;
        parameterCount = 0;
        returnParametersToPool = false;
        try
        {
            return useUtf8Parameters
                ? PrepareUtf8Parameters(
                    expectedParameters,
                    methodName,
                    in request.IdRef,
                    providedParametersUtf8,
                    reservedParameterCount,
                    out parameters,
                    out parameterCount,
                    out returnParametersToPool)
                : PrepareJsonElementParameters(
                    expectedParameters,
                    methodName,
                    in request.IdRef,
                    providedParameters,
                    providedParametersUtf8,
                    reservedParameterCount,
                    out parameters,
                    out parameterCount,
                    out returnParametersToPool);
        }
        catch (Exception e)
        {
            ReturnParameters(parameters, returnParametersToPool);
            // A fault the params cannot cause is a condition of this node, and the catch is deliberately broad
            // enough to swallow one. It keeps the operator's line, and marks the response so the processor does
            // not demote it either - -32602 alone would otherwise read as the caller's fault at both sites.
            if (IsNodeFault(e))
            {
                if (_logger.IsError) _logger.Error($"Failed to bind JSON RPC parameters for {methodName}: {e.GetType().Name}{DiagnosticStackTrace(e)}");
                JsonRpcErrorResponse nodeFault = GetErrorResponse(methodName, ErrorCodes.InvalidParams, "Invalid params", in request.IdRef);
                if (nodeFault.Error is not null) nodeFault.Error.OperatorActionable = true;
                return nodeFault;
            }

            // Caller-supplied params and exception messages can contain credentials.
            if (_logger.IsDebug) _logger.Debug($"Incorrect JSON RPC parameters when calling {methodName}: {e.GetType().Name}");
            string? reason = GetSafePublicMessage(e, out bool omitArgumentPosition);
            string message = e switch
            {
                InvalidArgumentException when omitArgumentPosition => reason!,
                InvalidArgumentException { Index: int index } when reason is not null => $"invalid argument {index}: {reason}",
                InvalidArgumentException { Index: int index } => $"invalid argument {index}",
                _ => reason ?? "Invalid params"
            };
            return GetErrorResponse(methodName, ErrorCodes.InvalidParams, message, in request.IdRef);
        }
    }

    /// <summary>
    /// Whether the fault is a condition of this node rather than something the caller's params can cause.
    /// </summary>
    /// <remarks>
    /// A deny-list of two, not an allow-list of expected binding failures: a converter can throw anything, and
    /// promoting an unanticipated caller-fault type back into a per-request WARN is what #13156 was about.
    /// </remarks>
    private static bool IsNodeFault(Exception e)
    {
        for (Exception? ex = e; ex is not null; ex = ex.InnerException)
        {
            if (ex is OutOfMemoryException or ObjectDisposedException) return true;
        }

        return false;
    }

    private JsonRpcErrorResponse? PrepareUtf8Parameters(
        ExpectedParameter[] expectedParameters,
        string methodName,
        in JsonRpcId requestId,
        ReadOnlyMemory<byte> providedParametersUtf8,
        int reservedParameterCount,
        out object?[]? parameters,
        out int parameterCount,
        out bool returnParametersToPool)
    {
        parameters = DeserializeParameters(
            expectedParameters,
            providedParametersUtf8,
            reservedParameterCount,
            out int providedParametersLength,
            out int missingParamsCount,
            out int missingRequiredParameterIndex,
            out ExceptionDispatchInfo? parameterDeserializationException,
            out returnParametersToPool);

        JsonRpcErrorResponse? validationError = ValidateMissingParameters(
            expectedParameters,
            methodName,
            in requestId,
            providedParametersLength,
            missingRequiredParameterIndex,
            ref missingParamsCount);
        if (validationError is not null)
        {
            ReturnParameters(parameters, returnParametersToPool);
            parameters = null;
            returnParametersToPool = false;
            parameterCount = 0;
            return validationError;
        }

        parameterDeserializationException?.Throw();
        parameterCount = Math.Min(expectedParameters.Length, providedParametersLength + missingParamsCount);
        FillDefaultParameters(expectedParameters, parameters, providedParametersLength, parameterCount);
        return null;
    }

    private JsonRpcErrorResponse? PrepareJsonElementParameters(
        ExpectedParameter[] expectedParameters,
        string methodName,
        in JsonRpcId requestId,
        JsonElement providedParameters,
        ReadOnlyMemory<byte> providedParametersUtf8,
        int reservedParameterCount,
        out object?[]? parameters,
        out int parameterCount,
        out bool returnParametersToPool)
    {
        parameters = null;
        parameterCount = 0;
        returnParametersToPool = false;

        int providedParametersLength = providedParameters.ValueKind == JsonValueKind.Array ? providedParameters.GetArrayLength() : 0;
        int missingParamsCount = CountMissingJsonElementParameters(expectedParameters, providedParameters, providedParametersLength, out int missingRequiredParameterIndex);

        JsonRpcErrorResponse? validationError = ValidateMissingParameters(
            expectedParameters,
            methodName,
            in requestId,
            providedParametersLength,
            missingRequiredParameterIndex,
            ref missingParamsCount);
        if (validationError is not null)
        {
            return validationError;
        }

        parameters = DeserializeParameters(
            expectedParameters,
            providedParametersLength,
            providedParameters,
            providedParametersUtf8,
            missingParamsCount,
            reservedParameterCount,
            out parameterCount,
            out returnParametersToPool);
        return null;
    }

    private static int CountMissingJsonElementParameters(
        ExpectedParameter[] expectedParameters,
        JsonElement providedParameters,
        int providedParametersLength,
        out int missingRequiredParameterIndex)
    {
        int missingParamsCount = expectedParameters.Length - providedParametersLength;
        int initialMissingParamsCount = missingParamsCount;
        missingRequiredParameterIndex = -1;

        if (providedParametersLength > 0)
        {
            int index = 0;
            foreach (JsonElement item in providedParameters.EnumerateArray())
            {
                bool isMissing = IsMissingParameterMarker(item);
                missingParamsCount = isMissing ? missingParamsCount + 1 : initialMissingParamsCount;
                if (isMissing)
                {
                    TrackMissingRequiredParameter(expectedParameters, index, ref missingRequiredParameterIndex);
                }

                index++;
            }
        }

        return missingParamsCount;
    }

    private void LogRequest(string methodName)
    {
        if (_logger.IsTrace && !_methodsLoggingFiltering.Contains(methodName))
        {
            _logger.Trace($"Executing JSON RPC call {methodName} (params omitted)");
        }
    }

    private static bool HasUnexpectedZeroParameterArray(
        bool useUtf8Parameters,
        ReadOnlyMemory<byte> providedParametersUtf8,
        JsonElement providedParameters) =>
        useUtf8Parameters
            ? HasAnyUtf8Parameter(providedParametersUtf8)
            : providedParameters.ValueKind == JsonValueKind.Array && providedParameters.GetArrayLength() != 0;

    private static bool HasAnyUtf8Parameter(ReadOnlyMemory<byte> providedParametersUtf8)
    {
        JsonReaderState readerState = default;
        int offset = 0;
        bool started = false;
        return JsonRpcArrayReader.TryReadNextItemRange(
            providedParametersUtf8,
            ref offset,
            ref readerState,
            ref started,
            out _,
            out _);
    }

    private JsonRpcErrorResponse? ValidateMissingParameters(
        ExpectedParameter[] expectedParameters,
        string methodName,
        in JsonRpcId requestId,
        int providedParametersLength,
        int missingRequiredParameterIndex,
        ref int missingParamsCount)
    {
        // The JSON element deserializer walks every provided element against expectedParameters, so an
        // over-long request has to be rejected here rather than indexing past the end.
        if (providedParametersLength > expectedParameters.Length || missingParamsCount < 0)
        {
            return GetErrorResponse(methodName, ErrorCodes.InvalidParams, TooManyArguments(expectedParameters.Length), in requestId);
        }

        if (missingRequiredParameterIndex >= 0)
        {
            return GetErrorResponse(methodName, ErrorCodes.InvalidParams,
                $"missing value for required argument {missingRequiredParameterIndex}", in requestId);
        }

        int explicitNullableParamsCount = 0;

        for (int i = 0; i < missingParamsCount; i++)
        {
            int parameterIndex = expectedParameters.Length - missingParamsCount + i;

            // Preserve compatibility for calls that pass trailing nullable defaults as null or "".
            bool isExplicit = providedParametersLength >= parameterIndex + 1;
            if (expectedParameters[parameterIndex].IsNullable && isExplicit)
            {
                explicitNullableParamsCount += 1;
            }

            if (RequiresExplicitValue(in expectedParameters[parameterIndex]))
            {
                return GetErrorResponse(methodName, ErrorCodes.InvalidParams,
                    $"missing value for required argument {parameterIndex}", in requestId);
            }
        }

        missingParamsCount -= explicitNullableParamsCount;
        return null;
    }

    private static bool CanDeserializeParametersFromUtf8(JsonRpcRequest request, ExpectedParameter[] expectedParameters)
    {
        if (request.ParamsUtf8.IsEmpty || request.ParamsKind != JsonValueKind.Array)
        {
            return false;
        }

        for (int i = 0; i < expectedParameters.Length; i++)
        {
            if (expectedParameters[i].Kind == ParameterKind.JsonElement)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsMissingParameterMarker(in Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.Null
        || (reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(ReadOnlySpan<byte>.Empty));

    private static bool IsMissingParameterMarker(JsonElement item) =>
        item.ValueKind == JsonValueKind.Null
        || (item.ValueKind == JsonValueKind.String && item.ValueEquals(ReadOnlySpan<byte>.Empty));

    private static bool RequiresExplicitValue(in ExpectedParameter parameter) =>
        !parameter.IsOptional && !parameter.IsNullable;

    /// <summary>
    /// Records <paramref name="index"/> as the first argument where a missing-argument marker landed on a
    /// parameter that requires an explicit value, leaving an already recorded index untouched.
    /// </summary>
    private static void TrackMissingRequiredParameter(ExpectedParameter[] expectedParameters, int index, ref int missingRequiredParameterIndex)
    {
        if (missingRequiredParameterIndex < 0
            && index < expectedParameters.Length
            && RequiresExplicitValue(in expectedParameters[index]))
        {
            missingRequiredParameterIndex = index;
        }
    }

    private JsonRpcErrorResponse HandleInvocationException(Exception ex, string methodName, JsonRpcRequest request, Action? returnAction, bool isStreaming = false)
    {
        return ex switch
        {
            // Must precede the ArgumentException arm: ResourceNotFoundException derives from it, and answering
            // "invalid params" (or a generic internal error) for history the node does not hold reads as a
            // retry-forever signal to indexers. EIP-4444 defines the accurate code.
            ResourceNotFoundException or TargetInvocationException { InnerException: ResourceNotFoundException } =>
                LogFailureType(ex, GetErrorResponse(methodName, ErrorCodes.PrunedHistoryUnavailable,
                    ErrorMessages.PrunedHistoryUnavailable, in request.IdRef, returnAction)),

            TargetParameterCountException or ArgumentException =>
                LogFailureType(ex, GetErrorResponse(methodName, ErrorCodes.InvalidParams, ex.Message, in request.IdRef, returnAction)),

            GethTraceDeadlineException =>
                GetErrorResponse(methodName, ErrorCodes.InvalidInput, ex.Message, in request.IdRef, returnAction),

            TraceDurationFormatException =>
                GetErrorResponse(methodName, ErrorCodes.InvalidInput, ex.Message, in request.IdRef, returnAction),

            JsonException or TargetInvocationException and { InnerException: JsonException } when !isStreaming =>
                LogFailureType(ex, GetErrorResponse(methodName, ErrorCodes.InvalidParams, "Invalid params", in request.IdRef, returnAction)),

            OperationCanceledException or { InnerException: OperationCanceledException } =>
                GetErrorResponse(methodName, ErrorCodes.Timeout,
                    $"{methodName} request was canceled due to enabled timeout.", in request.IdRef, returnAction),

            RpcErrorException error =>
                GetErrorResponse(methodName, error.Code, error.Message, in request.IdRef, returnAction),

            TargetInvocationException { InnerException: RpcErrorException error } =>
                GetErrorResponse(methodName, error.Code, error.Message, in request.IdRef, returnAction),

            // suppressWarning doubles as the overload-shedding marker: GetErrorResponse counts
            // suppressed LimitExceeded/ModuleTimeout responses in Metrics.JsonRpcOverloadRejections.
            ModuleRentalTimeoutException or { InnerException: ModuleRentalTimeoutException } =>
                GetErrorResponse(methodName, ErrorCodes.ModuleTimeout, "Timeout", in request.IdRef, returnAction, suppressWarning: true),

            LimitExceededException or ConcurrencyLimitReachedException
                or { InnerException: LimitExceededException }
                or { InnerException: ConcurrencyLimitReachedException } =>
                GetErrorResponse(methodName, ErrorCodes.LimitExceeded, "Too many requests", in request.IdRef, returnAction, suppressWarning: true),

            InsufficientBalanceException or { InnerException: InsufficientBalanceException } =>
                LogFailureType(ex, GetErrorResponse(methodName, ErrorCodes.InvalidInput, GetInsufficientBalanceMessage(ex), in request.IdRef, returnAction)),

            RejectedCallException or { InnerException: RejectedCallException } when (ex as RejectedCallException ?? ex.InnerException as RejectedCallException) is { Reason: var rejection } =>
                GetErrorResponse(methodName, TransactionErrorCodes.Get(rejection.Error) ?? ErrorCodes.Default, rejection.ErrorDescription, in request.IdRef, returnAction),

            InvalidTransactionException or { InnerException: InvalidTransactionException } when (ex as InvalidTransactionException ?? ex.InnerException as InvalidTransactionException) is { Reason.ErrorDescription: var description } =>
                GetErrorResponse(methodName, ErrorCodes.Default, description, in request.IdRef, returnAction),

            InvalidBlockException or { InnerException: InvalidBlockException } =>
                GetErrorResponse(methodName, ErrorCodes.Default, ex.Message, in request.IdRef, returnAction),

            // Only state this node legitimately does not hold is -32002. A corrupt or untrusted history row is wrapped
            // the same way but must fall through to HandleMissingTrieNode, whose WARN is its only sign at default log level.
            MissingTrieNodeException { InnerException: StateNotRetainedException inner } =>
                HandleStateNotRetained(inner, methodName, request, returnAction),

            TargetInvocationException { InnerException: MissingTrieNodeException { InnerException: StateNotRetainedException inner } } =>
                HandleStateNotRetained(inner, methodName, request, returnAction),

            MissingTrieNodeException e =>
                HandleMissingTrieNode(e, methodName, request, returnAction),

            TargetInvocationException { InnerException: MissingTrieNodeException e } =>
                HandleMissingTrieNode(e, methodName, request, returnAction),

            StateNotRetainedException e =>
                HandleStateNotRetained(e, methodName, request, returnAction),

            TargetInvocationException { InnerException: StateNotRetainedException e } =>
                HandleStateNotRetained(e, methodName, request, returnAction),

            _ => HandleException(ex, methodName, request, returnAction)
        };

        // Exception messages can include caller-supplied parameter values. Keep the failure type in the log;
        // HandleException already logs at Error, so it does not need a second line here.
        JsonRpcErrorResponse LogFailureType(Exception ex, JsonRpcErrorResponse response)
        {
            ex = (ex as TargetInvocationException)?.InnerException ?? ex;
            if (_logger.IsDebug) _logger.Debug($"Exception during {methodName} execution: {ex.GetType().Name}{DiagnosticStackTrace(ex)}");
            return response;
        }

        JsonRpcErrorResponse HandleException(Exception ex, string methodName, JsonRpcRequest request, Action? returnAction)
        {
            ex = (ex as TargetInvocationException)?.InnerException ?? ex;
            if (_logger.IsError) _logger.Error($"Error during method execution, request: {DescribeRequestForLog(request)}, exception: {ex.GetType().Name}{DiagnosticStackTrace(ex)}");
            LogInternalErrorCause(request, ex);
            return GetErrorResponse(methodName, ErrorCodes.InternalError, "Internal error", in request.IdRef, returnAction);
        }

        static string GetInsufficientBalanceMessage(Exception ex) =>
            (ex as InsufficientBalanceException ?? ex.InnerException as InsufficientBalanceException)!.Message;

        JsonRpcErrorResponse HandleMissingTrieNode(MissingTrieNodeException ex, string methodName, JsonRpcRequest request, Action? returnAction)
        {
            // HasStateForBlock only checks the state root; subtree nodes can still be pruned out
            // after a successful guard. Surface as -32000 (Geth wire parity) and warn so operators
            // can investigate whether it's a legitimate pruning gap or a deeper issue.
            if (_logger.IsWarn) _logger.Warn($"Missing trie node during {methodName}: hash {ex.Hash:hide}, path {ex.Path:hide}{DiagnosticStackTrace(ex)}");
            return LogFailureType(ex, GetErrorResponse(methodName, ErrorCodes.ResourceNotFound, ex.Message, in request.IdRef, returnAction));
        }

        JsonRpcErrorResponse HandleStateNotRetained(StateNotRetainedException ex, string methodName, JsonRpcRequest request, Action? returnAction) =>
            LogFailureType(ex, GetErrorResponse(methodName, ErrorCodes.ResourceUnavailable, ex.Message, in request.IdRef, returnAction));
    }

    private static object? DeserializeParameter(JsonElement providedParameter, ExpectedParameter expectedParameter, ReadOnlyMemory<byte> providedParameterUtf8)
    {
        if (providedParameter.ValueKind == JsonValueKind.Null || (providedParameter.ValueKind == JsonValueKind.String && providedParameter.ValueEquals(ReadOnlySpan<byte>.Empty)))
        {
            return providedParameter.ValueKind == JsonValueKind.Null && expectedParameter.IsNullable
                ? null
                : expectedParameter.DefaultValue;
        }

        if (expectedParameter.Kind == ParameterKind.String)
        {
            return providedParameter.ValueKind == JsonValueKind.String
                ? providedParameter.GetString()
                : providedParameter.GetRawText();
        }

        if (expectedParameter.Kind == ParameterKind.JsonRpcParam)
        {
            IJsonRpcParam jsonRpcParam = expectedParameter.CreateRpcParam();
            jsonRpcParam!.ReadJson(providedParameter, EthereumJsonSerializer.JsonRpcRequestOptions);
            return jsonRpcParam;
        }

        return expectedParameter.Kind != ParameterKind.JsonElement && !providedParameterUtf8.IsEmpty
            ? DeserializeTypedParameter(providedParameter, expectedParameter, providedParameterUtf8)
            : DeserializeTypedParameter(providedParameter, expectedParameter);
    }

    private static object? DeserializeParameter(ref Utf8JsonReader reader, ExpectedParameter expectedParameter)
    {
        if (reader.TokenType == JsonTokenType.Null || (reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(ReadOnlySpan<byte>.Empty)))
        {
            return reader.TokenType == JsonTokenType.Null && expectedParameter.IsNullable
                ? null
                : expectedParameter.DefaultValue;
        }

        if (expectedParameter.Kind == ParameterKind.String)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return reader.GetString();
            }

            using JsonDocument jsonDocument = JsonDocument.ParseValue(ref reader);
            return jsonDocument.RootElement.GetRawText();
        }

        if (expectedParameter.Kind == ParameterKind.JsonRpcParam)
        {
            using JsonDocument jsonDocument = JsonDocument.ParseValue(ref reader);
            IJsonRpcParam jsonRpcParam = expectedParameter.CreateRpcParam();
            jsonRpcParam.ReadJson(jsonDocument.RootElement, EthereumJsonSerializer.JsonRpcRequestOptions);
            return jsonRpcParam;
        }

        if (reader.TokenType == JsonTokenType.String && expectedParameter.ReparseString)
        {
            return DeserializeReparsedString(reader.GetString(), expectedParameter);
        }

        return DeserializeTypedParameter(ref reader, expectedParameter);
    }

    private static object? DeserializeTypedParameter(JsonElement providedParameter, ExpectedParameter expectedParameter, ReadOnlyMemory<byte> providedParameterUtf8 = default)
    {
        Type paramType = expectedParameter.ParameterType;
        if (providedParameter.ValueKind == JsonValueKind.String && expectedParameter.ReparseString)
        {
            return DeserializeReparsedString(providedParameter.GetString(), expectedParameter);
        }

        JsonTypeInfo? typeInfo = expectedParameter.TypeInfo;
        if (providedParameterUtf8.IsEmpty)
        {
            return typeInfo is not null
                ? providedParameter.Deserialize(typeInfo)
                : TypeInfoJsonSerializer.Deserialize(providedParameter, paramType, EthereumJsonSerializer.JsonRpcRequestOptions);
        }

        return DeserializeTypedParameter(providedParameterUtf8.Span, expectedParameter);
    }

    private static object? DeserializeTypedParameter(ReadOnlySpan<byte> providedParameterUtf8, ExpectedParameter expectedParameter)
    {
        JsonTypeInfo? typeInfo = expectedParameter.TypeInfo;
        return typeInfo is not null
            ? JsonSerializer.Deserialize(providedParameterUtf8, typeInfo)
            : TypeInfoJsonSerializer.Deserialize(providedParameterUtf8, expectedParameter.ParameterType, EthereumJsonSerializer.JsonRpcRequestOptions);
    }

    private static object? DeserializeTypedParameter(ref Utf8JsonReader reader, ExpectedParameter expectedParameter) =>
        expectedParameter.ValueReader is { } valueReader
            ? valueReader(ref reader)
            : TypeInfoJsonSerializer.Deserialize(ref reader, expectedParameter.ParameterType, EthereumJsonSerializer.JsonRpcRequestOptions);

    private static object? DeserializeReparsedString(string? json, ExpectedParameter expectedParameter)
    {
        if (json is null)
        {
            return null;
        }

        JsonTypeInfo? typeInfo = expectedParameter.HasParameterConverter ? expectedParameter.TypeInfo : null;
        return typeInfo is not null
            ? JsonSerializer.Deserialize(json, typeInfo)
            : TypeInfoJsonSerializer.Deserialize(json, expectedParameter.ParameterType, EthereumJsonSerializer.JsonRpcRequestOptions);
    }

    private static object?[] DeserializeParameters(
        ExpectedParameter[] expectedParameters,
        ReadOnlyMemory<byte> providedParametersUtf8,
        int reservedParameterCount,
        out int providedParametersLength,
        out int missingParamsCount,
        out int missingRequiredParameterIndex,
        out ExceptionDispatchInfo? parameterDeserializationException,
        out bool returnParametersToPool)
    {
        providedParametersLength = 0;
        missingParamsCount = 0;
        missingRequiredParameterIndex = -1;
        parameterDeserializationException = null;
        returnParametersToPool = false;

        object?[] executionParameters = RentParameterArray(expectedParameters.Length + reservedParameterCount, out returnParametersToPool);

        Utf8JsonReader reader = new(providedParametersUtf8.Span, isFinalBlock: true, state: default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            ThrowExpectedJsonArray();
        }

        if (!reader.Read())
        {
            ThrowIncompleteJsonArray();
        }

        int trailingMissingParamsCount = 0;
        while (reader.TokenType != JsonTokenType.EndArray)
        {
            if (providedParametersLength == expectedParameters.Length)
            {
                missingParamsCount = -1;
                providedParametersLength++;
                return executionParameters;
            }

            bool isMissing = IsMissingParameterMarker(in reader);
            trailingMissingParamsCount = isMissing ? trailingMissingParamsCount + 1 : 0;
            if (isMissing)
            {
                TrackMissingRequiredParameter(expectedParameters, providedParametersLength, ref missingRequiredParameterIndex);
            }

            Utf8JsonReader parameterReader = reader;
            try
            {
                executionParameters[providedParametersLength] = DeserializeParameter(ref parameterReader, expectedParameters[providedParametersLength]);
                reader = parameterReader;
            }
            catch (Exception e)
            {
                parameterDeserializationException ??= ExceptionDispatchInfo.Capture(new InvalidArgumentException(providedParametersLength, e));
                reader.Skip();
            }

            providedParametersLength++;

            if (!reader.Read())
            {
                ThrowIncompleteJsonArray();
            }
        }

        missingParamsCount = expectedParameters.Length - providedParametersLength + trailingMissingParamsCount;
        return executionParameters;

        [DoesNotReturn, StackTraceHidden]
        static void ThrowExpectedJsonArray() =>
            throw new JsonException("Expected JSON array.");

        [DoesNotReturn, StackTraceHidden]
        static void ThrowIncompleteJsonArray() =>
            throw new JsonException("Incomplete JSON array.");
    }

    private static object?[] DeserializeParameters(
        ExpectedParameter[] expectedParameters,
        int providedParametersLength,
        JsonElement providedParameters,
        ReadOnlyMemory<byte> providedParametersUtf8,
        int missingParamsCount,
        int reservedParameterCount,
        out int parameterCount,
        out bool returnParametersToPool)
    {
        int totalLength = Math.Min(expectedParameters.Length, providedParametersLength + missingParamsCount);
        parameterCount = totalLength;
        returnParametersToPool = false;
        if (totalLength + reservedParameterCount == 0) return [];

        object?[] executionParameters = RentParameterArray(totalLength + reservedParameterCount, out returnParametersToPool);

        int i = 0;

        if (providedParametersLength > 0)
        {
            JsonElement.ArrayEnumerator enumerator = providedParameters.EnumerateArray();
            bool useUtf8Parameters = !providedParametersUtf8.IsEmpty && providedParameters.ValueKind == JsonValueKind.Array;
            JsonReaderState readerState = default;
            int offset = 0;
            bool started = false;
            while (enumerator.MoveNext())
            {
                ExpectedParameter expectedParameter = expectedParameters[i];
                ReadOnlyMemory<byte> providedParameterUtf8 = default;
                if (useUtf8Parameters && !JsonRpcArrayReader.TryReadNextItem(providedParametersUtf8, ref offset, ref readerState, ref started, out providedParameterUtf8))
                {
                    ThrowMissingParameterBytes();
                }

                object? parameter;
                try
                {
                    parameter = DeserializeParameter(enumerator.Current, expectedParameter, providedParameterUtf8);
                }
                catch (Exception e)
                {
                    throw new InvalidArgumentException(i, e);
                }

                executionParameters[i] = parameter;
                i++;
            }
        }

        FillDefaultParameters(expectedParameters, executionParameters, providedParametersLength, totalLength);
        return executionParameters;

        [DoesNotReturn, StackTraceHidden]
        static void ThrowMissingParameterBytes() =>
            throw new JsonException("Missing JSON-RPC parameter bytes.");
    }

    // Geth's wording, so clients can match the -32602 messages of either client.
    private static string TooManyArguments(int expectedCount) => $"too many arguments, want at most {expectedCount}";

    /// <summary>A parameter that failed to bind, with its zero-based position in the request.</summary>
    private sealed class InvalidArgumentException(int index, Exception innerException) : Exception(null, innerException)
    {
        public int Index { get; } = index;
    }

    private static string? GetSafePublicMessage(Exception e, out bool omitArgumentPosition)
    {
        for (Exception? ex = e; ex is not null; ex = ex.InnerException)
        {
            if (ex is IExceptionWithSafePublicMessage safe)
            {
                omitArgumentPosition = safe.OmitArgumentPosition;
                return ex.Message;
            }
        }

        omitArgumentPosition = false;
        return null;
    }

    private static void FillDefaultParameters(ExpectedParameter[] expected, object?[] actual, int start, int count)
    {
        for (int i = start; i < count; i++) actual[i] = expected[i].DefaultValue;
    }

    private static object?[] RentParameterArray(int length, out bool returnToPool)
    {
        returnToPool = length <= MaxPooledParameterCount;
        return returnToPool ? ArrayPool<object?>.Shared.Rent(length) : new object?[length];
    }

    public JsonRpcErrorResponse GetErrorResponse(int errorCode, string errorMessage, string? methodName = null)
        => GetErrorResponse(errorCode, errorMessage, in JsonRpcId.Null, methodName);

    public JsonRpcErrorResponse GetErrorResponse(int errorCode, string errorMessage, in JsonRpcId id, string? methodName = null) =>
        GetErrorResponse(methodName ?? string.Empty, errorCode, errorMessage, in id);

    private JsonRpcErrorResponse GetErrorResponse(
        string methodName,
        int errorCode,
        string? errorMessage,
        in JsonRpcId id,
        Action? disposableAction = null,
        bool suppressWarning = false)
    {
        if (_logger.IsDebug) _logger.Debug($"Sending error response, method: {(string.IsNullOrEmpty(methodName) ? "none" : JsonRpcRequest.EncodeLogText(methodName))}, id: {id}, errorType: {errorCode}");
        // Counted here, at the funnel every error response passes through: concurrency-cap
        // rejections reach this point along two distinct paths (module rental before invocation,
        // and the override-environment cap during invocation), and their warnings are suppressed
        // by design — without a counter operators cannot see that callers are being shed.
        // suppressWarning scopes the count to exactly those shedding sites. The batch-size cap keeps its own Warn,
        // and the response-body cap's entries never reached CreateSingleRequestEntry's WARN at all (the HTTP sink
        // warns when it trips); the one -32005 that WARN now demotes is eth_getLogs' "Too many logs requested".
        if (suppressWarning && errorCode is ErrorCodes.LimitExceeded or ErrorCodes.ModuleTimeout)
        {
            Metrics.IncrementJsonRpcOverloadRejections();
        }
        JsonRpcErrorResponse response = new(in id, disposableAction)
        {
            Error = new Error
            {
                Code = errorCode,
                Message = errorMessage,
                SuppressWarning = suppressWarning
            }
        };

        return response;
    }

    private (int? ErrorType, string? ErrorMessage, string MethodName, ResolvedMethodInfo? Method, bool OperatorActionable) Validate(JsonRpcRequest? rpcRequest, JsonRpcContext context)
    {
        if (rpcRequest is null)
        {
            return (ErrorCodes.InvalidRequest, "Invalid request", string.Empty, null, false);
        }

        string methodName = rpcRequest.Method;
        if (string.IsNullOrWhiteSpace(methodName))
        {
            return (ErrorCodes.InvalidRequest, "Method is required", methodName, null, false);
        }

        string trimmedMethodName = methodName.Trim();
        // Stats are keyed by the request's method, so whitespace variants must not mint new keys.
        rpcRequest.Method = trimmedMethodName;

        ModuleResolution result = _rpcModuleProvider.Check(trimmedMethodName, context, out string? module, out ResolvedMethodInfo? method);
        if (result == ModuleResolution.Enabled)
        {
            return (null, null, trimmedMethodName, method, false);
        }

        (int? errorType, string errorMessage, bool operatorActionable) = GetErrorResult(trimmedMethodName, context, result, module);
        return (errorType, errorMessage, trimmedMethodName, null, operatorActionable);

        // OperatorActionable is decided here, at the only place that knows *why* the request failed. A namespace
        // that is disabled for this URL or this endpoint is a fact about the node's configuration, not about the
        // request, and its message tells the operator how to fix it - so it must not be demoted with the rest of
        // the -32601 traffic. Unknown methods and failed authentication are genuine caller faults.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static (int? ErrorType, string ErrorMessage, bool OperatorActionable) GetErrorResult(string methodName, JsonRpcContext context, ModuleResolution result, string module) => result switch
        {
            ModuleResolution.Unknown => (ErrorCodes.MethodNotFound, ErrorMessages.MethodNotFound(methodName), false),
            ModuleResolution.Disabled when context.RpcEndpoint == RpcEndpoint.IPC => (ErrorCodes.MethodNotFound,
                $"The method '{methodName}' is found but the namespace '{module}' is disabled for IPC. Consider adding the namespace '{module}' to JsonRpc.IpcEnabledModules, or to JsonRpc.EnabledModules when IpcEnabledModules is unset or empty.", true),
            ModuleResolution.Disabled => (ErrorCodes.MethodNotFound,
                $"The method '{methodName}' is found but the namespace '{module}' is disabled for {context.Url?.ToString() ?? "n/a"}. Consider adding the namespace '{module}' to JsonRpc.AdditionalRpcUrls for an additional URL, or to JsonRpc.EnabledModules for the default URL.", true),
            ModuleResolution.EndpointDisabled => (ErrorCodes.MethodNotFound,
                $"The method '{methodName}' is found in namespace '{module}' for {context.Url?.ToString() ?? "n/a"}' but is disabled for {context.RpcEndpoint}.", true),
            ModuleResolution.NotAuthenticated => (ErrorCodes.InvalidRequest, $"The method '{methodName}' must be authenticated.", false),
            _ => (null, null, false)
        };
    }

    /// <summary>Maps deferred execution errors and reports the final response outcome.</summary>
    internal sealed class StreamingContext(JsonRpcService service, JsonRpcRequest request, string methodName)
    {
        internal bool ReportCompletion { get; set; }

        /// <summary>The outcome of the error that replaced a failed deferred result, if any.</summary>
        internal JsonRpcResponseWriteOutcome? Replacement { get; set; }

        /// <summary>Maps a deferred error to its JSON-RPC response.</summary>
        /// <remarks>The original response owns the module rental; the replacement must not return it twice.</remarks>
        internal JsonRpcErrorResponse MapException(Exception exception) =>
            service.HandleInvocationException(exception, methodName, request, returnAction: null, isStreaming: true);

        /// <summary>Reports one completed execution, excluding an unwritten or request-cancelled response.</summary>
        /// <remarks>A failure without request cancellation, including a transport exception, counts as an error.</remarks>
        internal void Complete(bool? success)
        {
            if (!ReportCompletion) return;
            ReportCompletion = false;
            if (success is true) Metrics.JsonRpcSuccesses++;
            else if (success is false) Metrics.JsonRpcErrors++;
        }
    }
}
