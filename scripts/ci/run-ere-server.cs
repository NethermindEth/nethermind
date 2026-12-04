#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include script-process.helpers.cs
#:include ere-server.helpers.cs

// Usage: run-ere-server.cs <image> <elf> <input> <digest>
//
// Runs an OpenVM guest on ere-server-openvm <image> and checks its public values. <input>, a pinned block framed as
// the tests take it, must give <digest>. Its first half fails to decode and must give the zero sentinel's: the guest
// throws and catches on it, which takes the unwinding path that valid blocks do not. The first execution compiles the
// guest with rvr, which takes most of an hour.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http.Headers;

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: run-ere-server.cs <image> <elf> <input> <digest>");
    return 2;
}

// keccak256 of the 43 zero bytes the guest outputs for an input that fails to decode
const string ZeroSentinelDigest = "dafb08ad2e8051263f565108f38cabb76abdca652cbe1b7f859cc22e76f2f85c";
const string Server = "http://localhost:3000";

var (image, elf) = (args[0], Path.GetFullPath(args[1]));
var framed = File.ReadAllBytes(args[2]);
var input = framed.AsSpan(8, (int)BinaryPrimitives.ReadUInt64LittleEndian(framed)).ToArray();
var status = 1;
string? container = null;
try
{
    for (var attempt = 1; (await ScriptProcess.Run("docker", ["pull", image], CancellationToken.None, echo: true, capture: false)).Code != 0; attempt++)
    {
        if (attempt == 3)
            return Fail($"could not pull {image}");
        await Task.Delay(TimeSpan.FromSeconds(10));
    }

    var run = await ScriptProcess.Run("docker", ["run", "-d", "-p", "3000:3000",
        "-v", $"{elf}:/input/guest.elf:ro", image, "--elf-path", "/input/guest.elf", "cpu"], CancellationToken.None);
    if (run.Code != 0)
        return Fail($"could not start ere-server: {run.Error}");
    container = run.Output.Trim();

    using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
    using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(15));
    try
    {
        while (!await Healthy(http, startup.Token))
        {
            var inspect = await ScriptProcess.Run("docker", ["inspect", "-f", "{{.State.Running}}", container], startup.Token);
            if (inspect.Output.Trim() != "true")
                return Fail("ere-server stopped before it was healthy");
            await Task.Delay(TimeSpan.FromSeconds(5), startup.Token);
        }
    }
    catch (OperationCanceledException) when (startup.IsCancellationRequested)
    {
        return Fail("ere-server was not healthy after 15 minutes");
    }

    var failures = 0;
    foreach (var (name, data, digest) in new[] { ("block", input, args[3]), ("first half", input[..(input.Length / 2)], ZeroSentinelDigest) })
    {
        var watch = Stopwatch.StartNew();
        using var content = new ByteArrayContent(EreServer.ExecuteRequest(data));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/protobuf");
        using var response = await http.PostAsync($"{Server}/twirp/api.ZkvmService/Execute", content);
        var body = await response.Content.ReadAsByteArrayAsync();
        var values = response.IsSuccessStatusCode ? EreServer.PublicValues(body) : null;
        if (values is null)
        {
            failures += Fail($"{name}: Execute failed with HTTP {(int)response.StatusCode}: {System.Text.Encoding.UTF8.GetString(body.AsSpan(0, Math.Min(body.Length, 2000)))}");
        }
        else if (!values.AsSpan().SequenceEqual(EreServer.OpenVMPublicValues(Convert.FromHexString(digest))))
        {
            failures += Fail($"{name}: public values {Convert.ToHexStringLower(values)}, expected {digest} and zeros");
        }
        else
        {
            Console.WriteLine($"{name}: OK after {watch.Elapsed.TotalSeconds:F0} s");
        }
    }

    return status = failures > 0 ? 1 : 0;
}
catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
{
    return status = Fail(exception.Message);
}
finally
{
    if (container is not null)
    {
        if (status != 0)
            await ScriptProcess.Run("docker", ["logs", "--tail", "200", container], CancellationToken.None, echo: true, capture: false);
        await ScriptProcess.Run("docker", ["rm", "-f", container], CancellationToken.None);
    }
}

static async Task<bool> Healthy(HttpClient http, CancellationToken cancellationToken)
{
    try
    {
        using var response = await http.GetAsync($"{Server}/health", cancellationToken);
        return response.IsSuccessStatusCode;
    }
    catch (HttpRequestException)
    {
        return false;
    }
}

static int Fail(string message)
{
    Console.Error.WriteLine($"::error::{message}");
    return 1;
}
