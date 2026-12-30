// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using NUnit.Framework;
using NSubstitute;

namespace Nethermind.Blockchain.Test;

public class GethLikeBlockMuxTracerTests
{
    [Test]
    public void Accepts_as_many_JavaScript_children_as_workers() =>
        Assert.That(() => GethStyleTracer.ThrowIfJavaScriptChildrenExceed(MuxConfig(4), maxJavaScriptChildren: 4), Throws.Nothing);

    [Test]
    public void Rejects_more_JavaScript_children_than_workers() =>
        Assert.That(() => GethStyleTracer.ThrowIfJavaScriptChildrenExceed(MuxConfig(5), maxJavaScriptChildren: 4),
            Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("muxTracer supports at most 4 JavaScript tracers."));

    [Test]
    public void Counts_JavaScript_children_inside_a_nested_mux()
    {
        JsonElement config = JsonSerializer.Deserialize<JsonElement>(
            """{"bigramTracer":{},"unigramTracer":{},"trigramTracer":{},"opcountTracer":{},"muxTracer":{"evmdisTracer":{}}}""");

        Assert.That(() => GethStyleTracer.ThrowIfJavaScriptChildrenExceed(config, maxJavaScriptChildren: 4),
            Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("muxTracer supports at most 4 JavaScript tracers."));
    }

    private static JsonElement MuxConfig(int javaScriptChildren)
    {
        string[] names = ["bigramTracer", "unigramTracer", "trigramTracer", "opcountTracer", "evmdisTracer"];
        StringBuilder json = new("{\"callTracer\":{}");
        for (int i = 0; i < javaScriptChildren; i++) json.Append(",\"").Append(names[i]).Append("\":{}");
        return JsonSerializer.Deserialize<JsonElement>(json.Append('}').ToString());
    }

    [Test]
    public void Mux_counts_nested_nodes_toward_the_total_limit()
    {
        JsonElement config = JsonSerializer.Deserialize<JsonElement>("{}");
        for (int i = 0; i < 33; i++)
            config = JsonSerializer.SerializeToElement(new { muxTracer = config });

        GethTraceOptions options = GethTraceOptions.Default with { TracerConfig = config };
        InvalidDataException? error = Assert.Throws<InvalidDataException>(() =>
        {
            using GethLikeBlockMuxTracer mux = new(options, _ => throw new InvalidOperationException());
        });
        Assert.That(error!.Message, Does.Contain("32 children"));
    }

    [Test]
    public void Mux_reads_nested_configs_without_copying_them([Values(1, 31)] int nestedMuxes)
    {
        const int leafBytes = 1_000_000;
        StringBuilder json = new();
        for (int i = 0; i < nestedMuxes; i++) json.Append("{\"muxTracer\":");
        json.Append("{\"noopTracer\":\"").Append('x', leafBytes).Append("\"}").Append('}', nestedMuxes);
        GethTraceOptions options = GethTraceOptions.Default with { TracerConfig = JsonSerializer.Deserialize<JsonElement>(json.ToString()) };

        long before = GC.GetAllocatedBytesForCurrentThread();
        GethStyleTracer.ThrowIfJavaScriptChildrenExceed(options.TracerConfig, maxJavaScriptChildren: 4);
        using GethLikeBlockMuxTracer mux = CreateNested(options);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.LessThan(leafBytes));

        static GethLikeBlockMuxTracer CreateNested(GethTraceOptions muxOptions) => new(muxOptions, child =>
            child.Tracer == GethLikeBlockMuxTracer.TracerName ? CreateNested(child) : new Child(0, new CountingResource()));
    }

    [Test]
    public void Mux_uses_the_last_config_of_a_repeated_child()
    {
        GethTraceOptions options = GethTraceOptions.Default with
        {
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"a":{"v":1},"b":{"v":2},"a":{"v":3}}""")
        };
        List<string> children = [];
        using GethLikeBlockMuxTracer mux = new(options, child =>
        {
            children.Add($"{child.Tracer}:{child.TracerConfig}");
            return new Child(0, new CountingResource());
        });

        Assert.That(children, Is.EqualTo(new[] { """a:{"v":3}""", """b:{"v":2}""" }));
    }

    [Test]
    public void Mux_rejects_a_child_name_with_an_unpaired_surrogate()
    {
        JsonElement config = JsonSerializer.Deserialize<JsonElement>("""{"\ud800":{}}""");

        Assert.That(() => GethStyleTracer.ThrowIfJavaScriptChildrenExceed(config, maxJavaScriptChildren: 4), Throws.TypeOf<JsonException>());
    }

    [Test]
    public void Mux_counts_nested_scripts_before_creating_children()
    {
        GethTraceOptions options = GethTraceOptions.Default with
        {
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"a":{},"b":{},"muxTracer":{"c":{},"d":{},"e":{}}}""")
        };

        Assert.Throws<InvalidDataException>(() =>
        {
            using GethLikeBlockMuxTracer mux = new(options, _ => throw new InvalidOperationException());
        });
    }

    [Test]
    public void Mux_divides_the_heap_between_scripts_only()
    {
        GethTraceOptions options = GethTraceOptions.Default with
        {
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("""{"a":{},"callTracer":{},"muxTracer":{"b":{}}}""")
        };
        List<int> counts = [];
        using GethLikeBlockMuxTracer mux = new(options, child =>
        {
            counts.Add(child.JavaScriptRuntimeCount);
            return new Child(0, new CountingResource());
        });

        Assert.That(counts, Is.EqualTo(new[] { 2, 2, 2 }));
    }

    [Test]
    public void Mux_children_use_independent_JavaScript_runtimes_in_a_call_batch()
    {
        using TracerRuntime.Batch batch = new();
        List<GethTraceOptions> children = [];
        using GethLikeBlockMuxTracer mux = new(GethTraceOptions.Default with
        {
            JavaScriptBatch = batch,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("{\"first\":{},\"second\":{}}")
        }, options =>
        {
            children.Add(options);
            return new Child(0, new CountingResource());
        });

        Assert.That(children.ConvertAll(child => child.JavaScriptBatch), Is.EqualTo(new TracerRuntime.Batch?[] { null, null }));
    }

    [Test]
    public void Rejects_child_trace_count_mismatch([Values(0, 2)] int count)
    {
        CountingResource resource = new();
        Child child = new(count, resource);
        using GethLikeBlockMuxTracer mux = Create(child);
        mux.StartNewTxTrace(Build.A.Transaction.TestObject);
        InvalidOperationException? exception = Assert.Throws<InvalidOperationException>(() => mux.BuildResult());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Is.EqualTo("Mux child returned a different number of transaction traces."));
            Assert.That(resource.Disposals, Is.EqualTo(count));
        }
    }

    [Test]
    public void Releases_traces_before_child_disposal_without_disposing_borrowed_collection([Values] bool buildResult)
    {
        CountingResource resource = new();
        Child child = new(1, resource);
        GethLikeBlockMuxTracer mux = Create(child);
        mux.StartNewTxTrace(Build.A.Transaction.TestObject);
        if (buildResult) mux.BuildResult();
        mux.Dispose();
        mux.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Disposals, Is.EqualTo(1));
            Assert.That(child.Disposals, Is.EqualTo(1));
            Assert.That(child.Results.Disposals, Is.Zero);
        }
    }

    [Test]
    public void Result_failure_still_releases_other_children_and_disposes_once()
    {
        CountingResource resource = new();
        Child failing = new(0, resource) { FailResult = true };
        Child other = new(1, resource);
        GethLikeBlockMuxTracer mux = new(GethTraceOptions.Default with
        {
            TracerConfig = JsonSerializer.Deserialize<JsonElement>("{\"first\":{},\"second\":{}}")
        }, options => options.Tracer == "first" ? failing : other);
        Assert.Throws<InvalidOperationException>(() => mux.Dispose());
        mux.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failing.Disposals, Is.EqualTo(1));
            Assert.That(other.Disposals, Is.EqualTo(1));
            Assert.That(resource.Disposals, Is.EqualTo(1));
            Assert.That(other.Results.Disposals, Is.Zero);
        }
    }

    [Test]
    public void Initialization_failure_survives_result_cleanup_failure([Values] bool constructorFailure, [Values] bool argumentFailure, [Values] bool existingDiagnostic)
    {
        Exception original = argumentFailure ? new ArgumentException("original failure") : new InvalidDataException("original failure");
        object diagnostic = new();
        if (existingDiagnostic) original.Data["MuxCleanupException"] = diagnostic;
        CountingResource resource = new();
        ITxTracer started = Substitute.For<ITxTracer>();
        Child failingResult = new(0, resource) { FailResult = true, StartResult = started };
        Child other = new(1, resource);
        Child failingStart = new(0, resource) { StartFailure = original };
        GethLikeBlockMuxTracer? mux = null;
        Exception? actual = Assert.Catch(() =>
        {
            mux = new GethLikeBlockMuxTracer(GethTraceOptions.Default with
            {
                TracerConfig = JsonSerializer.Deserialize<JsonElement>("{\"first\":{},\"second\":{},\"last\":{}}")
            }, options => options.Tracer switch
            {
                "first" => failingResult,
                "second" => other,
                _ => constructorFailure ? throw original : failingStart
            });
            mux.StartNewTxTrace(Build.A.Transaction.TestObject);
        });
        mux?.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, !constructorFailure && argumentFailure ? Is.TypeOf<InvalidDataException>() : Is.SameAs(original));
            if (!constructorFailure && argumentFailure) Assert.That(actual!.InnerException, Is.SameAs(original));
            Assert.That(actual!.Message, Is.EqualTo(original.Message));
            Assert.That(original.Data["MuxCleanupException"], existingDiagnostic ? Is.SameAs(diagnostic) : Is.TypeOf<InvalidOperationException>());
            Assert.That(resource.Disposals, Is.EqualTo(1));
            Assert.That(failingResult.Disposals, Is.EqualTo(1));
            Assert.That(other.Disposals, Is.EqualTo(1));
            Assert.That(failingStart.Disposals, Is.EqualTo(constructorFailure ? 0 : 1));
            Assert.That(other.Results.Disposals, Is.Zero);
        }
        started.Received(constructorFailure ? 0 : 1).Dispose();
    }

    private static GethLikeBlockMuxTracer Create(Child child) => new(GethTraceOptions.Default with
    {
        TracerConfig = JsonSerializer.Deserialize<JsonElement>("{\"child\":{}}")
    }, _ => child);

    private sealed class CountingResource : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private sealed class BorrowedResults(GethLikeTxTrace[] traces) : IReadOnlyCollection<GethLikeTxTrace>, IDisposable
    {
        public int Count => traces.Length;
        public int Disposals { get; private set; }
        public IEnumerator<GethLikeTxTrace> GetEnumerator() => ((IEnumerable<GethLikeTxTrace>)traces).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Dispose() => Disposals++;
    }

    private sealed class Child : IBlockTracer<GethLikeTxTrace>, IDisposable
    {
        public Child(int count, CountingResource resource)
        {
            GethLikeTxTrace[] traces = new GethLikeTxTrace[count];
            for (int i = 0; i < count; i++) traces[i] = new GethLikeTxTrace(resource);
            Results = new BorrowedResults(traces);
        }

        public BorrowedResults Results { get; }
        public bool FailResult { get; init; }
        public Exception? StartFailure { get; init; }
        public ITxTracer StartResult { get; init; } = NullTxTracer.Instance;
        public int Disposals { get; private set; }
        public bool IsTracingRewards => false;
        public void StartNewBlockTrace(Block block) { }
        public ITxTracer StartNewTxTrace(Transaction? tx) => StartFailure is null ? StartResult : throw StartFailure;
        public void EndTxTrace() { }
        public void EndBlockTrace() { }
        public void ReportReward(Address author, string rewardType, UInt256 rewardValue) { }
        public IReadOnlyCollection<GethLikeTxTrace> BuildResult()
        {
            ObjectDisposedException.ThrowIf(Disposals != 0, this);
            if (FailResult) throw new InvalidOperationException("result unavailable");
            return Results;
        }
        public void Dispose() => Disposals++;
    }
}
