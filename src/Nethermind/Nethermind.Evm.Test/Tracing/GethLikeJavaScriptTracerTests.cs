// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Blockchain.Tracing.GethStyle;
using NUnit.Framework;
using Nethermind.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using NSubstitute;

namespace Nethermind.Evm.Test.Tracing;

using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

public class GethLikeJavaScriptTracerTests : VirtualMachineTestsBase
{
    /// <summary>Mainnet with EIP-8565 on at Bogota, so the draft VOUCH opcode can be traced.</summary>
    private static readonly OverridableReleaseSpec BogotaWithVouch = new(Bogota.Instance) { IsEip8565Enabled = true };

    protected override ISpecProvider SpecProvider { get; } = new OverridableSpecProvider(MainnetSpecProvider.Instance,
        static spec => spec == Bogota.Instance ? BogotaWithVouch : spec);

    [Test]
    public void Tracer_engine_has_no_script_visible_lifecycle_methods()
    {
        using Engine tracerEngine = new(Shanghai.Instance);
        using V8ScriptEngine scriptEngine = new();
        scriptEngine.AddHostObject("host", tracerEngine);

        Assert.That(scriptEngine.Evaluate("typeof host.Dispose"), Is.EqualTo("undefined"));
    }

    private static IEnumerable<TestCaseData> JavaScriptResultCases()
    {
        yield return new TestCaseData("new Uint8Array([])", "{}");
        yield return new TestCaseData("new Uint8Array(12)", "{\"0\":0,\"1\":0,\"2\":0,\"3\":0,\"4\":0,\"5\":0,\"6\":0,\"7\":0,\"8\":0,\"9\":0,\"10\":0,\"11\":0}");
        yield return new TestCaseData("new Uint8Array([0, 1, 255])", "{\"0\":0,\"1\":1,\"2\":255}");
        yield return new TestCaseData("new Uint8Array([7, 1, 255, 8]).subarray(1, 3)", "{\"0\":1,\"1\":255}");
        yield return new TestCaseData("[]", "[]");
        yield return new TestCaseData("[0, 1, 255]", "[0,1,255]");
        yield return new TestCaseData("toHex(new Uint8Array([]))", "\"0x\"");
        yield return new TestCaseData("toHex(new Uint8Array([0, 1, 255]))", "\"0x0001ff\"");
        yield return new TestCaseData("toHex([256, 511, -1, 1.9, Infinity, -Infinity, NaN])", "\"0x00ffff01000000\"");
        yield return new TestCaseData("toHex([undefined, null, 'x', '2', true, , 3])", "\"0x00000002010003\"");
        yield return new TestCaseData("toHex(['0x10', '0b11', '0o77', ' 7 ', { valueOf: function() { return 37; } }])", "\"0x10033f0725\"");
        yield return new TestCaseData("(Uint8Array.from = function() { return new Uint8Array([9]); }, Array.prototype[Symbol.iterator] = function* () { yield 9; }, toHex([1, 2]))", "\"0x0102\"");
        yield return new TestCaseData("({ DUP1: 'a', PUSH1: 'b', LOG2: 'c', Foo: 'd', add: 'e' })", "{\"DUP1\":\"a\",\"PUSH1\":\"b\",\"LOG2\":\"c\",\"Foo\":\"d\",\"add\":\"e\"}");
        yield return new TestCaseData("({ counts: { SSTORE: 'x' } })", "{\"counts\":{\"SSTORE\":\"x\"}}");
        yield return new TestCaseData("[{ DUP1: 1 }]", "[{\"DUP1\":1}]");
        yield return new TestCaseData("({ Foo: [{ BarBaz: 1 }] })", "{\"Foo\":[{\"BarBaz\":1}]}");
        yield return new TestCaseData("({ a: undefined, b: 1, value: undefined, error: undefined })", "{\"b\":1}");
        yield return new TestCaseData("[3, 1, 2].sort()", "[1,2,3]");
        yield return new TestCaseData("[1, [2, [3]]].flat(2)", "[1,2,3]");
        yield return new TestCaseData("[1, 2].flatMap(function (x) { return [x, x]; })", "[1,1,2,2]");
        yield return new TestCaseData("[1].concat([2], 3)", "[1,2,3]");
        yield return new TestCaseData("(() => { const a = [, 2].concat([, 4, ,]); return [a.length, Object.keys(a)]; })()", """[5,["1","3"]]""");
        foreach (string expression in new[] { "[, 2].concat()", "[, 2].flat()", "[, 2].flatMap(x => [x])", "[, 2].values().toArray()" })
        {
            yield return new TestCaseData($$"""
                (() => {
                    Object.defineProperty(Array.prototype, 0, {
                        configurable: true,
                        get() { return 7; },
                        set() { throw Error('unexpected inherited setter'); }
                    });
                    let result;
                    try { result = {{expression}}; }
                    finally { delete Array.prototype[0]; }
                    return [Array.isArray(result), Object.getPrototypeOf(result) === Array.prototype, result];
                })()
                """, "[true,true,[7,2]]");
        }
        yield return new TestCaseData("Array.from('ab')", "[\"a\",\"b\"]");
        yield return new TestCaseData("Object.keys('ab')", "[\"0\",\"1\"]");
        yield return new TestCaseData("'a,b'.split(',')", "[\"a\",\"b\"]");
        yield return new TestCaseData("'aXbX'.match(/X/g)", "[\"X\",\"X\"]");
        yield return new TestCaseData("'ab'.replace(/a/, 'c')", "\"cb\"");
        yield return new TestCaseData("[1, 2].values().toArray()", "[1,2]");
        yield return new TestCaseData("new Array(1 << 20).fill(0).length", "1048576");
        yield return new TestCaseData("Array.prototype.slice.call({ length: 2, 0: 'a', 1: 'b' })", "[\"a\",\"b\"]");
        yield return new TestCaseData("(function () { return Array.prototype.slice.call(arguments); })(1, 2)", "[1,2]");
        yield return new TestCaseData("Array.from({ length: 2 }, function (x, i) { return i; })", "[0,1]");
        yield return new TestCaseData("Array.prototype.fill.call({ length: 2 }, 1)", "{\"0\":1,\"1\":1,\"length\":2}");
        yield return new TestCaseData("(function (o) { Array.prototype.splice.call(o, 0, 1); return o; })({ length: 2, 0: 'a', 1: 'b' })", "{\"0\":\"b\",\"length\":1}");
        yield return new TestCaseData("(function () { var c = 0, o = { get length() { return c++ ? 1 << 30 : 1; } }; Array.prototype.fill.call(o, 7); return o[0]; })()", "7");
        yield return new TestCaseData("[1, [2, , 3]].flat()", "[1,2,3]");
        yield return new TestCaseData("[1].concat({ length: 1, 0: 2, [Symbol.isConcatSpreadable]: true })", "[1,2]");
        yield return new TestCaseData("(function () { var f = function (a, b) { }; f[Symbol.isConcatSpreadable] = true; f[0] = 1; f[1] = 2; return [].concat(f); })()", "[1,2]");
        yield return new TestCaseData("[[1]].flat(0.5)", "[[1]]");
        yield return new TestCaseData("[[[1]]].flat(1.5)", "[[1]]");
        yield return new TestCaseData("[1].flatMap(function () { return [, 2]; })", "[2]");
        yield return new TestCaseData("(function () { var a = [1, 2]; return Array.from(a, function (v, i) { if (!i) a[1] = 3; return v; }); })()", "[1,3]");
        yield return new TestCaseData("Reflect.ownKeys([1])", "[\"0\",\"length\"]");
        yield return new TestCaseData("JSON.parse('[1,{\"a\":2}]')", "[1,{\"a\":2}]");
        yield return new TestCaseData("Array.prototype.join.call(new Uint8Array([1, 2]))", "\"1,2\"");
        yield return new TestCaseData("new Uint8Array([3, 1, 2]).sort().join()", "\"1,2,3\"");
        yield return new TestCaseData("Object.keys({ length: 1 << 21 })", "[\"length\"]");
        yield return new TestCaseData("(function () { var c = 0, p = new Proxy([], { get: function (t, k) { return k === 'length' ? (c++ ? 1 << 30 : 1) : t[k]; } }); Array.prototype.fill.call(p, 7); return p[0]; })()", "7");
        yield return new TestCaseData("(function () { var o = { length: 1, 0: 'a' }; return Array.prototype.map.call(o, function (v, i, s) { return s === o; }); })()", "[true]");
        yield return new TestCaseData("(function () { var closed = false; function* g() { try { yield 1; } finally { closed = true; } } try { Array.from(g(), function () { throw 0; }); } catch (e) { } return closed; })()", "true");
        yield return new TestCaseData("(function () { class A extends Array { } return Array.from.call(A, [1, 2]) instanceof A; })()", "true");
        yield return new TestCaseData("(function () { function C(n) { this.n = n; } return Array.from.call(C, { length: 2 }).n; })()", "2");
        yield return new TestCaseData("(function () { var i = 0; try { Iterator.prototype.toArray.call({ next: function () { return i++ ? { done: true } : 1; } }); } catch (e) { return e instanceof TypeError; } })()", "true");
        yield return new TestCaseData("new Uint8Array({ length: 2, 0: 1, 1: 2 })", "{\"0\":1,\"1\":2}");
        yield return new TestCaseData("Uint8Array.from(new Set([1, 2]), function (x) { return x * 2; })", "{\"0\":2,\"1\":4}");
        yield return new TestCaseData("(function () { var t = new Uint8Array(3); t.set({ length: 2, 0: 5, 1: 6 }, 1); return t; })()", "{\"0\":0,\"1\":5,\"2\":6}");
        yield return new TestCaseData("(function () { class B extends Uint8Array { } var b = new B([1]); return [b instanceof B, b instanceof Uint8Array, new Uint8Array(1).constructor === Uint8Array, Uint8Array.BYTES_PER_ELEMENT, Uint8Array.name, Uint8Array.length]; })()", "[true,true,true,1,\"Uint8Array\",3]");
        yield return new TestCaseData("Math.max.apply(null, { length: 2, 0: 1, 1: 3 })", "3");
        yield return new TestCaseData("(() => { const a = [1, 2]; const p = new Proxy(a, {}); return [p.shift(), a]; })()", "[1,[2]]");
        yield return new TestCaseData("(() => { const a = [1]; const t = new Uint8Array(2); t.set(a, { valueOf() { a.push(2); return 0; } }); return [...t]; })()", "[1,2]");
        yield return new TestCaseData("(() => { const a = { get length() { return 2; }, 0: 1, 1: 2 }; return Array.prototype.reduce.call(a, (sum, v, i, s) => sum + (s === a ? v : 0), 0); })()", "3");
        yield return new TestCaseData("(() => { const a = { length: 2, 0: { valueOf() { a[1] = 7; return 3; } }, 1: 2 }; return [...new Uint8Array(a)]; })()", "[3,7]");
        yield return new TestCaseData("(() => { const a = [1, 2]; class C extends Array { constructor() { super(); a[1] = 7; } } return Array.from.call(C, a); })()", "[1,7]");
        yield return new TestCaseData("(() => { const a = { length: 1, 0: 1 }; function C(n) { a[0] = 7; this.n = n; } const c = Array.from.call(C, a); return [c.n, c[0]]; })()", "[1,7]");
        yield return new TestCaseData("(() => { const a = { get length() { return 1; }, join() { return this === a; } }; return Array.prototype.toString.call(a); })()", "true");
        yield return new TestCaseData("(() => { const a = [[1]]; return a.flat({ valueOf() { a.push([2]); return 1; } }); })()", "[1]");
        yield return new TestCaseData("(() => { const a = { toString() { throw Error('unread'); } }; return String.prototype.match.call(a, { [Symbol.match](s) { return s === a; } }); })()", "true");
        yield return new TestCaseData("(() => { const a = new String('abc'); return a.split({ [Symbol.split](s, n) { return s === a && n === 2; } }, 2); })()", "true");
        yield return new TestCaseData("(() => { const a = new String('abc'); return a.matchAll({ [Symbol.matchAll](s) { return s === a; } }); })()", "true");
        yield return new TestCaseData("(() => { const a = new String('abc'); const p = { [Symbol.replace](s, v) { return this === p && s === a && v === 'x'; } }; return [a.replace(p, 'x'), a.replaceAll(p, 'x')]; })()", "[true,true]");
        yield return new TestCaseData("(() => { const a = new String('abc'); let reads = 0; const p = { get [Symbol.split]() { reads++; }, toString() { return 'b'; } }; return [a.split(p), reads]; })()", "[[\"a\",\"c\"],1]");
        yield return new TestCaseData("(() => { try { new String('abc').replaceAll(/a/, 'x'); } catch (e) { return e instanceof TypeError; } })()", "true");
        yield return new TestCaseData("Array.prototype.some.call({ get length() { return 2; }, 0: 1, get 1() { throw Error('unread'); } }, x => x === 1)", "true");
        yield return new TestCaseData("(() => { const a = new Uint8Array([1, 2]); return Array.prototype.map.call(a, (v, i, s) => { if (!i) a[1] = 9; return s === a ? v : 0; }); })()", "[1,9]");
        yield return new TestCaseData("(() => { const a = [1, 2]; return [...Uint8Array.from(a, (v, i) => { if (!i) a[1] = 9; return v; })]; })()", "[1,2]");
        yield return new TestCaseData("(() => { const a = { length: 2, 0: 1, 1: 2 }; return [...Uint8Array.from(a, (v, i) => { if (!i) a[1] = 9; return v; })]; })()", "[1,9]");
        yield return new TestCaseData("(() => { const t = new Uint8Array(2); t.set({ length: 2, 0: 7, get 1() { return t[0]; } }); return [...t]; })()", "[7,7]");
        yield return new TestCaseData("(() => { const a = { length: 1, 0: 1 }; const first = new Uint8Array(a); a[0] = 2; return [first[0], new Uint8Array(a)[0]]; })()", "[1,2]");
        yield return new TestCaseData("(() => { const bytes = new Uint8Array([1, 2]); const view = new Uint8Array(bytes.buffer, 1); view[0] = 7; return bytes[1]; })()", "7");
        yield return new TestCaseData("(() => { const p = new Proxy([], {}); p.push(1, p, 3); return p.join(':'); })()", "\"1::3\"");
        yield return new TestCaseData("(() => { const a = { get length() { return 1; }, toString() { return Array.prototype.join.call(this); } }; a[0] = a; return a.toString(); })()", "\"\"");
        yield return new TestCaseData("(() => { class A extends Array {} const p = new Proxy(new A(1, 2), {}); return [p.slice() instanceof A, p.map(x => x) instanceof A, p.splice(0, 1) instanceof A]; })()", "[true,true,true]");
        yield return new TestCaseData("(() => { const r = /b/; Object.defineProperty(r, Symbol.match, { value: undefined }); try { new String('abc').replaceAll(r, 'x'); } catch (e) { return e instanceof TypeError; } })()", "true");
        yield return new TestCaseData("(() => { const r = /b/; r[Symbol.match] = undefined; try { new String('abc').matchAll(r); } catch (e) { return e instanceof TypeError; } })()", "true");
        yield return new TestCaseData("(() => { const r = /b/; r[Symbol.match] = false; return new String('abc').replaceAll(r, 'x'); })()", "\"axc\"");
        yield return new TestCaseData("(() => { const log = []; const a = { get [Symbol.iterator]() { log.push('iter'); }, length: 1 }; const C = new Proxy(Uint8Array, { get(t, k) { if (k === 'prototype') log.push('proto'); return t[k]; } }); Reflect.construct(Uint8Array, [a], C); return log; })()", "[\"iter\",\"proto\"]");
        yield return new TestCaseData("(() => { const o = { length: 2, 0: 1, 1: 2 }; const t = new Uint8Array(2); t.set(o); return [...t]; })()", "[1,2]");
        foreach (string method in new[] { "match", "matchAll", "replace", "split" })
        {
            yield return new TestCaseData($"(() => {{ try {{ /x/g[Symbol.{method}](Symbol('x')); }} catch (e) {{ return e instanceof TypeError; }} }})()", "true");
        }
        foreach (string receiver in new[] { "{}", "() => 0" })
        {
            yield return new TestCaseData($"(() => {{ const a = {{ get [Symbol.iterator]() {{ throw Error('unread'); }} }}; try {{ Uint8Array.from.call({receiver}, a); }} catch (e) {{ return e instanceof TypeError; }} }})()", "true");
        }
        yield return new TestCaseData("Object.keys({ get length() { throw Error('unread'); } })", "[\"length\"]");
    }

    [TestCaseSource(nameof(JavaScriptResultCases))]
    public void Javascript_results_match_json_stringify(string expression, string expected)
    {
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result:function(){return " + expression + ";}}");
        object result = tracer.result();
        Assert.That(JsonSerializer.Serialize(result, EthereumJsonSerializer.JsonOptions), Is.EqualTo(expected));
    }

    [Test]
    public void Javascript_revocation_releases_target_and_proxy()
    {
        using TracerRuntime runtime = new();
        using V8ScriptEngine engine = runtime.CreateScriptEngine(V8ScriptEngineFlags.None);
        using ScriptObject install = (ScriptObject)engine.Evaluate(runtime.CollectionLimits);
        install.Invoke(false, Engine.DefaultMaxCollectionLength, Engine.DefaultMaxJsonParseLength);
        engine.Execute("""
            const retained = (() => {
                const target = {};
                const { proxy, revoke } = Proxy.revocable(target, {});
                const weak = new WeakRef(target);
                revoke();
                revoke();
                return { proxy, revoke, weak, weakProxy: new WeakRef(proxy) };
            })();
            """);

        engine.CollectGarbage(true);

        Assert.That(engine.Evaluate("retained.weak.deref() === undefined"), Is.True);

        engine.Execute("delete retained.proxy");
        engine.CollectGarbage(true);

        Assert.That(engine.Evaluate("retained.weakProxy.deref() === undefined"), Is.True);
    }

    [Test]
    public void Disposing_engine_releases_its_context_in_shared_runtime()
    {
        using TracerRuntime runtime = new();
        using V8ScriptEngine observer = runtime.CreateScriptEngine(V8ScriptEngineFlags.None);
        using ScriptObject watch = (ScriptObject)observer.Evaluate("item => { globalThis.weak = new WeakRef(item); }");
        using (Engine engine = new(Shanghai.Instance, runtime))
        {
            using ScriptObject marker = (ScriptObject)engine.CreateTracer("globalThis.marker = {}");
            watch.Invoke(false, marker);
        }

        observer.CollectGarbage(true);

        Assert.That(observer.Evaluate("weak.deref() === undefined"), Is.True);
    }

    private static readonly string[] OverLimitExpressions =
    [
        "new Array(n).fill(0)",
        "Array.from({ length: n })",
        "var a = []; a.length = n; a.copyWithin(1, 0)",
        "var a = []; a.length = n; a.splice(0, 0, 1)",
        "var a = []; a.length = n; a.indexOf(1)",
        "[new Array(n)].flat()",
        "[0].flatMap(function () { return new Array(n); })",
        "[].concat(new Array(n))",
        "new Array((1 << 16) + 1).sort()",
        "'x'.repeat(n).split('')",
        "'x'.repeat(n).match(/x/g)",
        "/x/g[Symbol.match]('x'.repeat(n))",
        "Object.keys('x'.repeat(n))",
        "Object.keys(new Uint8Array(n))",
        "Reflect.ownKeys(new Uint8Array(n))",
        "JSON.parse(' '.repeat(1 << 25) + '0')",
        "new Array(n).values().toArray()",
        "Array.prototype.fill.call({ length: n }, 1)",
        "var t = new Uint8Array(1); Object.defineProperty(t, 'length', { value: n }); Array.prototype.indexOf.call(t, 7)",
        "var b = [1], a = []; Object.defineProperty(a, 0, { get: function () { b.length = n; return 1; } }); [].concat(a, b)",
        "var b = [1], a = []; Object.defineProperty(a, 0, { get: function () { b.length = n; return 1; } }); [a, b].flat()",
        "var a = [1, 2]; Object.defineProperty(a, 0, { get: function () { a.length = n; return 1; } }); Array.from(a)",
        "Array.prototype.fill.call(new Proxy([], { get: function (t, k) { return k === 'length' ? n : t[k]; } }), 1)",
        "new Uint8Array(n).sort()",
        "new Uint8Array(n).join()",
        "var a = { length: 1 }; new Uint8Array(a); a.length = n; new Uint8Array(a)",
        "new Uint8Array({ length: n })",
        "Uint8Array.from({ length: n })",
        "new Uint8Array(n).set({ length: n })",
        "Math.max.apply(null, new Array(n))",
        "Reflect.apply(Math.max, null, { length: n })",
        "Reflect.construct(Array, new Array(n))",
        "Object.keys(new Proxy(new Uint8Array(n), {}))",
        "Array.from.call(class extends Array {}, { length: n })",
        "Array.from.call(class extends Array {}, new Array(n))",
        "new Uint8Array(1).set(new Array(n))",
        "new String('x'.repeat(n)).split('')",
        "new String('x'.repeat(n)).match(/x/g)",
        "new Array(n).toString()",
        "Object.keys(new String('x'.repeat(n)))",
        "Array.prototype.some.call({ get length() { return n; } }, () => true)",
        "new Uint8Array(1).set({ get length() { return n; } })"
    ];

    [Test]
    public void Javascript_collection_builtins_refuse_lengths_over_the_limit([ValueSource(nameof(OverLimitExpressions))] string expression)
    {
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result:function(){var n = " + (Engine.DefaultMaxCollectionLength + 1) + "; " + expression + ";}}");
        Assert.That(() => tracer.result(), Throws.InstanceOf<ScriptEngineException>().With.Message.Contains("exceeds the tracer limit"));
    }

    [Test]
    public void Javascript_builtins_enforce_configured_limits([Values] bool jsonParse, [Values] bool overLimit)
    {
        const int limit = 1;
        using TracerRuntime runtime = new();
        using Engine engine = new(Shanghai.Instance, runtime,
            jsonParse ? Engine.DefaultMaxCollectionLength : limit,
            jsonParse ? limit : Engine.DefaultMaxJsonParseLength);
        string expression = jsonParse ? "JSON.parse(' '.repeat(n - 1) + '0')" : "new Array(n).fill(0).length";
        dynamic tracer = engine.CreateTracer("{result:function(){var n = " + (overLimit ? limit + 1 : limit) + "; return " + expression + ";}}");

        if (overLimit)
        {
            Assert.That(() => tracer.result(), Throws.InstanceOf<ScriptEngineException>().With.Message.Contains("exceeds the tracer limit of " + limit));
        }
        else
        {
            Assert.That(() => tracer.result(), Throws.Nothing);
        }
    }

    [Test]
    public void Javascript_result_stringifier_enforces_the_collection_limit()
    {
        const int limit = 1000;
        using TracerRuntime runtime = new();
        using Engine engine = new(Shanghai.Instance, runtime, limit);
        engine.PrepareNullThrowCapture();
        dynamic tracer = engine.CreateTracer("{result:function(){return { a: new Uint8Array(" + (limit + 1) + ") };}}");
        object result = tracer.result();

        Assert.That(() => engine.StringifyResult(result, 64, new System.Buffers.ArrayBufferWriter<byte>(), out _), Throws.InstanceOf<ScriptEngineException>().With.Message.Contains("exceeds the tracer limit of " + limit));
    }

    [Test]
    public void Javascript_array_buffer_memory_is_capped()
    {
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result:function(){return new Uint8Array(2 ** 31).length;}}");
        Assert.That(() => tracer.result(), Throws.InstanceOf<ScriptEngineException>().With.Message.Contains("Array buffer allocation failed"));
    }

    [Test]
    public void Javascript_tracer_has_no_webassembly_global([Values] bool sharedRuntime)
    {
        using TracerRuntime? runtime = sharedRuntime ? new() : null;
        using Engine engine = runtime is null ? new(Shanghai.Instance) : new(Shanghai.Instance, runtime);
        dynamic tracer = engine.CreateTracer("{seen:typeof WebAssembly,result:function(){return [this.seen, typeof WebAssembly].join();}}");

        Assert.That((string)tracer.result(), Is.EqualTo("undefined,undefined"));
    }

    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(true, 1)]
    public void Javascript_db_exists_includes_empty_accounts(bool exists, int balance)
    {
        Address address = new("0x00000000000000000000000000000000deadbeef");
        if (exists)
            TestState.CreateAccount(address, (UInt256)balance);
        Db db = new(TestState);
        Assert.That(db.exists(address.Bytes.ToArray()), Is.EqualTo(exists));
    }

    [TestCaseSource(nameof(AddressInputCases), new object[] { false })]
    public void Javascript_address_inputs_normalize_geth_widths(string expression, string inputHex, string addressHex) =>
        AssertAddressInputNormalization(expression, inputHex, addressHex);

    [TestCaseSource(nameof(AddressInputCases), new object[] { true })]
    public void Javascript_address_inputs_preserve_nethermind_extended_input_kinds(string expression, string inputHex, string addressHex) =>
        AssertAddressInputNormalization(expression, inputHex, addressHex);

    private void AssertAddressInputNormalization(string expression, string inputHex, string addressHex)
    {
        Address address = new(addressHex);
        byte[] code = [0x60, 0x2a];
        TestState.CreateAccount(address, 123, 7);
        TestState.InsertCode(address, code, Spec);
        TestState.Set(new StorageCell(address, 0), (UInt256)42);
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer($$"""
            {
                result: function(db) {
                    var input = {{expression}};
                    var before = toHex(input);
                    return [toHex(toAddress(input)), isPrecompiled(input).toString(),
                        toHex(toContract(input, 7)), toHex(toContract2(input, "0x01", [0x60, 0x00])),
                        db.getBalance(input).toString(), db.getNonce(input).toString(), toHex(db.getCode(input)),
                        toHex(db.getState(input, [0])), db.exists(input).toString(), before, toHex(input)].join(":");
                }
            }
            """);

        string result = tracer.result(new Db(TestState));
        string expected = string.Join(":", addressHex, Shanghai.Instance.IsPrecompile(address) ? "true" : "false",
            ContractAddress.From(address, 7).ToString(),
            ContractAddress.From(address, Bytes.FromHexString("01").PadLeft(32), new byte[] { 0x60, 0x00 }).ToString(),
            "123", "7", "0x602a", "0x" + "2a".PadLeft(64, '0'), "true", inputHex, inputHex);
        Assert.That(result, Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> AddressInputCases(bool nethermindExtensions)
    {
        if (nethermindExtensions)
            yield return new TestCaseData("new Uint16Array([1, 2])", "0x01000200", "0x0000000000000000000000000000000001000200");

        foreach (int length in new[] { 0, 1, 19, 20, 21, 32 })
        {
            byte[] bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i + 1);
            string inputHex = bytes.ToHexString(withZeroX: true);
            string addressHex = "0x" + inputHex[2..].PadLeft(40, '0')[^40..];
            string array = "[" + string.Join(",", bytes) + "]";
            if (!nethermindExtensions)
            {
                yield return new TestCaseData(array, inputHex, addressHex);
                yield return new TestCaseData($"new Uint8Array([238].concat({array}, [255])).subarray(1, {length + 1})", inputHex, addressHex);
                continue;
            }

            if (length is 1 or 21)
            {
                yield return new TestCaseData($"new Uint8Array({array}).buffer", inputHex, addressHex);
                yield return new TestCaseData($"new DataView(new Uint8Array([238].concat({array}, [255])).buffer, 1, {length})", inputHex, addressHex);
            }
            if (length is 1 or 20 or 21)
                yield return new TestCaseData($"\"{inputHex}\"", inputHex, addressHex);
        }
    }

    [TestCase("")]
    [TestCase("0x")]
    public void Address_conversion_preserves_empty_string_rejection(string input) =>
        Assert.That(() => input.ToAddress(), Throws.TypeOf<ArgumentException>());

    [Test]
    public void Address_conversion_wraps_out_of_range_elements([Values(-1, 256)] int element, [Values(1, 21)] int length)
    {
        int[] input = new int[length];
        input[^1] = element;
        Assert.That(input.ToAddress(), Is.EqualTo(new Address(new byte[Address.Size - 1].Append((byte)element).ToArray())));
    }

    [Test]
    public void Concurrent_custom_tracer_compilation_keeps_cached_script_alive()
    {
        const int concurrency = 16;
        string marker = Guid.NewGuid().ToString("N");
        string tracerCode = $$"""
                              {
                                  marker: "{{marker}}",
                                  result: function() { return this.marker; }
                              }
                              """;
        using CountdownEvent ready = new(concurrency);
        using ManualResetEventSlim start = new();

        Task[] tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Factory.StartNew(
            () =>
            {
                using Engine engine = new(Shanghai.Instance);
                ready.Signal();
                start.Wait();
                dynamic tracer = engine.CreateTracer(tracerCode);
                Assert.That((string)tracer.result(), Is.EqualTo(marker));
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        bool allReady = ready.Wait(TimeSpan.FromSeconds(30));
        start.Set();
        Assert.That(allReady, Is.True);
        Task.WhenAll(tasks).GetAwaiter().GetResult();

        using Engine sequentialEngine = new(Shanghai.Instance);
        dynamic cachedTracer = sequentialEngine.CreateTracer(tracerCode);
        Assert.That((string)cachedTracer.result(), Is.EqualTo(marker));
    }

    [TestCase("{ result: function(ctx, db) { return null } }", TestName = "fault")]
    [TestCase("{ fault: function(log, db) { } }", TestName = "result")]
    [TestCase("{ fault: function(log, db) { }, result: function(ctx, db) { return null }, enter: function(frame) { } }", TestName = "exit")]
    [TestCase("{ fault: function(log, db) { }, result: function(ctx, db) { return null }, exit: function(frame) { } }", TestName = "enter")]
    public void missing_functions(string tracerCode)
    {
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(tracerCode);
        Action trace = () => ExecuteBlock(tracer, MStore());
        Assert.That(trace, Throws.TypeOf<InvalidDataException>());
    }

    [TestCase("fe", "INVALID")]
    [TestCase("0c", "opcode 0xc not defined")]
    [TestCase("5e", "MCOPY", MainnetSpecProvider.ParisBlockNumber + 1, MainnetSpecProvider.ShanghaiBlockTimestamp)]
    [TestCase("f5", "CREATE2", MainnetSpecProvider.ByzantiumBlockNumber, 0UL)]
    [TestCase("3f", "EXTCODEHASH", MainnetSpecProvider.ByzantiumBlockNumber, 0UL)]
    [TestCase("fd", "REVERT", MainnetSpecProvider.SpuriousDragonBlockNumber, 0UL)]
    [TestCase("5f", "PUSH0", MainnetSpecProvider.ParisBlockNumber + 1, 0UL)]
    [TestCase("a5", "opcode 0xa5 not defined")]
    public void Invalid_opcode_callbacks_have_geth_cost_and_error(string code, string opcode,
        ulong blockNumber = MainnetSpecProvider.ParisBlockNumber + 2, ulong timestamp = MainnetSpecProvider.CancunBlockTimestamp)
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { this.events.push("step:" + log.op.toString() + ":" + log.getCost() + ":" + (log.getError() || "")); },
                fault: function(log) { this.events.push("fault:" + log.op.toString() + ":" + log.getCost() + ":" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer), Bytes.FromHexString(code), (blockNumber, timestamp));
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { $"step:{opcode}:0:", $"fault:{opcode}:0:invalid opcode: {opcode}" });
    }

    [Test]
    public void Active_vouch_keeps_its_name_in_steps()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { this.events.push("step:" + log.op.toString()); },
                fault: function(log) { this.events.push("fault:" + log.op.toString() + ":" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(MainnetSpecProvider.BogotaActivation),
            GethTraceOptions.Default with { Tracer = userTracer });
        ExecuteBlock(tracer, Bytes.FromHexString("60016000a5"), MainnetSpecProvider.BogotaActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();

        string[] events = JsonSerializer.Deserialize<string[]>(ResultJson(trace))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Does.Contain("step:VOUCH"));
            Assert.That(events, Has.None.StartsWith("fault:"));
        }
    }

    [Test]
    public void Nested_precompile_out_of_gas_is_reported_by_exit_not_fault()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { if (["CALL", "POP", "STOP"].indexOf(log.op.toString()) >= 0) this.events.push("step:" + log.op.toString() + ":" + (log.getError() || "")); },
                fault: function(log) { this.events.push("fault:" + log.op.toString() + ":" + log.getError()); },
                enter: function(frame) { this.events.push("enter"); },
                exit: function(frame) { this.events.push("exit:" + frame.getError()); },
                result: function() { return this.events; }
            }
            """;
        byte[] code = Prepare.EvmCode.Call(Sha256Precompile.Address, 10).Op(Instruction.POP).Op(Instruction.STOP).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(userTracer), code, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { "step:CALL:", "enter", "exit:out of gas", "step:POP:", "step:STOP:" });
    }

    [TestCase("01", 10000L, "stack underflow (0 <=> 2)")]
    [TestCase("600055", 10000L, "stack underflow (1 <=> 2)")]
    [TestCase("6000600055", 2300L, "out of gas: not enough gas for reentrancy sentry")]
    [TestCase("fe", 10000L, "invalid opcode: INVALID")]
    [TestCase("600056", 10000L, "invalid jump destination")]
    public void Exit_reports_frame_error_details_without_leaking_to_later_frames(string childCode, long childGas, string expected)
    {
        const string userTracer = """
            {
                errors: [],
                enter: function(frame) { },
                exit: function(frame) { this.errors.push(frame.getError() || ""); },
                fault: function(log) { },
                result: function() { return this.errors; }
            }
            """;
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(childCode), Spec);
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, childGas).Op(Instruction.POP)
            .Call(Sha256Precompile.Address, 10).Op(Instruction.POP)
            .Call(TestItem.AddressD, 10000).Op(Instruction.POP)
            .Op(Instruction.STOP).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(userTracer), code, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { expected, "out of gas", "" });
    }

    [Test]
    public void Create_frame_to_is_the_creation_address_when_the_precheck_fails([Values] bool salted)
    {
        const string userTracer = """
            {
                events: [],
                enter: function(frame) { this.events.push(frame.getType() + ":" + toHex(frame.getTo())); },
                exit: function(frame) { this.events.push("exit:" + (frame.getError() || "")); },
                fault: function(log) { },
                result: function() { return this.events; }
            }
            """;
        byte[] initCode = Prepare.EvmCode.ForInitOf(new byte[3]).Done;
        byte[] salt = Bytes.FromHexString("0x01").PadLeft(32);
        // A creation with 1000 ether to transfer fails its precheck. CREATE deploys first, so its failed creation
        // reports the address for the creator's next nonce; CREATE2 fails first, then deploys at the same address.
        Prepare code = salted
            ? Prepare.EvmCode.Create2(initCode, salt, 1000.Ether).Op(Instruction.POP).Create2(initCode, salt, 0)
            : Prepare.EvmCode.Create(initCode, 0).Op(Instruction.POP).Create(initCode, 1000.Ether);
        const string rejected = "exit:insufficient balance for transfer";
        string create2 = Enter("CREATE2", ContractAddress.From(Recipient, salt, initCode));
        string[] expected = salted
            ? [create2, rejected, create2, "exit:"]
            : [Enter("CREATE", ContractAddress.From(Recipient, 0)), "exit:", Enter("CREATE", ContractAddress.From(Recipient, 1)), rejected];

        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer), code.Op(Instruction.POP).STOP().Done, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();

        AssertResult(trace, expected);

        static string Enter(string type, Address to) => $"{type}:{to.ToString().ToLowerInvariant()}";
    }

    [Test]
    public void Fixed_cost_stack_underflow_is_reported_by_step()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { this.events.push("step:" + log.getCost() + ":" + log.getError() + ":" + log.stack.length()); },
                fault: function(log) { this.events.push("fault"); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer), Prepare.EvmCode.Op(Instruction.ADD).Done, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { "step:3:stack underflow (0 <=> 2):0" });
    }

    [TestCase(Instruction.PUSH0, 2)]
    [TestCase(Instruction.DUP1, 3)]
    public void Fixed_cost_stack_overflow_is_reported_by_step(Instruction opcode, int cost)
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { if (log.getError()) this.events.push("step:" + log.getCost() + ":" + log.getError()); },
                fault: function(log) { this.events.push("fault"); },
                result: function() { return this.events; }
            }
            """;
        byte[] code = new byte[1025];
        Array.Fill(code, (byte)Instruction.PUSH0);
        code[^1] = (byte)opcode;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer), code, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { $"step:{cost}:stack limit reached 1024 (1023)" });
    }

    [Test]
    public void Step_cost_matches_struct_log_gas_cost()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { this.events.push(log.op.toString() + ":" + log.getCost()); },
                fault: function(log) { },
                result: function() { return this.events; }
            }
            """;
        byte[] code = Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SIGNEXTEND).Op(Instruction.POP)
            .Op(Instruction.JUMPDEST)
            .PushData(0).Op(Instruction.BLOCKHASH).Op(Instruction.POP)
            .PushData(32).PushData(0).Op(Instruction.KECCAK256).Op(Instruction.POP)
            .PushData(32).PushData(0).Op(Instruction.LOG0)
            .Op(Instruction.STOP)
            .Done;
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000UL, code);
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(block.Header), GethTraceOptions.Default with { Tracer = userTracer });
        using GethLikeTxMemoryTracer structLog = new(transaction, GethTraceOptions.Default);
        tracer.StartNewBlockTrace(block);
        ITxTracer javascript = ((IBlockTracer)tracer).StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), new CompositeTxTracer(javascript, structLog));
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        using GethLikeTxTrace structLogTrace = structLog.BuildResult();

        string[] steps = JsonSerializer.Deserialize<string[]>(ResultJson(trace))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(steps, Is.SupersetOf(new[] { "SIGNEXTEND:5", "JUMPDEST:1", "BLOCKHASH:20", "KECCAK256:39", "LOG0:631" }));
            Assert.That(steps, Is.EqualTo(structLogTrace.Entries.Select(static entry => entry.Opcode + ":" + entry.GasCost)));
        }
    }

    [TestCase("600156", 100000UL, "step:JUMP:8::1:1:0", "fault:JUMP:8:invalid jump destination:1:1:0")]
    [TestCase("6001600157", 100000UL, "step:JUMPI:10::2:1,1:0", "fault:JUMPI:10:invalid jump destination:2:1,1:0")]
    [TestCase("6000600157", 100000UL, "step:JUMPI:10::2:1,0:0", null)]
    [TestCase("6001600060003e", 100000UL, "step:RETURNDATACOPY:9::3:0,0,1:0", "fault:RETURNDATACOPY:9:return data out of bounds:3:0,1,1:0")]
    [TestCase("6000600060003e", 100000UL, "step:RETURNDATACOPY:3::3:0,0,0:0", null)]
    [TestCase("60006000f3", 100000UL, "step:RETURN:0::2:0,0:0", null)]
    [TestCase("60016000f3", 100000UL, "step:RETURN:3::2:0,1:0", null)]
    [TestCase("60006000fd", 100000UL, "step:REVERT:0::2:0,0:0", "fault:REVERT:0:execution reverted:2:0,0:0")]
    [TestCase("60016000fd", 100000UL, "step:REVERT:3::2:0,1:0", "fault:REVERT:3:execution reverted:2:0,1:0")]
    [TestCase("56", 21000UL, "step:JUMP:8:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("57", 21000UL, "step:JUMPI:10:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("3e", 21000UL, "step:RETURNDATACOPY:3:stack underflow (0 <=> 3):0::0", null)]
    [TestCase("f3", 21000UL, "step:RETURN:0:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("fd", 21000UL, "step:REVERT:0:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("600156", 21003UL, "step:JUMP:8:out of gas:1:1:0", null)]
    [TestCase("6001600157", 21006UL, "step:JUMPI:10:out of gas:2:1,1:0", null)]
    [TestCase("6000600060003e", 21009UL, "step:RETURNDATACOPY:3:out of gas:3:0,0,0:0", null)]
    [TestCase("6001600060003e", 21012UL, "step:RETURNDATACOPY:9:out of gas:3:0,0,1:0", null)]
    [TestCase("60016000f3", 21006UL, "step:RETURN:3:out of gas:2:0,1:0", null)]
    [TestCase("60016000fd", 21006UL, "step:REVERT:3:out of gas:2:0,1:0", null)]
    [TestCase("600160005360406000f3", 100000UL, "step:RETURN:3::2:0,64:32", null)]
    [TestCase("600160005360406000fd", 100000UL, "step:REVERT:3::2:0,64:32", "fault:REVERT:3:execution reverted:2:0,64:32")]
    [TestCase("600160005360006000600160006004612710fa506001600060403e", 100000UL, "step:RETURNDATACOPY:12::3:64,0,1:32", null)]
    [TestCase("51", 21000UL, "step:MLOAD:3:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("52", 21000UL, "step:MSTORE:3:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("53", 21000UL, "step:MSTORE8:3:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("37", 21000UL, "step:CALLDATACOPY:3:stack underflow (0 <=> 3):0::0", null)]
    [TestCase("39", 21000UL, "step:CODECOPY:3:stack underflow (0 <=> 3):0::0", null)]
    [TestCase("600051", 21003UL, "step:MLOAD:3:out of gas:1:0:0", null)]
    [TestCase("600051", 21006UL, "step:MLOAD:6:out of gas:1:0:0", null)]
    [TestCase("6001600052", 21006UL, "step:MSTORE:3:out of gas:2:0,1:0", null)]
    [TestCase("6001600052", 21009UL, "step:MSTORE:6:out of gas:2:0,1:0", null)]
    [TestCase("6001600053", 21006UL, "step:MSTORE8:3:out of gas:2:0,1:0", null)]
    [TestCase("6001600053", 21009UL, "step:MSTORE8:6:out of gas:2:0,1:0", null)]
    [TestCase("60016000600037", 21009UL, "step:CALLDATACOPY:3:out of gas:3:0,0,1:0", null)]
    [TestCase("60016000600037", 21012UL, "step:CALLDATACOPY:9:out of gas:3:0,0,1:0", null)]
    [TestCase("60016000600039", 21009UL, "step:CODECOPY:3:out of gas:3:0,0,1:0", null)]
    [TestCase("60016000600039", 21012UL, "step:CODECOPY:9:out of gas:3:0,0,1:0", null)]
    [TestCase("60006000600037", 100000UL, "step:CALLDATACOPY:3::3:0,0,0:0", null)]
    [TestCase("60006000600039", 100000UL, "step:CODECOPY:3::3:0,0,0:0", null)]
    [TestCase("600051", 100000UL, "step:MLOAD:6::1:0:0", null)]
    [TestCase("6001600052", 100000UL, "step:MSTORE:6::2:0,1:0", null)]
    [TestCase("6001600053", 100000UL, "step:MSTORE8:6::2:0,1:0", null)]
    [TestCase("60016000600037", 100000UL, "step:CALLDATACOPY:9::3:0,0,1:0", null)]
    [TestCase("60016000600039", 100000UL, "step:CODECOPY:9::3:0,0,1:0", null)]
    [TestCase("31", 21000UL, "step:BALANCE:100:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("61beef31", 21003UL, "step:BALANCE:100:out of gas:1:48879:0", null)]
    [TestCase("61beef31", 21103UL, "step:BALANCE:2600:out of gas:1:48879:0", null)]
    [TestCase("61beef31", 100000UL, "step:BALANCE:2600::1:48879:0", null)]
    [TestCase("600431", 100000UL, "step:BALANCE:100::1:4:0", null)]
    [TestCase("3b", 21000UL, "step:EXTCODESIZE:100:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("61beef3b", 21003UL, "step:EXTCODESIZE:100:out of gas:1:48879:0", null)]
    [TestCase("61beef3b", 21103UL, "step:EXTCODESIZE:2600:out of gas:1:48879:0", null)]
    [TestCase("61beef3b", 100000UL, "step:EXTCODESIZE:2600::1:48879:0", null)]
    [TestCase("60043b", 100000UL, "step:EXTCODESIZE:100::1:4:0", null)]
    [TestCase("3f", 21000UL, "step:EXTCODEHASH:100:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("61beef3f", 21003UL, "step:EXTCODEHASH:100:out of gas:1:48879:0", null)]
    [TestCase("61beef3f", 21103UL, "step:EXTCODEHASH:2600:out of gas:1:48879:0", null)]
    [TestCase("61beef3f", 100000UL, "step:EXTCODEHASH:2600::1:48879:0", null)]
    [TestCase("60043f", 100000UL, "step:EXTCODEHASH:100::1:4:0", null)]
    [TestCase("54", 21000UL, "step:SLOAD:0:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("600054", 21003UL, "step:SLOAD:2100:out of gas:1:0:0", null)]
    [TestCase("600054", 100000UL, "step:SLOAD:2100::1:0:0", null)]
    [TestCase("5c", 21000UL, "step:TLOAD:100:stack underflow (0 <=> 1):0::0", null)]
    [TestCase("5d", 21000UL, "step:TSTORE:100:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("60005c", 21003UL, "step:TLOAD:100:out of gas:1:0:0", null)]
    [TestCase("600160005d", 21006UL, "step:TSTORE:100:out of gas:2:0,1:0", null)]
    [TestCase("600160005d", 21106UL, "step:TSTORE:100::2:0,1:0", null)]
    [TestCase("600160005d60005c", 100000UL, "step:TLOAD:100::1:0:0", null)]
    [TestCase("0a", 21000UL, "step:EXP:0:stack underflow (0 <=> 2):0::0", null)]
    [TestCase("61ffff60020a", 21115UL, "step:EXP:110:out of gas:2:2,65535:0", null)]
    [TestCase("61ffff60020a", 100000UL, "step:EXP:110::2:2,65535:0", null)]
    [TestCase("600160010b", 21010UL, "step:SIGNEXTEND:5:out of gas:2:1,1:0", null)]
    [TestCase("6001600020", 21035UL, "step:KECCAK256:30:out of gas:2:0,1:0", null)]
    [TestCase("6001600020", 100000UL, "step:KECCAK256:39::2:0,1:0", null)]
    [TestCase("3c", 21000UL, "step:EXTCODECOPY:100:stack underflow (0 <=> 4):0::0", null)]
    [TestCase("60016000600061beef3c", 21062UL, "step:EXTCODECOPY:100:out of gas:4:48879,0,0,1:0", null)]
    [TestCase("60016000600061beef3c", 23617UL, "step:EXTCODECOPY:2606:out of gas:4:48879,0,0,1:0", null)]
    [TestCase("60016000600061beef3c", 100000UL, "step:EXTCODECOPY:2606::4:48879,0,0,1:0", null)]
    [TestCase("600040", 21022UL, "step:BLOCKHASH:20:out of gas:1:0:0", null)]
    [TestCase("600049", 21005UL, "step:BLOBHASH:3:out of gas:1:0:0", null)]
    [TestCase("6020600060005e", 21017UL, "step:MCOPY:9:out of gas:3:0,0,32:0", null)]
    [TestCase("6020600060005e", 100000UL, "step:MCOPY:9::3:0,0,32:0", null)]
    [TestCase("5f5f60205fa2", 22392UL, "step:LOG2:1384:out of gas:4:0,32,0,0:0", null)]
    [TestCase("5f5f60205fa2", 100000UL, "step:LOG2:1384::4:0,32,0,0:0", null)]
    [TestCase("5f5f5ff0", 53005UL, "step:CREATE:32000:out of gas:3:0,0,0:0", null)]
    [TestCase("5f5f5f5ff5", 53007UL, "step:CREATE2:32000:out of gas:4:0,0,0,0:0", null)]
    [TestCase("6200c0015f5ff0", 100000UL, "step:CREATE:32000:out of gas: max initcode size exceeded:3:0,0,49153:0", null)]
    [TestCase("6420000000005f5ff0", 100000UL, "step:CREATE:32000:out of gas: gas uint64 overflow:3:0,0,137438953472:0", null)]
    [TestCase("680100000000000000005f5ff0", 100000UL, "step:CREATE:32000:gas uint64 overflow:3:0,0,18446744073709551616:0", null)]
    [TestCase("5fff", 26001UL, "step:SELFDESTRUCT:5000:out of gas:1:0:0", null)]
    [TestCase("61beefff", 26003UL, "step:SELFDESTRUCT:5000:out of gas: out of gas:1:48879:0", null)]
    [TestCase("61beefff", 28603UL, "step:SELFDESTRUCT:32600:out of gas:1:48879:0", null)]
    [TestCase("61beefff", 100000UL, "step:SELFDESTRUCT:32600::1:48879:0", null)]
    [TestCase("6001600360003e", 100000UL, "step:RETURNDATACOPY:9::3:0,3,1:0", "fault:RETURNDATACOPY:9:return data out of bounds:3:0,4,1:0")]
    [TestCase("60006801000000000000000060003e", 100000UL, "step:RETURNDATACOPY:3::3:0,18446744073709551616,0:0", "fault:RETURNDATACOPY:3:return data out of bounds:3:0,18446744073709551616,0:0")]
    [TestCase("600167ffffffffffffffff60003e", 100000UL, "step:RETURNDATACOPY:9::3:0,18446744073709551615,1:0", "fault:RETURNDATACOPY:9:return data out of bounds:3:0,18446744073709551616,1:0")]
    public void Jump_and_memory_boundaries_preserve_geth_callback_order_and_state(string code, ulong gasLimit, string step, string? fault)
    {
        const string userTracer = """
            {
                events: [],
                record: function(phase, log) {
                    var op = log.op.toString();
                    var stack = [];
                    for (var i = 0; i < log.stack.length(); i++) stack.push(log.stack.peek(i).toString());
                    if (log.op.toNumber() === 0x$opcode)
                        this.events.push(phase + ":" + op + ":" + log.getCost() + ":" + (log.getError() || "") + ":" +
                            log.stack.length() + ":" + stack.join(",") + ":" + log.memory.length());
                },
                step: function(log) { this.record("step", log); },
                fault: function(log) { this.record("fault", log); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(userTracer.Replace("$opcode", code[^2..], StringComparison.Ordinal));
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit, Bytes.FromHexString(code));
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, fault is null ? new[] { step } : new[] { step, fault });
    }

    // A reversed or partly reversed salt reads differently from this one.
    private const string DistinctSalt = "a1a2a3a4a5a6a7a8a9aaabacadaeafb0b1b2b3b4b5b6b7b8b9babbbcbdbebfc0";

    // Each row pushes three sentinels and a salt with 32 distinct bytes, then CREATE2's other operands (value on top).
    [TestCase("5f5f5ff500", 100000UL,
        "step:CREATE2::0,0,0,$salt,f00d,cafe,beef|post:CREATE2::0,0,0,$salt,f00d,cafe,beef|step:STOP:4:beef|post:STOP:4:beef",
        TestName = "Salted_create_success")]
    [TestCase("5f5f683635c9adc5dea00000f500", 100000UL,
        "step:CREATE2::3635c9adc5dea00000,0,0,$salt,f00d,cafe,beef|post:CREATE2::3635c9adc5dea00000,0,0,$salt,f00d,cafe,beef|step:STOP:4:beef|post:STOP:4:beef",
        TestName = "Salted_create_rejected_for_balance_pushes_zero_onto_the_salt")]
    [TestCase("600162ffffff5ff5", 100000UL,
        "step:CREATE2:out of gas:0,ffffff,1,$salt,f00d,cafe,beef|post:CREATE2:out of gas:0,ffffff,1,$salt,f00d,cafe,beef",
        TestName = "Salted_create_memory_cost_above_gas")]
    [TestCase("6200c0015f5ff5", 100000UL,
        "step:CREATE2:out of gas: max initcode size exceeded:0,0,c001,$salt,f00d,cafe,beef|post:CREATE2:out of gas: max initcode size exceeded:0,0,c001,$salt,f00d,cafe,beef",
        TestName = "Salted_create_initcode_too_large")]
    [TestCase("600163ffffffff5ff5", 100000UL,
        "step:CREATE2:out of gas:0,ffffffff,1,$salt,f00d,cafe,beef|post:CREATE2:out of gas:0,ffffffff,1,$salt,f00d,cafe,beef",
        TestName = "Salted_create_memory_range_beyond_the_cap")]
    [TestCase("5f5f5ff5", 53017UL,
        "step:CREATE2:out of gas:0,0,0,$salt,f00d,cafe,beef|post:CREATE2:out of gas:0,0,0,$salt,f00d,cafe,beef",
        TestName = "Salted_create_below_its_static_cost")]
    // EIP-8037: the gas covers the base charge the step reports, then the new account's state gas faults after the pop.
    [TestCase("5f5f5ff500", 100000UL,
        "step:CREATE2::0,0,0,$salt,f00d,cafe,beef|post:CREATE2::0,0,0,$salt,f00d,cafe,beef|fault:CREATE2:out of gas:0,0,0,$salt,f00d,cafe,beef",
        true, TestName = "Salted_create_state_gas_fault_after_the_pop")]
    public void Salted_create_callbacks_read_the_pushed_salt(string operands, ulong gasLimit, string expected, bool amsterdam = false)
    {
        const string userTracer = """
            {
                events: [],
                record: function(phase, log) {
                    var op = log.op.toNumber();
                    if (log.getDepth() !== 1 || (op !== 0xf5 && op !== 0x00)) return;
                    var stack = [];
                    for (var i = 0; i < log.stack.length(); i++) stack.push(log.stack.peek(i).toString(16));
                    this.events.push(phase + ":" + log.op.toString() + ":" + (op === 0x00
                        ? log.stack.length() + ":" + log.stack.peek(3).toString(16)
                        : (log.getError() || "") + ":" + stack.join(",")));
                },
                step: function(log) { this.record("step", log); },
                postStep: function(log) { this.record("post", log); },
                fault: function(log) { this.record("fault", log); },
                result: function() { return this.events.join("|"); }
            }
            """;
        byte[] code = Bytes.FromHexString("61beef61cafe61f00d7f" + DistinctSalt + operands);
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(userTracer);
        (Block block, Transaction transaction) = PrepareTx(
            amsterdam ? MainnetSpecProvider.AmsterdamActivation : MainnetSpecProvider.CancunActivation, gasLimit, code);
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, expected.Replace("$salt", DistinctSalt, StringComparison.Ordinal));
    }

    [TestCase("600051", 3, "0", "aa", false)]
    [TestCase("60bb600052", 3, "0,187", "bb", true)]
    [TestCase("60bb600053", 3, "0,187", "bb", false)]
    [TestCase("60016000600037", 6, "0,0,1", "00", false)]
    [TestCase("60016000600039", 6, "0,0,1", "60", false)]
    public void Memory_callbacks_observe_pre_effect_stack_memory_and_database(string operation, int cost, string operands, string finalByte, bool rightAligned)
    {
        const string prefix = "600160005560aa600053";
        const string suffix = "600260005500";
        string userTracer = $$"""
            {
                events: [],
                step: function(log, db) {
                    if (log.getPC() !== {{(prefix.Length + operation.Length) / 2 - 1}} && log.op.toNumber() !== 0) return;
                    var stack = [];
                    for (var i = 0; i < log.stack.length(); i++) stack.push(log.stack.peek(i).toString());
                    var memory = toHex(log.memory.slice(0, 32));
                    var storage = toHex(db.getState(log.contract.getAddress(), toWord("0x00")));
                    this.events.push(log.op.toNumber() === 0 ? "end:" + memory + ":" + storage :
                        "step:" + log.getCost() + ":" + stack.join(",") + ":" + log.memory.length() + ":" + memory + ":" + storage);
                },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer), Bytes.FromHexString(prefix + operation + suffix), MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        string initialStorage = "1".PadLeft(64, '0');
        string finalStorage = "2".PadLeft(64, '0');
        string initialMemory = "aa".PadRight(64, '0');
        string finalMemory = rightAligned ? finalByte.PadLeft(64, '0') : finalByte.PadRight(64, '0');
        AssertResult(trace, new[]
        {
            $"step:{cost}:{operands}:32:0x{initialMemory}:0x{initialStorage}",
            $"end:0x{finalMemory}:0x{finalStorage}"
        });
    }

    [TestCase("31", MainnetSpecProvider.ConstantinopleFixBlockNumber, 400, 400)]
    [TestCase("3b", MainnetSpecProvider.ConstantinopleFixBlockNumber, 700, 700)]
    [TestCase("3f", MainnetSpecProvider.ConstantinopleFixBlockNumber, 400, 400)]
    [TestCase("54", MainnetSpecProvider.ConstantinopleFixBlockNumber, 200, 200)]
    [TestCase("31", MainnetSpecProvider.IstanbulBlockNumber, 700, 700)]
    [TestCase("3b", MainnetSpecProvider.IstanbulBlockNumber, 700, 700)]
    [TestCase("3f", MainnetSpecProvider.IstanbulBlockNumber, 700, 700)]
    [TestCase("54", MainnetSpecProvider.IstanbulBlockNumber, 800, 800)]
    [TestCase("31", MainnetSpecProvider.BerlinBlockNumber, 2600, 100)]
    [TestCase("3b", MainnetSpecProvider.BerlinBlockNumber, 2600, 100)]
    [TestCase("3f", MainnetSpecProvider.BerlinBlockNumber, 2600, 100)]
    [TestCase("54", MainnetSpecProvider.BerlinBlockNumber, 2100, 100)]
    public void Account_and_storage_callbacks_use_active_fork_costs_before_overwriting_operands(string opcode, ulong blockNumber, int firstCost, int secondCost)
    {
        string userTracer = $$"""
            {
                events: [],
                step: function(log, db) {
                    if (log.op.toNumber() !== 0x{{opcode}}) return;
                    var storage = parseInt(toHex(db.getState(log.contract.getAddress(), toWord("0x00"))), 16);
                    this.events.push(log.getCost() + ":" + log.stack.length() + ":" + log.stack.peek(0).toString() + ":" + storage + ":" + (log.getError() || ""));
                },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        string push = opcode == "54" ? "6000" : "61beef";
        byte[] code = Bytes.FromHexString(push + opcode + "50" + push + opcode);
        TestState.CreateAccount(Recipient, 1.Ether);
        TestState.Set(new StorageCell(Recipient, 0), (UInt256)42);
        Address external = new("0x000000000000000000000000000000000000beef");
        TestState.CreateAccount(external, 7);
        TestState.InsertCode(external, Bytes.FromHexString("6000"), Spec);
        (Block block, Transaction transaction) = PrepareTx((blockNumber, 0), 100000UL, code);
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(block.Header), GethTraceOptions.Default with { EnableMemory = true, Tracer = userTracer });
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        string operand = opcode == "54" ? "0" : "48879";
        AssertResult(trace, new[] { $"{firstCost}:1:{operand}:42:", $"{secondCost}:1:{operand}:42:" });
    }

    [TestCase("5d", "step:100:stack underflow (0 <=> 2)", null)]
    [TestCase("600160005d", "step:100:", "fault:100:write protection")]
    [TestCase("5f5f5ff0", "step:32000:out of gas: write protection", null)]
    [TestCase("5f5f5f5ff5", "step:32000:out of gas: write protection", null)]
    [TestCase("680100000000000000005f5ff0", "step:32000:gas uint64 overflow", null)]
    [TestCase("5f5f5f5fa2", "step:1125:", "fault:1125:write protection")]
    [TestCase("5f5f60205fa2", "step:1384:", "fault:1384:write protection")]
    [TestCase("ff", "step:5000:stack underflow (0 <=> 1)", null)]
    [TestCase("61beefff", "step:5000:out of gas: write protection", null)]
    public void Static_context_preserves_precondition_and_execution_failure_callbacks(string childCode, string step, string? fault)
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0x$opcode) this.events.push("step:" + log.getCost() + ":" + (log.getError() || "")); },
                fault: function(log) { if (log.op.toNumber() === 0x$opcode) this.events.push("fault:" + log.getCost() + ":" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(childCode), Spec);
        byte[] code = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0)
            .PushData(TestItem.AddressC).PushData(50000).Op(Instruction.STATICCALL).Op(Instruction.STOP).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer.Replace("$opcode", childCode[^2..], StringComparison.Ordinal)), code, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, fault is null ? new[] { step } : new[] { step, fault });
    }

    [TestCase(false, "00", true)]
    [TestCase(false, "60006000fd", false)]
    [TestCase(false, "fe", false)]
    [TestCase(true, "00", true)]
    [TestCase(true, "60006000fd", false)]
    [TestCase(true, "fe", false)]
    public void Storage_refund_counter_tracks_child_commit_and_rollback(bool clearParentStorage, string childEnding, bool childCommits)
    {
        const string userTracer = """
            {
                events: [],
                child: null,
                step: function(log, db) {
                    if (log.getDepth() === 2 && log.getPC() === 5) {
                        this.child = log.contract.getAddress();
                        this.events.push("child:" + log.getRefund());
                    }
                    if (log.getDepth() === 1 && log.op.toNumber() === 0) {
                        var childStorage = parseInt(toHex(db.getState(this.child, toWord("0x00"))), 16);
                        this.events.push("parent:" + log.getRefund() + ":" + childStorage);
                    }
                },
                fault: function(log) { },
                result: function() { return this.events; }
            }
            """;
        TestState.CreateAccount(Recipient, 1.Ether);
        TestState.Set(new StorageCell(Recipient, 0), UInt256.One);
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.Set(new StorageCell(TestItem.AddressC, 0), UInt256.One);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString("6000600055" + childEnding), Spec);
        Prepare code = Prepare.EvmCode;
        if (clearParentStorage)
            code = code.PushData(0).PushData(0).Op(Instruction.SSTORE);
        byte[] bytecode = code.Call(TestItem.AddressC, 50000).Op(Instruction.POP).Op(Instruction.STOP).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(userTracer), bytecode, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        int parentRefund = clearParentStorage ? 4800 : 0;
        AssertResult(trace, new[]
        {
            $"child:{parentRefund + 4800}",
            $"parent:{parentRefund + (childCommits ? 4800 : 0)}:{(childCommits ? 0 : 1)}"
        });
    }

    [TestCase(MainnetSpecProvider.IstanbulBlockNumber, 24000)]
    [TestCase(MainnetSpecProvider.BerlinBlockNumber, 24000)]
    [TestCase(MainnetSpecProvider.LondonBlockNumber, 0)]
    public void Selfdestruct_finalization_does_not_double_count_refund_in_retained_log(ulong blockNumber, int expectedRefund)
    {
        const string userTracer = """
            {
                last: null,
                step: function(log) { this.last = log; },
                fault: function(log) { },
                result: function() { return this.last.getRefund(); }
            }
            """;
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        byte[] code = Prepare.EvmCode.PushData(TestItem.AddressC).Op(Instruction.SELFDESTRUCT).Done;
        (Block block, Transaction transaction) = PrepareTx((blockNumber, 0), 100000UL, code);
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(block.Header), GethTraceOptions.Default with { Tracer = userTracer });
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, expectedRefund);
    }

    [Test]
    public void log_operations()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) { this.retVal.push(log.getPC() + ':' + log.op.toString() + ':' + log.getCost() + ':' + log.getGas() + ':' + log.getRefund()) },
                    fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log)) },
                    result: function(ctx, db) { return this.retVal }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "0:PUSH32:3:79000:0", "33:PUSH1:3:78997:0", "35:MSTORE:6:78994:0", "36:PUSH32:3:78988:0", "69:PUSH1:3:78985:0", "71:MSTORE:6:78982:0", "72:STOP:0:78976:0" };
        AssertResult(traces, expectedStrings);
    }

    [TestCase("../JSTracers/callTracer_legacy", typeof(InvalidDataException), "SyntaxError: Unexpected token '.'")]
    [TestCase(null, typeof(ArgumentException), "Tracer '' not found")]
    [TestCase("{ ) }", typeof(InvalidDataException), "SyntaxError: Unexpected token ')'")]
    public void Unusable_tracer_is_refused_on_construction(string? tracer, Type exceptionType, string message)
    {
        Exception error = Assert.Throws(exceptionType, () => GetTracer(tracer!).Dispose())!;
        Assert.That(error.Message, Is.EqualTo(message));
    }

    [TestCase("flatCallTracer")]
    [TestCase("noSuchTracer.js")]
    [TestCase("_bigInteger")]
    [TestCase("callTracer_legacy.tracer")]
    [TestCase("callTracer_legacy")]
    [TestCase(" opcountTracer.js ")]
    [TestCase("{ result: function(ctx, db) { return null } }")]
    public void Usable_tracer_is_accepted_on_construction(string tracer) =>
        Assert.That(() => GetTracer(tracer).Dispose(), Throws.Nothing);

    [TestCase("callTracer_legacy", true)]
    [TestCase("{ result: function(ctx, db) { return null } }", false)]
    [TestCase("{ ) }", false)]
    public void Tracer_code_is_refused_on_construction_when_only_shipped_tracers_are_allowed(string tracer, bool accepted) =>
        Assert.That(() => new GethLikeBlockJavaScriptTracer(TestState, Shanghai.Instance, GethTraceOptions.Default with { Tracer = tracer, RefuseInlineTracer = true }).Dispose(),
            accepted ? Throws.Nothing : Throws.ArgumentException.With.Message.Contains("JsonRpc.EnableInlineJsTracers"));

    [Test]
    public void Tracer_does_not_request_per_operation_storage_or_return_data()
    {
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, Shanghai.Instance,
            GethTraceOptions.Default with { EnableReturnData = true, Tracer = "{ fault: function(log, db) { }, result: function(ctx, db) { return null } }" });
        Transaction tx = Build.A.Transaction.SignedAndResolved().TestObject;
        tracer.StartNewBlockTrace(Build.A.Block.WithTransactions(tx).TestObject);

        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(txTracer.IsTracingOpLevelStorage, Is.False);
            Assert.That(txTracer.IsTracingReturnData, Is.False);
            Assert.That(txTracer.IsTracingStack, Is.True);
            Assert.That(txTracer.IsTracingMemory, Is.True);
        }

        ((IBlockTracer)tracer).EndTxTrace();
    }

    private GethLikeBlockJavaScriptTracer GetTracer(string userTracer) => new(TestState, Shanghai.Instance, GethTraceOptions.Default with { EnableMemory = true, Tracer = userTracer });

    [TestCase("ctx.Input.ToArray().CopyTo(ctx.Output, 0);", "rejected", TestName = "Output host member")]
    [TestCase("""
              var nativeUint8Array = Uint8Array, args = [];
              Uint8Array = function(arg) { args.push(arg); return new nativeUint8Array(arg); };
              ctx.input; ctx.output;
              if (args.length !== 0) throw new Error('replaced constructor was called');
              """, "written", TestName = "Replaced Uint8Array")]
    public void Script_keeps_transaction_output_unchanged(string write, string expectedMarker)
    {
        byte[] output = [1, 2, 3, 4];
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(
            "{ fault: function(log, db) { }, result: function(ctx, db) { try { " + write + " } catch (e) { return 'rejected' } return 'written' } }");
        IBlockTracer blockTracer = tracer;
        blockTracer.StartNewBlockTrace(Build.A.Block.TestObject);
        ITxTracer txTracer = blockTracer.StartNewTxTrace(Build.A.Transaction.WithData([9, 9, 9, 9]).TestObject);
        txTracer.MarkAsSuccess(TestItem.AddressA, new GasConsumed(21000, 21000), output, []);
        blockTracer.EndTxTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();

        Assert.That(output, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        AssertResult(trace, expectedMarker);
    }

    [Test]
    public void Script_receives_byte_arrays_by_value()
    {
        string userTracer = """
                            {
                                fault: function(log, db) { },
                                result: function(ctx, db) {
                                    var nativeUint8Array = Uint8Array, args = [];
                                    Uint8Array = function(arg) { args.push(typeof arg); return new nativeUint8Array(arg); };
                                    db.getCode(ctx.to);
                                    db.getState(ctx.to, '0x00');
                                    args.push(typeof db.WorldState);
                                    return args;
                                }
                            }
                            """;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(userTracer), MStore());
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { "undefined" });
    }

    [Test]
    public void log_operation_functions()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) { this.retVal.push(log.op.toString() + ' : ' + log.op.toNumber() + ' : ' + log.op.isPush() ) },
                    fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log)) },
                    result: function(ctx, db) { return this.retVal }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "PUSH32 : 127 : true", "PUSH1 : 96 : true", "MSTORE : 82 : false", "PUSH32 : 127 : true", "PUSH1 : 96 : true", "MSTORE : 82 : false", "STOP : 0 : false" };
        AssertResult(traces, expectedStrings);
    }

    [TestCase(Instruction.PREVRANDAO, "DIFFICULTY")]
    [TestCase((Instruction)0x0f, "opcode 0xf not defined")]
    [TestCase(Instruction.VOUCH, "opcode 0xa5 not defined")]
    [TestCase(Instruction.VOUCH, "VOUCH", true)]
    public void Log_opcode_to_string_uses_geth_names(Instruction instruction, string expected, bool eip8565 = false)
    {
        Log.Opcode opcode = Log.Opcode.Of(instruction, eip8565);

        Assert.That(opcode.toString(), Is.EqualTo(expected));
    }

    [Test]
    public void log_stack_functions()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) { this.retVal.push(log.stack.length()) },
                    fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log)) },
                    result: function(ctx, db) { return this.retVal }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        int[] expected = { 0, 1, 2, 0, 1, 2, 0 };
        AssertResult(traces, expected);
    }

    [Test]
    public void log_memory_functions()
    {
        string userTracer = @"{
                    retVal: [],
                         step: function(log, db) {
                        if (log.op.toNumber() == 0x52) {
                            this.retVal.push(log.memory.length());
                        } else if (log.op.toNumber() == 0x00) {
                            this.retVal.push(log.memory.length());
                        }
                    },
                    fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log.getError())) },
                    result: function(ctx, db) { return this.retVal }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        int[] expectedResult = { 0, 32, 64 };
        AssertResult(traces, expectedResult);
    }

    [Test]
    public void Result_sees_empty_views_after_the_final_frame()
    {
        const string script = """
            {
                step: function(log) {
                    if (log.op.toNumber() === 0) {
                        this.stack = log.stack;
                        this.memory = log.memory;
                        this.before = [this.stack.length(), this.memory.length()];
                    }
                },
                fault: function() {},
                result: function() { return { before: this.before, after: [this.stack.length(), this.memory.length()] }; }
            }
            """;
        byte[] code = Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.MSTORE)
            .PushData(7).Op(Instruction.STOP).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(script), code);
        using GethLikeTxTrace trace = tracer.BuildResult().First();

        AssertResult(trace, new { before = new[] { 1, 32 }, after = new[] { 0, 0 } });
    }

    [Test]
    public void Nested_call_input_is_owned_by_the_trace()
    {
        const string script = """
            {
                enter: function(frame) { this.frame = frame; },
                exit: function() {},
                fault: function() {},
                result: function() { return toHex(this.frame.getInput()); }
            }
            """;
        using GethLikeJavaScriptTxTracer tracer = new(new Engine(Shanghai.Instance), new Db(TestState), new Context(),
            GethTraceOptions.Default with { Tracer = script });
        byte[] input = [0x2a];
        tracer.ReportAction(100_000, UInt256.Zero, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportAction(50_000, UInt256.Zero, TestItem.AddressB, TestItem.AddressC, input, ExecutionType.CALL);
        tracer.ReportActionEnd(49_000, ReadOnlyMemory<byte>.Empty);
        input[0] = 0x12;
        tracer.ReportActionEnd(98_000, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace trace = tracer.BuildResult();

        AssertResult(trace, "0x2a");
    }

    [Test]
    public void Retained_log_contract_keeps_its_call_input()
    {
        const string script = """
            {
                postStep: function(log) { this.contract = log.contract; },
                fault: function() {},
                result: function() { return toHex(this.contract.getInput()); }
            }
            """;
        using GethLikeJavaScriptTxTracer tracer = new(new Engine(Shanghai.Instance), new Db(TestState), new Context(),
            GethTraceOptions.Default with { Tracer = script });
        byte[] input = [0x2a];
        tracer.ReportAction(100_000, UInt256.Zero, TestItem.AddressA, TestItem.AddressB, ReadOnlyMemory<byte>.Empty, ExecutionType.CALL);
        tracer.ReportAction(50_000, UInt256.Zero, TestItem.AddressB, TestItem.AddressC, input, ExecutionType.CALL);
        using ExecutionEnvironment environment = ExecutionEnvironment.Rent(
            CodeInfo.Empty, TestItem.AddressC, TestItem.AddressB, TestItem.AddressC, 1, UInt256.Zero, input);
        tracer.StartOperation(0, Instruction.STOP, 49_000, environment);
        tracer.ReportOperationRemainingGas(49_000);
        tracer.ReportActionEnd(49_000, ReadOnlyMemory<byte>.Empty);
        input[0] = 0x12;
        tracer.ReportActionEnd(98_000, ReadOnlyMemory<byte>.Empty);
        using GethLikeTxTrace trace = tracer.BuildResult();

        AssertResult(trace, "0x2a");
    }

    [Test]
    public void log_contract_functions()
    {
        string userTracer = @"{
                    retVal: '',
                    step: function(log, db) { this.retVal = toHex(log.contract.getAddress()) + ':' + toHex(log.contract.getCaller()) + ':' + toHex(log.contract.getInput()) },
                    fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log)) },
                    result: function(ctx, db) { return this.retVal }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        AssertResult(traces, "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0xb7705ae4c6f81b66cdb323c65f4e8133690fc099:0x");
    }

    [Test]
    public void log_contract_is_restored_after_inner_call_returns()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        var entry = log.getDepth() + ':' + toHex(log.contract.getAddress());
                        if (this.retVal.length == 0 || this.retVal[this.retVal.length - 1] != entry) {
                            this.retVal.push(entry);
                        }
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.retVal }
                }";
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done, Spec);
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                code,
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string caller = "1:0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358";
        string callee = "2:0x76e68a8696537e4141926f3e528733af9e237d69";
        AssertResult(traces, new[] { caller, callee, caller });
    }

    [Test]
    public void log_op_stack_and_contract_are_read_per_step_across_call_frames()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        var stack = log.stack.length() > 0 ? log.stack.length() + '/' + log.stack.peek(0) : '0';
                        this.retVal.push(log.getDepth() + ':' + log.op.toString() + ':' + stack + '|'
                            + toHex(log.contract.getAddress()) + ':' + toHex(log.contract.getCaller()) + ':' + log.contract.getValue());
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.retVal }
                }";
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode
            .PushData(7)
            .Op(Instruction.STOP)
            .Done, Spec);
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                code,
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        const string caller = "|0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0xb7705ae4c6f81b66cdb323c65f4e8133690fc099:1";
        const string callee = "|0x76e68a8696537e4141926f3e528733af9e237d69:0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0";
        AssertResult(traces, new[]
        {
            "1:PUSH1:0" + caller,
            "1:PUSH1:1/0" + caller,
            "1:PUSH1:2/0" + caller,
            "1:PUSH1:3/0" + caller,
            "1:PUSH1:4/0" + caller,
            "1:PUSH20:5/0" + caller,
            "1:PUSH2:6/6.788021496459886e+47" + caller,
            "1:CALL:7/50000" + caller,
            "2:PUSH1:0" + callee,
            "2:STOP:1/7" + callee,
            "1:STOP:1/1" + caller,
        });
    }

    [Test]
    public void log_contract_byte_arrays_are_fresh_on_each_call()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        var address = log.contract.getAddress();
                        var caller = log.contract.getCaller();
                        this.retVal.push(toHex(address) + ':' + toHex(caller));
                        address[0] = 0;
                        caller[0] = 0;
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.retVal }
                }";
        byte[] code = Prepare.EvmCode
            .PushData(1)
            .Op(Instruction.STOP)
            .Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                code,
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        const string expected = "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0xb7705ae4c6f81b66cdb323c65f4e8133690fc099";
        AssertResult(traces, new[] { expected, expected });
    }

    // Recipient 0x9429…, sender 0xb770…, AddressC 0x76e6…
    [TestCase(Instruction.CALL, "0x76e68a8696537e4141926f3e528733af9e237d69:0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358")]
    [TestCase(Instruction.CALLCODE, "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358")]
    [TestCase(Instruction.DELEGATECALL, "0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0xb7705ae4c6f81b66cdb323c65f4e8133690fc099")]
    public void log_contract_in_child_frame_matches_the_executing_account(Instruction callOpcode, string expected)
    {
        const string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        if (log.getDepth() === 2) this.retVal.push(toHex(log.contract.getAddress()) + ':' + toHex(log.contract.getCaller()));
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.retVal }
                }";
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done, Spec);
        Prepare code = callOpcode switch
        {
            Instruction.CALLCODE => Prepare.EvmCode.CallCode(TestItem.AddressC, 50000),
            Instruction.DELEGATECALL => Prepare.EvmCode.DelegateCall(TestItem.AddressC, 50000),
            _ => Prepare.EvmCode.Call(TestItem.AddressC, 50000)
        };
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                code.Op(Instruction.STOP).Done,
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        AssertResult(traces, new[] { expected });
    }

    [Test]
    public void post_step_fires_once_per_step()
    {
        string userTracer = @"{
                    steps: 0,
                    postSteps: 0,
                    step: function(log, db) { this.steps++ },
                    postStep: function(log, db) { this.postSteps++ },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.steps + ':' + this.postSteps }
                }";
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Prepare.EvmCode
            .PushData(0)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done, Spec);
        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;

        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                code,
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        string[] counts = ResultJson(traces).Trim('"').Split(':');
        int steps = int.Parse(counts[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(steps, Is.GreaterThan(0));
            Assert.That(int.Parse(counts[1]), Is.EqualTo(steps), "postStep must fire once per step");
        }
    }

    [TestCase("5f5f20", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:KECCAK256,P2:KECCAK256,S3:STOP,P3:STOP", 0, TestName = "Callbacks_ordered_fallthrough_to_implicit_stop")]
    // A PUSH truncated by the end of code moves the counter past the code length; the implicit STOP is traced at that counter.
    [TestCase("5f61ff", "S0:PUSH0,P0:PUSH0,S1:PUSH2,P1:PUSH2,S4:STOP,P4:STOP", 0, TestName = "Callbacks_ordered_truncated_push_to_implicit_stop")]
    [TestCase("5f5f205000", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:KECCAK256,P2:KECCAK256,S3:POP,P3:POP,S4:STOP,P4:STOP", 0, TestName = "Callbacks_ordered_mid_code_opcode")]
    [TestCase("00", "S0:STOP,P0:STOP", 0, TestName = "Callbacks_ordered_explicit_stop")]
    [TestCase("5f5ff3", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:RETURN,P2:RETURN", 0, TestName = "Callbacks_ordered_explicit_return")]
    // REVERT faults from SetOperationStack, so its marker lands between step and postStep;
    // every other failure faults from EndInstructionTrace, i.e. after postStep.
    [TestCase("5f5ffd", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:REVERT,F2:REVERT,P2:REVERT", 1, TestName = "Callbacks_ordered_explicit_revert")]
    [TestCase("5fff", "S0:PUSH0,P0:PUSH0,S1:SELFDESTRUCT,P1:SELFDESTRUCT", 0, TestName = "Callbacks_ordered_explicit_self_destruct")]
    [TestCase("5f5f0a00", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:EXP,P2:EXP,S3:STOP,P3:STOP", 0, TestName = "Callbacks_ordered_exp_zero_exponent")]
    // As in Geth, an opcode that fails before it runs reports the error from step and calls no fault.
    [TestCase("20", "S0:KECCAK256(stack underflow (0 <=> 2)),P0:KECCAK256", 0, TestName = "Callbacks_ordered_stack_underflow")]
    [TestCase("0a", "S0:EXP(stack underflow (0 <=> 2)),P0:EXP", 0, TestName = "Callbacks_ordered_exp_stack_underflow")]
    [TestCase("5e", "S0:MCOPY(stack underflow (0 <=> 3)),P0:MCOPY", 0, TestName = "Callbacks_ordered_mcopy_stack_underflow")]
    [TestCase("a2", "S0:LOG2(stack underflow (0 <=> 4)),P0:LOG2", 0, TestName = "Callbacks_ordered_log2_stack_underflow")]
    [TestCase("f5", "S0:CREATE2(stack underflow (0 <=> 4)),P0:CREATE2", 0, TestName = "Callbacks_ordered_create2_stack_underflow")]
    [TestCase("5f5f5ff5", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:PUSH0,P2:PUSH0,S3:CREATE2(stack underflow (3 <=> 4)),P3:CREATE2", 0, TestName = "Callbacks_ordered_create2_one_item_short")]
    [TestCase("ff", "S0:SELFDESTRUCT(stack underflow (0 <=> 1)),P0:SELFDESTRUCT", 0, TestName = "Callbacks_ordered_self_destruct_stack_underflow")]
    [TestCase("63ffffffff5f20", "S0:PUSH4,P0:PUSH4,S5:PUSH0,P5:PUSH0,S6:KECCAK256(out of gas),P6:KECCAK256", 0, TestName = "Callbacks_ordered_out_of_gas")]
    [TestCase("63ffffffff51", "S0:PUSH4,P0:PUSH4,S5:MLOAD(out of gas),P5:MLOAD", 0, TestName = "Callbacks_ordered_memory_out_of_gas")]
    [TestCase("63ffffffff5f5f5e", "S0:PUSH4,P0:PUSH4,S5:PUSH0,P5:PUSH0,S6:PUSH0,P6:PUSH0,S7:MCOPY(out of gas),P7:MCOPY", 0, TestName = "Callbacks_ordered_mcopy_out_of_gas")]
    [TestCase("5f5f63ffffffff5fa2", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:PUSH4,P2:PUSH4,S7:PUSH0,P7:PUSH0,S8:LOG2(out of gas),P8:LOG2", 0, TestName = "Callbacks_ordered_log2_out_of_gas")]
    [TestCase("5f600163ffffffff5ff5", "S0:PUSH0,P0:PUSH0,S1:PUSH1,P1:PUSH1,S3:PUSH4,P3:PUSH4,S8:PUSH0,P8:PUSH0,S9:CREATE2(out of gas),P9:CREATE2", 0, TestName = "Callbacks_ordered_create2_out_of_gas")]
    // The memory expansion leaves too little gas for the cold beneficiary, then for the new account.
    [TestCase("5f62029a3f5361beefff", "S0:PUSH0,P0:PUSH0,S1:PUSH3,P1:PUSH3,S5:MSTORE8,P5:MSTORE8,S6:PUSH2,P6:PUSH2,S9:SELFDESTRUCT(out of gas: out of gas),P9:SELFDESTRUCT", 0, TestName = "Callbacks_ordered_self_destruct_cold_access_out_of_gas")]
    [TestCase("5f620270ff5361beefff", "S0:PUSH0,P0:PUSH0,S1:PUSH3,P1:PUSH3,S5:MSTORE8,P5:MSTORE8,S6:PUSH2,P6:PUSH2,S9:SELFDESTRUCT(out of gas),P9:SELFDESTRUCT", 0, TestName = "Callbacks_ordered_self_destruct_new_account_out_of_gas")]
    [TestCase("5f5f57", "S0:PUSH0,P0:PUSH0,S1:PUSH0,P1:PUSH0,S2:JUMPI,P2:JUMPI,S3:STOP,P3:STOP", 0, TestName = "Callbacks_ordered_jumpi_falls_off_code")]
    [TestCase("fe", "S0:INVALID,P0:INVALID,F0:INVALID", 1, TestName = "Callbacks_ordered_invalid_opcode")]
    [TestCase("0f", "S0:opcode 0xf not defined,P0:opcode 0xf not defined,F0:opcode 0xf not defined", 1, TestName = "Callbacks_ordered_undefined_opcode")]
    public void Step_post_step_and_fault_callbacks_are_ordered(string codeHex, string sequence, int faults)
    {
        string userTracer = @"{
                    sequence: [],
                    faults: 0,
                    step: function(log, db) { this.sequence.push('S' + log.getPC() + ':' + log.op.toString() + (log.getError() ? '(' + log.getError() + ')' : '')) },
                    postStep: function(log, db) { this.sequence.push('P' + log.getPC() + ':' + log.op.toString()) },
                    fault: function(log, db) { this.sequence.push('F' + log.getPC() + ':' + log.op.toString()); this.faults++ },
                    result: function(ctx, db) { return this.sequence.join(',') + '|' + this.faults }
                }";

        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
            GetTracer(userTracer),
            Bytes.FromHexString(codeHex),
            MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        AssertResult(traces, $"{sequence}|{faults}");
    }

    [Test]
    public void Self_destruct_post_step_reports_the_charge_beyond_its_static_cost()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { },
                postStep: function(log) { if (log.op.toNumber() === 0xff) this.events.push("postStep:" + log.getCost()); },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        // A cold beneficiary that does not exist adds 2600 and 25000 to the static 5000.
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(userTracer), Bytes.FromHexString("61beefff"), MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { "postStep:32600" });
    }

    [Test]
    public void Js_traces_simple_filter()
    {
        string userTracer = @"{
                                retVal: [],
                                step: function(log, db) { this.retVal.push(log.getPC() + ':' + log.op.toString()) },
                                fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log)) },
                                result: function(ctx, db) { return this.retVal }
                            }";
        ;

        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "0:PUSH32", "33:PUSH1", "35:MSTORE", "36:PUSH32", "69:PUSH1", "71:MSTORE", "72:STOP" };
        AssertResult(traces, expectedStrings);
    }

    [Test]
    public void filter_with_conditionals()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        if (log.op.toNumber() == 0x60) {
                            this.retVal.push(log.getPC() + ': PUSH1');
                        } else if (log.op.toNumber() == 0x52) {
                            this.retVal.push(log.getPC() + ': MSTORE');
                        }
                    },
                    fault: function(log, db) { this.retVal.push('FAULT: ' + JSON.stringify(log)); },
                    result: function(ctx, db) { return this.retVal; }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "33: PUSH1", "35: MSTORE", "69: PUSH1", "71: MSTORE" };
        AssertResult(traces, expectedStrings);
    }

    [Test]
    public void storage_information()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        if (log.op.toNumber() == 0x55)
                            this.retVal.push(log.getPC() + ': SSTORE ' + log.stack.peek(0).toString(16));
                        if (log.op.toNumber() == 0x54)
                            this.retVal.push(log.getPC() + ': SLOAD ' + log.stack.peek(0).toString(16));
                        if (log.op.toNumber() == 0x00)
                            this.retVal.push(log.getPC() + ': STOP ' + log.stack.peek(0).toString(16) + ' <- ' + log.stack.peek(1).toString(16));
                    },
                    fault: function(log, db) {
                        this.retVal.push('FAULT: ' + JSON.stringify(log));
                    },
                    result: function(ctx, db) {
                        return this.retVal;
                    }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                SStore_double(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "35: SSTORE 0", "71: SSTORE 20", "107: SLOAD 0", "108: STOP a01234 <- a01234" };
        AssertResult(traces, expectedStrings);
    }

    [Test]
    public void getState_reads_live_slot_by_raw_key()
    {
        string userTracer = @"{
                    retVal: [],
                    step: function(log, db) {
                        if (log.op.toNumber() == 0x00) {
                            let a = log.contract.getAddress();
                            this.retVal.push(toHex(db.getState(a, toWord('0'))));
                            this.retVal.push(toHex(db.getState(a, toWord('20'))));
                        }
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) {
                        return this.retVal;
                    }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                SStore_double(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "0x" + SampleHexData1.PadLeft(64, '0'), "0x" + SampleHexData2.PadLeft(64, '0') };
        AssertResult(traces, expectedStrings);
    }

    [Test]
    public void operation_results()
    {
        string userTracer = """
                            {
                                retVal: [],
                                afterSload: false,
                                step: function(log, db) {
                                    if (this.afterSload) {
                                            this.retVal.push("Result: " + log.stack.peek(0).toString(16));
                                        this.afterSload = false;
                                    }
                                    if (log.op.toNumber() == 0x54) {
                                            this.retVal.push(log.getPC() + " SLOAD " + log.stack.peek(0).toString(16));
                                        this.afterSload = true;
                                    }
                                    if (log.op.toNumber() == 0x55)
                                        this.retVal.push(log.getPC() + " SSTORE " + log.stack.peek(0).toString(16) + " <- " + log.stack.peek(1).toString(16));
                                },
                                fault: function(log, db) {
                                    this.retVal.push("FAULT: " + JSON.stringify(log));
                                },
                                result: function(ctx, db) {
                                    return this.retVal;
                                }
                            }
                            """;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                SStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "68 SSTORE 1 <- a01234", "104 SLOAD 1", "Result: a01234" };
        AssertResult(traces, expectedStrings);
    }

    [Test]
    public void calls_btn_contracts()
    {
        string userTracer = """
                            {
                                retVal: [],
                                afterSload: false,
                                callStack: [],
                                byte2Hex: function(byte) {
                                    if (byte < 0x10) {
                                        return "0" + byte.toString(16);
                                    }
                                    return byte.toString(16);
                                },
                                array2Hex: function(arr) {
                                    var retVal = "";
                                    for (var i=0; i<arr.length; i++) {
                                        retVal += this.byte2Hex(arr[i]);
                                    }
                                    return retVal;
                                },
                                getAddr: function(log) {
                                    return this.array2Hex(log.contract.getAddress());
                                },
                                step: function(log, db) {
                                    var opcode = log.op.toNumber();
                                    // SLOAD
                                    if (opcode == 0x54) {
                                        this.retVal.push(log.getPC() + ": SLOAD " +
                                            this.getAddr(log) + ":" +
                                            log.stack.peek(0).toString(16));
                                        this.afterSload = true;
                                    }
                                    // SLOAD Result
                                    if (this.afterSload) {
                                        this.retVal.push("Result: " +
                                            log.stack.peek(0).toString(16));
                                        this.afterSload = false;
                                    }
                                    // SSTORE
                                    if (opcode == 0x55) {
                                        this.retVal.push(log.getPC() + ": SSTORE " +
                                            this.getAddr(log) + ":" +
                                            log.stack.peek(0).toString(16) + " <- " +
                                            log.stack.peek(1).toString(16));
                                    }
                                    // End of step

                                },
                                fault: function(log, db) {
                                    this.retVal.push("FAULT: " + JSON.stringify(log));
                                },
                                result: function(ctx, db) {
                                    return this.retVal;
                            }
                        }
                        """;

        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                SStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        string[] expectedStrings = { "68: SSTORE 942921b14f1b1c385cd7e0cc2ef7abe5598c8358:1 <- a01234", "104: SLOAD 942921b14f1b1c385cd7e0cc2ef7abe5598c8358:1", "Result: 1" };
        AssertResult(traces, expectedStrings);
    }

    [Test]
    public void noop_tracer_legacy([Values("noopTracer_legacy", "noopTracerLegacy")] string name)
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(name),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        AssertResult(traces, new { });
    }

    [Test]
    public void opcount_tracer()
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer("opcountTracer"),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        AssertResult(traces, 7);
    }

    [Test]
    public void unigram_tracer()
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer("unigramTracer"),
                MStore(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();
        Assert.That(ResultJson(traces), Is.EqualTo("{\"PUSH32\":2,\"PUSH1\":2,\"MSTORE\":2,\"STOP\":1}"));
    }

    [Test]
    public void prestate_tracer([Values("prestateTracer_legacy", "prestateTracerLegacy")] string name)
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(name),
                NestedCalls(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        Assert.That(JsonSerializer.Serialize(traces.CustomTracerResult?.Value), Is.EqualTo("{\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\":{\"balance\":\"0x56bc75e2d63100000\",\"nonce\":0,\"code\":\"0x60006000600060007376e68a8696537e4141926f3e528733af9e237d6961c350f400\",\"storage\":{}},\"0x76e68a8696537e4141926f3e528733af9e237d69\":{\"balance\":\"0xde0b6b3a7640000\",\"nonce\":0,\"code\":\"0x7f7f000000000000000000000000000000000000000000000000000000000000006000527f0060005260036000f30000000000000000000000000000000000000000000000602052602960006000f000\",\"storage\":{}},\"0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3\":{\"balance\":\"0x0\",\"nonce\":0,\"code\":\"0x\",\"storage\":{}},\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\":{\"balance\":\"0x56bc75e2d63100000\",\"nonce\":0,\"code\":\"0x\",\"storage\":{}}}"));
    }

    [Test]
    public void prestate_tracer_names_the_create2_address()
    {
        byte[] salt = Bytes.FromHexString(DistinctSalt);
        byte[] initCode = Prepare.EvmCode.ForInitOf(new byte[3]).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer("prestateTracer_legacy"),
                Prepare.EvmCode.Create2(initCode, salt, 0).Op(Instruction.POP).STOP().Done,
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        using JsonDocument result = JsonDocument.Parse(JsonSerializer.Serialize(traces.CustomTracerResult?.Value));
        string created = Key(ContractAddress.From(Recipient, salt, initCode));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.RootElement.EnumerateObject().Select(static account => account.Name),
                Is.EquivalentTo(new[] { Key(Sender), Key(Recipient), created }));
            Assert.That(result.RootElement.TryGetProperty(created, out JsonElement account) ? account.GetRawText() : null,
                Is.EqualTo("""{"balance":"0x0","nonce":0,"code":"0x","storage":{}}"""));
        }

        static string Key(Address address) => address.ToString().ToLowerInvariant();
    }

    [Test]
    public void call_tracer([Values("callTracer_legacy", "callTracerLegacy", "callTracerLegacy.js")] string name)
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(name),
                NestedCalls(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        Assert.That(JsonSerializer.Serialize(traces.CustomTracerResult?.Value), Is.EqualTo("{\"type\":\"CALL\",\"from\":\"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099\",\"to\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"value\":\"0x1\",\"gas\":\"0x186a0\",\"gasUsed\":\"0xdbd1\",\"input\":\"0x\",\"output\":\"0x\",\"calls\":[{\"type\":\"DELEGATECALL\",\"from\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"to\":\"0x76e68a8696537e4141926f3e528733af9e237d69\",\"gas\":\"0xc350\",\"gasUsed\":\"0x7f8f\",\"input\":\"0x\",\"output\":\"0x\",\"calls\":[{\"type\":\"CREATE\",\"from\":\"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358\",\"to\":\"0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3\",\"value\":\"0x0\",\"gas\":\"0x4513\",\"gasUsed\":\"0x26a\",\"input\":\"0x7f000000000000000000000000000000000000000000000000000000000000000060005260036000f3\",\"output\":\"0x000000\"}]}]}"));
    }

    [Test]
    public void _4byte_tracer_legacy([Values("4byteTracer_legacy", "4byteTracerLegacy")] string name)
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(name),
                CallWithInput(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        Assert.That(JsonSerializer.Serialize(traces.CustomTracerResult?.Value), Is.EqualTo("{\"0x00000000-1\":2,\"0x00000000-2\":1}"));
    }

    [Test]
    public void multiple_prestate_tracer([Values(10)] int count)
    {
        for (int i = 0; i < count; i++)
        {
            calls_btn_contracts();
        }
    }

    private static byte[] MStore() => Prepare.EvmCode
                .PushData(SampleHexData1.PadLeft(64, '0'))
                .PushData(0)
                .Op(Instruction.MSTORE)
                .PushData(SampleHexData2.PadLeft(64, '0'))
                .PushData(32)
                .Op(Instruction.MSTORE)
                .Op(Instruction.STOP)
                .Done;

    private static byte[] SStore_double() => Prepare.EvmCode
            .PushData(SampleHexData1.PadLeft(64, '0'))
            .PushData(0)
            .Op(Instruction.SSTORE)
            .PushData(SampleHexData2.PadLeft(64, '0'))
            .PushData(32)
            .Op(Instruction.SSTORE)
            .PushData(SampleHexData1.PadLeft(64, '0'))
            .PushData(0)
            .Op(Instruction.SLOAD)
            .Op(Instruction.STOP)
            .Done;

    private static byte[] SStore() => Prepare.EvmCode
            .PushData(SampleHexData2.PadLeft(64, '0'))
            .PushData(SampleHexData1.PadLeft(64, '0'))
            .PushData(UInt256.One)
            .Op(Instruction.SSTORE)
            .PushData(SampleHexData1.PadLeft(64, '0'))
            .PushData(UInt256.One)
            .Op(Instruction.SLOAD)
            .Op(Instruction.STOP)
            .Done;

    private byte[] NestedCalls()
    {
        byte[] deployedCode = new byte[3];

        byte[] initCode = Prepare.EvmCode
            .ForInitOf(deployedCode)
            .Done;

        byte[] createCode = Prepare.EvmCode
            .Create(initCode, 0)
            .Op(Instruction.STOP)
            .Done;

        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, createCode, Spec);
        return Prepare.EvmCode
            .DelegateCall(TestItem.AddressC, 50000)
            .Op(Instruction.STOP)
            .Done;
    }

    private byte[] CallWithInput()
    {
        byte[] input = new byte[5];
        byte[] input2 = new byte[6];

        return Prepare.EvmCode
            .CallWithInput(TestItem.AddressC, 50000, input)
            .CallWithInput(TestItem.AddressC, 50000, input)
            .CallWithInput(TestItem.AddressC, 50000, input2)
            .Done;
    }

    [Test]
    public void complex_tracer()
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(ComplexTracer),
                [],
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        TestContext.Out.WriteLine(GetEthereumJsonSerializer().Serialize(traces.CustomTracerResult));
    }

    [Test]
    public void complex_tracer_nested_call()
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(ComplexTracer),
                NestedCalls(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        TestContext.Out.WriteLine(GetEthereumJsonSerializer().Serialize(traces.CustomTracerResult));
    }

    [Test]
    public void Tracer_objects_can_be_stringified()
    {
        const string userTracer = """
            {
                retVal: [],
                step: function(log, db) { if (this.retVal.length === 0) this.retVal.push(JSON.stringify(log)); },
                enter: function(frame) { this.retVal.push(JSON.stringify(frame)); },
                exit: function(result) { this.retVal.push(JSON.stringify(result)); },
                fault: function(log, db) { },
                result: function(ctx, db) { this.retVal.push(Object.keys(JSON.parse(JSON.stringify(ctx))).join()); return this.retVal; }
            }
            """;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(
                GetTracer(userTracer),
                NestedCalls(),
                MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace traces = tracer.BuildResult().First();

        Assert.That(JsonSerializer.Serialize(traces.CustomTracerResult?.Value), Is.EqualTo(
            """["{\"op\":{},\"stack\":{},\"memory\":{},\"contract\":{}}","{}","{}","{}","{}","type,from,to,coinbase,input,gas,gasUsed,gasPrice,value,block,output,blockHash,txIndex,txHash"]"""));
    }

    [Test]
    public void Completed_results_keep_big_integer_values_after_repeated_disposal()
    {
        const string valueTracer = """
            {
                fault: function(log, db) { },
                result: function(ctx, db) { return { value: ctx.value.add(1).toString(), bytes: toHex(toWord('1')) }; }
            }
            """;

        for (int i = 0; i < 3; i++)
        {
            using Engine engine = new(Shanghai.Instance);
            using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState),
                new Context { Value = UInt256.MaxValue }, GethTraceOptions.Default with { Tracer = valueTracer });
            using GethLikeTxTrace trace = tracer.BuildResult();
            tracer.Dispose();
            tracer.Dispose();

            AssertResult(trace, new
            {
                value = "115792089237316195423570985008687907853269984665640564039457584007913129639936",
                bytes = "0x0000000000000000000000000000000000000000000000000000000000000001"
            });
        }
    }

    [Test]
    public void Result_failure_does_not_prevent_the_next_trace_from_using_host_helpers()
    {
        const string failingTracer = "{ fault: function() { }, result: function() { throw new Error('result failed'); } }";
        using (GethLikeBlockJavaScriptTracer tracer = GetTracer(failingTracer))
        {
            Assert.That(() => ExecuteBlock(tracer, MStore()), Throws.TypeOf<InvalidDataException>()
                .With.Message.EqualTo("Error: result failed in server-side tracer function 'result'")
                .And.InnerException.InstanceOf<ScriptEngineException>());
        }

        const string recoveringTracer = "{ fault: function() { }, result: function() { return toHex(toWord('1')); } }";
        using GethLikeBlockJavaScriptTracer recovered = ExecuteBlock(GetTracer(recoveringTracer), MStore());
        using GethLikeTxTrace trace = recovered.BuildResult().First();

        AssertResult(trace, "0x0000000000000000000000000000000000000000000000000000000000000001");
    }

    [Test]
    public void Block_trace_gives_every_transaction_a_fresh_script_scope()
    {
        const string countingTracer = @"{
                    step: function(log, db) { },
                    fault: function(log, db) { },
                    result: function(ctx, db) { globalThis.traced = (globalThis.traced || 0) + 1; return globalThis.traced; }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteTwoTransactionBlock(GetTracer(countingTracer));

        string[] results = ResultJsons(tracer.BuildResult());

        Assert.That(results, Is.EqualTo(new[] { "1", "1" }));
    }

    [Test]
    public void Tracer_reused_across_block_traces_traces_every_block()
    {
        const string stepAndIndexTracer = @"{
                    steps: 0,
                    step: function(log, db) { this.steps++; },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return { steps: this.steps, txIndex: ctx.txIndex }; }
                }";
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(stepAndIndexTracer);

        for (int block = 0; block < 2; block++)
        {
            ExecuteTwoTransactionBlock(tracer);

            Assert.That(ResultJsons(tracer.BuildResult()),
                Is.EqualTo(new[] { """{"steps":7,"txIndex":0}""", """{"steps":7,"txIndex":1}""" }), $"block {block}");
        }
    }

    [Test]
    public void Disposing_one_transaction_trace_keeps_the_sibling_result_readable()
    {
        using GethLikeBlockJavaScriptTracer tracer = ExecuteTwoTransactionBlock(GetTracer(StepCountingTracer));
        GethLikeTxTrace[] traces = tracer.BuildResult().ToArray();

        traces[0].Dispose();
        using GethLikeTxTrace survivor = traces[1];

        Assert.That(GetEthereumJsonSerializer().Serialize(survivor.CustomTracerResult), Is.EqualTo("""{"steps":7}"""));
    }

    [Test]
    [NonParallelizable]
    public void Heap_limit_violation_fails_the_trace_and_later_traces_recover()
    {
        Action hoardingTrace = () =>
        {
            using GethLikeBlockJavaScriptTracer tracer = GetTracer(HoardingTracer);
            ExecuteBlock(tracer, PushPopSequence(400));
        };

        Assert.That(hoardingTrace, Throws.InstanceOf(typeof(IScriptEngineException)));

        using GethLikeBlockJavaScriptTracer recovered = ExecuteBlock(GetTracer(StepCountingTracer), MStore());
        using GethLikeTxTrace trace = recovered.BuildResult().First();

        Assert.That(GetEthereumJsonSerializer().Serialize(trace.CustomTracerResult), Is.EqualTo("""{"steps":7}"""));
    }

    [Test]
    public void Block_trace_does_not_carry_a_failed_transaction_error_into_the_next()
    {
        const string errorTracer = @"{
                    step: function(log, db) { },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return ctx.error === undefined ? 'none' : 'error'; }
                }";
        byte[] failingCode = Prepare.EvmCode.Op(Instruction.REVERT).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteTwoTransactionBlock(GetTracer(errorTracer), failingCode, MStore());

        string[] results = ResultJsons(tracer.BuildResult());

        Assert.That(results, Is.EqualTo(new[] { "\"error\"", "\"none\"" }));
    }

    [Test]
    public void Creation_output_survives_code_deposit_failure(
        [Values("root", "root-no-hooks", "CREATE", "CREATE2", "CREATE-no-hooks", "CREATE2-no-hooks")] string kind,
        [Values("prefix", "size", "deposit", "success", "revert", "return-oog", "execution-oog", "empty")] string outcome,
        [Values(0, 37)] int offset, [Values] bool callFromInit)
    {
        int length = outcome switch { "size" => 24577, "deposit" => 1024, "return-oog" => 1_000_000, "empty" => 0, _ => 2 };
        byte firstByte = outcome == "prefix" ? (byte)0xEF : (byte)0x42;
        byte[] initCode = outcome == "execution-oog"
            ? Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done
            : Prepare.EvmCode.PushData(firstByte).PushData(offset).Op(Instruction.MSTORE8)
                .PushData(length).PushData(offset).Op(outcome == "revert" ? Instruction.REVERT : Instruction.RETURN).Done;
        if (callFromInit)
        {
            byte[] calledCode = Prepare.EvmCode.PushData(0x43).PushData(0).Op(Instruction.MSTORE8)
                .PushData(1).PushData(0).Op(Instruction.RETURN).Done;
            TestState.CreateAccount(TestItem.AddressC, 0);
            TestState.InsertCode(TestItem.AddressC, calledCode, Spec);
            byte[] prefix = Prepare.EvmCode.Call(TestItem.AddressC, 10000).Op(Instruction.POP).Done;
            if (outcome == "execution-oog")
                initCode = Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(prefix.Length).Op(Instruction.JUMP).Done;
            initCode = [.. prefix, .. initCode];
        }
        ulong gasLimit = outcome == "size" ? 6_000_000UL : 100_000UL;
        bool root = kind.StartsWith("root", StringComparison.Ordinal);
        bool hasHooks = !kind.EndsWith("-no-hooks", StringComparison.Ordinal);
        (Block block, Transaction transaction) = root
            ? PrepareInitTx(MainnetSpecProvider.CancunActivation, gasLimit, initCode)
            : PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit, (kind is "CREATE" or "CREATE-no-hooks"
                ? Prepare.EvmCode.Create(initCode, 0)
                : Prepare.EvmCode.Create2(initCode, new byte[32], 0)).STOP().Done);
        string hooks = !hasHooks ? "" : """
            enter:function(){},
            exit:function(result){this.exits.push({output:toHex(result.getOutput()),error:result.getError() || null});},
            """;
        string script = "{exits:[]," + hooks + """
            fault:function(){},
            result:function(ctx){return {output:toHex(ctx.output),error:ctx.error || null,exits:this.exits};}}
            """;
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(script);
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        using JsonDocument result = JsonDocument.Parse(ResultJson(trace));
        JsonElement value = result.RootElement;
        byte[] expectedOutput = outcome is "return-oog" or "execution-oog" ? [] : new byte[length];
        if (expectedOutput.Length > 0) expectedOutput[0] = firstByte;
        string? expectedError = outcome switch
        {
            "prefix" => "invalid code: must not begin with 0xef",
            "size" => "max code size exceeded: code size 24577 limit 24576",
            "deposit" => "contract creation code storage out of gas",
            "revert" => "execution reverted",
            "return-oog" or "execution-oog" => "out of gas",
            _ => null
        };
        JsonElement exits = value.GetProperty("exits");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Bytes.FromHexString(value.GetProperty("output").GetString()!), Is.EqualTo(root ? expectedOutput : Array.Empty<byte>()), "ctx.output");
            Assert.That(value.GetProperty("error").GetString(), Is.EqualTo(root ? expectedError : null), "ctx.error");
            Assert.That(exits.GetArrayLength(), Is.EqualTo(hasHooks ? (root ? 0 : 1) + (callFromInit ? 1 : 0) : 0), "exit count");
        }
        if (callFromInit && hasHooks)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exits[0].GetProperty("output").GetString(), Is.EqualTo("0x43"), "nested call output");
                Assert.That(exits[0].GetProperty("error").GetString(), Is.Null, "nested call error");
            }
        }
        if (!root && hasHooks)
        {
            JsonElement frame = exits[exits.GetArrayLength() - 1];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Bytes.FromHexString(frame.GetProperty("output").GetString()!), Is.EqualTo(expectedOutput), "frameResult.getOutput()");
                Assert.That(frame.GetProperty("error").GetString(), Is.EqualTo(expectedError), "frameResult.getError()");
            }
        }
    }

    [Test]
    public void Top_level_precompile_failure_sets_ctx_error_without_fault()
    {
        const string faultTracer = @"{
                    events: [],
                    fault: function(log, db) { this.events.push('fault:' + log.op.toString()); },
                    result: function(ctx, db) { this.events.push('error:' + ctx.error); return this.events; }
                }";
        const ulong gasLimit = 21050UL;
        Transaction precompileCall = Build.A.Transaction
            .WithGasLimit(gasLimit)
            .WithGasPrice(1)
            .To(Sha256Precompile.Address)
            .SignedAndResolved(SenderKey)
            .TestObject;
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit, transaction: precompileCall);
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(faultTracer);

        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();

        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new[] { "error:out of gas" });
    }

    [TestCase(false, 100000UL, "enter:SELFDESTRUCT:0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358:0x000000000000000000000000000000000000dead:0x:0:100000000000000000000|exit:SELFDESTRUCT:0:0x:undefined")]
    // The new-account charge for the dead beneficiary runs SELFDESTRUCT out of gas, so no frame is reported.
    [TestCase(false, 40000UL, "")]
    [TestCase(true, 100000UL, "enter:CALL|enter:SELFDESTRUCT:0x76e68a8696537e4141926f3e528733af9e237d69:0x000000000000000000000000000000000000dead:0x:0:1000000000000000000|exit:SELFDESTRUCT:0:0x:undefined|exit:CALL")]
    public void Self_destruct_is_reported_as_an_enter_exit_frame(bool nested, ulong gasLimit, string expected)
    {
        const string frameTracer = @"{
                    events: [],
                    types: [],
                    enter: function(frame) {
                        this.types.push(frame.getType());
                        this.events.push(frame.getType() !== 'SELFDESTRUCT' ? 'enter:' + frame.getType() : 'enter:' + frame.getType() + ':' + toHex(frame.getFrom())
                            + ':' + toHex(frame.getTo()) + ':' + toHex(frame.getInput()) + ':' + frame.getGas() + ':' + frame.getValue());
                    },
                    exit: function(result) {
                        var type = this.types.pop();
                        this.events.push(type !== 'SELFDESTRUCT' ? 'exit:' + type : 'exit:' + type + ':' + result.getGasUsed()
                            + ':' + toHex(result.getOutput()) + ':' + result.getError());
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.events.join('|'); }
                }";
        Address beneficiary = new("0x000000000000000000000000000000000000dead");
        byte[] selfDestruct = Prepare.EvmCode.PushData(beneficiary).Op(Instruction.SELFDESTRUCT).Done;
        byte[] code = selfDestruct;
        if (nested)
        {
            TestState.CreateAccount(TestItem.AddressC, 1.Ether);
            TestState.InsertCode(TestItem.AddressC, selfDestruct, Spec);
            code = Prepare.EvmCode.Call(TestItem.AddressC, 50000).Op(Instruction.STOP).Done;
        }

        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit, code);
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(frameTracer);
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();

        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, expected);
    }

    [Test]
    public void Ctx_coinbase_is_the_block_beneficiary()
    {
        const string coinbaseTracer = @"{
                    fault: function(log, db) { },
                    result: function(ctx, db) {
                        var coinbase = (ctx.coinbase instanceof Uint8Array) + ':' + toHex(ctx.coinbase);
                        ctx.coinbase[0] = 0xff;
                        return coinbase;
                    }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteTwoTransactionBlock(GetTracer(coinbaseTracer));

        string expected = JsonSerializer.Serialize($"true:{Miner}");
        Assert.That(ResultJsons(tracer.BuildResult()), Is.EqualTo(new[] { expected, expected }));
    }

    [TestCase("5b600056", null, "out of gas")]
    [TestCase("600056", null, "invalid jump destination")]
    [TestCase(null, 2, "out of gas")]
    [TestCase("5b5f600056", null, "stack limit reached 1024 (1023)", 100_000UL)]
    [TestCase("5f5ffd", null, "execution reverted", 100_000UL)]
    [TestCase("602a5f5360015ffd", null, "execution reverted", 100_000UL)]
    // The decoded reason must not replace the VM error, even when it names another exception.
    [TestCase("6308c379a0600052602060205260086040527f4f75744f664761730000000000000000000000000000000000000000000000006060526064601cfd",
        null, "execution reverted", 100_000UL)]
    public void Failed_transaction_reports_geth_error_text_in_ctx_error(string? code, int? precompile, string expected, ulong gasLimit = 21050UL)
    {
        const string errorTracer = @"{
                    step: function(log, db) { },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return ctx.error; }
                }";
        Transaction? precompileCall = precompile is null ? null : Build.A.Transaction
            .WithGasLimit(gasLimit)
            .WithGasPrice(1)
            .To(Address.FromNumber((uint)precompile.Value))
            .SignedAndResolved(SenderKey)
            .TestObject;
        (Block block, Transaction transaction) = PrepareTx(MainnetSpecProvider.CancunActivation, gasLimit,
            code is null ? null : Bytes.FromHexString(code), transaction: precompileCall);
        using GethLikeBlockJavaScriptTracer tracer = GetTracer(errorTracer);

        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, transaction);
        tracer.EndBlockTrace();

        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, expected);
    }

    [TestCase(Instruction.INVALID, "invalid opcode: INVALID")]
    [TestCase(Instruction.JUMP, "invalid jump destination")]
    public void Child_revert_does_not_replace_the_root_halt_in_ctx_error(Instruction halt, string expected)
    {
        const string errorTracer = """
            {
                errors: [],
                enter: function(frame) { },
                exit: function(frame) { this.errors.push(frame.getError()); },
                fault: function(log) { },
                result: function(ctx) { return [ctx.error, this.errors]; }
            }
            """;
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString("5f5ffd"), Spec);
        byte[] code = Prepare.EvmCode.Call(TestItem.AddressC, 10000).Op(Instruction.POP).PushData(0).Op(halt).Done;
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(errorTracer), code, MainnetSpecProvider.CancunActivation);
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        AssertResult(trace, new object[] { expected, new[] { "execution reverted" } });
    }

    [Test]
    [NonParallelizable]
    public void Heap_limit_violation_still_trips_after_an_earlier_transaction_re_armed_it()
    {
        Action hoardingSecondTransaction = () =>
        {
            using GethLikeBlockJavaScriptTracer tracer = GetTracer(HoardingTracer);
            ExecuteTwoTransactionBlock(tracer, MStore(), PushPopSequence(400));
        };

        Assert.That(hoardingSecondTransaction, Throws.InstanceOf(typeof(IScriptEngineException)));
    }

    [Test]
    public void Rendered_result_respects_the_response_serializer_depth_limit()
    {
        const string nestedTracer = @"{
                    step: function(log, db) { },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return { a: { b: { c: { d: 1 } } } }; }
                }";
        using GethLikeBlockJavaScriptTracer tracer = ExecuteBlock(GetTracer(nestedTracer), MStore());
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        JsonSerializerOptions shallow = new(EthereumJsonSerializer.JsonOptions) { MaxDepth = 3 };

        Assert.That(() => JsonSerializer.Serialize(trace.CustomTracerResult, shallow), Throws.InstanceOf<JsonException>());
    }

    private static string DepthError(int maxDepth) => $"JavaScript tracer result exceeds the maximum depth of {maxDepth} (possibly cyclic)";

    private static IEnumerable<TestCaseData> DeepResultCases()
    {
        (string Name, string Body, string? Expected)[] cases =
        [
            ("object_2000", ChainScript("obj", 2000, "scalar"), ExpectedChain("obj", 2000, "scalar")),
            ("object_4096", ChainScript("obj", 4096, "scalar"), ExpectedChain("obj", 4096, "scalar")),
            ("array_4096", ChainScript("arr", 4096, "scalar"), ExpectedChain("arr", 4096, "scalar")),
            ("mixed_4096", ChainScript("mix", 4096, "scalar"), ExpectedChain("mix", 4096, "scalar")),
            ("empty_end_4096", ChainScript("mix", 4096, "empty"), ExpectedChain("mix", 4096, "empty")),
            ("object_4097", ChainScript("obj", 4097, "scalar"), null),
            ("empty_end_4097", ChainScript("mix", 4097, "empty"), null),
            ("array_5000", ChainScript("arr", 5000, "scalar"), null),
            ("cyclic_object", "var o = {}; o.self = o; return o;", null),
            ("cyclic_object_after_scalars", "var o = {n: 1, s: 'x', z: null, t: true, d: 0.1, l: 3000000000, w: bigInt('2')}; o.self = o; return o;", null),
            ("cyclic_array", "var a = []; a.push(a); return a;", null),
            ("mutual_cycle", "var a = {}; var b = [a]; a.b = b; return a;", null),
        ];
        foreach ((string name, string body, string? expected) in cases)
        {
            foreach (bool capture in new[] { true, false })
            {
                yield return new TestCaseData(body, expected, capture)
                    .SetName($"{nameof(Deep_javascript_results_render_or_fail_cleanly)}_{name}_{(capture ? "captured" : "thrown")}");
            }
        }
    }

    [TestCaseSource(nameof(DeepResultCases))]
    public void Deep_javascript_results_render_or_fail_cleanly(string resultBody, string? expected, bool capture) =>
        // A thread-pool thread, as an RPC request has: the failure being fixed depended on its stack.
        Task.Run(() =>
        {
            NumberConversion original = ForcedNumberConversion.Value;
            ForcedNumberConversion.Value = NumberConversion.Decimal;
            try
            {
                using (GethLikeJavaScriptTxTracer tracer = CreateResultTracer(resultBody, capture))
                {
                    if (expected is null && !capture)
                    {
                        JavaScriptTraceFailure failure = Assert.Throws<JavaScriptTraceFailure>(() => tracer.BuildResult())!;
                        Assert.That(failure.Message, Is.EqualTo(DepthError(EthereumJsonSerializer.DefaultMaxDepth)));
                    }
                    else
                    {
                        using GethLikeTxTrace trace = tracer.BuildResult();
                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(trace.TraceError, expected is null ? Is.EqualTo(DepthError(EthereumJsonSerializer.DefaultMaxDepth)) : Is.Null);
                            Assert.That(trace.CustomTracerResult, expected is null ? Is.Null : Is.Not.Null);
                        }

                        if (expected is not null)
                        {
                            string json = ResultJson(trace);
                            Assert.That(json, Is.EqualTo(expected));
                            AssertValidJson(json, EthereumJsonSerializer.DefaultMaxDepth);
                        }
                    }

                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(Engine.CurrentEngine, Is.Null, "the engine must be released on every path");
                        Assert.That(ForcedNumberConversion.Value, Is.EqualTo(NumberConversion.Decimal), "the number format must be restored on every path");
                    }
                }

                using GethLikeJavaScriptTxTracer next = CreateResultTracer("return {after: [1, 'x', {deep: {er: null}}]};", capture);
                using GethLikeTxTrace after = next.BuildResult();
                Assert.That(ResultJson(after), Is.EqualTo("""{"after":[1,"x",{"deep":{"er":null}}]}"""));
            }
            finally
            {
                ForcedNumberConversion.Value = original;
            }
        }).GetAwaiter().GetResult();

    private static readonly JsonSerializerOptions MaxDepth0 = new(EthereumJsonSerializer.JsonOptions) { MaxDepth = 0 };
    private static readonly JsonSerializerOptions MaxDepth3 = new(EthereumJsonSerializer.JsonOptions) { MaxDepth = 3 };
    private static readonly JsonSerializerOptions MaxDepth4 = new(EthereumJsonSerializer.JsonOptions) { MaxDepth = 4 };

    private static IEnumerable<TestCaseData> DepthBoundaryCases()
    {
        foreach (int maxDepth in new[] { 3, 4 })
        {
            foreach (string shape in new[] { "obj", "arr", "mix" })
            {
                foreach (string end in shape == "obj" ? new[] { "scalar", "empty", "view", "wrapper", "null" } : new[] { "scalar", "empty" })
                {
                    for (int containers = maxDepth - 1; containers <= maxDepth + 1; containers++)
                    {
                        yield return new TestCaseData(maxDepth, shape, end, containers, false, containers <= maxDepth)
                            .SetName($"{nameof(Javascript_result_depth_limit_counts_open_objects_and_arrays)}_max{maxDepth}_{shape}_{end}_{containers}");
                    }
                }
            }
        }

        // MaxDepth 0 stands for the serializer default of 64.
        foreach (int containers in new[] { 64, 65 })
        {
            yield return new TestCaseData(0, "obj", "scalar", containers, false, containers <= 64)
                .SetName($"{nameof(Javascript_result_depth_limit_counts_open_objects_and_arrays)}_max0_obj_scalar_{containers}");
        }

        // The limit counts the writer's depth, so a script value written inside a host array has one level less.
        foreach (int containers in new[] { 2, 3 })
        {
            yield return new TestCaseData(3, "obj", "scalar", containers, true, containers <= 2)
                .SetName($"{nameof(Javascript_result_depth_limit_counts_open_objects_and_arrays)}_max3_in_host_array_{containers}");
        }
    }

    [TestCaseSource(nameof(DepthBoundaryCases))]
    public void Javascript_result_depth_limit_counts_open_objects_and_arrays(int maxDepth, string shape, string end, int containers, bool inHostArray, bool accepted)
    {
        JsonSerializerOptions options = maxDepth switch { 0 => MaxDepth0, 3 => MaxDepth3, _ => MaxDepth4 };
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result: function() {" + ChainScript(shape, containers, end) + "}}");
        object result = tracer.result();
        object root = inHostArray ? new[] { result } : result;

        if (accepted)
        {
            string expected = ExpectedChain(shape, containers, end);
            Assert.That(JsonSerializer.Serialize(root, options), Is.EqualTo(inHostArray ? "[" + expected + "]" : expected));
        }
        else
        {
            Assert.That(() => JsonSerializer.Serialize(root, options),
                Throws.InstanceOf<JsonException>().With.Message.EqualTo(DepthError(maxDepth == 0 ? 64 : maxDepth)));
        }
    }

    private const string InHostListsResult = "var v = {x: 1}; for (var i = 0; i < COUNT; i++) { var h = host(); h.Add(v); v = h; } return v;";
    private const string InTurnWithHostListsResult = "var v = {x: 1}; for (var i = 0; i < COUNT; i++) { var h = host(); h.Add(v); v = {h: h}; } return v;";

    [TestCase(InHostListsResult, 16, "[", "]")]
    [TestCase(InTurnWithHostListsResult, 16, """{"h":[""", "]}")]
    public void Javascript_result_script_value_inside_host_values_up_to_the_limit_is_written(string resultBody, int count, string open, string close)
    {
        using Engine engine = new(Shanghai.Instance);
        object result = HostValueResult(engine, resultBody.Replace("COUNT", count.ToString(CultureInfo.InvariantCulture)));

        string expected = string.Concat(Enumerable.Repeat(open, count)) + """{"x":1}""" + string.Concat(Enumerable.Repeat(close, count));
        Assert.That(JsonSerializer.Serialize(result, ReflectionOptions(JsonNumberHandling.Strict)), Is.EqualTo(expected));
    }

    [Test]
    public void Javascript_result_host_value_deep_inside_script_arrays_is_written()
    {
        using Engine engine = new(Shanghai.Instance);
        object result = HostValueResult(engine, "var h = host(); h.Add({x: 1}); var v = {h: h}; for (var i = 0; i < 4000; i++) { v = [v]; } return v;");

        string expected = string.Concat(Enumerable.Repeat("[", 4000)) + """{"h":[{"x":1}]}""" + string.Concat(Enumerable.Repeat("]", 4000));
        Assert.That(JsonSerializer.Serialize(result, ReflectionOptions(JsonNumberHandling.Strict)), Is.EqualTo(expected));
    }

    [TestCase("var v = {x: 1}; for (var i = 0; i < 17; i++) { var h = host(); h.Add(v); v = h; } return v;")]
    [TestCase("var v = {x: 1}; for (var i = 0; i < 17; i++) { var h = host(); h.Add(v); v = {h: h}; } return v;")]
    [TestCase("var o = {}; var h = host(); h.Add(o); o.h = h; return o;")]
    [TestCase("var a = []; var h = host(); h.Add(a); a.push(h); return a;")]
    public void Javascript_result_script_value_inside_too_many_host_values_is_rejected(string resultBody)
    {
        using Engine engine = new(Shanghai.Instance);
        object result = HostValueResult(engine, resultBody);

        Assert.That(() => JsonSerializer.Serialize(result, ReflectionOptions(JsonNumberHandling.Strict)),
            Throws.TypeOf<JavaScriptResultDepthException>()
                .With.Message.EqualTo("JavaScript tracer result holds a script value inside more than 16 nested host values (possibly cyclic)"));
    }

    [Test]
    public void Javascript_result_host_value_limit_holds_after_a_deep_result()
    {
        JsonSerializerOptions options = ReflectionOptions(JsonNumberHandling.Strict);
        using Engine engine = new(Shanghai.Instance);
        object deep = HostValueResult(engine, "var h = host(); h.Add({x: 1}); var v = {h: h}; for (var i = 0; i < 4000; i++) { v = [v]; } return v;");
        object inHostLists = HostValueResult(engine, "var v = {x: 1}; for (var i = 0; i < 17; i++) { var h = host(); h.Add(v); v = h; } return v;");

        JsonSerializer.Serialize(deep, options);

        Assert.That(() => JsonSerializer.Serialize(inHostLists, options), Throws.TypeOf<JavaScriptResultDepthException>());
    }

    [Test]
    public void Javascript_result_host_value_limit_holds_after_a_rejected_result()
    {
        JsonSerializerOptions options = ReflectionOptions(JsonNumberHandling.Strict);
        using Engine engine = new(Shanghai.Instance);
        object rejected = HostValueResult(engine, InTurnWithHostListsResult.Replace("COUNT", "17"));
        object inHostLists = HostValueResult(engine, InHostListsResult.Replace("COUNT", "17"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => JsonSerializer.Serialize(rejected, options), Throws.TypeOf<JavaScriptResultDepthException>());
            Assert.That(() => JsonSerializer.Serialize(inHostLists, options), Throws.TypeOf<JavaScriptResultDepthException>());
        }
    }

    private const string HostExceptionData = "function data() { try { toAddress('zz'); } catch (e) { return e.hostException.Data; } }";

    private const string HostDataChain = "var v = data(); for (var i = 1; i < COUNT; i++) { var d = data(); d.Add('k', v); v = d; } return v;";

    private const string ScriptInHostData = "var v = {x: 1}; for (var i = 0; i < COUNT; i++) { var d = data(); d.Add('k', v); v = d; } return v;";

    [Test]
    public void Javascript_result_script_value_in_exception_data_at_the_limit_is_written([Values] bool capture)
    {
        using GethLikeJavaScriptTxTracer tracer = CreateResultTracer(HostExceptionData + " " + ScriptInHostData.Replace("COUNT", "16"), capture);
        using GethLikeTxTrace trace = tracer.BuildResult();

        Assert.That(ResultJson(trace), Is.EqualTo(string.Concat(Enumerable.Repeat("{\"k\":", 16)) + """{"x":1}""" + new string('}', 16)));
    }

    [Test]
    public void Javascript_result_host_value_at_the_depth_limit_is_written([Values] bool capture) =>
        Task.Run(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = CreateResultTracer(HostExceptionData + " " + HostDataChain.Replace("COUNT", "256"), capture);
            using GethLikeTxTrace trace = tracer.BuildResult();

            Assert.That(ResultJson(trace), Is.EqualTo(string.Concat(Enumerable.Repeat("{\"k\":", 255)) + "{}" + new string('}', 255)));
        }).GetAwaiter().GetResult();

    [TestCase("var d = data(); d.Add('k', d); return d;")]
    [TestCase("var v = data(); for (var i = 1; i < 257; i++) { var d = data(); d.Add('k', v); v = d; } return v;")]
    [TestCase("var v = data(); for (var i = 1; i < 4000; i++) { var d = data(); d.Add('k', v); v = d; } return v;")]
    public void Javascript_result_nested_too_deep_in_host_values_fails_the_trace(string resultBody) =>
        AssertHostResultFailure(resultBody, DepthError(256));

    [Test]
    public void Javascript_result_script_value_in_too_many_exception_data_levels_fails_the_trace() =>
        AssertHostResultFailure(ScriptInHostData.Replace("COUNT", "17"),
            "JavaScript tracer result holds a script value inside more than 16 nested host values (possibly cyclic)");

    private void AssertHostResultFailure(string resultBody, string expectedError) =>
        Task.Run(() =>
        {
            using (GethLikeJavaScriptTxTracer tracer = CreateResultTracer(HostExceptionData + " " + resultBody, capture: false))
            {
                JavaScriptTraceFailure failure = Assert.Throws<JavaScriptTraceFailure>(() => tracer.BuildResult())!;
                Assert.That(failure.Message, Is.EqualTo(expectedError));
            }

            using GethLikeJavaScriptTxTracer captured = CreateResultTracer(HostExceptionData + " " + resultBody, capture: true);
            using GethLikeTxTrace trace = captured.BuildResult();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trace.TraceError, Is.EqualTo(expectedError));
                Assert.That(trace.CustomTracerResult, Is.Null);
            }
        }).GetAwaiter().GetResult();

    private static object HostValueResult(Engine engine, string resultBody)
    {
        Func<List<object>> host = static () => [];
        dynamic tracer = engine.CreateTracer("{result: function(host) {" + resultBody + "}}");
        return tracer.result(host);
    }

    // At the limit a script value is looked at before its depth is checked: one that is neither an object, an array nor a
    // view, or whose value getter throws, fails as it does anywhere else; the getter of any other property is not reached.
    [TestCase("{a: {a: {a: new ArrayBuffer(1)}}}", typeof(NotSupportedException), "Microsoft.ClearScript.V8.V8ScriptItem+V8ArrayBuffer")]
    [TestCase("[[[new ArrayBuffer(1)]]]", typeof(NotSupportedException), "Microsoft.ClearScript.V8.V8ScriptItem+V8ArrayBuffer")]
    [TestCase("{a: {a: {a: { get value() { throw new Error('value getter'); } }}}}", typeof(ScriptEngineException), "The V8 runtime cannot perform the requested operation because a script exception is pending")]
    [TestCase("{a: {a: {a: { get x() { throw new Error('getter'); } }}}}", typeof(JavaScriptResultDepthException), "JavaScript tracer result exceeds the maximum depth of 3 (possibly cyclic)")]
    public void Javascript_result_depth_limit_comes_after_the_value_kind(string expression, Type exception, string message)
    {
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result: function() { return " + expression + "; }}");
        object result = tracer.result();

        Assert.That(() => JsonSerializer.Serialize(result, MaxDepth3), Throws.TypeOf(exception).With.Message.StartWith(message));
    }

    [TestCase(JsonNumberHandling.Strict, "[[[1.5]]]")]
    [TestCase(JsonNumberHandling.WriteAsString, null)]
    public void Javascript_result_scalar_at_the_depth_limit_needs_strict_number_handling(JsonNumberHandling handling, string? expected)
    {
        // Other number handling is applied by the serializer only, which does not write a scalar inside the deepest container.
        JsonSerializerOptions options = ReflectionOptions(handling, maxDepth: 3);
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result: function() { return [[[1.5]]]; }}");
        object result = tracer.result();

        if (expected is not null) Assert.That(JsonSerializer.Serialize(result, options), Is.EqualTo(expected));
        else Assert.That(() => JsonSerializer.Serialize(result, options), Throws.TypeOf<JavaScriptResultDepthException>().With.Message.EqualTo(DepthError(3)));
    }

    [TestCase("({a: 1, b: 'x', c: true, d: false})", """{"a":1,"b":"x","c":true,"d":false}""")]
    [TestCase("[1, 'x', true, false]", """[1,"x",true,false]""")]
    [TestCase("[[], {}, [{}], {a: []}]", """[[],{},[{}],{"a":[]}]""")]
    [TestCase("({Outer: {Inner: {DUP1: 1}}, lower: [{PUSH1: 2}], mIxEd: {LOG2: [3]}})", """{"Outer":{"Inner":{"DUP1":1}},"lower":[{"PUSH1":2}],"mIxEd":{"LOG2":[3]}}""")]
    [TestCase("({b: 1, 2: 'x', a: 3, 1: 'y'})", """{"1":"y","2":"x","b":1,"a":3}""")]
    [TestCase("""({'a"b': 1, 'ł': 2, '': 3, 'tab\t': 4, '<&>': 5})""", """{"a\"b":1,"ł":2,"":3,"tab\t":4,"<&>":5}""")]
    [TestCase("null", "{}")]
    [TestCase("undefined", "{}")]
    [TestCase("({a: null})", """{"a":null}""")]
    [TestCase("({a: undefined, b: 1})", """{"b":1}""")]
    [TestCase("[null, 1]", "[null,1]")]
    [TestCase("[undefined, 1]", "[null,1]")]
    [TestCase("(function(){ var a = [1]; a[3] = 4; return a; })()", "[1,null,null,4]")]
    [TestCase("({value: 5, other: 1})", """{"value":5,"other":1}""")]
    [TestCase("({value: undefined, a: 1})", """{"a":1}""")]
    [TestCase("({error: undefined, a: 1})", """{"a":1}""")]
    [TestCase("({error: 'boom', a: 1})", """{"error":"boom","a":1}""")]
    [TestCase("[{value: undefined, a: 1}]", """[{"a":1}]""")]
    [TestCase("(function(){ var o = {value: undefined, get later(){ return 'value' in o; }}; return o; })()", """{"later":true}""")]
    [TestCase("42", "42")]
    [TestCase("-7", "-7")]
    [TestCase("2147483647", "2147483647")]
    [TestCase("3000000000", "3000000000")]
    [TestCase("[4294967296, -2147483648]", "[4294967296,-2147483648]")]
    [TestCase("9007199254740993", "9007199254740992")]
    [TestCase("1e21", "1E+21")]
    [TestCase("0.1", "0.1")]
    [TestCase("({z: -0})", """{"z":0}""")]
    [TestCase("[1e-7, 5e-324, 1.7976931348623157e308]", "[1e-7,5e-324,1.7976931348623157e+308]")]
    [TestCase("''", "\"\"")]
    [TestCase("new Uint8Array([1, 2, 3])", """{"0":1,"1":2,"2":3}""")]
    [TestCase("new Uint8Array([])", "{}")]
    [TestCase("new Uint8Array([7, 1, 255, 8]).subarray(1, 3)", """{"0":1,"1":255}""")]
    [TestCase("({a: new Uint8Array([1])})", """{"a":{"0":1}}""")]
    [TestCase("new Uint16Array([256, 1])", """{"0":256,"1":1}""")]
    [TestCase("new Int32Array([-1])", """{"0":-1}""")]
    [TestCase("new Float64Array([1.5])", """{"0":1.5}""")]
    [TestCase("new DataView(new Uint8Array([1, 2, 3]).buffer, 1)", "{}")]
    [TestCase("function(){}", "null")]
    [TestCase("(function(){ var f = function(){}; f.x = 1; return f; })()", "null")]
    [TestCase("({f: () => 1, a: 1})", """{"a":1}""")]
    [TestCase("new Date(0)", "\"1970-01-01T00:00:00.000Z\"")]
    [TestCase("({d: new Date(0)})", """{"d":"1970-01-01T00:00:00.000Z"}""")]
    [TestCase("/ab+c/g", "{}")]
    [TestCase("({toJSON: function(){ return 'J'; }, a: 1})", "\"J\"")]
    [TestCase("(function(){ var a = [1]; a.x = 2; return a; })()", "[1]")]
    [TestCase("({ get a() { return 1; }, b: 2 })", """{"a":1,"b":2}""")]
    [TestCase("(function(){ var o = { get a() { o.b = 2; return 1; }, b: 1 }; return o; })()", """{"a":1,"b":2}""")]
    [TestCase("(function(){ var s = {x: 1}; return {a: s, b: s}; })()", """{"a":{"x":1},"b":{"x":1}}""")]
    [TestCase("(function(){ var s = [1]; return [s, s]; })()", "[[1],[1]]")]
    [TestCase("(function(){ var s = {x: [1]}; var l = [s]; return {a: s, b: s, c: [l, l]}; })()", """{"a":{"x":[1]},"b":{"x":[1]},"c":[[{"x":[1]}],[{"x":[1]}]]}""")]
    [TestCase("[new Map([[1, 2]]), new Set([1]), new WeakMap(), Promise.resolve(1), new Error('e')]", "[{},{},{},{},{}]")]
    [TestCase("[Symbol('s'), {[Symbol('k')]: 1, a: 2}, {a: Symbol('v')}]", """[null,{"a":2},{}]""")]
    [TestCase("[new Number(1), new String('ab'), new Boolean(false)]", """[1,"ab",false]""")]
    [TestCase("(function(){ var o = Object.create(null); o.a = 1; return o; })()", """{"a":1}""")]
    [TestCase("Object.defineProperty({a: 1}, 'hidden', {value: 2, enumerable: false})", """{"a":1}""")]
    [TestCase("Object.create({inherited: 1})", "{}")]
    [TestCase("(function(){ class K { constructor(){ this.a = 1; } get g(){ return 2; } } return new K(); })()", """{"a":1}""")]
    [TestCase("new Proxy({a: 1}, {})", """{"a":1}""")]
    [TestCase("(function(){ return arguments; })(1, 2)", """{"0":1,"1":2}""")]
    [TestCase("Object.freeze({a: 1, value: undefined})", """{"a":1}""")]
    [TestCase("({value: {toString: function(){ return 'x'; }}})", """{"value":{}}""")]
    [TestCase("[-Infinity]", "[null]")]
    [TestCase("new Uint8Array([1, 2]).buffer", "{}")]
    [TestCase("({b: new Uint8Array([1, 2]).buffer})", """{"b":{}}""")]
    public void Javascript_result_rendering_keeps_its_bytes(string expression, string expected)
    {
        using GethLikeJavaScriptTxTracer tracer = CreateResultTracer("return " + expression + ";", capture: false);
        using GethLikeTxTrace trace = tracer.BuildResult();

        Assert.That(ResultJson(trace), Is.EqualTo(expected));
    }

    [Test]
    public void Javascript_result_rendering_keeps_escaped_and_multibyte_strings()
    {
        // Escapes are spelled with a separate backslash so the sources stay plain ASCII apart from the multibyte letters.
        const string U = @"\" + "u";
        using GethLikeJavaScriptTxTracer tracer = CreateResultTracer(
            "return ['q\"b\\\\s/\\n\\t" + U + "0001<>&\\'" + U + "2028', 'zażółć ' + String.fromCodePoint(0x1F984) + ' 日本', String.fromCharCode(0xD800) + 'x'];",
            capture: false);
        using GethLikeTxTrace trace = tracer.BuildResult();

        Assert.That(ResultJson(trace), Is.EqualTo(
            "[\"q\\\"b\\\\s/\\n\\t" + U + "0001<>&'\u2028\",\"zażółć " + char.ConvertFromUtf32(0x1F984) + " 日本\",\"" + U + "d800x\"]"));
    }

    [Test]
    public void Javascript_result_rendering_keeps_long_strings()
    {
        using GethLikeJavaScriptTxTracer tracer = CreateResultTracer("return ['ab'.repeat(50000), '\"\\n'.repeat(20000)];", capture: false);
        using GethLikeTxTrace trace = tracer.BuildResult();

        Assert.That(ResultJson(trace), Is.EqualTo("[\"" + string.Concat(Enumerable.Repeat("ab", 50000)) + "\",\"" + string.Concat(Enumerable.Repeat("\\\"\\n", 20000)) + "\"]"));
    }

    [TestCase("NaN", typeof(InvalidDataException), "json: unsupported value: NaN")]
    [TestCase("({ get a() { throw new Error('getter boom'); } })", typeof(InvalidDataException), "Error: getter boom")]
    [TestCase("[{ get a() { throw new Error('nested getter boom'); } }]", typeof(InvalidDataException), "Error: nested getter boom")]
    [TestCase("({value: 5n})", typeof(InvalidDataException), "TypeError: Do not know how to serialize a BigInt")]
    [TestCase("({value: 5n, other: 1})", typeof(InvalidDataException), "TypeError: Do not know how to serialize a BigInt")]
    [TestCase("({other: 1, value: 5n})", typeof(InvalidDataException), "TypeError: Do not know how to serialize a BigInt")]
    [TestCase("({x: {value: 5n, other: {deep: 1}}})", typeof(InvalidDataException), "TypeError: Do not know how to serialize a BigInt")]
    [TestCase("({value: -123456789012345678901234567890n})", typeof(InvalidDataException), "TypeError: Do not know how to serialize a BigInt")]
    public void Javascript_result_rendering_keeps_its_failures(string expression, Type exception, string message)
    {
        using GethLikeJavaScriptTxTracer tracer = CreateResultTracer("return " + expression + ";", capture: false);

        Assert.That(() => tracer.BuildResult(), Throws.TypeOf(exception).With.Message.EqualTo(message));
    }

    private static IEnumerable<TestCaseData> ScalarNumberHandlingCases()
    {
        object?[] values = ["x", 1, 3000000000L, 0.1, double.NaN, 1.5f, float.NaN, float.NegativeInfinity, true, new System.Numerics.BigInteger(-5), null];
        // Every combination of the three flags; reading from strings changes no output, but makes the handling non-strict.
        for (int handling = 0; handling <= 7; handling++)
        {
            for (int i = 0; i < values.Length; i++)
            {
                yield return new TestCaseData((JsonNumberHandling)handling, values[i])
                    .SetName($"{nameof(Javascript_result_scalars_keep_the_serializer_number_handling)}_handling{handling}_{values[i]?.GetType().Name ?? "null"}_{i}");
            }
        }
    }

    [TestCaseSource(nameof(ScalarNumberHandlingCases))]
    public void Javascript_result_scalars_keep_the_serializer_number_handling(JsonNumberHandling handling, object? value)
    {
        JsonSerializerOptions options = ReflectionOptions(handling);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Render(ScriptArrayOf(value)), Is.EqualTo(Render(new List<object?> { value })));
            Assert.That(Render(ScriptObjectOf(("p", value))), Is.EqualTo(Render(new Dictionary<string, object?> { ["p"] = value })));
        }

        string Render(object root)
        {
            try
            {
                return JsonSerializer.Serialize(root, options);
            }
            catch (Exception exception)
            {
                return $"{exception.GetType()}: {exception.Message}";
            }
        }
    }

    // One value of each scalar type the walk can write with its converter, as ClearScript passes them. The serializer's
    // default options have no converter for BigInteger and write its properties, so rows with those options leave it out.
    private static readonly object?[] ScriptScalars = ["x", 1, 3000000000L, 0.1, 1.5f, true, new System.Numerics.BigInteger(-5), null];
    private static readonly object?[] ScriptScalarsWithoutBigInteger = ["x", 1, 3000000000L, 0.1, 1.5f, true, null];

    // The expected bytes are those the serializer writes for a scalar inside an IList<object> (array items) and as a
    // value serialized on its own (property values).
    [TestCase(JsonNumberHandling.Strict, false,
        """["x",1,3000000000,0.1,1.5,true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":1.5,"f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.AllowReadingFromString, false,
        """["x",1,3000000000,0.1,1.5,true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":1.5,"f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.WriteAsString, false,
        """["x",1,3000000000,0.1,"1.5",true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":"1.5","f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString, false,
        """["x",1,3000000000,0.1,"1.5",true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":"1.5","f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals, false,
        """["x",1,3000000000,0.1,1.5,true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":1.5,"f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString, false,
        """["x",1,3000000000,0.1,1.5,true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":1.5,"f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.WriteAsString, false,
        """["x",1,3000000000,0.1,"1.5",true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":"1.5","f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString, false,
        """["x",1,3000000000,0.1,"1.5",true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":"1.5","f":true,"g":"-5","h":null}""")]
    [TestCase(JsonNumberHandling.Strict, true,
        """["x",1,3000000000,0.1,1.5,true,null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":1.5,"f":true,"g":null}""")]
    [TestCase(JsonNumberHandling.WriteAsString, true,
        """["x","1","3000000000","0.1","1.5",true,null]""", """{"a":"x","b":"1","c":"3000000000","d":"0.1","e":"1.5","f":true,"g":null}""")]
    public void Javascript_result_scalars_render_under_each_number_handling(JsonNumberHandling handling, bool defaultOptions, string inArray, string asProperties) =>
        AssertScalarsRender(defaultOptions ? DefaultOptions(handling) : ReflectionOptions(handling), defaultOptions ? ScriptScalarsWithoutBigInteger : ScriptScalars, inArray, asProperties);

    [TestCase(JsonNumberHandling.Strict, "ArgumentException", "ArgumentException")]
    [TestCase(JsonNumberHandling.AllowReadingFromString, "ArgumentException", "ArgumentException")]
    [TestCase(JsonNumberHandling.WriteAsString, """["NaN","-Infinity"]""", """{"a":"NaN","b":"-Infinity"}""")]
    [TestCase(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString, """["NaN","-Infinity"]""", """{"a":"NaN","b":"-Infinity"}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals, """["NaN","-Infinity"]""", """{"a":"NaN","b":"-Infinity"}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString, """["NaN","-Infinity"]""", """{"a":"NaN","b":"-Infinity"}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.WriteAsString, """["NaN","-Infinity"]""", """{"a":"NaN","b":"-Infinity"}""")]
    [TestCase(JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString, """["NaN","-Infinity"]""", """{"a":"NaN","b":"-Infinity"}""")]
    public void Javascript_result_named_floats_render_under_each_number_handling(JsonNumberHandling handling, string inArray, string asProperties) =>
        AssertScalarsRender(ReflectionOptions(handling), [float.NaN, float.NegativeInfinity], inArray, asProperties);

    // Number handling set on a type applies to a property value, which the serializer writes with a call of its own,
    // but not to an array item, which it writes as part of the list.
    [TestCase(typeof(float), false,
        """["x",1,3000000000,0.1,1.5,true,"-5",null]""", """{"a":"x","b":1,"c":3000000000,"d":0.1,"e":"1.5","f":true,"g":"-5","h":null}""")]
    [TestCase(typeof(double), true,
        """["x",1,3000000000,0.1,1.5,true,null]""", """{"a":"x","b":1,"c":3000000000,"d":"0.1","e":1.5,"f":true,"g":null}""")]
    public void Javascript_result_number_handling_set_on_a_scalar_type_applies_to_property_values(Type type, bool defaultOptions, string inArray, string asProperties)
    {
        JsonSerializerOptions options = defaultOptions ? DefaultOptions(JsonNumberHandling.Strict) : ReflectionOptions(JsonNumberHandling.Strict);
        options.TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { info => { if (info.Type == type) info.NumberHandling = JsonNumberHandling.WriteAsString; } }
        };
        AssertScalarsRender(options, defaultOptions ? ScriptScalarsWithoutBigInteger : ScriptScalars, inArray, asProperties);
    }

    [TestCase(true,
        """["base String",1,3000000000,0.1,"base Single","base Boolean","-5",null]""",
        """{"a":"base String","b":1,"c":3000000000,"d":0.1,"e":"base Single","f":"base Boolean","g":"-5","h":null}""")]
    [TestCase(false,
        """["typed String",1,3000000000,0.1,"typed Single","typed Boolean","-5",null]""",
        """{"a":"typed String","b":1,"c":3000000000,"d":0.1,"e":"typed Single","f":"typed Boolean","g":"-5","h":null}""")]
    public void Javascript_result_scalars_use_the_converters_registered_for_their_type_or_a_base_type(bool baseType, string inArray, string asProperties)
    {
        JsonSerializerOptions options = ReflectionOptions(JsonNumberHandling.Strict);
        JsonConverter[] converters = baseType ? [new BaseTypeConverter()] : [new TypedConverter<string>(), new TypedConverter<bool>(), new TypedConverter<float>()];
        foreach (JsonConverter converter in converters)
        {
            options.Converters.Insert(0, converter);
        }

        AssertScalarsRender(options, ScriptScalars, inArray, asProperties);
    }

    [TestCase("[[['x', 1, 3000000000, 0.1, true, null]]]", """[[["x",1,3000000000,0.1,true,null]]]""")]
    [TestCase("({a: {a: {s: 'x', i: 1, l: 3000000000, d: 0.1, b: true, z: null}}})", """{"a":{"a":{"s":"x","i":1,"l":3000000000,"d":0.1,"b":true,"z":null}}}""")]
    public void Javascript_result_scalars_render_inside_the_deepest_container_with_the_tracer_options(string expression, string expected)
    {
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result: function() { return " + expression + "; }}");
        object result = tracer.result();

        Assert.That(SerializeWithRawNumbers(result, MaxDepth3), Is.EqualTo(expected));
    }

    /// <summary>
    /// Renders <paramref name="values"/> as the items of a script array and as the properties <c>a</c>, <c>b</c>, ... of a
    /// script object; a failure renders as the name of its exception.
    /// </summary>
    private static void AssertScalarsRender(JsonSerializerOptions options, object?[] values, string inArray, string asProperties)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Render(ScriptArrayOf(values)), Is.EqualTo(inArray));
            Assert.That(Render(ScriptObjectOf(values.Select(static (value, i) => (((char)('a' + i)).ToString(), value)).ToArray())), Is.EqualTo(asProperties));
        }

        string Render(object root)
        {
            try
            {
                return SerializeWithRawNumbers(root, options);
            }
            catch (Exception exception)
            {
                return exception.GetType().Name;
            }
        }
    }

    // Tracer results are rendered with raw numbers, which the Nethermind converter for long reads from the thread.
    private static string SerializeWithRawNumbers(object root, JsonSerializerOptions options)
    {
        NumberConversion original = ForcedNumberConversion.Value;
        ForcedNumberConversion.Value = NumberConversion.Raw;
        try
        {
            return JsonSerializer.Serialize(root, options);
        }
        finally
        {
            ForcedNumberConversion.Value = original;
        }
    }

    private static JsonSerializerOptions DefaultOptions(JsonNumberHandling handling) =>
        new() { NumberHandling = handling, Converters = { new JavaScriptObjectConverter() } };

    /// <summary>Writes the scalar types it accepts as the name of their type, from a converter declared for their base type.</summary>
    private sealed class BaseTypeConverter : JsonConverter<object>
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert == typeof(string) || typeToConvert == typeof(bool) || typeToConvert == typeof(float);

        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options) => writer.WriteStringValue("base " + value.GetType().Name);
    }

    private sealed class TypedConverter<T> : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => writer.WriteStringValue("typed " + typeof(T).Name);
    }

    [Test]
    public void Javascript_result_walk_disposes_the_open_enumerators_when_it_fails()
    {
        List<TrackingEnumerator> opened = [];
        IJavaScriptObject root = FakeObject(FakeObject(FakeObject(FakeObject(null))));
        using Utf8JsonWriter writer = new(Stream.Null);

        Assert.That(() => new JavaScriptObjectConverter().Write(writer, root, MaxDepth3),
            Throws.InstanceOf<JsonException>().With.Message.EqualTo(DepthError(3)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened, Has.Count.EqualTo(3));
            Assert.That(opened.Select(static enumerator => enumerator.Disposed), Is.All.True);
        }

        IJavaScriptObject FakeObject(IJavaScriptObject? child) => TrackedFakeObject(opened, child);
    }

    [Test]
    public void Javascript_result_walk_disposes_each_enumerator_it_finishes()
    {
        List<TrackingEnumerator> opened = [];
        IJavaScriptObject root = FakeObject(FakeObject(FakeObject(null)));
        using MemoryStream output = new();
        using (Utf8JsonWriter writer = new(output))
        {
            new JavaScriptObjectConverter().Write(writer, root, MaxDepth3);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Encoding.UTF8.GetString(output.ToArray()), Is.EqualTo("""{"a":{"a":{}}}"""));
            Assert.That(opened, Has.Count.EqualTo(3));
            Assert.That(opened.Select(static enumerator => enumerator.Disposed), Is.All.True);
        }

        IJavaScriptObject FakeObject(IJavaScriptObject? child) => TrackedFakeObject(opened, child);
    }

    /// <summary>A fake script object holding <paramref name="child"/> as <c>a</c>, recording each enumerator it hands out.</summary>
    private static IJavaScriptObject TrackedFakeObject(List<TrackingEnumerator> opened, IJavaScriptObject? child)
    {
        object fake = Substitute.For([typeof(IJavaScriptObject), typeof(IDictionary<string, object>)], []);
        ((IDictionary<string, object>)fake).GetEnumerator().Returns(_ =>
        {
            TrackingEnumerator enumerator = new(child);
            opened.Add(enumerator);
            return enumerator;
        });
        return (IJavaScriptObject)fake;
    }

    [Test]
    public void Javascript_result_interrupted_while_rendering_reports_the_interruption([Values] bool capture)
    {
        using Engine engine = new(Shanghai.Instance);
        Action interrupt = engine.Interrupt;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(action){globalThis.interruptForTest=action;}}"))
            installer.InvokeMethod("install", interrupt);
        // The getter runs while the result is rendered, as the trace timeout can fire then; the cycle after it reaches the depth limit.
        using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), GethTraceOptions.Default with
        {
            Tracer = "{fault: function() {}, result: function() { var o = {}; o.self = o; return {get first() { interruptForTest(); return 1; }, rest: o}; }}",
            CaptureJavaScriptErrors = capture
        });

        Assert.That(() => tracer.BuildResult(), Throws.TypeOf<ScriptInterruptedException>());
    }

    [Test]
    public void Shared_deadline_interrupts_an_executing_js_callback([Values] bool cloneOptions)
    {
        ManualTimeProvider clock = new();
        using GethTraceDeadline deadline = new(clock: clock);
        IWorldState state = Substitute.For<IWorldState>();
        state.GetNonce(Arg.Any<Address>()).Returns(_ =>
        {
            deadline.Start(TimeSpan.Zero);
            Assert.That(deadline.Expired, Is.False);
            clock.AdvanceAndFireDueTimers(TimeSpan.Zero);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(deadline.Expired, Is.True);
                Assert.That(deadline.Token.IsCancellationRequested, Is.True);
            }
            return 0UL;
        });
        GethTraceDeadlineScope cancellation = new();
        GethTraceOptions options = new()
        {
            DeadlineScope = cancellation,
            Tracer = "{fault:function(){},result:function(ctx,db){db.getNonce('0x0000000000000000000000000000000000000001');for(var i=0;i<100000;i++){}return {};}}"
        };
        if (cloneOptions) options = options with { DisableStack = true };
        cancellation.Current = deadline;
        using Engine engine = new(Cancun.Instance);
        using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(state), new Context(), options);
        Assert.That(() => tracer.BuildResult(), Throws.TypeOf<GethTraceDeadlineException>().With.Message.EqualTo("execution timeout"));
        Assert.That(deadline.Expired, Is.True);
    }

    [Test]
    public void Already_cancelled_execution_does_not_construct_js_tracer()
    {
        using CancellationTokenSource external = new();
        external.Cancel();
        using Engine engine = new(Cancun.Instance);
        OperationCanceledException failure = Assert.Throws<OperationCanceledException>(() => new GethLikeJavaScriptTxTracer(
            engine, new Db(Substitute.For<IWorldState>()), new Context(), new GethTraceOptions
            {
                ExecutionCancellationToken = external.Token,
                Tracer = "(()=>{throw Error('must not execute');})()"
            }))!;
        Assert.That(failure.CancellationToken, Is.EqualTo(external.Token));
    }

    [TestCase("{fault:function(){}}")]
    [TestCase("{fault:function(){},result:function(){return {};},setup:function(){throw Error('setup failed');}}")]
    public void Failed_js_construction_releases_external_cancellation_registration(string script)
    {
        using CancellationTokenSource external = new();
        using Engine engine = new(Cancun.Instance);
        Assert.That(() => new GethLikeJavaScriptTxTracer(engine, new Db(Substitute.For<IWorldState>()), new Context(), new GethTraceOptions
        {
            ExecutionCancellationToken = external.Token,
            Tracer = script
        }), script == "{fault:function(){}}" ? Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("trace object must expose a function result()") : Throws.InstanceOf<Exception>());
        external.Cancel();
        Assert.That(() => engine.CreateTracer("{fault:function(){},result:function(){return {};}}"), Throws.Nothing);
    }

    [Test]
    public void Javascript_request_cancellation_interrupts_a_busy_tracer(
        [Values("expression", "setup", "result", "nested", "render")] string phase, [Values] bool capture)
    {
        using CancellationTokenSource request = new();
        using Engine engine = new(Shanghai.Instance);
        // While the result renders, a getter cancels the request and returns; the cycle after it then reaches the depth limit,
        // which reports the interruption. A busy getter that V8 stops is reported as a pending script exception instead.
        Action entered = phase == "render" ? request.Cancel : () => request.CancelAfter(150);
        using ScriptObject spin = (ScriptObject)((ScriptObject)engine.CreateTracer("{f: function() { var e = Date.now() + 20; while (Date.now() < e) {} }}")).GetProperty("f");
        Func<object> nested = () => spin.Invoke(false);
        bool caught = false;
        Action caughtNested = () => caught = true;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer(
            "{install:function(action, nested, caught){globalThis.enteredForTest=action;globalThis.nestedForTest=nested;globalThis.caughtForTest=caught;}}"))
            installer.InvokeMethod("install", entered, nested, caughtNested);
        // Every busy script ends on its own after 5 s, so a tracer the request cannot stop fails the bound instead of hanging.
        const string busy = "enteredForTest(); var end = Date.now() + 5000; while (Date.now() < end) {} throw new Error('escape');";
        string script = phase switch
        {
            "expression" => "{fault: function() {}, result: (function() {" + busy + "})()}",
            "setup" => "{fault: function() {}, result: function() { return 1; }, setup: function() {" + busy + "}}",
            "result" => "{fault: function() {}, result: function() {" + busy + "}}",
            // A host helper re-enters a 20 ms script; an interrupt there must end the whole script, not reach the catch.
            "nested" => "{fault: function() {}, result: function() { enteredForTest(); var end = Date.now() + 5000;"
                + " while (Date.now() < end) { try { nestedForTest(); } catch (e) { caughtForTest(); } } throw new Error('escape'); }}",
            _ => "{fault: function() {}, result: function() { var o = {}; o.self = o; return {get first() { enteredForTest(); return 1; }, rest: o}; }}"
        };
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = script,
            CaptureJavaScriptErrors = capture,
            ExecutionCancellationToken = request.Token,
            Timeout = TimeSpan.FromSeconds(30)
        };

        Stopwatch elapsed = Stopwatch.StartNew();
        OperationCanceledException failure = Assert.Throws<OperationCanceledException>(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), options);
            elapsed.Restart();
            using GethLikeTxTrace trace = tracer.BuildResult();
        })!;
        elapsed.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.CancellationToken, Is.EqualTo(request.Token));
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
            Assert.That(caught, Is.False);
        }
    }

    [Test]
    public void Javascript_result_is_not_rendered_after_the_request_is_cancelled([Values] bool capture)
    {
        using CancellationTokenSource request = new();
        using Engine engine = new(Shanghai.Instance);
        bool rendered = false;
        Action render = () => rendered = true;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(cancel, render){globalThis.cancelForTest=cancel;globalThis.renderedForTest=render;}}"))
            installer.InvokeMethod("install", (Action)request.Cancel, render);
        // The result hook cancels the request as its last call; the getter of what it returns runs only if it is rendered.
        using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), GethTraceOptions.Default with
        {
            Tracer = "{fault: function() {}, result: function() { var r = {get value() { renderedForTest(); return 1; }}; cancelForTest(); return r; }}",
            CaptureJavaScriptErrors = capture,
            ExecutionCancellationToken = request.Token
        });

        OperationCanceledException failure = Assert.Throws<OperationCanceledException>(() => tracer.BuildResult())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rendered, Is.False);
            Assert.That(failure.CancellationToken, Is.EqualTo(request.Token));
        }
    }

    [Test]
    public void Javascript_request_cancelled_while_the_hook_check_throws_is_reported_as_cancellation([Values] bool capture)
    {
        using CancellationTokenSource request = new();
        using Engine engine = new(Shanghai.Instance);
        using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), GethTraceOptions.Default with
        {
            Tracer = "{fault: function() {}, result: function() { return 1; }, step: function() {}}",
            CaptureJavaScriptErrors = capture,
            ExecutionCancellationToken = request.Token,
            Timeout = TimeSpan.FromSeconds(30)
        });
        engine.Interrupt();
        // The hook check sits inside the handlers that classify it, so a request cancellation that becomes visible only
        // after the check has thrown is still reported as cancellation. The observer acts once, on this thread only.
        bool cancelledAtThrow = false;
        int owner = Environment.CurrentManagedThreadId;
        EventHandler<FirstChanceExceptionEventArgs> cancel = (_, args) =>
        {
            if (Environment.CurrentManagedThreadId != owner || cancelledAtThrow || args.Exception is not ScriptInterruptedException) return;
            cancelledAtThrow = true;
            request.Cancel();
        };
        AppDomain.CurrentDomain.FirstChanceException += cancel;
        Exception failure;
        try { failure = Assert.Catch(() => tracer.SetOperationStack(default))!; }
        finally { AppDomain.CurrentDomain.FirstChanceException -= cancel; }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelledAtThrow, Is.True);
            Assert.That(failure, Is.TypeOf<OperationCanceledException>());
            Assert.That((failure as OperationCanceledException)?.CancellationToken, Is.EqualTo(request.Token));
        }
    }

    [Test]
    public void Javascript_recorded_hook_failure_outlasts_the_trace_timeout()
    {
        using Engine engine = new(Shanghai.Instance);
        using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), GethTraceOptions.Default with
        {
            Tracer = "{fault: function() {}, result: function() { return 1; }, step: function() { throw new Error('first step failure'); }}",
            CaptureJavaScriptErrors = true,
            Timeout = TimeSpan.FromMilliseconds(200)
        });
        tracer.SetOperationStack(default);
        bool expired = WaitForInterrupt(engine);

        tracer.SetOperationStack(default);
        using GethLikeTxTrace trace = tracer.BuildResult();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expired, Is.True);
            Assert.That(trace.TraceError, Does.Contain("first step failure"));
        }
    }

    [Test]
    public void Javascript_interrupt_while_no_script_runs_stops_the_next_script(
        [Values("construction", "result", "trace timeout")] string before, [Values] bool capture)
    {
        using Engine engine = new(Shanghai.Instance);
        // V8 drops an interrupt that arrives while no script runs; the engine has to stop the script entered after it.
        const string busy = "var end = Date.now() + 5000; while (Date.now() < end) {} throw new Error('escape');";
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = before == "construction"
                ? "{fault: function() {}, result: (function() {" + busy + "})()}"
                : "{fault: function() {}, result: function() {" + busy + "}}",
            CaptureJavaScriptErrors = capture,
            Timeout = TimeSpan.FromMilliseconds(before == "trace timeout" ? 50 : 30_000)
        };

        if (before == "construction") engine.Interrupt();
        Stopwatch elapsed = Stopwatch.StartNew();
        Exception failure = Assert.Catch(() =>
        {
            using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), options);
            if (before == "result") engine.Interrupt();
            else if (before == "trace timeout") Thread.Sleep(250);
            elapsed.Restart();
            using GethLikeTxTrace trace = tracer.BuildResult();
        })!;
        elapsed.Stop();

        using (Assert.EnterMultipleScope())
        {
            if (before == "trace timeout")
                Assert.That(failure, Is.TypeOf<GethTraceDeadlineException>().With.Message.EqualTo("execution timeout"));
            else
                Assert.That(JavaScriptTraceFailure.IsInterruption(failure), Is.True, failure.ToString());
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
        }
    }

    [Test]
    public void Javascript_hook_does_not_start_after_the_trace_timeout([Values] bool capture)
    {
        using Engine engine = new(Shanghai.Instance);
        bool armed = false, busy = false;
        Func<bool> late = () => busy = armed;
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(late){globalThis.lateForTest=late;}}"))
            installer.InvokeMethod("install", late);
        // The warmed step hook turns busy only once the test has seen the trace timeout's interrupt reach the engine.
        using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), GethTraceOptions.Default with
        {
            Tracer = "{fault: function() {}, result: function() { return 1; },"
                + " step: function() { if (lateForTest()) { var end = Date.now() + 5000; while (Date.now() < end) {} throw new Error('escape'); } }}",
            CaptureJavaScriptErrors = capture,
            Timeout = TimeSpan.FromMilliseconds(150)
        });
        // On a slow runner the timeout can expire during the warm-up; the hook then refuses to start, as it should.
        try { for (int i = 0; i < 200; i++) tracer.SetOperationStack(default); }
        catch (GethTraceDeadlineException) { }
        bool expired = WaitForInterrupt(engine);
        armed = true;

        Exception failure = Assert.Catch(() => tracer.SetOperationStack(default))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expired, Is.True);
            Assert.That(busy, Is.False);
            Assert.That(failure, Is.TypeOf<GethTraceDeadlineException>().With.Message.EqualTo("execution timeout"));
        }
    }

    [Test]
    public void Engine_dispose_stops_interrupt_redelivery()
    {
        Engine engine = new(Shanghai.Instance);
        engine.Interrupt();
        Timer redelivery = RedeliveryTimer(engine)!;
        engine.Dispose();
        Assert.That(redelivery.Change(10, 10), Is.False);
    }

    [Test]
    public void Engine_interrupt_after_dispose_starts_no_redelivery()
    {
        Engine engine = new(Shanghai.Instance);
        engine.Dispose();
        using (Assert.EnterMultipleScope())
        {
            Assert.DoesNotThrow(engine.Interrupt);
            Assert.DoesNotThrow(engine.Interrupt);
            Assert.That(RedeliveryTimer(engine), Is.Null);
        }
    }

    [Test]
    public void Engine_repeated_interrupt_waits_for_the_delivery_gate()
    {
        // Interrupt delivery takes the gate that disposal also takes, so a delivery cannot run while the gate is held.
        Engine engine = new(Shanghai.Instance);
        Thread second = new(engine.Interrupt);
        bool started = false, finishedWhileHeld = false;
        try
        {
            engine.Interrupt();
            using (InterruptGate(engine).EnterScope())
            {
                second.Start();
                started = true;
                finishedWhileHeld = second.Join(300);
            }
        }
        finally
        {
            if (started) second.Join();
            engine.Dispose();
        }
        Assert.That(finishedWhileHeld, Is.False);
    }

    private static Timer? RedeliveryTimer(Engine engine) =>
        (Timer?)typeof(Engine).GetField("_interruptRedelivery", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine);

    private static Lock InterruptGate(Engine engine) =>
        (Lock)typeof(Engine).GetField("_interruptGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;

    private static bool WaitForInterrupt(Engine engine) => SpinWait.SpinUntil(() =>
    {
        try { engine.ThrowIfInterrupted(); return false; }
        catch (ScriptInterruptedException) { return true; }
    }, TimeSpan.FromSeconds(5));

    [Test]
    public void Javascript_trace_timeout_interrupts_setup_or_result([Values] bool busyResult)
    {
        using Engine engine = new(Shanghai.Instance);
        using ManualResetEventSlim entered = new();
        using (ScriptObject installer = (ScriptObject)engine.CreateTracer("{install:function(enter){globalThis.enterForTest=enter;}}"))
            installer.InvokeMethod("install", (Action)entered.Set);

        // Signal once from the selected hook, then stay in JavaScript past the three-second assertion.
        const string busy = "var end = Date.now() + 5000; for (var first = true; Date.now() < end; first = false) { if (first) enterForTest(); } throw new Error('escape');";
        string script = busyResult
            ? "{fault: function() {}, result: function() {" + busy + "}}"
            : "{fault: function() {}, result: function() { return 7; }, setup: function() {" + busy + "}}";
        TimeSpan timeout = TimeSpan.FromMilliseconds(250);
        ManualTimeProvider clock = new();
        GethTraceOptions options = GethTraceOptions.Default with { Tracer = script, Timeout = timeout, DeadlineClock = clock };
        // Expiring the deadline before hook entry could satisfy the exception assertion without interrupting JS.
        // Deliver it off the script thread without depending on a free thread-pool worker.
        Thread deadline = new(() =>
        {
            if (entered.Wait(TimeSpan.FromSeconds(3))) clock.AdvanceAndFireDueTimers(timeout);
        });

        Stopwatch elapsed = Stopwatch.StartNew();
        deadline.Start();
        try
        {
            if (busyResult)
            {
                using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), options);
                Assert.That(() => tracer.BuildResult(), Throws.TypeOf<GethTraceDeadlineException>().With.Message.EqualTo("execution timeout"));
            }
            else
            {
                Assert.That(() =>
                {
                    using GethLikeJavaScriptTxTracer tracer = new(engine, new Db(TestState), new Context(), options);
                }, Throws.TypeOf<GethTraceDeadlineException>().With.Message.EqualTo("execution timeout"));
            }
        }
        finally
        {
            deadline.Join();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entered.IsSet, Is.True, "the selected hook must have entered its loop");
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
        }
    }

    [TestCase(2, true)]
    [TestCase(3, false)]
    public void Javascript_result_depth_limit_counts_undefined_in_an_array_as_an_object(int arrays, bool accepted)
    {
        using Engine engine = new(Shanghai.Instance);
        dynamic tracer = engine.CreateTracer("{result: function() { var v = [undefined]; for (var i = 1; i < " + arrays + "; i++) { v = [v]; } return v; }}");
        object result = tracer.result();

        // The serializer writes undefined in an array as an empty object, which takes a level of its own.
        if (accepted) Assert.That(JsonSerializer.Serialize(result, MaxDepth3), Is.EqualTo(new string('[', arrays) + "{}" + new string(']', arrays)));
        else Assert.That(() => JsonSerializer.Serialize(result, MaxDepth3), Throws.InstanceOf<JsonException>().With.Message.EqualTo(DepthError(3)));
    }

    private sealed class TrackingEnumerator(object? child) : IEnumerator<KeyValuePair<string, object>>
    {
        private bool _moved;

        public bool Disposed { get; private set; }

        public KeyValuePair<string, object> Current => new("a", child!);

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (child is null || _moved) return false;
            _moved = true;
            return true;
        }

        public void Reset() => _moved = false;

        public void Dispose() => Disposed = true;
    }

    // Reflection metadata, which production falls back to, so that float and BigInteger do not fail the metadata coverage check.
    private static JsonSerializerOptions ReflectionOptions(JsonNumberHandling handling, int maxDepth = EthereumJsonSerializer.DefaultMaxDepth) =>
        new(EthereumJsonSerializer.JsonOptions) { NumberHandling = handling, MaxDepth = maxDepth, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static IJavaScriptObject ScriptArrayOf(params object?[] items)
    {
        object fake = Substitute.For([typeof(IJavaScriptObject), typeof(IList<object>)], []);
        ((IEnumerable<object>)fake).GetEnumerator().Returns(_ => new List<object>(items!).GetEnumerator());
        return (IJavaScriptObject)fake;
    }

    private static IJavaScriptObject ScriptObjectOf(params (string Key, object? Value)[] properties)
    {
        object fake = Substitute.For([typeof(IJavaScriptObject), typeof(IDictionary<string, object>)], []);
        ((IDictionary<string, object>)fake).GetEnumerator().Returns(_ => properties.Select(static property => new KeyValuePair<string, object>(property.Key, property.Value!)).GetEnumerator());
        return (IJavaScriptObject)fake;
    }

    private GethLikeJavaScriptTxTracer CreateResultTracer(string resultBody, bool capture) =>
        new(new Engine(Shanghai.Instance), new Db(TestState), new Context(),
            GethTraceOptions.Default with { Tracer = "{fault: function() {}, result: function(ctx, db) {" + resultBody + "}}", CaptureJavaScriptErrors = capture });

    /// <summary>
    /// Script that returns <paramref name="containers"/> nested objects (<c>obj</c>), arrays (<c>arr</c>) or both in turn
    /// (<c>mix</c>, an object innermost). The innermost one holds 1 (<c>scalar</c>), a <c>{value: 1n}</c> wrapper written as
    /// a string (<c>wrapper</c>) or <c>null</c>, or is itself empty (<c>empty</c>) or a one-byte view (<c>view</c>).
    /// </summary>
    private static string ChainScript(string shape, int containers, string end)
    {
        (string start, int wraps) = end switch
        {
            "scalar" => ("1", containers),
            "wrapper" => ("{value: 1n}", containers),
            "null" => ("null", containers),
            "empty" => (shape == "arr" ? "[]" : "{}", containers - 1),
            "view" => ("new Uint8Array([1])", containers - 1),
            _ => throw new ArgumentOutOfRangeException(nameof(end))
        };
        string wrap = shape switch
        {
            "obj" => "v = {a: v};",
            "arr" => "v = [v];",
            "mix" => "v = i % 2 == 0 ? {a: v} : [v];",
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        return "var v = " + start + "; for (var i = 0; i < " + wraps + "; i++) { " + wrap + " } return v;";
    }

    /// <summary>The JSON of <see cref="ChainScript"/>, built with loops rather than by the code under test.</summary>
    private static string ExpectedChain(string shape, int containers, string end)
    {
        (string inner, int wraps) = end switch
        {
            "scalar" => ("1", containers),
            "wrapper" => ("\"1\"", containers),
            "null" => ("null", containers),
            "empty" => (shape == "arr" ? "[]" : "{}", containers - 1),
            "view" => ("""{"0":1}""", containers - 1),
            _ => throw new ArgumentOutOfRangeException(nameof(end))
        };
        StringBuilder json = new();
        for (int i = wraps - 1; i >= 0; i--) json.Append(IsArray(i) ? "[" : """{"a":""");
        json.Append(inner);
        for (int i = 0; i < wraps; i++) json.Append(IsArray(i) ? ']' : '}');
        return json.ToString();

        bool IsArray(int wrapFromInside) => shape == "arr" || (shape == "mix" && wrapFromInside % 2 == 1);
    }

    private static void AssertValidJson(string json, int maxDepth)
    {
        Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { MaxDepth = maxDepth });
        while (reader.Read())
        {
        }

        Assert.That(reader.BytesConsumed, Is.EqualTo(Encoding.UTF8.GetByteCount(json)));
    }

    [Test]
    public void Engine_in_another_runtime_stays_usable_while_a_violation_is_pending()
    {
        using Engine hoarder = new(Shanghai.Instance);
        dynamic hoardingTracer = hoarder.CreateTracer(HoardingTracer);
        try
        {
            Action hoard = () =>
            {
                for (int i = 0; i < 400; i++)
                {
                    hoardingTracer.step(null, null);
                }
            };
            Assert.That(hoard, Throws.InstanceOf(typeof(IScriptEngineException)), "the hoarding script must trip the limit");

            using Engine bystander = new(Shanghai.Instance);
            dynamic probe = bystander.CreateTracer("{ result: function(ctx, db) { return 7; } }");

            Assert.That((int)probe.result(), Is.EqualTo(7), "an engine in another runtime is unaffected");
            Assert.That(() => hoarder.CreateTracer("{ result: function(ctx, db) { return 1; } }"), Throws.InstanceOf(typeof(IScriptEngineException)),
                "the violation stands in the hoarder's own runtime while it is alive");
        }
        finally
        {
            ((object)hoardingTracer as IDisposable)?.Dispose();
        }
    }

    [Test]
    [NonParallelizable]
    public void Heap_held_at_the_soft_limit_does_not_raise_the_hard_limit()
    {
        using TracerRuntime runtime = new();
        using Engine engine = new(Shanghai.Instance, runtime);
        ulong hardLimit = runtime.HeapSizeLimit;
        dynamic hoveringTracer = engine.CreateTracer(HoveringTracer);
        try
        {
            for (int i = 0; i < 10; i++)
            {
                hoveringTracer.step(null, null);
            }

            int steps = (int)hoveringTracer.result(null, null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(steps, Is.EqualTo(10), "the script stays under the soft limit after each collection");
                Assert.That(runtime.HeapSizeLimit, Is.EqualTo(hardLimit), "the collections enforcing the soft limit leave V8's hard limit as configured");
            }
        }
        finally
        {
            ((object)hoveringTracer as IDisposable)?.Dispose();
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Allocation_burst_between_heap_samples_ends_in_the_memory_limit_error()
    {
        // V8 ends the process if the burst reaches its hard heap limit, so the burst runs in a child process.
        (int exitCode, string output) = await RunInChildProcess(AllocationBurstChildArgument);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.Contain("exceeded its memory limit"));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Large_call_without_interrupt_checks_ends_in_the_memory_limit_error_at_the_next_hook()
    {
        // V8 ends the process if the call reaches its hard heap limit, so the call runs in a child process.
        (int exitCode, string output) = await RunInChildProcess(UnsampledCallChildArgument);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero, output);
            Assert.That(output, Does.Contain("exceeded its memory limit"));
        }
    }

    [Test]
    public void Hard_heap_limit_covers_the_fixed_old_space()
    {
        using TracerRuntime runtime = new();

        Assert.That(runtime.HeapSizeLimit, Is.GreaterThanOrEqualTo(16384UL * 1024 * 1024), "V8's hard limit includes the old space");
    }

    private static async Task<(int ExitCode, string Output)> RunInChildProcess(string argument)
    {
        ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(typeof(GethLikeJavaScriptTracerTests).Assembly.Location);
        start.ArgumentList.Add(argument);
        using Process child = new() { StartInfo = start };
        Assert.That(child.Start(), Is.True);
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> error = child.StandardError.ReadToEndAsync();
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        try
        {
            await child.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            Assert.Fail($"The child process did not end.\n{await output}\n{await error}");
        }

        return (child.ExitCode, $"{await output}\n{await error}");
    }

    // Runs before the test host starts, so whatever ends a child process ends only that process.
    private static Task<int> Main(string[] args) => args switch
    {
        [AllocationBurstChildArgument] => Task.FromResult(RunAllocationBurst()),
        [UnsampledCallChildArgument] => Task.FromResult(RunUnsampledCall()),
        [PrecompileFaultTests.NativeLoadFailureChildArgument, string call] => Task.FromResult(PrecompileFaultTests.RunNativeLoadFailureChild(call)),
        [PrecodeStubResolverTests.LiveResolutionChildArgument, string fixture, string body, .. string[] arguments] =>
            Task.FromResult(PrecodeStubResolverTests.RunLiveResolutionChild(fixture, body, arguments)),
        _ => MicrosoftTestingPlatformEntryPoint.Main(args)
    };

    [Test]
    public void Call_batch_reuses_the_compiled_script_and_runtime()
    {
        const string script = "{fault:function(){},result:function(){return 1}}";
        using TracerRuntime.Batch batch = new();
        TracerRuntime first = batch.Get(script);
        TracerRuntime second = batch.Get(script);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(second.GetTracerScript(script), Is.SameAs(first.GetTracerScript(script)));
        }
    }

    [Test]
    public void Call_batch_runs_the_next_tracer_after_a_heap_limit_violation()
    {
        const string script = "{result:function(){return 7;}}";
        using TracerRuntime.Batch batch = new();
        using (V8ScriptEngine first = batch.Get(script).CreateScriptEngine(V8ScriptEngineFlags.None))
        {
            first.MaxRuntimeHeapSize = 1;
            Assert.That(() => first.Evaluate("1"), Throws.InstanceOf(typeof(IScriptEngineException)).With.Message.Contains("memory limit"));
        }

        using Engine next = new(Shanghai.Instance, batch.Get(script));
        using ScriptObject tracer = (ScriptObject)next.CreateTracer(script);
        Assert.That(tracer.InvokeMethod("result"), Is.EqualTo(7));
    }

    private static int RunAllocationBurst()
    {
        using TracerRuntime runtime = new();
        using Engine engine = new(Shanghai.Instance, runtime);
        dynamic burstingTracer = engine.CreateTracer(BurstingTracer);
        try
        {
            burstingTracer.step(null, null);
            Console.Error.WriteLine("The burst ended without a memory-limit error.");
            return 1;
        }
        catch (ScriptEngineException exception)
        {
            Console.WriteLine(exception.Message);
            return exception.Message.Contains("exceeded its memory limit", StringComparison.Ordinal) ? 0 : 1;
        }
        finally
        {
            ((object)burstingTracer as IDisposable)?.Dispose();
        }
    }

    private static int RunUnsampledCall()
    {
        using TracerRuntime runtime = new();
        using Engine engine = new(Shanghai.Instance, runtime);
        dynamic unsampledCallTracer = engine.CreateTracer(UnsampledCallTracer);
        try
        {
            try
            {
                unsampledCallTracer.step(null, null);
            }
            catch (ScriptEngineException exception)
            {
                Console.Error.WriteLine($"The large call was interrupted while it ran: {exception.Message}");
                return 1;
            }

            unsampledCallTracer.step(null, null);
            Console.Error.WriteLine("The hook after the large call ended without a memory-limit error.");
            return 1;
        }
        catch (ScriptEngineException exception)
        {
            Console.WriteLine(exception.Message);
            return exception.Message.Contains("exceeded its memory limit", StringComparison.Ordinal) ? 0 : 1;
        }
        finally
        {
            ((object)unsampledCallTracer as IDisposable)?.Dispose();
        }
    }

    private const string AllocationBurstChildArgument = "--nethermind-js-tracer-allocation-burst";
    private const string UnsampledCallChildArgument = "--nethermind-js-tracer-unsampled-call";

    // One JSON.parse that builds about 640 MiB of heap, far over the 128 MiB soft limit. The built-in never reaches an
    // interrupt check, so the heap is not sampled until the next hook enters the script.
    private const string UnsampledCallTracer = @"{
                    step: function(log, db) {
                        if (!this.h) this.h = JSON.parse('[' + ('[' + '{},'.repeat(999) + '{}],').repeat(10000) + '[]]');
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.h.length; }
                }";

    // Tries to allocate about 9.6 GB in one step, far past the soft limit. Only the heap samples taken while the step
    // runs can end the step with the memory-limit error. Without them the step would finish if the host has enough
    // memory, and the child would report the missing error; otherwise the child dies or times out. Every one of these
    // outcomes fails the test.
    private const string BurstingTracer = @"{
                    hoard: [],
                    step: function(log, db) { for (var i = 0; i < 1200; i++) this.hoard.push(new Array(1000000).fill(i + 0.5)); },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.hoard.length; }
                }";

    // Keeps 120 MB of arrays alive (about 116 MiB of heap after a collection) and leaves 16 MB of garbage per step,
    // so the heap is over the 128 MiB soft limit when the next step starts and back under it after the collection
    // that enforces the limit. Each 1 MB array of garbage is unreferenced once it is filled, so a heap sample
    // during the step also gets back under the limit.
    private const string HoveringTracer = @"{
                    live: null,
                    steps: 0,
                    step: function(log, db) {
                        this.steps++;
                        if (this.live === null) {
                            this.live = [];
                            for (var i = 0; i < 15; i++) this.live.push(new Array(1000000).fill(i + 0.5));
                        }
                        for (var j = 0; j < 16; j++) new Array(125000).fill(1.5);
                    },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.steps; }
                }";

    private const string HoardingTracer = @"{
                    hoard: [],
                    step: function(log, db) { this.hoard.push(new Array(524288).fill(1)); },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return this.hoard.length; }
                }";

    private GethLikeBlockJavaScriptTracer ExecuteTwoTransactionBlock(GethLikeBlockJavaScriptTracer tracer) =>
        ExecuteTwoTransactionBlock(tracer, MStore(), MStore());

    private GethLikeBlockJavaScriptTracer ExecuteTwoTransactionBlock(GethLikeBlockJavaScriptTracer tracer, byte[] firstCode, byte[] secondCode)
    {
        (Block block, Transaction first) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000UL, firstCode);
        tracer.StartNewBlockTrace(block);
        ExecuteTraced(tracer, block, first);
        (_, Transaction second) = PrepareTx(MainnetSpecProvider.CancunActivation, 100000UL, secondCode);
        ExecuteTraced(tracer, block, second);
        tracer.EndBlockTrace();
        return tracer;
    }

    private void ExecuteTraced(IBlockTracer tracer, Block block, Transaction transaction)
    {
        ITxTracer txTracer = tracer.StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), txTracer);
        tracer.EndTxTrace();
    }

    private static byte[] PushPopSequence(int count)
    {
        Prepare code = Prepare.EvmCode;
        for (int i = 0; i < count; i++)
        {
            code = code.PushData(1).Op(Instruction.POP);
        }

        return code.Op(Instruction.STOP).Done;
    }

    private const string StepCountingTracer = @"{
                    steps: 0,
                    step: function(log, db) { this.steps++; },
                    fault: function(log, db) { },
                    result: function(ctx, db) { return { steps: this.steps }; }
                }";

    private static readonly JsonSerializerOptions ExpectedResultOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string ResultJson(GethLikeTxTrace trace) => JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions);

    private static string[] ResultJsons(IReadOnlyCollection<GethLikeTxTrace> traces)
    {
        string[] results = new string[traces.Count];
        int index = 0;
        foreach (GethLikeTxTrace trace in traces)
        {
            results[index++] = ResultJson(trace);
        }

        return results;
    }

    private static void AssertResult(GethLikeTxTrace trace, object expected) =>
        Assert.That(
            ResultJson(trace),
            Is.EqualTo(JsonSerializer.Serialize(expected, ExpectedResultOptions)));

    private static EthereumJsonSerializer GetEthereumJsonSerializer() => new();

    private const string ComplexTracer = """
                                         {
                                             trace: [],
                                             randomAddress: Array(19).fill(87).concat([1]),
                                             setup: function(config) {
                                                 this.trace.push(config);
                                                 this.hash = toWord(Array(31).fill(1).concat([1]));
                                                 this.previousStackLength = 0;
                                                 this.previousMemoryLength = 0;
                                             },
                                             enter: function(callFrame) {
                                                 this.trace.push({
                                                     "type": callFrame.getType(),
                                                     "from": callFrame.getFrom(),
                                                     "to": callFrame.getTo(),
                                                     "input": callFrame.getInput(),
                                                     "gas": callFrame.getGas(),
                                                     "value": callFrame.getValue()
                                                 });
                                             },
                                             exit: function(frameResult) {
                                                 this.trace.push({
                                                     "gasUsed": frameResult.getGasUsed(),
                                                     "output": frameResult.getOutput(),
                                                     "error": frameResult.getError()
                                                 });
                                             },
                                             step: function(log, db) {
                                                 if (log.getError() === undefined) {
                                                     let contractAddress = log.contract.getAddress();
                                                     let currentStackLength = log.stack.length();
                                                     let topStackItem = currentStackLength > 0 ? log.stack.peek(0) : 0;
                                                     let topStackItemValueOf = currentStackLength > 0 ? log.stack.peek(0).valueOf() : 0;
                                                     let topStackItemToString = currentStackLength > 0 ? log.stack.peek(0).toString(16) : 0;
                                                     let bottomStackItem = currentStackLength > 0 ? log.stack.peek(currentStackLength - 1) : 0;
                                                     let currentMemoryLength = log.memory.length();
                                                     let memoryExpanded = currentMemoryLength > this.previousMemoryLength;
                                                     let newMemorySlice = memoryExpanded ? log.memory.slice(Math.max(this.previousMemoryLength, currentMemoryLength - 10), currentMemoryLength) : [];
                                                     let newMemoryItem = memoryExpanded && currentMemoryLength >= 32 ? log.memory.getUint(currentMemoryLength - 32) : 0;
                                                     this.trace.push({
                                                         "op": {
                                                             "isPush": log.op.isPush(),
                                                             "asString": log.op.toString(),
                                                             "asNumber": log.op.toNumber()
                                                         },
                                                         "stack": {
                                                             "top": topStackItem,
                                                             "topValueOf": topStackItemValueOf,
                                                             "topToString": topStackItemToString,
                                                             "bottom": bottomStackItem,
                                                             "length": currentStackLength
                                                         },
                                                         "memory": {
                                                             "newSlice": newMemorySlice,
                                                             "newMemoryItem": newMemoryItem,
                                                             "length": currentMemoryLength
                                                         },
                                                         "contract": {
                                                             "caller": log.contract.getCaller(),
                                                             "address": toAddress(toHex(contractAddress)),
                                                             "value": log.contract.getValue(),
                                                             "input": log.contract.getInput(),
                                                             "balance": db.getBalance(contractAddress),
                                                             "nonce": db.getNonce(contractAddress),
                                                             "code": db.getCode(contractAddress),
                                                             "state": db.getState(contractAddress, this.hash),
                                                             "stateString": db.getState(contractAddress, this.hash).toString(16),
                                                             "exists": db.exists(contractAddress),
                                                             "randomexists": db.exists(this.randomAddress)
                                                         },
                                                         "pc": log.getPC(),
                                                         "gas": log.getGas(),
                                                         "cost": log.getCost(),
                                                         "depth": log.getDepth(),
                                                         "refund": log.getRefund()
                                                     });
                                                     this.previousStackLength = currentStackLength;
                                                     this.previousMemoryLength = currentMemoryLength;
                                                 }
                                                 else {
                                                     this.trace.push({"error": log.getError()});
                                                 }
                                             },
                                             result: function(ctx, db) {
                                                 let ctxToAddress = toAddress(toHex(ctx.to));
                                                 this.trace.push({
                                                     "ctx": {
                                                         "type": ctx.type,
                                                         "from": ctx.from,
                                                         "to": ctx.to,
                                                         "input": ctx.input,
                                                         "gas": ctx.gas,
                                                         "gasUsed": ctx.gasUsed,
                                                         "gasPrice": ctx.gasPrice,
                                                         "value": ctx.value,
                                                         "block": ctx.block,
                                                         "output": ctx.output,
                                                         "error": ctx.error
                                                     },
                                                     "db": {
                                                         "balance": db.getBalance(ctxToAddress),
                                                         "nonce": db.getNonce(ctxToAddress),
                                                         "code": db.getCode(ctxToAddress),
                                                         "state": db.getState(ctxToAddress, this.hash),
                                                         "exists": db.exists(ctxToAddress),
                                                         "randomexists": db.exists(this.randomAddress)
                                                     }
                                                 });
                                                 return this.trace;
                                             },
                                             fault: function(log, db) { this.step(log, db); }
                                         }
                                         """;
}


public class GethLikeJavaScriptSStoreTracerTests : VirtualMachineTestsBase
{
    protected override ISpecProvider SpecProvider => new CustomSpecProvider(
        ((ForkActivation)0, Frontier.Instance), ((ForkActivation)1, Constantinople.Instance),
        ((ForkActivation)2, ConstantinopleFix.Instance), ((ForkActivation)3, Istanbul.Instance),
        ((ForkActivation)4, Berlin.Instance), ((ForkActivation)5, London.Instance),
        ((ForkActivation)6, Shanghai.Instance), ((ForkActivation)7, Amsterdam.Instance));

    [TestCaseSource(nameof(StorageCases))]
    public void SStore_callbacks_capture_cost_refund_and_operands_before_mutation(
        ulong blockNumber, string code, int initial, int pc, ulong gas, string expected, int final)
    {
        TestState.CreateAccount(Recipient, 1.Ether);
        StorageCell cell = new(Recipient, 0);
        TestState.Set(cell, (UInt256)(uint)initial);
        (Block block, Transaction transaction) = PrepareTx((blockNumber, 0), gas, Bytes.FromHexString(code), blockGasLimit: 40000000);
        if (blockNumber == 7 && gas < 100000)
            transaction.GasLimit = IntrinsicGasCalculator.Calculate(transaction, Amsterdam.Instance, block.Header.GasLimit).Standard + 6 + gas;
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(block.Header),
            GethTraceOptions.Default with { EnableMemory = true, Tracer = StorageTracer(pc) });
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        TestState.Get(cell, out UInt256 finalValue);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions),
                Is.EqualTo(JsonSerializer.Serialize(new[] { expected }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
            Assert.That(finalValue, Is.EqualTo((UInt256)(uint)final));
        }
    }

    [Test]
    public void Static_SStore_checks_stack_before_write_protection_and_sentry(
        [Range(2UL, 6UL)] ulong blockNumber,
        [Values("55", "600055", "6001600055")] string childCode,
        [Values(2306, 50000)] int childGas)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(childCode), SpecProvider.GetSpec((ForkActivation)blockNumber));
        TestState.Set(new StorageCell(TestItem.AddressC, 0), UInt256.One);
        byte[] code = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0)
            .PushData(TestItem.AddressC).PushData(childGas).Op(Instruction.STATICCALL).Op(Instruction.STOP).Done;
        int depth = (childCode.Length - 2) / 4;
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec((ForkActivation)blockNumber),
            GethTraceOptions.Default with { EnableMemory = true, Tracer = StorageTracer((childCode.Length - 2) / 2) });
        ExecuteBlock(tracer, code, (blockNumber, 0));
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        string error = depth == 2 ? "out of gas: write protection" : $"stack underflow ({depth} <=> 2)";
        string operands = depth == 2 ? "0,1" : depth == 1 ? "0" : "";
        string expected = $"step:0:0:{error}:{operands}:1:0";
        Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions),
            Is.EqualTo(JsonSerializer.Serialize(new[] { expected }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
    }

    [Test]
    public void Legacy_SStore_initial_oog_native_trace_is_unchanged_when_composed([Values(0UL, 2UL)] ulong blockNumber)
    {
        TestState.CreateAccount(Recipient, 1.Ether);
        StorageCell cell = new(Recipient, 0);
        TestState.Set(cell, UInt256.One);
        string? nativeEntries = null;
        foreach (bool composite in new[] { false, true })
        {
            (Block block, Transaction transaction) = PrepareTx((blockNumber, 0), 21007UL, Bytes.FromHexString("600060005500"));
            using GethLikeTxMemoryTracer native = new(transaction, GethTraceOptions.Default);
            using GethLikeBlockJavaScriptTracer script = new(TestState, SpecProvider.GetSpec(block.Header),
                GethTraceOptions.Default with { Tracer = StorageTracer(4) });
            script.StartNewBlockTrace(block);
            ITxTracer javascript = ((IBlockTracer)script).StartNewTxTrace(transaction);
            _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)),
                composite ? new CompositeTxTracer(native, javascript) : native);
            script.EndTxTrace();
            script.EndBlockTrace();
            using GethLikeTxTrace nativeResult = native.BuildResult();
            string entries = JsonSerializer.Serialize(nativeResult.Entries, EthereumJsonSerializer.JsonOptions);
            if (!composite)
                nativeEntries = entries;
            else
            {
                using GethLikeTxTrace scriptResult = script.BuildResult().First();
                TestState.Get(cell, out UInt256 finalValue);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(entries, Is.EqualTo(nativeEntries));
                    Assert.That(finalValue, Is.EqualTo(UInt256.One));
                    Assert.That(JsonSerializer.Serialize(scriptResult.CustomTracerResult, EthereumJsonSerializer.JsonOptions),
                        Is.EqualTo("[\"step:5000:15000:out of gas:0,0:1:0\"]"));
                }
            }
        }
    }

    private static string StorageTracer(int pc) => $$"""
        {
            events: [],
            capture: function(phase, log, db) {
                if (log.getPC() !== {{pc}} || log.op.toNumber() !== 0x55) return;
                var stack = [];
                for (var i = 0; i < log.stack.length(); i++) stack.push(log.stack.peek(i).toString());
                var storage = parseInt(toHex(db.getState(log.contract.getAddress(), toWord("0x00"))), 16);
                this.events.push(phase + ":" + log.getCost() + ":" + log.getRefund() + ":" + (log.getError() || "") + ":" + stack.join(",") + ":" + storage + ":" + log.memory.length());
            },
            step: function(log, db) { this.capture("step", log, db); },
            fault: function(log, db) { this.capture("fault", log, db); },
            result: function() { return this.events; }
        }
        """;

    private static IEnumerable<TestCaseData> StorageCases()
    {
        foreach (ulong gas in new[] { 250000UL, 20000000UL })
        {
            yield return new TestCaseData(7UL, "600060005500", 0, 4, gas, "step:2100:0::0,0:0:0", 0).SetName($"SStore_Amsterdam_noop_{gas}");
            yield return new TestCaseData(7UL, "600160005500", 0, 4, gas, "step:12100:0::0,1:0:0", 1).SetName($"SStore_Amsterdam_create_{gas}");
            yield return new TestCaseData(7UL, "600060005500", 1, 4, gas, "step:12100:11616::0,0:1:0", 0).SetName($"SStore_Amsterdam_clear_{gas}");
            yield return new TestCaseData(7UL, "6001600055600060005500", 0, 9, gas, "step:100:10000::0,0:1:0", 0).SetName($"SStore_Amsterdam_reverse_zero_{gas}");
            yield return new TestCaseData(7UL, "6000600055600160005500", 1, 9, gas, "step:100:10000::0,1:0:0", 1).SetName($"SStore_Amsterdam_reverse_one_{gas}");
            yield return new TestCaseData(7UL, "6000600055600260005500", 1, 9, gas, "step:100:0::0,2:0:0", 2).SetName($"SStore_Amsterdam_replace_cleared_{gas}");
        }
        yield return new TestCaseData(7UL, "600160005500", 0, 4, 50000UL, "step:12100:0:out of gas:0,1:0:0", 0).SetName("SStore_Amsterdam_state_spill_oog");
        yield return new TestCaseData(7UL, "600060005500", 1, 4, 10000UL, "step:12100:11616:out of gas:0,0:1:0", 1).SetName("SStore_Amsterdam_clear_execution_oog");
        yield return new TestCaseData(7UL, "600060005500", 0, 4, 2300UL, "step:0:0:out of gas: not enough gas for reentrancy sentry:0,0:0:0", 0).SetName("SStore_Amsterdam_sentry");
        yield return new TestCaseData(7UL, "600060005500", 0, 4, 2301UL, "step:2100:0::0,0:0:0", 0).SetName("SStore_Amsterdam_above_sentry_noop");
        for (ulong fork = 0; fork <= 6; fork++)
        {
            yield return new TestCaseData(fork, "55", 1, 0, 21000UL, "step:0:0:stack underflow (0 <=> 2)::1:0", 1).SetName($"SStore_stack_underflow_empty_fork_{fork}");
            yield return new TestCaseData(fork, "600055", 1, 2, 21003UL, "step:0:0:stack underflow (1 <=> 2):0:1:0", 1).SetName($"SStore_stack_underflow_one_fork_{fork}");
        }
        foreach ((ulong fork, string name) in new[] { (0UL, "Frontier"), (2UL, "ConstantinopleFix") })
        {
            yield return new TestCaseData(fork, "600060005500", 0, 4, 51006UL, "step:5000:0::0,0:0:0", 0).SetName($"SStore_{name}_noop_zero");
            yield return new TestCaseData(fork, "600160005500", 1, 4, 51006UL, "step:5000:0::0,1:1:0", 1).SetName($"SStore_{name}_noop_one");
            yield return new TestCaseData(fork, "600160005500", 0, 4, 51006UL, "step:20000:0::0,1:0:0", 1).SetName($"SStore_{name}_set");
            yield return new TestCaseData(fork, "600260005500", 1, 4, 51006UL, "step:5000:0::0,2:1:0", 2).SetName($"SStore_{name}_reset");
            yield return new TestCaseData(fork, "600060005500", 1, 4, 51006UL, "step:5000:15000::0,0:1:0", 0).SetName($"SStore_{name}_clear");
            yield return new TestCaseData(fork, "600160005500", 0, 4, 26005UL, "step:20000:0:out of gas:0,1:0:0", 0).SetName($"SStore_{name}_set_initial_charge_oog");
            yield return new TestCaseData(fork, "600060005500", 1, 4, 26005UL, "step:5000:15000:out of gas:0,0:1:0", 1).SetName($"SStore_{name}_clear_initial_charge_oog");
            yield return new TestCaseData(fork, "600160005500", 0, 4, 41005UL, "step:20000:0:out of gas:0,1:0:0", 0).SetName($"SStore_{name}_set_extra_charge_oog");
            yield return new TestCaseData(fork, "600160005500", 0, 4, 41006UL, "step:20000:0::0,1:0:0", 1).SetName($"SStore_{name}_set_exact");
            yield return new TestCaseData(fork, "600060005500", 1, 4, 26006UL, "step:5000:15000::0,0:1:0", 0).SetName($"SStore_{name}_clear_exact");
            yield return new TestCaseData(fork, "6001600055600060005500", 0, 9, 71012UL, "step:5000:15000::0,0:1:0", 0).SetName($"SStore_{name}_set_then_clear");
            yield return new TestCaseData(fork, "6000600055600160005500", 1, 9, 56012UL, "step:20000:15000::0,1:0:0", 1).SetName($"SStore_{name}_clear_restore");
            yield return new TestCaseData(fork, "60006000556001600055600060005500", 1, 14, 76018UL, "step:5000:30000::0,0:1:0", 0).SetName($"SStore_{name}_clear_restore_clear");
        }
        yield return new TestCaseData(1UL, "600160005500", 1, 4, 51006UL, "step:200:0::0,1:1:0", 1).SetName("SStore_Constantinople_noop");
        yield return new TestCaseData(1UL, "600160005500", 0, 4, 51006UL, "step:20000:0::0,1:0:0", 1).SetName("SStore_Constantinople_set");
        yield return new TestCaseData(1UL, "600260005500", 1, 4, 51006UL, "step:5000:0::0,2:1:0", 2).SetName("SStore_Constantinople_reset");
        yield return new TestCaseData(1UL, "600060005500", 1, 4, 51006UL, "step:5000:15000::0,0:1:0", 0).SetName("SStore_Constantinople_clear");
        yield return new TestCaseData(1UL, "6001600055600060005500", 0, 9, 71012UL, "step:200:19800::0,0:1:0", 0).SetName("SStore_Constantinople_restore_zero");
        yield return new TestCaseData(1UL, "6000600055600160005500", 1, 9, 56012UL, "step:200:4800::0,1:0:0", 1).SetName("SStore_Constantinople_restore_one");
        yield return new TestCaseData(1UL, "6000600055600260005500", 1, 9, 56012UL, "step:200:0::0,2:0:0", 2).SetName("SStore_Constantinople_dirty_after_clear");
        yield return new TestCaseData(1UL, "600060005500", 1, 4, 26005UL, "step:5000:15000:out of gas:0,0:1:0", 1).SetName("SStore_Constantinople_clear_oog");
        yield return new TestCaseData(1UL, "600160005500", 1, 4, 21205UL, "step:200:0:out of gas:0,1:1:0", 1).SetName("SStore_Constantinople_noop_oog");
        yield return new TestCaseData(1UL, "600160005500", 1, 4, 21206UL, "step:200:0::0,1:1:0", 1).SetName("SStore_Constantinople_noop_exact");
        yield return new TestCaseData(1UL, "6001600055600060005500", 0, 9, 41211UL, "step:200:19800:out of gas:0,0:1:0", 0).SetName("SStore_Constantinople_restore_zero_oog");
        yield return new TestCaseData(1UL, "6000600055600160005500", 1, 9, 26211UL, "step:200:4800:out of gas:0,1:0:0", 1).SetName("SStore_Constantinople_restore_one_oog");
        yield return new TestCaseData(3UL, "600160005500", 1, 4, 51006UL, "step:800:0::0,1:1:0", 1).SetName("SStore_Istanbul_noop");
        yield return new TestCaseData(3UL, "600160005500", 0, 4, 51006UL, "step:20000:0::0,1:0:0", 1).SetName("SStore_Istanbul_set");
        yield return new TestCaseData(3UL, "600260005500", 1, 4, 51006UL, "step:5000:0::0,2:1:0", 2).SetName("SStore_Istanbul_reset");
        yield return new TestCaseData(3UL, "600060005500", 1, 4, 51006UL, "step:5000:15000::0,0:1:0", 0).SetName("SStore_Istanbul_clear");
        yield return new TestCaseData(3UL, "6001600055600060005500", 0, 9, 71012UL, "step:800:19200::0,0:1:0", 0).SetName("SStore_Istanbul_restore_zero");
        yield return new TestCaseData(3UL, "6000600055600160005500", 1, 9, 56012UL, "step:800:4200::0,1:0:0", 1).SetName("SStore_Istanbul_restore_one");
        yield return new TestCaseData(3UL, "6000600055600260005500", 1, 9, 56012UL, "step:800:0::0,2:0:0", 2).SetName("SStore_Istanbul_dirty_after_clear");
        yield return new TestCaseData(3UL, "600060005500", 1, 4, 26005UL, "step:5000:15000:out of gas:0,0:1:0", 1).SetName("SStore_Istanbul_clear_oog");
        yield return new TestCaseData(3UL, "600060005500", 1, 4, 23306UL, "step:0:0:out of gas: not enough gas for reentrancy sentry:0,0:1:0", 1).SetName("SStore_Istanbul_sentry");
        yield return new TestCaseData(3UL, "600160005500", 1, 4, 23307UL, "step:800:0::0,1:1:0", 1).SetName("SStore_Istanbul_above_sentry_noop");
        yield return new TestCaseData(3UL, "600160005500", 0, 4, 23307UL, "step:20000:0:out of gas:0,1:0:0", 0).SetName("SStore_Istanbul_above_sentry_set_oog");
        yield return new TestCaseData(6UL, "0x600060005500", 0, 4, 100000UL, "step:2200:0::0,0:0:0", 0).SetName("SStore_cold_zero_noop");
        yield return new TestCaseData(6UL, "0x600160005500", 0, 4, 100000UL, "step:22100:0::0,1:0:0", 1).SetName("SStore_cold_set");
        yield return new TestCaseData(6UL, "0x600160005500", 1, 4, 100000UL, "step:2200:0::0,1:1:0", 1).SetName("SStore_cold_nonzero_noop");
        yield return new TestCaseData(6UL, "0x600260005500", 1, 4, 100000UL, "step:5000:0::0,2:1:0", 2).SetName("SStore_cold_reset");
        yield return new TestCaseData(6UL, "0x600060005500", 1, 4, 100000UL, "step:5000:4800::0,0:1:0", 0).SetName("SStore_cold_clear");
        yield return new TestCaseData(6UL, "0x60005450600160005500", 1, 8, 100000UL, "step:100:0::0,1:1:0", 1).SetName("SStore_warm_noop");
        yield return new TestCaseData(6UL, "0x60005450600260005500", 1, 8, 100000UL, "step:2900:0::0,2:1:0", 2).SetName("SStore_warm_reset");
        yield return new TestCaseData(6UL, "0x60005450600060005500", 1, 8, 100000UL, "step:2900:4800::0,0:1:0", 0).SetName("SStore_warm_clear");
        yield return new TestCaseData(6UL, "0x6001600055600260005500", 0, 9, 100000UL, "step:100:0::0,2:1:0", 2).SetName("SStore_dirty_zero_replace");
        yield return new TestCaseData(6UL, "0x6001600055600060005500", 0, 9, 100000UL, "step:100:19900::0,0:1:0", 0).SetName("SStore_dirty_zero_restore");
        yield return new TestCaseData(6UL, "0x6000600055600160005500", 1, 9, 100000UL, "step:100:2800::0,1:0:0", 1).SetName("SStore_dirty_nonzero_clear_restore");
        yield return new TestCaseData(6UL, "0x6000600055600260005500", 1, 9, 100000UL, "step:100:0::0,2:0:0", 2).SetName("SStore_dirty_nonzero_clear_replace");
        yield return new TestCaseData(6UL, "0x6002600055600060005500", 1, 9, 100000UL, "step:100:4800::0,0:2:0", 0).SetName("SStore_dirty_nonzero_replace_clear");
        yield return new TestCaseData(6UL, "0x6002600055600160005500", 1, 9, 100000UL, "step:100:2800::0,1:2:0", 1).SetName("SStore_dirty_nonzero_replace_restore");
        yield return new TestCaseData(6UL, "0x600160005500", 0, 4, 23306UL, "step:0:0:out of gas: not enough gas for reentrancy sentry:0,1:0:0", 0).SetName("SStore_sentry_2300");
        yield return new TestCaseData(6UL, "0x600060005500", 0, 4, 23307UL, "step:2200:0::0,0:0:0", 0).SetName("SStore_sentry_2301_noop_success");
        yield return new TestCaseData(6UL, "0x600160005500", 0, 4, 23307UL, "step:22100:0:out of gas:0,1:0:0", 0).SetName("SStore_sentry_2301_set_oog");
        yield return new TestCaseData(6UL, "0x600060005500", 1, 4, 26005UL, "step:5000:4800:out of gas:0,0:1:0", 1).SetName("SStore_clear_oog_4999");
        yield return new TestCaseData(6UL, "0x600060005500", 1, 4, 26006UL, "step:5000:4800::0,0:1:0", 0).SetName("SStore_clear_exact_5000");
        yield return new TestCaseData(6UL, "0x60005450600060005500", 1, 8, 26010UL, "step:2900:4800:out of gas:0,0:1:0", 1).SetName("SStore_warm_clear_oog_2899");
        yield return new TestCaseData(6UL, "0x60005450600160005500", 1, 8, 25411UL, "step:0:0:out of gas: not enough gas for reentrancy sentry:0,1:1:0", 1).SetName("SStore_warm_noop_sentry_2300");
        yield return new TestCaseData(6UL, "0x55", 1, 0, 21000UL, "step:0:0:stack underflow (0 <=> 2)::1:0", 1).SetName("SStore_empty_underflow");
        yield return new TestCaseData(6UL, "0x600155", 1, 2, 21003UL, "step:0:0:stack underflow (1 <=> 2):1:1:0", 1).SetName("SStore_one_underflow");
    }
}


public class GethLikeJavaScriptStaticCallTracerTests : VirtualMachineTestsBase
{
    protected override ISpecProvider SpecProvider => new CustomSpecProvider(
        ((ForkActivation)0, Byzantium.Instance), ((ForkActivation)1, Berlin.Instance),
        ((ForkActivation)2, Prague.Instance), ((ForkActivation)3, Amsterdam.Instance));

    [Test]
    public void StaticCall_cost_is_ready_before_child_entry(
        [Range(0UL, 3UL)] ulong fork,
        [Values] bool warm,
        [Values] bool precompile,
        [Values(0, 32, 64)] int memoryLength,
        [Values] bool maximumForwarding)
    {
        IReleaseSpec spec = SpecProvider.GetSpec((ForkActivation)fork);
        Address target = precompile ? Address.FromNumber(4) : TestItem.AddressC;
        if (!precompile)
        {
            TestState.CreateAccount(target, 1.Ether);
            TestState.InsertCode(target, Bytes.FromHexString("60006000f3"), spec);
        }
        Prepare builder = Prepare.EvmCode;
        if (warm) builder = builder.PushData(target).Op(Instruction.BALANCE).Op(Instruction.POP);
        UInt256 requested = maximumForwarding ? UInt256.MaxValue : 10000;
        byte[] code = builder.PushData(memoryLength).PushData(0).PushData(memoryLength).PushData(0)
            .PushData(target).PushData(requested).Op(Instruction.STATICCALL).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx((fork, 0), 100000, code);
        ulong coldCost = spec.IsEip8038Enabled ? 3000UL : 2600UL;
        ulong access = spec.UseHotAndColdStorage ? warm || precompile ? 100UL : coldCost : spec.GasCosts.CallCost;
        ulong warmup = warm ? 5 + (spec.UseHotAndColdStorage ? precompile ? 100UL : coldCost : spec.GasCosts.BalanceCost) : 0;
        ulong entryGas = transaction.GasLimit - IntrinsicGasCalculator.Calculate(transaction, spec, block.Header.GasLimit).Standard - 18 - warmup;
        ulong intrinsic = access + (ulong)(memoryLength / 32 * 3);
        ulong forwarded = maximumForwarding ? entryGas - intrinsic - (entryGas - intrinsic) / 64 : 10000;
        string tracerCode = """
            {
                events: [],
                step: function(log) {
                    if (log.op.toNumber() === 0xfa)
                        this.events.push("step:" + log.getCost() + ":" + log.stack.length() + ":" + log.stack.peek(0).toString() + ":" + log.getGas() + ":" + log.getRefund() + ":" + log.memory.length() + ":" + (log.getError() || ""));
                },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                enter: function(frame) { this.events.push("enter:" + frame.getGas()); },
                exit: function() { this.events.push("exit"); },
                result: function() { return this.events; }
            }
            """;
        string result = RunTrace(block, transaction, tracerCode);
        Assert.That(result, Is.EqualTo(JsonSerializer.Serialize(new[] { $"step:{intrinsic + forwarded}:6:{requested}:{entryGas}:0:0:", $"enter:{forwarded}", "exit" })));
    }

    [TestCase("fa", 0UL, 100UL, "stack underflow (0 <=> 6)")]
    [TestCase("60006000600060006000fa", 15UL, 100UL, "stack underflow (5 <=> 6)")]
    [TestCase("600060006000600061beef612710fa", 117UL, 100UL, "out of gas")]
    [TestCase("600060006000600061beef612710fa", 2617UL, 100UL, "out of gas: out of gas")]
    [TestCase("6000600060017fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff61beef612710fa", 79000UL, 100UL, "gas uint64 overflow")]
    [TestCase("600060006001641fffffffe061beef612710fa", 79000UL, 100UL, "out of gas: gas uint64 overflow")]
    public void StaticCall_failures_emit_one_step_with_geth_cost(string code, ulong executionGas, ulong expectedCost, string error)
    {
        (Block block, Transaction transaction) = PrepareTx((2UL, 0), 21000 + executionGas, Bytes.FromHexString(code));
        const string tracerCode = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0xfa) this.events.push("step:" + log.getCost() + ":" + (log.getError() || "")); },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        Assert.That(RunTrace(block, transaction, tracerCode),
            Is.EqualTo(JsonSerializer.Serialize(new[] { $"step:{expectedCost}:{error}" }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
    }

    // Before Berlin, Geth's gas function prices the 5000 with the new-account charge; from Berlin it is constant gas.
    [TestCase(0UL, 4999UL, 30000UL, "out of gas")]
    [TestCase(1UL, 4999UL, 5000UL, "out of gas")]
    [TestCase(0UL, 29999UL, 30000UL, "out of gas")]
    [TestCase(0UL, 30000UL, 30000UL, "")]
    [TestCase(3UL, 7999UL, 8000UL, "out of gas: out of gas")]
    [TestCase(3UL, 200599UL, 17000UL, "out of gas")]
    [TestCase(3UL, 200600UL, 17000UL, "")]
    public void SelfDestruct_dynamic_charge_reports_geth_execution_cost_from_one_step(ulong fork, ulong executionGas, ulong expectedCost, string error)
    {
        (Block block, Transaction transaction) = PrepareTx((fork, 0), 100000, Bytes.FromHexString("61beefff"));
        transaction.GasLimit = IntrinsicGasCalculator.Calculate(transaction, SpecProvider.GetSpec((ForkActivation)fork), block.Header.GasLimit).Standard + 3 + executionGas;
        const string tracerCode = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0xff) this.events.push("step:" + log.getCost() + ":" + (log.getError() || "")); },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        Assert.That(RunTrace(block, transaction, tracerCode),
            Is.EqualTo(JsonSerializer.Serialize(new[] { $"step:{expectedCost}:{error}" }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
    }

    [TestCase(0UL, "61beefff", 50000, "step:0:out of gas: write protection")]
    [TestCase(0UL, "61beefff", 4000, "step:0:out of gas: write protection")]
    [TestCase(0UL, "ff", 50000, "step:0:stack underflow (0 <=> 1)")]
    [TestCase(1UL, "61beefff", 50000, "step:5000:out of gas: write protection")]
    [TestCase(1UL, "61beefff", 4000, "step:5000:out of gas")]
    [TestCase(1UL, "ff", 50000, "step:5000:stack underflow (0 <=> 1)")]
    public void Static_self_destruct_reports_constant_gas_before_write_protection(ulong fork, string childCode, long callGas, string expected)
    {
        TestState.CreateAccount(TestItem.AddressC, 1.Ether);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString(childCode), SpecProvider.GetSpec((ForkActivation)fork));
        byte[] code = Prepare.EvmCode.StaticCall(TestItem.AddressC, callGas).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx((fork, 0), 100000, code);
        const string tracerCode = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0xff) this.events.push("step:" + log.getCost() + ":" + (log.getError() || "")); },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        Assert.That(RunTrace(block, transaction, tracerCode),
            Is.EqualTo(JsonSerializer.Serialize(new[] { expected }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
    }

    [Test]
    public void SelfDestruct_warm_beneficiary_reports_constant_cost([Values(1UL, 3UL)] ulong fork, [Values("30ff", "33ff")] string code)
    {
        (Block block, Transaction transaction) = PrepareTx((fork, 0), 100000, Bytes.FromHexString(code));
        const string tracerCode = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0xff) this.events.push("step:" + log.getCost() + ":" + (log.getError() || "")); },
                postStep: function(log) { if (log.op.toNumber() === 0xff) this.events.push("post:" + log.getCost()); },
                fault: function(log) { this.events.push("fault:" + log.getError()); },
                result: function() { return this.events; }
            }
            """;
        Assert.That(RunTrace(block, transaction, tracerCode), Is.EqualTo(JsonSerializer.Serialize(new[] { "step:5000:", "post:5000" })));
    }

    private string RunTrace(Block block, Transaction transaction, string tracerCode)
    {
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(block.Header),
            GethTraceOptions.Default with { EnableMemory = true, Tracer = tracerCode });
        tracer.StartNewBlockTrace(block);
        ITxTracer transactionTracer = ((IBlockTracer)tracer).StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), transactionTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        return JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions);
    }
}


public class GethLikeJavaScriptCallTracerTests : VirtualMachineTestsBase
{
    protected override ISpecProvider SpecProvider => new CustomSpecProvider(
        ((ForkActivation)0, Homestead.Instance), ((ForkActivation)1, Byzantium.Instance),
        ((ForkActivation)2, Prague.Instance), ((ForkActivation)3, Amsterdam.Instance));

    [TestCaseSource(nameof(CallCases))]
    public void Call_cost_is_ready_before_transfer_and_child_entry(Instruction opcode, ulong fork, bool warm, bool newAccount,
        int value, int memoryLength, bool maximumForwarding, ulong gasLimit, bool refundPrefix)
    {
        IReleaseSpec spec = SpecProvider.GetSpec((ForkActivation)fork);
        Address target = TestItem.AddressC;
        if (!newAccount)
        {
            TestState.CreateAccount(target, 10);
            TestState.InsertCode(target, Bytes.FromHexString("00"), spec);
        }
        TestState.CreateAccount(Recipient, 1.Ether);
        TestState.Set(new StorageCell(Recipient, 0), UInt256.One);
        Prepare builder = Prepare.EvmCode;
        if (refundPrefix) builder = builder.PushData(0).PushData(0).Op(Instruction.SSTORE);
        if (warm) builder = builder.PushData(target).Op(Instruction.BALANCE).Op(Instruction.POP);
        builder = builder.PushData(memoryLength).PushData(0).PushData(memoryLength).PushData(0);
        if (opcode != Instruction.DELEGATECALL) builder = builder.PushData(value);
        UInt256 requested = maximumForwarding ? UInt256.MaxValue : 10000;
        byte[] code = builder.PushData(target).PushData(requested).Op(opcode).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx((fork, 0), gasLimit, code, blockGasLimit: 40000000);
        ulong coldCost = spec.IsEip8038Enabled ? 3000UL : 2600UL;
        ulong access = spec.UseHotAndColdStorage ? warm ? 100UL : coldCost : spec.GasCosts.CallCost;
        ulong warmup = warm ? 5 + (spec.UseHotAndColdStorage ? coldCost : spec.GasCosts.BalanceCost) : 0;
        ulong clearingCost = refundPrefix ? 6 + (spec.IsEip8038Enabled ? 12100UL : 5000UL) : 0;
        ulong refund = refundPrefix ? spec.GasCosts.SClearRefund : 0;
        ulong intrinsic = IntrinsicGasCalculator.Calculate(transaction, spec, block.Header.GasLimit).Standard;
        ulong available = gasLimit - intrinsic;
        ulong reservoir = spec.IsEip8037Enabled && available > 16777216 - intrinsic ? available - (16777216 - intrinsic) : 0;
        int inputs = opcode == Instruction.DELEGATECALL ? 6 : 7;
        ulong entryGas = available - reservoir - (ulong)(inputs * 3) - warmup - clearingCost;
        bool createsAccount = opcode == Instruction.CALL && newAccount && (!spec.ClearEmptyAccountWhenTouched || value != 0);
        ulong stateSpill = createsAccount && spec.IsEip8037Enabled ? (ulong)Math.Max(0, GasCostOf.NewAccountState - (long)reservoir) : 0;
        ulong extra = access + (ulong)(memoryLength / 32 * 3) + (value != 0 ? spec.IsEip8038Enabled ? 11300UL : 9000UL : 0)
            + (createsAccount && !spec.IsEip8037Enabled ? 25000UL : 0);
        ulong forwarded = maximumForwarding ? entryGas - extra - stateSpill - (entryGas - extra - stateSpill) / 64 : 10000;
        string result = RunTrace(block, transaction, CallTracer, out GethLikeTxTrace native);
        using (native)
        using (Assert.EnterMultipleScope())
        {
            string expectedStep = $"step:{extra + forwarded}:{entryGas}:{refund}:{inputs}:{requested}:0:{(newAccount ? 0 : 10)}:{(!newAccount).ToString().ToLowerInvariant()}";
            Assert.That(result, Is.EqualTo(JsonSerializer.Serialize(new[] { expectedStep, $"enter:{forwarded + (value != 0 ? 2300UL : 0)}", "exit:0:" })));
            Assert.That(TestState.GetBalance(target), Is.EqualTo((UInt256)(uint)((newAccount ? 0 : 10) + (opcode == Instruction.CALL ? value : 0))));
            // As in Geth, the struct log and the JavaScript step both leave out the state gas spilled into gas_left.
            GethTxTraceEntry callEntry = native.Entries.First(entry => entry.Opcode == opcode.ToString());
            Assert.That(callEntry.GasCost, Is.EqualTo(extra + forwarded));
        }
    }

    [Test]
    public void Insufficient_balance_call_has_enter_exit_without_fault([Values(Instruction.CALL, Instruction.CALLCODE)] Instruction opcode)
    {
        TestState.CreateAccount(TestItem.AddressC, 10);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString("00"), Prague.Instance);
        byte[] code = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(UInt256.MaxValue)
            .PushData(TestItem.AddressC).PushData(10000).Op(opcode).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx((2UL, 0), 100000, code);
        string result = RunTrace(block, transaction, CallTracer, out GethLikeTxTrace native);
        using (native)
        {
            Assert.That(result, Is.EqualTo(JsonSerializer.Serialize(new[]
            {
                "step:21600:78979:0:7:10000:0:10:true", "enter:12300", "exit:0:insufficient balance for transfer"
            })));
        }
    }

    [TestCase(Instruction.CALL, 0UL, 8000UL, 1, false, 40UL, "out of gas: out of gas")]
    [TestCase(Instruction.CALLCODE, 0UL, 8000UL, 1, false, 19040UL, "out of gas")]
    [TestCase(Instruction.CALL, 0UL, 50000UL, 0, true, 40UL, "out of gas: gas uint64 overflow")]
    [TestCase(Instruction.CALLCODE, 0UL, 50000UL, 0, true, 40UL, "out of gas: gas uint64 overflow")]
    [TestCase(Instruction.DELEGATECALL, 0UL, 50000UL, 0, true, 40UL, "out of gas: gas uint64 overflow")]
    [TestCase(Instruction.CALL, 2UL, 2599UL, 0, false, 100UL, "out of gas: out of gas")]
    [TestCase(Instruction.CALLCODE, 2UL, 2599UL, 0, false, 100UL, "out of gas: out of gas")]
    [TestCase(Instruction.DELEGATECALL, 2UL, 2599UL, 0, false, 100UL, "out of gas: out of gas")]
    [TestCase(Instruction.CALL, 2UL, 8000UL, 1, false, 100UL, "out of gas: out of gas")]
    [TestCase(Instruction.CALLCODE, 2UL, 8000UL, 1, false, 100UL, "out of gas: out of gas")]
    [TestCase(Instruction.CALL, 3UL, 12000UL, 1, false, 100UL, "out of gas: out of gas")]
    [TestCase(Instruction.CALLCODE, 3UL, 12000UL, 1, false, 100UL, "out of gas: out of gas")]
    public void Call_gas_failure_keeps_fork_specific_attempted_cost(Instruction opcode, ulong fork, ulong entryGas,
        int value, bool oversizedGas, ulong expectedCost, string error)
    {
        TestState.CreateAccount(TestItem.AddressC, 10);
        TestState.InsertCode(TestItem.AddressC, Bytes.FromHexString("00"), SpecProvider.GetSpec((ForkActivation)fork));
        Prepare builder = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0);
        if (opcode != Instruction.DELEGATECALL) builder = builder.PushData(value);
        byte[] code = builder.PushData(TestItem.AddressC).PushData(oversizedGas ? UInt256.MaxValue : 10000).Op(opcode).Done;
        int inputs = opcode == Instruction.DELEGATECALL ? 6 : 7;
        (Block block, Transaction transaction) = PrepareTx((fork, 0), 100000, code);
        transaction.GasLimit = IntrinsicGasCalculator.Calculate(transaction, SpecProvider.GetSpec(block.Header), block.Header.GasLimit).Standard + (ulong)(inputs * 3) + entryGas;
        string result = RunTrace(block, transaction, ErrorTracer, out GethLikeTxTrace native);
        using (native)
            Assert.That(result, Is.EqualTo(JsonSerializer.Serialize(new[] { $"step:{expectedCost}:{error}" })));
    }

    [Test]
    public void Call_stack_underflow_precedes_gas_checks(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL)] Instruction opcode,
        [Values(0UL, 2UL, 3UL)] ulong fork, [Values] bool oneMissing)
    {
        int required = opcode == Instruction.DELEGATECALL ? 6 : 7;
        int present = oneMissing ? required - 1 : 0;
        Prepare builder = Prepare.EvmCode;
        for (int i = 0; i < present; i++) builder = builder.PushData(0);
        (Block block, Transaction transaction) = PrepareTx((fork, 0), 100000, builder.Op(opcode).Done);
        transaction.GasLimit = IntrinsicGasCalculator.Calculate(transaction, SpecProvider.GetSpec(block.Header), block.Header.GasLimit).Standard + (ulong)(present * 3);
        string result = RunTrace(block, transaction, ErrorTracer, out GethLikeTxTrace native);
        using (native)
            Assert.That(result, Is.EqualTo(JsonSerializer.Serialize(new[] { $"step:{(fork == 0 ? 40 : 100)}:stack underflow ({present} <=> {required})" },
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
    }

    [TestCase(false, 50000, false, "step:100:out of gas: write protection")]
    [TestCase(false, 2620, false, "step:100:out of gas: write protection")]
    [TestCase(false, 50000, true, "step:100:gas uint64 overflow")]
    [TestCase(true, 50000, false, "step:21600:")]
    public void Static_frame_call_value_failure_obeys_precondition_order(bool callCode, int childGas, bool invalidMemory, string expected)
    {
        TestState.CreateAccount(TestItem.AddressC, 10);
        TestState.CreateAccount(TestItem.AddressE, 10);
        TestState.InsertCode(TestItem.AddressE, Bytes.FromHexString("00"), Prague.Instance);
        byte[] child = Prepare.EvmCode.PushData(0).PushData(0).PushData(invalidMemory ? 1 : 0)
            .PushData(invalidMemory ? UInt256.MaxValue : UInt256.Zero).PushData(1).PushData(TestItem.AddressE).PushData(10000)
            .Op(callCode ? Instruction.CALLCODE : Instruction.CALL).Done;
        TestState.InsertCode(TestItem.AddressC, child, Prague.Instance);
        byte[] code = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(TestItem.AddressC).PushData(childGas)
            .Op(Instruction.STATICCALL).Done;
        (Block block, Transaction transaction) = PrepareTx((2UL, 0), 100000, code);
        string result = RunTrace(block, transaction, ErrorTracer, out GethLikeTxTrace native);
        using (native)
            Assert.That(result, Is.EqualTo(JsonSerializer.Serialize(new[] { expected })));
    }

    [Test]
    public void Depth_rejected_call_emits_balanced_callbacks_without_fault(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction opcode)
    {
        Prepare builder = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0);
        if (opcode is Instruction.CALL or Instruction.CALLCODE) builder = builder.PushData(0);
        byte[] code = builder.PushData(Recipient).Op(Instruction.GAS).Op(opcode).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx((1UL, 0), 1_000_000_000_000UL, code,
            blockGasLimit: 1_000_000_000_000UL);
        const string tracer = """
            {
                enters: 0, exits: 0, faults: 0, rejected: [], deep: 0,
                step: function(log) {
                    if (log.getDepth() == 1025 && log.op.toNumber() >= 0xf0 && !log.getError()) this.deep++;
                },
                fault: function(log) { this.faults++; },
                enter: function(frame) { this.enters++; },
                exit: function(frame) {
                    this.exits++;
                    if (frame.getError()) this.rejected.push([frame.getGasUsed(), frame.getError()]);
                },
                result: function() { return [this.enters, this.exits, this.faults, this.rejected, this.deep]; }
            }
            """;
        string result = RunTrace(block, transaction, tracer, out GethLikeTxTrace native);
        using (native)
            Assert.That(result, Is.EqualTo("[1025,1025,0,[[0,\"max call depth exceeded\"]],1]"));
    }

    [Test]
    public void Rejected_call_keeps_caller_views_for_post_step()
    {
        byte[] code = Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.MSTORE)
            .PushData(0).PushData(0).PushData(0).PushData(0).PushData(1_000.Ether)
            .PushData(TestItem.AddressC).PushData(50_000).Op(Instruction.CALL).Op(Instruction.STOP).Done;
        (Block block, Transaction transaction) = PrepareTx((2UL, 0), 100_000, code);
        const string tracer = """
            {
                rejected: false,
                views: null,
                step: function() {},
                fault: function() {},
                enter: function() {},
                exit: function(frame) { if (frame.getError()) this.rejected = true; },
                postStep: function(log) {
                    if (log.op.toString() === 'CALL')
                        this.views = [log.stack.length(), log.memory.length(), log.memory.getUint(0).toString()];
                },
                result: function() { return [this.rejected, this.views]; }
            }
            """;

        string result = RunTrace(block, transaction, tracer, out GethLikeTxTrace native);
        using (native)
            Assert.That(result, Is.EqualTo("[true,[7,32,\"42\"]]"));
    }

    private const string ErrorTracer = """
        {
            events: [],
            step: function(log) { if ([0xf1,0xf2,0xf4].indexOf(log.op.toNumber()) >= 0) this.events.push("step:" + log.getCost() + ":" + (log.getError() || "")); },
            fault: function(log) { this.events.push("fault:" + log.getError()); },
            result: function() { return this.events; }
        }
        """;

    private string RunTrace(Block block, Transaction transaction, string tracerCode, out GethLikeTxTrace nativeResult)
    {
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, SpecProvider.GetSpec(block.Header),
            GethTraceOptions.Default with { EnableMemory = true, Tracer = tracerCode });
        using GethLikeTxMemoryTracer native = new(transaction, GethTraceOptions.Default);
        tracer.StartNewBlockTrace(block);
        ITxTracer javascript = ((IBlockTracer)tracer).StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, SpecProvider.GetSpec(block.Header)), new CompositeTxTracer(javascript, native));
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();
        nativeResult = native.BuildResult();
        return JsonSerializer.Serialize(trace.CustomTracerResult, EthereumJsonSerializer.JsonOptions);
    }

    private static IEnumerable<TestCaseData> CallCases()
    {
        foreach (Instruction opcode in new[] { Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL })
            for (ulong fork = 0; fork <= 3; fork++)
                foreach (bool warm in new[] { false, true })
                    foreach (bool newAccount in new[] { false, true })
                        foreach (int value in opcode == Instruction.DELEGATECALL ? new[] { 0 } : new[] { 0, 1 })
                            foreach (int memory in new[] { 0, 32 })
                                foreach (bool maximum in fork == 0 ? new[] { false } : new[] { false, true })
                                    yield return new TestCaseData(opcode, fork, warm, newAccount, value, memory, maximum, 250000UL, false);

        foreach (Instruction opcode in new[] { Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL })
            foreach (ulong fork in new[] { 0UL, 2UL, 3UL })
                yield return new TestCaseData(opcode, fork, false, false, 0, 32, false, 250000UL, true);
        yield return new TestCaseData(Instruction.CALL, 3UL, false, true, 1, 32, true, 20000000UL, false);
        yield return new TestCaseData(Instruction.CALL, 3UL, false, true, 1, 32, false, 20000000UL, false);
    }

    private const string CallTracer = """
        {
            events: [],
            step: function(log, db) {
                if ([0xf1,0xf2,0xf4].indexOf(log.op.toNumber()) < 0) return;
                var target = toAddress(log.stack.peek(1).toString(16).padStart(40, "0"));
                this.stepCost = log.getCost();
                this.events.push("step:" + log.getCost() + ":" + log.getGas() + ":" + log.getRefund() + ":" + log.stack.length() + ":" + log.stack.peek(0).toString() + ":" + log.memory.length() + ":" + db.getBalance(target).toString() + ":" + db.exists(target));
            },
            postStep: function(log) { if ([0xf1,0xf2,0xf4].indexOf(log.op.toNumber()) >= 0 && log.getCost() !== this.stepCost) this.events.push("postStep:" + log.getCost()); },
            fault: function(log) { this.events.push("fault:" + log.getError()); },
            enter: function(frame) { this.events.push("enter:" + frame.getGas()); },
            exit: function(frame) { this.events.push("exit:" + frame.getGasUsed() + ":" + (frame.getError() || "")); },
            result: function() { return this.events; }
        }
        """;
}
