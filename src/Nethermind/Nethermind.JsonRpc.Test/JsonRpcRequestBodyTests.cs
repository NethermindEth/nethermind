// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Nethermind.JsonRpc.Hosting;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test;

public class JsonRpcRequestBodyTests
{
    private const long DeclaredLength = 16 * 1024 * 1024;

    [Test]
    [CancelAfter(10_000)]
    public async Task ReadAsync_reserves_declared_length_before_the_body_arrives_only_when_asked([Values] bool reserveDeclaredLength, CancellationToken cancellationToken)
    {
        Pipe pipe = new();
        DefaultHttpContext context = new();
        context.Features.Set<IRequestBodyPipeFeature>(new BodyPipeFeature(pipe.Reader));
        using JsonRpcRequestBody body = new();

        int announced = 0;
        Task reading = reserveDeclaredLength
            ? body.ReadAsync(context, DeclaredLength, maxRequestBodySize: null, reserveDeclaredLength: true, cancellationToken).AsTask()
            : body.ReadAsync(context, DeclaredLength, maxRequestBodySize: null, cancellationToken, count => announced = count).AsTask();
        if (!reserveDeclaredLength) Assert.That(announced, Is.EqualTo(DeclaredLength));

        Assert.That(body.Capacity, reserveDeclaredLength ? Is.GreaterThanOrEqualTo(DeclaredLength) : Is.LessThanOrEqualTo(4096));

        byte[] request = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"eth_chainId"}""");
        await pipe.Writer.WriteAsync(request, cancellationToken);
        await pipe.Writer.CompleteAsync();
        await reading;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.Memory.ToArray(), Is.EqualTo(request));
            Assert.That(body.Capacity, reserveDeclaredLength ? Is.GreaterThanOrEqualTo(DeclaredLength) : Is.LessThanOrEqualTo(4096));
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task ReadAsync_uses_a_small_buffer_for_a_small_declared_body([Values] bool reserveDeclaredLength, CancellationToken cancellationToken)
    {
        byte[] request = new byte[512];
        Pipe pipe = new();
        DefaultHttpContext context = new();
        context.Features.Set<IRequestBodyPipeFeature>(new BodyPipeFeature(pipe.Reader));
        await pipe.Writer.WriteAsync(request, cancellationToken);
        await pipe.Writer.CompleteAsync();

        using JsonRpcRequestBody body = new();
        await body.ReadAsync(context, request.Length, maxRequestBodySize: null, reserveDeclaredLength, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.Memory.Length, Is.EqualTo(request.Length));
            Assert.That(body.Capacity, Is.LessThan(4096));
        }
    }

    [TestCase(4096, 8192L, 8192)]
    [TestCase(4096, 16777216L, 16 * 1024)]
    [TestCase(256 * 1024, 524288L, 524288)]
    [TestCase(256 * 1024, 16777216L, 1024 * 1024)]
    [TestCase(64 * 1024, 16777216L, 256 * 1024)]
    [TestCase(1024 * 1024, 16777216L, 4 * 1024 * 1024)]
    [TestCase(4096, null, 8192)]
    [TestCase(4096, 4096L, 8192)]
    [CancelAfter(10_000)]
    public async Task ReadAsync_grows_on_demand_within_the_declared_length(
        int firstRead, long? contentLength, int expectedCapacity, CancellationToken cancellationToken)
    {
        Pipe pipe = new(new PipeOptions(pauseWriterThreshold: 0));
        DefaultHttpContext context = new();
        context.Features.Set<IRequestBodyPipeFeature>(new BodyPipeFeature(pipe.Reader));
        using JsonRpcRequestBody body = new();

        byte[] prefix = new byte[firstRead];
        prefix[^1] = 1;
        await pipe.Writer.WriteAsync(prefix, cancellationToken);
        Task reading = body.ReadAsync(context, contentLength, maxRequestBodySize: null, cancellationToken).AsTask();
        Assert.That(body.Capacity, Is.EqualTo(firstRead));

        await pipe.Writer.WriteAsync(new byte[] { 2 }, cancellationToken);
        await pipe.Writer.CompleteAsync();
        await reading;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.Capacity, Is.EqualTo(expectedCapacity));
            Assert.That(body.BytesRead, Is.EqualTo(firstRead + 1));
            Assert.That(body.Memory.Span[^2], Is.EqualTo(1));
            Assert.That(body.Memory.Span[^1], Is.EqualTo(2));
        }
    }

    private sealed class BodyPipeFeature(PipeReader reader) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = reader;
    }
}
