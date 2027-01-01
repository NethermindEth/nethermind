// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;
using Nethermind.BeaconChain.Api;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;

namespace Nethermind.BeaconChain.Test.Api;

public class StateRequestLimiterTests
{
    private const string Octet = "application/octet-stream";
    private const string Json = "application/json";
    private const string Download = "/eth/v2/debug/beacon/states/head";
    private static readonly Hash256 Root = BeaconApiTestHost.TestRoot(0x50);
    private static readonly byte[] StateBytes = CreateStateBytes();
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Test]
    public async Task Both_http1_versions_require_a_minimum_download_rate([Values("HTTP/1.0", "HTTP/1.1")] string protocol)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig());
        DefaultHttpContext request = StateRequest(Download, "192.0.2.7");
        request.Request.Protocol = protocol;
        ResponseRateFeature feature = new();
        request.Features.Set<IHttpMinResponseDataRateFeature>(feature);
        await limiter.InvokeAsync(request, _ => Task.CompletedTask);
        Assert.That(feature.MinDataRate?.BytesPerSecond, Is.EqualTo(64 * 1024));
    }

    private sealed class ResponseRateFeature : IHttpMinResponseDataRateFeature
    {
        public MinDataRate? MinDataRate { get; set; }
    }

    [Test]
    public async Task A_download_does_not_consume_the_state_query_capacity()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { MaxConcurrentStateRequests = 1, StateDownloadsPerMinutePerClient = 0 });
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task download = limiter.InvokeAsync(StateRequest(Download, "192.0.2.7"), _ => release.Task);
        bool reached = false;
        try
        {
            await limiter.InvokeAsync(StateRequest("/eth/v1/beacon/states/head/pending_consolidations", "192.0.2.7"), _ =>
            {
                reached = true;
                return Task.CompletedTask;
            });
            Assert.That(reached, Is.True);
        }
        finally
        {
            release.SetResult();
            await download;
        }
    }

    [Test]
    public async Task A_stalled_post_body_expires_before_the_total_response_timeout()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateResponseTimeoutSeconds = 40, StateResponseIdleTimeoutSeconds = 1 });
        DefaultHttpContext request = StateRequest("/eth/v1/beacon/states/head/validators", "192.0.2.7");
        request.Request.Method = HttpMethods.Post;
        await limiter.InvokeAsync(request, c => Task.Delay(Timeout.Infinite, c.RequestAborted)).WaitAsync(Wait);
        Assert.That(request.RequestAborted.IsCancellationRequested, Is.True);
    }

    [Test]
    public async Task State_requests_beyond_the_concurrency_bound_are_refused_with_503_while_the_bound_is_held()
    {
        TestMemColumnsDb<BeaconChainDbColumns> db = new();
        await using BeaconApiTestHost host = await StartWithStateAsync(db, new BeaconApiConfig { MaxConcurrentStateRequests = 1, StateDownloadsPerMinutePerClient = 2 });

        TestMemDb states = (TestMemDb)db.GetColumnDb(BeaconChainDbColumns.States);
        Dictionary<byte[], byte[]> stored = states.GetAll().ToDictionary(entry => entry.Key, entry => entry.Value, Bytes.EqualityComparer);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        int reads = 0;
        states.ReadFunc = key =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.Set();
                release.Wait(Wait);
            }

            return stored.GetValueOrDefault(key)!;
        };

        Task<HttpResponseMessage> holder = host.GetAsync(Download, Octet);
        Assert.That(entered.Wait(Wait), Is.True, "the first request must reach the state read and hold its permit there");

        HttpResponseMessage[] refused = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => host.GetAsync(Download, Octet)));

        using (Assert.EnterMultipleScope())
        {
            foreach (HttpResponseMessage response in refused)
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), response.RequestMessage!.RequestUri!.ToString());
                using JsonDocument body = await BeaconApiTestHost.ReadJsonAsync(response);
                Assert.That(body.RootElement.GetProperty("code").GetInt32(), Is.EqualTo(503));
                Assert.That(body.RootElement.GetProperty("message").GetString(), Does.Contain("already serving 1 beacon state request"));
            }
        }

        Assert.That(reads, Is.EqualTo(1), "a refused request must not touch the state column");
        release.Set();
        HttpResponseMessage served = await holder;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(served.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await served.Content.ReadAsByteArrayAsync(), Is.EqualTo(StateBytes));
        }

        HttpResponseMessage afterRelease = await host.GetAsync(Download, Octet);
        Assert.That(afterRelease.StatusCode, Is.EqualTo(HttpStatusCode.OK), "the permit must be returned once a request completes, and a refused download must not spend the client's rate");
    }

    [Test]
    public async Task State_downloads_beyond_the_per_client_rate_are_refused_with_429_and_a_retry_after()
    {
        await using BeaconApiTestHost host = await StartWithStateAsync(new TestMemColumnsDb<BeaconChainDbColumns>(),
            new BeaconApiConfig { StateDownloadsPerMinutePerClient = 2 });

        for (int i = 0; i < 2; i++)
        {
            Assert.That((await host.GetAsync(Download, Octet)).StatusCode, Is.EqualTo(HttpStatusCode.OK), $"download {i + 1} is within the rate");
        }

        HttpResponseMessage limited = await host.GetAsync(Download, Octet);
        Assert.That(limited.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        using JsonDocument body = await BeaconApiTestHost.ReadJsonAsync(limited);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.RootElement.GetProperty("code").GetInt32(), Is.EqualTo(429));
            Assert.That(limited.Headers.RetryAfter?.Delta, Is.GreaterThan(TimeSpan.Zero));
        }

        HttpResponseMessage otherStateRoute = await host.GetAsync("/eth/v1/beacon/states/head/fork", Json);
        Assert.That(otherStateRoute.StatusCode, Is.Not.EqualTo(HttpStatusCode.TooManyRequests), "the per-client rate covers state downloads only");
    }

    [TestCase(0, 30, TestName = "No concurrent state request allowed")]
    [TestCase(2, -1, TestName = "Negative download rate")]
    public async Task A_limit_out_of_range_fails_the_host_start(int maxConcurrent, int perMinute) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BeaconApiTestHost.StartAsync(BeaconChainSpec.Mainnet,
            apiConfig: new BeaconApiConfig { MaxConcurrentStateRequests = maxConcurrent, StateDownloadsPerMinutePerClient = perMinute }));

    [TestCase("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:ffff", true, TestName = "Addresses of one IPv6 /64 share a budget")]
    [TestCase("2001:db8:1:2::1", "2001:db8:1:3::1", false, TestName = "Adjacent IPv6 /64s do not")]
    [TestCase("::ffff:192.0.2.7", "192.0.2.7", true, TestName = "An IPv4-mapped IPv6 address is its IPv4 address")]
    [TestCase("192.0.2.7", "192.0.2.8", false, TestName = "Each IPv4 address has its own budget")]
    [TestCase("::", "0.0.0.0", false, TestName = "IPv6 and IPv4 keys never collide")]
    public void Clients_are_counted_per_IPv4_address_and_per_IPv6_64(string first, string second, bool shared) =>
        Assert.That(StateRequestLimiter.ClientKey(IPAddress.Parse(first)) == StateRequestLimiter.ClientKey(IPAddress.Parse(second)), Is.EqualTo(shared));

    [Test]
    public async Task A_client_with_a_state_request_in_flight_is_refused_a_second_while_other_clients_are_served()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { MaxConcurrentStateRequests = 3, StateDownloadsPerMinutePerClient = 0 });
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int served = 0;
        RequestDelegate hold = _ =>
        {
            Interlocked.Increment(ref served);
            return release.Task;
        };

        Task held = limiter.InvokeAsync(StateRequest(Download, "2001:db8::1"), hold);
        DefaultHttpContext sameClient = StateRequest(Download, "2001:db8::2");
        await limiter.InvokeAsync(sameClient, _ =>
        {
            Interlocked.Increment(ref served);
            return Task.CompletedTask;
        });
        Task otherClient = limiter.InvokeAsync(StateRequest(Download, "192.0.2.7"), hold);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sameClient.Response.StatusCode, Is.EqualTo(StatusCodes.Status429TooManyRequests), "one address of the same /64 is the same client");
            Assert.That(served, Is.EqualTo(2), "the holder and the other client reach the endpoint; the refused request does not");
        }

        release.SetResult();
        await Task.WhenAll(held, otherClient);
        DefaultHttpContext afterRelease = StateRequest(Download, "2001:db8::2");
        await limiter.InvokeAsync(afterRelease, _ => Task.CompletedTask);
        Assert.That(afterRelease.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK), "the client's permit is returned once its request completes");
    }

    [TestCase(2, "192.0.2.7", TestName = "Two requests per client allowed")]
    [TestCase(1, "127.0.0.1", TestName = "Loopback is limited like any other address")]
    [TestCase(1, "::1", TestName = "IPv6 loopback is limited like any other address")]
    public async Task The_configured_per_client_limit_is_the_number_of_state_requests_one_client_may_hold(int perClient, string client)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { MaxConcurrentStateRequests = 4, StateDownloadsPerMinutePerClient = 0, MaxConcurrentStateRequestsPerClient = perClient });
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reached = 0;
        Task[] held = Enumerable.Range(0, perClient).Select(_ => limiter.InvokeAsync(StateRequest(Download, client), _ =>
        {
            Interlocked.Increment(ref reached);
            return release.Task;
        })).ToArray();
        Assert.That(reached, Is.EqualTo(perClient), "every request within the limit must reach the endpoint");

        DefaultHttpContext over = StateRequest(Download, client);
        await limiter.InvokeAsync(over, _ => Task.CompletedTask);
        Assert.That(over.Response.StatusCode, Is.EqualTo(StatusCodes.Status429TooManyRequests), $"request {perClient + 1} from one client exceeds its limit of {perClient}");

        release.SetResult();
        await Task.WhenAll(held);
        DefaultHttpContext afterRelease = StateRequest(Download, client);
        await limiter.InvokeAsync(afterRelease, _ => Task.CompletedTask);
        Assert.That(afterRelease.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK), "a released permit admits the next request");
    }

    [TestCase(1, null, null, true, TestName = "A_response_unfinished_at_the_deadline_is_aborted_and_its_permits_are_released")]
    [TestCase(40, 1, 0, true, TestName = "A_response_that_stops_being_written_is_cut_at_the_idle_bound_however_generous_the_total_cap")]
    [TestCase(40, 1, Timeout.Infinite, false, TestName = "A_first_write_that_never_completes_is_cut_at_the_idle_bound_however_generous_the_total_cap")]
    [TestCase(1, 3600, null, false, TestName = "A_response_never_written_is_cut_at_the_total_cap")]
    public async Task An_unfinished_response_observes_its_deadline_and_releases_its_permits(
        int totalSeconds, int? idleSeconds, int? writeDelayMilliseconds, bool verifyRelease)
    {
        BeaconApiConfig config = new() { StateDownloadsPerMinutePerClient = 0, StateResponseTimeoutSeconds = totalSeconds };
        if (idleSeconds is { } idle) config.StateResponseIdleTimeoutSeconds = idle;
        if (verifyRelease) config.MaxConcurrentStateRequests = 1;
        using StateRequestLimiter limiter = new(config);
        DefaultHttpContext request = StateRequest(Download, "192.0.2.7");
        if (writeDelayMilliseconds is { } delay) request.Response.Body = new PacedStream(TimeSpan.FromMilliseconds(delay));

        await limiter.InvokeAsync(request, async c =>
        {
            if (writeDelayMilliseconds is not null) await c.Response.Body.WriteAsync(new byte[16], c.RequestAborted);
            if (writeDelayMilliseconds is null or >= 0) await Task.Delay(Timeout.Infinite, c.RequestAborted);
        }).WaitAsync(Wait);

        bool reached = false;
        if (verifyRelease)
        {
            await limiter.InvokeAsync(StateRequest(Download, "192.0.2.7"), _ =>
            {
                reached = true;
                return Task.CompletedTask;
            });
        }
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(request.RequestAborted.IsCancellationRequested, Is.True, "the handler must see the configured deadline through RequestAborted");
        if (verifyRelease) Assert.That(reached, Is.True, "both the node-wide and the per-client permit must be free after the deadline");
    }

    [TestCase(16 * 1024, 100, 0, TestName = "A_slow_but_steady_download_completes_past_the_idle_bound_even_when_one_write_is_larger_than_it_can_send_in_that_time(16384)")]
    [TestCase(256 * 1024, 100, 0, TestName = "A_slow_but_steady_download_completes_past_the_idle_bound_even_when_one_write_is_larger_than_it_can_send_in_that_time(262144)")]
    [TestCase(16, 0, 1600, TestName = "A_state_that_takes_longer_than_the_idle_bound_to_load_is_not_cut_before_its_first_write")]
    public async Task A_download_with_steady_writes_or_a_slow_load_completes(int writeBytes, int chunkDelayMilliseconds, int loadDelayMilliseconds)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateDownloadsPerMinutePerClient = 0, StateResponseTimeoutSeconds = 40, StateResponseIdleTimeoutSeconds = 1 });
        using PacedStream reader = new(TimeSpan.FromMilliseconds(chunkDelayMilliseconds), 16 * 1024);
        DefaultHttpContext download = StateRequest(Download, "192.0.2.7");
        download.Response.Body = reader;
        byte[] state = new byte[writeBytes];

        await limiter.InvokeAsync(download, async c =>
        {
            if (loadDelayMilliseconds != 0) await Task.Delay(loadDelayMilliseconds, c.RequestAborted);
            await c.Response.Body.WriteAsync(state, c.RequestAborted);
        }).WaitAsync(Wait);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(reader.Written, Is.EqualTo(state.Length), "every byte must reach the reader");
        Assert.That(download.RequestAborted.IsCancellationRequested, Is.False,
            loadDelayMilliseconds == 0
                ? "steady writes must complete even when draining 256 KiB takes 1.6 s and the idle bound is 1 s"
                : "loading a state is the node's own time, not a stalled reader, so only the total cap bounds it");
    }

    [Test]
    public Task A_client_that_stops_reading_cannot_hold_its_permit_past_the_deadline(
        [Values(1, 40)] int totalSeconds,
        [Values(Download, "/eth/v2/beacon/blocks/head", "/eth/v1/beacon/execution_payload_envelopes/head", "/eth/v1/beacon/blobs/head", "/eth/v1/debug/fork_choice", "/eth/v1/debug/beacon/fork_choice", "/eth/v1/debug/beacon/fork_choice/")] string path) =>
        AssertStalledResponseReleasesItsPermitAsync(totalSeconds, path, async c =>
        {
            byte[] chunk = new byte[64 * 1024];
            while (true)
            {
                await c.Response.Body.WriteAsync(chunk, c.RequestAborted);
                await c.Response.Body.FlushAsync(c.RequestAborted);
            }
        });

    /// <summary>
    /// A write that ignores <see cref="HttpContext.RequestAborted"/> stays blocked on a client that stopped reading until the
    /// connection is aborted, so only the limiter's eager abort at the deadline lets the handler return and release its permits.
    /// </summary>
    [Test]
    public Task A_write_that_ignores_the_deadline_token_is_unblocked_by_the_abort_at_the_deadline([Values(1, 40)] int totalSeconds) =>
        AssertStalledResponseReleasesItsPermitAsync(totalSeconds, Download, async c =>
        {
            byte[] chunk = new byte[64 * 1024];
            for (int written = 0; written < 32 * 1024 * 1024; written += chunk.Length)
            {
                await c.Response.Body.WriteAsync(chunk, CancellationToken.None);
                await c.Response.Body.FlushAsync(CancellationToken.None);
            }
        });

    private static async Task AssertStalledResponseReleasesItsPermitAsync(int totalSeconds, string path, Func<HttpContext, Task> writeResponse)
    {
        int idleSeconds = totalSeconds == 1 ? 120 : 1;
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateDownloadsPerMinutePerClient = 0, StateResponseTimeoutSeconds = totalSeconds, StateResponseIdleTimeoutSeconds = idleSeconds });
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        app.Use(limiter.InvokeAsync);
        using SemaphoreSlim started = new(0);
        app.MapGet(path, c =>
        {
            started.Release();
            return writeResponse(c);
        });
        await app.StartAsync();
        int port = new Uri(app.Urls.First()).Port;

        using TcpClient slowReader = new() { ReceiveBufferSize = 1024 };
        await slowReader.ConnectAsync(IPAddress.Loopback, port);
        await slowReader.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: localhost\r\nAccept: {Octet}\r\n\r\n"));
        Assert.That(await started.WaitAsync(Wait), Is.True, "the slow reader's request must reach the endpoint");

        using HttpClient client = new() { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await Task.Delay(200);
        using (HttpResponseMessage held = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.That(held.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests), "the stalled response must hold the client's permit before the deadline");
        }

        // The server's own minimum response rate would end the stall after its 5 s grace period; the configured deadline must come first.
        DateTime giveUp = DateTime.UtcNow.AddSeconds(4);
        HttpStatusCode status;
        do
        {
            await Task.Delay(100);
            using HttpResponseMessage probe = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
            status = probe.StatusCode;
        }
        while (status == HttpStatusCode.TooManyRequests && DateTime.UtcNow < giveUp);

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), "the stalled response's permit must be released at the deadline");
    }

    [Test]
    public async Task A_state_cut_off_at_the_deadline_reaches_the_client_as_a_failed_read_not_a_complete_response()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateDownloadsPerMinutePerClient = 0, StateResponseTimeoutSeconds = 1 });
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using WebApplication app = builder.Build();
        app.Use(limiter.InvokeAsync);
        app.MapGet(Download, async c =>
        {
            await c.Response.Body.WriteAsync(new byte[64 * 1024], c.RequestAborted);
            await c.Response.Body.FlushAsync(c.RequestAborted);
            await Task.Delay(Timeout.Infinite, c.RequestAborted);
        });
        await app.StartAsync();

        using HttpClient client = new() { BaseAddress = new Uri(app.Urls.First()) };
        await Assert.ThrowsAsync<HttpRequestException>(async () => await client.GetByteArrayAsync(Download).WaitAsync(Wait),
            "a truncated state must not be served as a complete 200");
    }

    /// <summary>
    /// The deadline's callbacks run on the timer thread while the handler resumes on another, so a handler that ends at the
    /// deadline, by returning or by letting the cancellation unwind, can finish the request before the limiter's abort callback
    /// runs; the server would then end the cut-off response as a complete one. The test holds the callbacks until the request
    /// completes, so the handler always wins.
    /// </summary>
    [Test]
    public async Task A_handler_that_ends_at_the_deadline_still_has_its_response_aborted([Values] bool handlerCatches)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateDownloadsPerMinutePerClient = 0, StateResponseTimeoutSeconds = 1 });
        DefaultHttpContext request = StateRequest(Download, "192.0.2.7");
        AbortRecorder lifetime = new();
        request.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        TaskCompletionSource<bool> abortedWhenDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task invocation = limiter.InvokeAsync(request, async c =>
        {
            // Newer than the limiter's abort callback, so it runs before it; never disposed, as disposing would wait for it.
            _ = c.RequestAborted.Register(() => abortedWhenDone.Task.Wait(Wait));
            if (!handlerCatches)
            {
                await Task.Delay(Timeout.Infinite, c.RequestAborted);
                return;
            }

            try
            {
                await Task.Delay(Timeout.Infinite, c.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
        _ = invocation.ContinueWith(_ => abortedWhenDone.SetResult(lifetime.Aborted), TaskContinuationOptions.ExecuteSynchronously);

        Assert.That(await abortedWhenDone.Task.WaitAsync(Wait), Is.True, "the response must be aborted before the request completes");
    }

    [Test]
    public async Task A_client_abort_reaches_the_host_instead_of_being_taken_for_the_deadline()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateDownloadsPerMinutePerClient = 0, StateResponseTimeoutSeconds = 600 });
        using CancellationTokenSource clientGone = new();
        DefaultHttpContext request = StateRequest(Download, "192.0.2.7");
        request.RequestAborted = clientGone.Token;
        Task invocation = limiter.InvokeAsync(request, c => Task.Delay(Timeout.Infinite, c.RequestAborted));

        clientGone.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await invocation.WaitAsync(Wait));
    }

    [Test]
    public async Task An_idle_bound_out_of_range_fails_the_host_start([Values(0, StateRequestLimiter.MaxResponseTimeoutSeconds + 1)] int idleSeconds) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BeaconApiTestHost.StartAsync(BeaconChainSpec.Mainnet,
            apiConfig: new BeaconApiConfig { StateResponseIdleTimeoutSeconds = idleSeconds }));

    /// <summary>
    /// A reader just fast enough to download the smallest state within the total cap takes total / 40 s to accept one chunk, so a
    /// shorter idle bound would cut a steady download the total cap allows.
    /// </summary>
    [TestCase(3600, 89, false)]
    [TestCase(3600, 90, true)]
    [TestCase(41, 1, false)]
    [TestCase(40, 1, true)]
    public void An_idle_bound_shorter_than_one_chunk_at_the_slowest_finishing_rate_is_refused(int totalSeconds, int idleSeconds, bool accepted)
    {
        BeaconApiConfig config = new() { StateResponseTimeoutSeconds = totalSeconds, StateResponseIdleTimeoutSeconds = idleSeconds };

        Assert.That(() => new StateRequestLimiter(config).Dispose(), accepted
            ? Throws.Nothing
            : Throws.TypeOf<ArgumentOutOfRangeException>().With.Message.Contains($"{nameof(IBeaconApiConfig.StateResponseIdleTimeoutSeconds)} must be at least {(totalSeconds + 39) / 40}"));
    }

    [TestCase(0, 600, TestName = "No state request per client allowed")]
    [TestCase(1, 0, TestName = "No time to answer a state request")]
    [TestCase(1, StateRequestLimiter.MaxResponseTimeoutSeconds + 1, TestName = "A deadline CancelAfter cannot schedule")]
    public async Task A_per_client_limit_or_deadline_out_of_range_fails_the_host_start(int perClient, int timeoutSeconds) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => BeaconApiTestHost.StartAsync(BeaconChainSpec.Mainnet,
            apiConfig: new BeaconApiConfig { MaxConcurrentStateRequestsPerClient = perClient, StateResponseTimeoutSeconds = timeoutSeconds }));

    [TestCase("/eth/v1/beacon/states/head/root", true)]
    [TestCase("/eth/v1/beacon/states/0x01/ROOT/", true)]
    [TestCase("/eth/v1/beacon/states/head/fork", true)]
    [TestCase("/eth/v1/beacon/states/head/finality_checkpoints", false)]
    [TestCase("/eth/v1/beacon/states/0x01/finality_checkpoints", false)]
    [TestCase("/eth/v1/beacon/states/finalized/randao", false)]
    [TestCase("/eth/v1/beacon/states/head/randao", false)]
    [TestCase("/eth/v1/beacon/states/head/proposer_lookahead", false)]
    [TestCase("/eth/v1/beacon/states/head/pending_deposits", false)]
    [TestCase("/eth/v1/beacon/states/head/pending_partial_withdrawals", false)]
    [TestCase("/eth/v1/beacon/states/0x01/proposer_lookahead", false)]
    [TestCase("/eth/v1/beacon/states/head/committees", false)]
    [TestCase("/eth/v1/beacon/states/head/sync_committees", false)]
    [TestCase("/eth/v1/beacon/states/head/validator_identities", false)]
    [TestCase("/eth/v1/beacon/states/0x01/validators", false)]
    [TestCase("/eth/v1/beacon/states/head/pending_consolidations", false)]
    [TestCase("/eth/v1/beacon/states/0x01/pending_consolidations", false)]
    [TestCase("/eth/v1/beacon/states/head/validators", false)]
    [TestCase("/eth/v1/beacon/states/head/validator_balances", false)]
    [TestCase("/eth/v1/beacon/states/root/validators", false)]
    [TestCase("/eth/v1/beacon/states/head/validators/root", false)]
    [TestCase("/eth/v2/debug/beacon/states/root", false)]
    [TestCase("/eth/v1/beacon/headers", false)]
    [TestCase("/eth/v1/beacon/headers/head", false)]
    public async Task Only_exempt_routes_are_served_while_all_request_permits_are_held(string path, bool served)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { MaxConcurrentStateRequests = 1, StateDownloadsPerMinutePerClient = 0 });
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task held = limiter.InvokeAsync(StateRequest(Download, "192.0.2.7"), _ => release.Task);
        Task query = limiter.InvokeAsync(StateRequest("/eth/v1/beacon/states/head/pending_consolidations", "192.0.2.7"), _ => release.Task);

        Task large = limiter.InvokeAsync(StateRequest("/eth/v2/beacon/blocks/head", "192.0.2.7"), _ => release.Task);

        bool reached = false;
        DefaultHttpContext probe = StateRequest(path, "192.0.2.8");
        await limiter.InvokeAsync(probe, _ =>
        {
            reached = true;
            return Task.CompletedTask;
        });
        release.SetResult();
        await Task.WhenAll(held, query, large);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(reached, Is.EqualTo(served));
        Assert.That(probe.Response.StatusCode, Is.EqualTo(served ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable));
    }

    [TestCase("/eth/v2/beacon/blocks")]
    [TestCase("/eth/v1/beacon/execution_payload_envelopes")]
    public async Task A_proposal_publication_is_served_while_block_reads_of_its_client_hold_every_permit(string publicationPath)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { MaxConcurrentStateRequests = 1, StateDownloadsPerMinutePerClient = 0 });
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task held = limiter.InvokeAsync(StateRequest("/eth/v2/beacon/blocks/head", "192.0.2.7"), _ => release.Task);

        DefaultHttpContext read = StateRequest("/eth/v2/beacon/blocks/head", "192.0.2.7");
        await limiter.InvokeAsync(read, _ => Task.CompletedTask);
        DefaultHttpContext publication = StateRequest(publicationPath, "192.0.2.7");
        publication.Request.Method = HttpMethods.Post;
        await limiter.InvokeAsync(publication, _ => Task.CompletedTask);
        release.SetResult();
        await held;

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(read.Response.StatusCode, Is.Not.EqualTo(StatusCodes.Status200OK), "a second read waits for the first");
        Assert.That(publication.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
    }

    [Test]
    public async Task Two_clients_holding_the_validator_list_do_not_make_the_prefix_routes_busy()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateQueriesPerMinutePerClient = 0, StateDownloadsPerMinutePerClient = 0 });
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = limiter.InvokeAsync(StateRequest("/eth/v1/beacon/states/head/validators", "192.0.2.7"), _ => release.Task);
        Task second = limiter.InvokeAsync(StateRequest("/eth/v1/beacon/states/head/validators", "192.0.2.8"), _ => release.Task);

        DefaultHttpContext third = StateRequest("/eth/v1/beacon/states/head/validators", "192.0.2.9");
        await limiter.InvokeAsync(third, _ => Task.CompletedTask);
        DefaultHttpContext fork = StateRequest("/eth/v1/beacon/states/head/fork", "192.0.2.9");
        await limiter.InvokeAsync(fork, _ => Task.CompletedTask);
        DefaultHttpContext finality = StateRequest("/eth/v1/beacon/states/head/finality_checkpoints", "192.0.2.9");
        await limiter.InvokeAsync(finality, _ => Task.CompletedTask);
        DefaultHttpContext query = StateRequest("/eth/v1/beacon/states/head/pending_consolidations", "192.0.2.9");
        await limiter.InvokeAsync(query, _ => Task.CompletedTask);
        release.SetResult();
        await Task.WhenAll(first, second);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(third.Response.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable), "the registry-sized route still shares the bounded pool");
        Assert.That(query.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK), "readers of the registry hold download permits, never query permits");
        Assert.That(fork.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        Assert.That(finality.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
    }

    [Test]
    public async Task A_client_is_refused_state_queries_beyond_its_per_minute_budget_while_other_clients_are_served()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateQueriesPerMinutePerClient = 2 });
        const string Path = "/eth/v1/beacon/states/head/finality_checkpoints";
        int[] statuses = new int[3];
        for (int i = 0; i < statuses.Length; i++)
        {
            DefaultHttpContext request = StateRequest(Path, "192.0.2.7");
            await limiter.InvokeAsync(request, _ => Task.CompletedTask);
            statuses[i] = request.Response.StatusCode;
        }

        DefaultHttpContext other = StateRequest(Path, "192.0.2.8");
        await limiter.InvokeAsync(other, _ => Task.CompletedTask);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(statuses, Is.EqualTo(new[] { StatusCodes.Status200OK, StatusCodes.Status200OK, StatusCodes.Status429TooManyRequests }));
        Assert.That(other.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
    }

    [TestCase("/eth/v1/beacon/states/finalized/validator_balances", true)]
    [TestCase("/eth/v1/beacon/states/finalized/validators/0", true)]
    [TestCase("/eth/v1/beacon/states/justified/pending_deposits", true)]
    [TestCase("/eth/v1/beacon/states/0x01/pending_partial_withdrawals", true)]
    [TestCase("/eth/v1/beacon/states/finalized/pending_consolidations/", true)]
    [TestCase("/eth/v1/beacon/states/123/proposer_lookahead", true)]
    [TestCase("/eth/v1/beacon/states/head/validators/0", false)]
    [TestCase("/eth/v1/beacon/states/head/pending_deposits", false)]
    [TestCase("/eth/v1/beacon/states/head/proposer_lookahead", false)]
    [TestCase("/eth/v1/beacon/states/finalized/finality_checkpoints", false)]
    [TestCase("/eth/v1/beacon/states/finalized/randao", false)]
    public async Task Routes_that_decode_a_whole_state_spend_the_download_budget_not_the_query_budget(string path, bool download)
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig { StateDownloadsPerMinutePerClient = 1, StateQueriesPerMinutePerClient = 0 });
        DefaultHttpContext first = StateRequest("/eth/v1/beacon/states/head/validators", "192.0.2.7");
        await limiter.InvokeAsync(first, _ => Task.CompletedTask);
        DefaultHttpContext second = StateRequest(path, "192.0.2.7");
        await limiter.InvokeAsync(second, _ => Task.CompletedTask);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(first.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
        Assert.That(second.Response.StatusCode, Is.EqualTo(download ? StatusCodes.Status429TooManyRequests : StatusCodes.Status200OK),
            "a read that decodes a persisted state must not starve the prefix and head queries of their pool");
    }

    [Test]
    public async Task A_client_polling_a_few_validators_every_slot_is_not_rate_limited_within_an_epoch()
    {
        using StateRequestLimiter limiter = new(new BeaconApiConfig());
        int refused = 0;
        for (int i = 0; i < 5 * 32; i++)
        {
            DefaultHttpContext request = StateRequest("/eth/v1/beacon/states/head/validators/1", "192.0.2.7");
            await limiter.InvokeAsync(request, _ => Task.CompletedTask);
            if (request.Response.StatusCode == StatusCodes.Status429TooManyRequests) refused++;
        }

        Assert.That(refused, Is.Zero, "five queries per slot across an epoch must fit the default budget");
    }

    private sealed class PacedStream(TimeSpan perChunk, int bytesPerChunk = StateRequestLimiter.WriteChunkBytes) : Stream
    {
        public long Written { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            TimeSpan delay = perChunk == Timeout.InfiniteTimeSpan ? perChunk : perChunk * ((double)buffer.Length / bytesPerChunk);
            await Task.Delay(delay, cancellationToken);
            Written += buffer.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class AbortRecorder : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private static DefaultHttpContext StateRequest(string path, string client)
    {
        DefaultHttpContext context = new();
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse(client);
        return context;
    }

    private static async Task<BeaconApiTestHost> StartWithStateAsync(TestMemColumnsDb<BeaconChainDbColumns> db, BeaconApiConfig config)
    {
        BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(BeaconChainSpec.Mainnet, db: db, apiConfig: config);
        host.SetStatus(Root, Root, 0);
        host.Store.PutState(Root, StateBytes);
        return host;
    }

    private static byte[] CreateStateBytes()
    {
        byte[] bytes = new byte[48];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40), BeaconChainSpec.Mainnet.FuluForkEpoch * BeaconChainSpec.Mainnet.SlotsPerEpoch);
        return bytes;
    }
}
