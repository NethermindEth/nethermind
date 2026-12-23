// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Nethermind.Serialization.Ssz;

namespace Nethermind.BeaconChain.Api.Common;

/// <summary>
/// The request body of a <see cref="NegotiatedAttribute.SszBody"/> handler: either a JSON <typeparamref name="TJson"/> or an
/// unread SSZ body.
/// </summary>
/// <remarks>
/// An SSZ body is left for the handler to read with <see cref="ReadSszListAsync{T}"/>, as its type can depend on the fork the
/// request's <c>Eth-Consensus-Version</c> header names, and its size limit on the type. A JSON body is read as the minimal-API body
/// binder reads one: malformed JSON and a missing or <c>null</c> body are 400s.
/// </remarks>
internal sealed class SszOrJsonBody<TJson> : IBindableFromHttpContext<SszOrJsonBody<TJson>>, IEndpointParameterMetadataProvider where TJson : class
{
    private HttpRequest? _sszRequest;

    /// <summary>The body, when it was sent as JSON.</summary>
    public TJson? Json { get; private init; }

    /// <inheritdoc/>
    public static async ValueTask<SszOrJsonBody<TJson>?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        if (ContentNegotiation.HasContentType(context, ContentNegotiation.OctetStream)) return new SszOrJsonBody<TJson> { _sszRequest = context.Request };
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true) return null;
        try
        {
            return await context.Request.ReadFromJsonAsync<TJson>(context.RequestAborted) is { } json ? new SszOrJsonBody<TJson> { Json = json } : null;
        }
        catch (JsonException e)
        {
            throw new BadHttpRequestException("Malformed JSON request body", StatusCodes.Status400BadRequest, e);
        }
    }

    /// <inheritdoc/>
    public static void PopulateMetadata(ParameterInfo parameter, EndpointBuilder builder) =>
        builder.Metadata.Add(new AcceptsMetadata([ContentNegotiation.Json, ContentNegotiation.OctetStream], typeof(TJson)));

    /// <summary>Reads an SSZ body as a list of <typeparamref name="T"/>.</summary>
    /// <param name="maxLength">The most bytes the body may have. No more than one byte past it is read.</param>
    /// <returns><c>null</c> when the body is longer or is not such a list.</returns>
    /// <exception cref="InvalidOperationException">The body was sent as JSON.</exception>
    public async ValueTask<T[]?> ReadSszListAsync<T>(int maxLength, CancellationToken cancellationToken) where T : ISszCodec<T>
    {
        HttpRequest request = _sszRequest ?? throw new InvalidOperationException("The request body was sent as JSON.");
        if (request.ContentLength > maxLength) return null;

        byte[] ssz = new byte[(request.ContentLength ?? maxLength) + 1];
        int length = await request.Body.ReadAtLeastAsync(ssz, ssz.Length, throwOnEndOfStream: false, cancellationToken);
        if (length > maxLength) return null;
        try
        {
            T.Decode(ssz.AsSpan(0, length), out T[] items);
            return items;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
