// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Reflection;
using System.Text;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;
using ZstdSharp;

namespace Nethermind.Specs.Test.ChainSpecStyle;

[TestFixture]
public class ZstdChainSpecLoaderTests
{
    [Test]
    public void Keeps_the_two_argument_constructor_with_optional_dictionary_path()
    {
        ConstructorInfo? constructor = typeof(ZstdChainSpecLoader).GetConstructor([typeof(IChainSpecLoader), typeof(string)]);
        Assert.That(constructor, Is.Not.Null);

        ParameterInfo dictionaryPath = constructor!.GetParameters()[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dictionaryPath.IsOptional, Is.True);
            Assert.That(dictionaryPath.DefaultValue, Is.Null);
        }
    }

    [Test]
    public void Loads_a_zstd_stream()
    {
        byte[] payload = Encoding.UTF8.GetBytes("generic chain specification payload");
        using MemoryStream compressed = new();
        using (CompressionStream compressor = new(compressed, leaveOpen: true))
        using (MemoryStream source = new(payload))
        {
            source.CopyTo(compressor);
        }

        compressed.Position = 0;
        RecordingLoader recordingLoader = new();

        _ = new ZstdChainSpecLoader(recordingLoader).Load(compressed);

        Assert.That(recordingLoader.Payload, Is.EqualTo(payload));
    }

    [Test]
    public void Loads_a_zstd_stream_with_an_explicit_dictionary()
    {
        byte[] dictionary = Encoding.UTF8.GetBytes("dictionary-backed chain specification payload with repeated words");
        byte[] payload = Encoding.UTF8.GetBytes("dictionary-backed chain specification payload");
        using MemoryStream compressed = new();
        using (Compressor zstdCompressor = new())
        {
            zstdCompressor.LoadDictionary(dictionary);
            using CompressionStream compressor = new(compressed, zstdCompressor, leaveOpen: true);
            compressor.Write(payload);
        }

        string dictionaryPath = Path.Combine(Path.GetTempPath(), $"{nameof(ZstdChainSpecLoaderTests)}-{Guid.NewGuid():N}.dict");
        File.WriteAllBytes(dictionaryPath, dictionary);
        try
        {
            compressed.Position = 0;
            RecordingLoader recordingLoader = new();

            _ = new ZstdChainSpecLoader(recordingLoader, dictionaryPath).Load(compressed);

            Assert.That(recordingLoader.Payload, Is.EqualTo(payload));
        }
        finally
        {
            File.Delete(dictionaryPath);
        }
    }

    private sealed class RecordingLoader : IChainSpecLoader
    {
        public byte[]? Payload { get; private set; }

        public ChainSpec Load(Stream streamData)
        {
            using MemoryStream payload = new();
            streamData.CopyTo(payload);
            Payload = payload.ToArray();
            return new ChainSpec();
        }
    }
}
