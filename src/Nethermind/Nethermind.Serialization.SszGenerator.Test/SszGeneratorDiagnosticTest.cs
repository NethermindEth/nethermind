// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nethermind.Int256;
using Nethermind.Serialization.Ssz;
using Nethermind.Serialization.Ssz.Merkleization;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Nethermind.Serialization.SszGenerator.Test;

public class SszGeneratorDiagnosticTest
{
    private const int ProgressiveContainerStackAllocationLimit = 32;

    [TestCase("public static int Length() ", "=> 4;", "=> 8;", "")]
    [TestCase("public static int Length() ", "{ return 4; }", "=> 8;", "")]
    [TestCase("public static int Length() ", "=> 4;", "{ return 8; }", "")]
    [TestCase("public static int Value { get ", "=> 4;", "{ return 8; }", "} public static int Length() => Value;")]
    [TestCase("static int four = 4, eight = 8; public static ref readonly int Value { get ", "=> ref four;", "{ return ref eight; }", "} public static int Length() => Value;")]
    [TestCase("public struct Holder { public int Value; public Holder(bool _) ", "=> Value = 4;", "{ Value = 8; }", "} public static int Length() => new Holder(true).Value;")]
    public void Preset_selection_preserves_expression_and_block_bodies(string member, string defaultBody, string alternateBody, string rest)
    {
        string declaration = "public static class Preset { public static bool Alternate; " + member;
        rest += "}";
        MethodInfo select = CreateSszGenerator().GetType().GetMethod("SelectPresetBodies", BindingFlags.NonPublic | BindingFlags.Static)!;
        string generated = (string)select.Invoke(null, [declaration + defaultBody + rest, declaration + alternateBody + rest, "Alternate"])!;
        CSharpCompilation compilation = CSharpCompilation.Create("Preset" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(generated)], BuildMetadataReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        Type preset = Assembly.Load(stream.ToArray()).GetType("Preset")!;
        Assert.That(preset.GetMethod("Length")!.Invoke(null, null), Is.EqualTo(4));
        preset.GetField("Alternate")!.SetValue(null, true);
        Assert.That(preset.GetMethod("Length")!.Invoke(null, null), Is.EqualTo(8));
    }

    [Test]
    public void Preset_selection_rejects_mismatched_signatures()
    {
        MethodInfo select = CreateSszGenerator().GetType().GetMethod("SelectPresetBodies", BindingFlags.NonPublic | BindingFlags.Static)!;
        TargetInvocationException exception = Assert.Throws<TargetInvocationException>(() => select.Invoke(null,
            ["class C { int Length() => 4; }", "class C { int Other() => 8; }", "true"]))!;
        Assert.That(exception.InnerException, Is.TypeOf<InvalidOperationException>().With.Message.Contains("signatures differ"));
    }

    [TestCase(0, false)]
    [TestCase(3, false)]
    [TestCase(4, false)]
    [TestCase(5, false)]
    [TestCase(33, false)]
    [TestCase(32, true)]
    [TestCase(33, true)]
    [TestCase(1, true, 31)]
    [TestCase(1, true, 32)]
    public void Generated_scratch_boundaries_preserve_roots(int fieldCount, bool progressive, int leadingGap = 0)
    {
        StringBuilder members = new();
        for (int i = 0; i < fieldCount; i++)
        {
            if (progressive) members.AppendLine($"[SszField({leadingGap + i})]");
            members.AppendLine($"public ulong Field{i} {{ get; set; }} = {i + 1};");
        }
        string source = $$"""
            using System;
            using Nethermind.Int256;
            using Nethermind.Serialization.Ssz;
            // Without locals init, stale stack memory would show up in the root.
            [SszContainer, System.Runtime.CompilerServices.SkipLocalsInit]
            public partial class BoundaryContainer
            {
                {{members}}
                public static (UInt256, long, long) Measure()
                {
                    BoundaryContainer value = new();
                    for (int i = 0; i < 100; i++) Merkleize(value, out _);
                    // Measure several windows so a one-off runtime allocation on this thread cannot flake a bound.
                    Span<long> windows = stackalloc long[5];
                    UInt256 root = default;
                    for (int w = 0; w < windows.Length; w++)
                    {
                        long before = GC.GetAllocatedBytesForCurrentThread();
                        for (int i = 0; i < 100; i++) Merkleize(value, out root);
                        windows[w] = GC.GetAllocatedBytesForCurrentThread() - before;
                    }
                    windows.Sort();
                    return (root, windows[0], windows[^2]);
                }
            }
            """;
        CSharpParseOptions options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        RunGenerator(source, options, $"ScratchBoundary{fieldCount}{progressive}{leadingGap}", out Compilation compilation);
        using MemoryStream stream = new();
        Microsoft.CodeAnalysis.Emit.EmitResult emitted = compilation.Emit(stream);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        Assembly assembly = Assembly.Load(stream.ToArray());
        (UInt256 actual, long minAllocated, long allocated) =
            ((UInt256, long, long))assembly.GetType("BoundaryContainer")!.GetMethod("Measure")!.Invoke(null, null)!;

        UInt256[] fields = new UInt256[leadingGap + fieldCount];
        for (int i = 0; i < fieldCount; i++) fields[leadingGap + i] = (ulong)(i + 1);
        UInt256 expected;
        if (progressive)
        {
            Merkle.MerkleizeProgressive(out expected, fields);
            byte[] activeFields = new byte[(fields.Length + 7) / 8];
            for (int i = leadingGap; i < fields.Length; i++) activeFields[i / 8] |= (byte)(1 << (i % 8));
            Merkle.MixInActiveFields(ref expected, activeFields);
        }
        else
        {
            Merkle.Merkleize(out expected, fields);
        }
        bool expectsHeapAllocation = progressive && fields.Length > ProgressiveContainerStackAllocationLimit;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(expectsHeapAllocation ? minAllocated : allocated, expectsHeapAllocation ? Is.GreaterThan(0) : Is.Zero);
        }
    }

    [Test]
    public void Converter_without_public_const_length_reports_diagnostic()
    {
        const string source = """
            using System;
            using Nethermind.Serialization.Ssz.Merkleization;
            using Nethermind.Serialization.Ssz;

            [SszContainer]
            public partial struct BadContainer
            {
                public BadFixedBytes Value { get; set; }
            }

            public readonly struct BadFixedBytes
            {
            }

            [SszVectorTypeConverter<BadFixedBytes>]
            public static class BadFixedBytesConverter
            {
                public static int Length => 4;

                public static BadFixedBytes FromSpan(ReadOnlySpan<byte> span) => default;

                public static void FromSpan(ReadOnlySpan<byte> span, Span<BadFixedBytes> values)
                {
                }

                public static void ToSpan(Span<byte> span, BadFixedBytes value)
                {
                }

                public static void ToSpan(Span<byte> span, ReadOnlySpan<BadFixedBytes> values)
                {
                }

                public static void Feed(ref Merkleizer merkleizer, BadFixedBytes value)
                {
                }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        Diagnostic diagnostic = GetSsz003Diagnostic(source, parseOptions, nameof(Converter_without_public_const_length_reports_diagnostic));
        Assert.That(diagnostic.GetMessage(), Does.Contain("public const int Length"));
    }

    [Test]
    public void Converter_without_from_span_reports_diagnostic()
    {
        const string source = """
            using System;
            using Nethermind.Serialization.Ssz.Merkleization;
            using Nethermind.Serialization.Ssz;

            [SszContainer]
            public partial struct BadContainer
            {
                public BadFixedBytes Value { get; set; }
            }

            public readonly struct BadFixedBytes
            {
            }

            [SszVectorTypeConverter<BadFixedBytes>]
            public static class BadFixedBytesConverter
            {
                public const int Length = 4;

                public static void ToSpan(Span<byte> span, BadFixedBytes value)
                {
                }

                public static void ToSpan(Span<byte> span, ReadOnlySpan<BadFixedBytes> values)
                {
                }

                public static void Feed(ref Merkleizer merkleizer, BadFixedBytes value)
                {
                }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        Diagnostic diagnostic = GetSsz003Diagnostic(source, parseOptions, nameof(Converter_without_from_span_reports_diagnostic));
        Assert.That(diagnostic.GetMessage(), Does.Contain("FromSpan"));
    }

    [Test]
    public void Converter_without_feed_reports_diagnostic()
    {
        const string source = """
            using System;
            using Nethermind.Serialization.Ssz;

            [SszContainer]
            public partial struct BadContainer
            {
                public BadFixedBytes Value { get; set; }
            }

            public readonly struct BadFixedBytes
            {
            }

            [SszVectorTypeConverter<BadFixedBytes>]
            public static class BadFixedBytesConverter
            {
                public const int Length = 4;

                public static BadFixedBytes FromSpan(ReadOnlySpan<byte> span) => default;

                public static void FromSpan(ReadOnlySpan<byte> span, Span<BadFixedBytes> values)
                {
                }

                public static void ToSpan(Span<byte> span, BadFixedBytes value)
                {
                }

                public static void ToSpan(Span<byte> span, ReadOnlySpan<BadFixedBytes> values)
                {
                }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        Diagnostic diagnostic = GetSsz003Diagnostic(source, parseOptions, nameof(Converter_without_feed_reports_diagnostic));
        Assert.That(diagnostic.GetMessage(), Does.Contain("Feed"));
    }

    [Test]
    public void Duplicate_converters_for_same_type_report_diagnostic()
    {
        const string source = """
            using System;
            using Nethermind.Serialization.Ssz.Merkleization;
            using Nethermind.Serialization.Ssz;

            [SszContainer]
            public partial struct DuplicateContainer
            {
                public DuplicateFixedBytes Value { get; set; }
            }

            public readonly struct DuplicateFixedBytes
            {
            }

            [SszVectorTypeConverter<DuplicateFixedBytes>]
            public static class FirstDuplicateFixedBytesConverter
            {
                public const int Length = 4;

                public static DuplicateFixedBytes FromSpan(ReadOnlySpan<byte> span) => default;

                public static void FromSpan(ReadOnlySpan<byte> span, Span<DuplicateFixedBytes> values)
                {
                }

                public static void ToSpan(Span<byte> span, DuplicateFixedBytes value)
                {
                }

                public static void ToSpan(Span<byte> span, ReadOnlySpan<DuplicateFixedBytes> values)
                {
                }

                public static void Feed(ref Merkleizer merkleizer, DuplicateFixedBytes value)
                {
                }
            }

            [SszVectorTypeConverter<DuplicateFixedBytes>]
            public static class SecondDuplicateFixedBytesConverter
            {
                public const int Length = 4;

                public static DuplicateFixedBytes FromSpan(ReadOnlySpan<byte> span) => default;

                public static void FromSpan(ReadOnlySpan<byte> span, Span<DuplicateFixedBytes> values)
                {
                }

                public static void ToSpan(Span<byte> span, DuplicateFixedBytes value)
                {
                }

                public static void ToSpan(Span<byte> span, ReadOnlySpan<DuplicateFixedBytes> values)
                {
                }

                public static void Feed(ref Merkleizer merkleizer, DuplicateFixedBytes value)
                {
                }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        Diagnostic diagnostic = GetSsz003Diagnostic(source, parseOptions, nameof(Duplicate_converters_for_same_type_report_diagnostic));
        Assert.That(diagnostic.GetMessage(), Does.Contain("Multiple SSZ converters"));
    }

    [Test]
    public void Bitlist_with_limit_beyond_int_range_reports_diagnostic()
    {
        const string source = """
            using System.Collections;
            using Nethermind.Serialization.Ssz;

            [SszContainer]
            public partial struct HugeBitlistContainer
            {
                [SszList(1_099_511_627_776)]
                public BitArray? Bits { get; set; }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        Diagnostic diagnostic = GetSsz003Diagnostic(source, parseOptions, nameof(Bitlist_with_limit_beyond_int_range_reports_diagnostic));
        Assert.That(diagnostic.GetMessage(), Does.Contain("BitArray cannot exceed int.MaxValue bits"));
    }

    [Test]
    public void Converter_backed_primitive_collections_emit_converter_calls()
    {
        const string source = """
            using System;
            using Nethermind.Serialization.Ssz;

            [SszContainer]
            public partial struct PrimitiveCollectionContainer
            {
                [SszVector(3)]
                public bool[]? Bools { get; set; }

                [SszVector(2)]
                public int[]? Ints { get; set; }

                [SszList(2)]
                public long[]? Longs { get; set; }

                [SszVector(2)]
                public UInt128[]? Wides { get; set; }

                [SszVector(2)]
                public PrimitiveEnum[]? Enums { get; set; }
            }

            public enum PrimitiveEnum : uint
            {
                A = 1,
                B = 2,
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        string generated = GetGeneratedSource(source, parseOptions, nameof(Converter_backed_primitive_collections_emit_converter_calls), "Serialization.SszCodec.PrimitiveCollectionContainer.cs");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(generated, Does.Contain("BooleanSszBasicTypeConverter.ToSpan"));
            Assert.That(generated, Does.Contain("BooleanSszBasicTypeConverter.FromSpan"));
            Assert.That(generated, Does.Not.Contain("ValidateBooleans"));
            Assert.That(generated, Does.Not.Contain("ValidateBoolean"));
            Assert.That(generated, Does.Contain("Int32SszBasicTypeConverter.ToSpan"));
            Assert.That(generated, Does.Contain("Int32SszBasicTypeConverter.FromSpan"));
            Assert.That(generated, Does.Contain("MerkleizeBasicVectorWithConverter<int>"));
            Assert.That(generated, Does.Contain("Int64SszBasicTypeConverter.ToSpan"));
            Assert.That(generated, Does.Contain("Int64SszBasicTypeConverter.FromSpan"));
            Assert.That(generated, Does.Contain("MerkleizeBasicListWithConverter<long>"));
            Assert.That(generated, Does.Contain("UInt128SszBasicTypeConverter.ToSpan"));
            Assert.That(generated, Does.Contain("UInt128SszBasicTypeConverter.FromSpan"));
            Assert.That(generated, Does.Contain("MerkleizeBasicVectorWithConverter<UInt128>"));
            Assert.That(generated, Does.Contain("UInt32SszBasicTypeConverter.ToSpan"));
            Assert.That(generated, Does.Contain("UInt32SszBasicTypeConverter.FromSpan"));
            Assert.That(generated, Does.Contain("MerkleizeBasicVectorWithConverter<uint>"));
            Assert.That(generated, Does.Not.Contain("SszBasicTypeConverter.MerkleizeVector"));
            Assert.That(generated, Does.Not.Contain("SszBasicTypeConverter.MerkleizeList"));
            Assert.That(generated, Does.Not.Contain("SszBasicTypeConverter.MerkleizeProgressiveList"));
            Assert.That(generated, Does.Contain("MemoryMarshal.Cast<PrimitiveEnum, uint>"));
            Assert.That(generated, Does.Not.Contain("EncodeItemsWithConverter"));
            Assert.That(generated, Does.Not.Contain("DecodeItemsWithConverter"));
            Assert.That(generated, Does.Not.Contain("SszLib.Encode"));
            Assert.That(generated, Does.Not.Contain("SszLib.Decode"));
            Assert.That(generated, Does.Not.Contain("using Nethermind.Core;"));
            Assert.That(generated, Does.Not.Contain("using Nethermind.Core.Crypto;"));
            Assert.That(generated, Does.Not.Contain("using Nethermind.Serialization.Ssz.SszBasicTypeConverters;"));
        }
    }

    [Test]
    public void Converter_backed_type_named_byte_outside_system_merkleizes_through_its_converter()
    {
        const string source = """
            using System;
            using Nethermind.Serialization.Ssz;
            using Nethermind.Serialization.Ssz.Merkleization;

            [SszContainer]
            public partial struct CustomByteContainer
            {
                [SszList(4)]
                public Custom.Byte[]? Items { get; set; }
            }

            namespace Custom
            {
                public readonly struct Byte
                {
                }

                [SszBasicTypeConverter<Byte>]
                public static class ByteConverter
                {
                    public const int Length = 1;

                    public static Byte FromSpan(ReadOnlySpan<byte> span) => default;

                    public static void FromSpan(ReadOnlySpan<byte> span, Span<Byte> values)
                    {
                    }

                    public static void ToSpan(Span<byte> span, Byte value)
                    {
                    }

                    public static void ToSpan(Span<byte> span, ReadOnlySpan<Byte> values)
                    {
                    }

                    public static void Feed(ref Merkleizer merkleizer, Byte value)
                    {
                    }
                }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        string generated = GetGeneratedSource(source, parseOptions, nameof(Converter_backed_type_named_byte_outside_system_merkleizes_through_its_converter), "Serialization.SszCodec.CustomByteContainer.cs");

        Assert.That(generated, Does.Contain("MerkleizeBasicListWithConverter<Byte>(container.Items"));
    }

    [Test]
    public void Containers_sharing_a_name_across_namespaces_generate_separate_codecs()
    {
        const string source = """
            using Nethermind.Serialization.Ssz;

            namespace Forks
            {
                [SszContainer]
                public partial class Body
                {
                    public ulong Newest { get; set; }
                }
            }

            namespace Forks.Old
            {
                [SszContainer]
                public partial class Body : Forks.Body
                {
                    [SszIgnore]
                    public new ulong Newest { get; set; }
                    public ulong Oldest { get; set; }
                }

                [SszContainer]
                public partial class Block
                {
                    public Body? Body { get; set; }
                }
            }
            """;

        CSharpParseOptions parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        RunGenerator(source, parseOptions, nameof(Containers_sharing_a_name_across_namespaces_generate_separate_codecs), out Compilation output);

        Assert.That(output.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    private static Diagnostic GetSsz003Diagnostic(string source, CSharpParseOptions parseOptions, string assemblyName)
    {
        GeneratorDriverRunResult result = RunGenerator(source, parseOptions, assemblyName);

        foreach (Diagnostic candidate in result.Diagnostics)
        {
            if (candidate.Id == "SSZ003")
            {
                return candidate;
            }
        }

        Assert.Fail("Expected SSZ003 diagnostic.");
        return null!;
    }

    private static string GetGeneratedSource(string source, CSharpParseOptions parseOptions, string assemblyName, string hintName)
    {
        GeneratorDriverRunResult result = RunGenerator(source, parseOptions, assemblyName);

        foreach (SyntaxTree generatedTree in result.GeneratedTrees)
        {
            if (Path.GetFileName(generatedTree.FilePath) == hintName)
            {
                return generatedTree.GetText().ToString();
            }
        }

        Assert.Fail($"Expected generated source {hintName}.");
        return string.Empty;
    }

    [Test]
    public void Json_shapes_preserve_field_order_and_original_partial_declaration_position([Values] bool reversed)
    {
        const string source = """
            using System.Text.Json;
            namespace Nethermind.Core.Crypto
            {
                public class Hash256 { public byte[] Bytes { get; set; } = [1]; }
            }
            namespace Nethermind.BeaconChain.Types
            {
                public class ArrayEntry { public Nethermind.Core.Crypto.Hash256[] Proof { get; set; } = [new()]; }
                public class Item
                {
                    public ulong First { get; set; }
                    public ulong Second { get; set; }
                    public ArrayEntry[] Deposits { get; set; } = [new()];
                }
            }
            namespace Nethermind.BeaconChain.Api.Common
            {
                internal static partial class BeaconJsonWriter
                {
                    public static void Before() { }
                    public static partial void WriteItem(Utf8JsonWriter w, Nethermind.BeaconChain.Types.Item item);
                    private static partial void WriteDeposits(Utf8JsonWriter w, Nethermind.BeaconChain.Types.ArrayEntry[] itemArrayEntry);
                    public static void After() { }
                    private static void WriteHexValue(Utf8JsonWriter w, byte[] value) => w.WriteStringValue(System.Convert.ToHexString(value));
                    private static void WriteUInt(Utf8JsonWriter w, string name, ulong value) => w.WriteString(name, value.ToString());
                }
            }
            """;
        string fields = reversed ? "Second=second First=first Deposits=deposits" : "First=first Second=second Deposits=deposits";
        CSharpCompilation input = CSharpCompilation.Create("JsonShapeContract", [CSharpSyntaxTree.ParseText(source)],
            BuildMetadataReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new BeaconJsonShapeGenerator().AsSourceGenerator()],
            additionalTexts: [new JsonSchema("ArrayEntry Proof=proof\nItem " + fields + "\nmethod public WriteItem Item item - object\nmethod private WriteDeposits ArrayEntry itemArrayEntry deposits array")]);
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out Compilation output, out _);
        string generated = driver.GetRunResult().Results[0].GeneratedSources[0].SourceText.ToString();
        if (reversed)
        {
            Assert.That(generated, Does.Contain("#error Beacon JSON generation failed: Unknown or reordered property"));
            return;
        }

        using MemoryStream image = new();
        Microsoft.CodeAnalysis.Emit.EmitResult result = output.Emit(image);
        Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        Assembly assembly = Assembly.Load(image.ToArray());
        MethodInfo[] methods = assembly.GetType("Nethermind.BeaconChain.Api.Common.BeaconJsonWriter")!
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Array.Sort(methods, static (a, b) => a.MetadataToken.CompareTo(b.MetadataToken));
        Assert.That(Array.ConvertAll(methods, static m => m.Name), Is.EqualTo(new[] { "Before", "WriteItem", "WriteDeposits", "After", "WriteHexValue", "WriteUInt" }));
        using MemoryStream json = new();
        using (System.Text.Json.Utf8JsonWriter writer = new(json))
        {
            object item = Activator.CreateInstance(assembly.GetType("Nethermind.BeaconChain.Types.Item")!)!;
            item.GetType().GetProperty("First")!.SetValue(item, 7UL);
            item.GetType().GetProperty("Second")!.SetValue(item, 9UL);
            methods[1].Invoke(null, [writer, item]);
        }
        Assert.That(Encoding.UTF8.GetString(json.ToArray()), Is.EqualTo("{\"first\":\"7\",\"second\":\"9\",\"deposits\":[{\"proof\":[\"01\"]}]}"));
    }

    private sealed class JsonSchema(string text) : AdditionalText
    {
        public override string Path => "Contract.beacon-json";
        public override Microsoft.CodeAnalysis.Text.SourceText GetText(System.Threading.CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(text);
    }

    private static GeneratorDriverRunResult RunGenerator(string source, CSharpParseOptions parseOptions, string assemblyName)
        => RunGenerator(source, parseOptions, assemblyName, out _);

    private static GeneratorDriverRunResult RunGenerator(string source, CSharpParseOptions parseOptions, string assemblyName, out Compilation output)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            BuildMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(CreateSszGenerator())
            .WithUpdatedParseOptions(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out _);

        return driver.GetRunResult();
    }

    private static IIncrementalGenerator CreateSszGenerator(string name = "SszGenerator")
    {
        DirectoryInfo configurationDirectory = new(AppContext.BaseDirectory);
        DirectoryInfo artifactsBinDirectory = configurationDirectory.Parent?.Parent
            ?? throw new InvalidOperationException($"Cannot resolve artifacts/bin from {AppContext.BaseDirectory}");
        string generatorAssemblyPath = Path.Combine(
            artifactsBinDirectory.FullName,
            "Nethermind.Serialization.SszGenerator",
            configurationDirectory.Name,
            "Nethermind.Serialization.SszGenerator.dll");

        Assembly assembly = Assembly.LoadFrom(generatorAssemblyPath);
        Type generatorType = assembly.GetType(name, throwOnError: true)!;
        return (IIncrementalGenerator)Activator.CreateInstance(generatorType)!;
    }

    private static MetadataReference[] BuildMetadataReferences()
    {
        string? trustedPlatformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        Assert.That(trustedPlatformAssemblies, Is.Not.Null);

        string[] platformAssemblyPaths = trustedPlatformAssemblies!.Split(Path.PathSeparator);
        MetadataReference[] references = new MetadataReference[platformAssemblyPaths.Length + 3];
        for (int i = 0; i < platformAssemblyPaths.Length; i++)
        {
            references[i] = MetadataReference.CreateFromFile(platformAssemblyPaths[i]);
        }

        references[^3] = MetadataReference.CreateFromFile(typeof(SszContainerAttribute).Assembly.Location);
        references[^2] = MetadataReference.CreateFromFile(typeof(SszVectorTypeConverterAttribute<>).Assembly.Location);
        references[^1] = MetadataReference.CreateFromFile(typeof(UInt256).Assembly.Location);
        return references;
    }
}
