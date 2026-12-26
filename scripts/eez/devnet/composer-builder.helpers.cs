// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Http.Headers;

/// <summary>Forwards the composer's dedicated builder RPC and counts each submission, including rejected ones.</summary>
internal sealed class ComposerBuilderProbe : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly HttpClient _client = new();
    private readonly CancellationTokenSource _stop;
    private readonly Task _forwarding;
    private long _requests;

    public ComposerBuilderProbe(string upstream, int port, CancellationToken token)
    {
        Endpoint = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(Endpoint);
        _listener.Start();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _forwarding = Forward(new Uri(upstream), _stop.Token);
    }

    public string Endpoint { get; }

    public long Requests => Interlocked.Read(ref _requests);

    private async Task Forward(Uri upstream, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().WaitAsync(token);
                using var downstream = context.Response;
                Interlocked.Increment(ref _requests);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    using var request = new HttpRequestMessage(HttpMethod.Post, upstream) { Content = new StreamContent(context.Request.InputStream) };
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    if (context.Request.ContentLength64 >= 0) request.Content.Headers.ContentLength = context.Request.ContentLength64;
                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    downstream.StatusCode = (int)response.StatusCode;
                    downstream.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
                    if (response.Content.Headers.ContentLength is { } length) downstream.ContentLength64 = length;
                    else downstream.SendChunked = true;
                    await response.Content.CopyToAsync(downstream.OutputStream, deadline.Token);
                }
                catch (Exception error) when (error is HttpRequestException or HttpListenerException or IOException ||
                                              error is OperationCanceledException && !token.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"Builder request failed: {error.Message}");
                    downstream.Abort();
                }
            }
        }
        catch (Exception error) when (token.IsCancellationRequested &&
            error is OperationCanceledException or HttpListenerException or ObjectDisposedException or IOException)
        {
            return;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (_stop)
        using (_client)
        using (_listener)
        {
            await _stop.CancelAsync();
            _listener.Abort();
            await _forwarding;
        }
    }
}
