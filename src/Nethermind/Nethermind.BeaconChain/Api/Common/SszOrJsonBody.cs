// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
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
/// The request body of a <see cref="NegotiatedAttribute.SszBody"/> handler: either a JSON <typeparamref name="TJson"/> or the
/// undecoded bytes of an SSZ body.
/// </summary>
/// <remarks>
/// The SSZ bytes are left for the handler to decode with <see cref="TryDecodeSsz{T}"/>, as the SSZ type can depend on the fork the
/// request's <c>Eth-Consensus-Version</c> header names. A JSON body is read as the minimal-API body binder reads one: malformed JSON
/// and a missing or <c>null</c> body are 400s.
/// </remarks>
internal sealed class SszOrJsonBody<TJson> : IBindableFromHttpContext<SszOrJsonBody<TJson>>, IEndpointParameterMetadataProvider where TJson : class
{
    /// <summary>The body, when it was sent as JSON.</summary>
    public TJson? Json { get; private init; }

    /// <summary>The body, when it was sent as SSZ.</summary>
    public byte[]? Ssz { get; private init; }

    /// <inheritdoc/>
    public static async ValueTask<SszOrJsonBody<TJson>?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        if (ContentNegotiation.HasContentType(context, ContentNegotiation.OctetStream))
        {
            using MemoryStream ssz = new();
            await context.Request.Body.CopyToAsync(ssz, context.RequestAborted);
            return new SszOrJsonBody<TJson> { Ssz = ssz.ToArray() };
        }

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

    /// <summary>Decodes <see cref="Ssz"/> as an SSZ list of <typeparamref name="T"/>.</summary>
    /// <returns><c>false</c> when the body is not such a list.</returns>
    public bool TryDecodeSsz<T>([NotNullWhen(true)] out T[]? items) where T : ISszCodec<T>
    {
        try
        {
            T.Decode(Ssz, out items);
            return true;
        }
        catch (InvalidDataException)
        {
            items = null;
            return false;
        }
    }
}
