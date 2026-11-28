// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Text;
using Nethermind.Specs.ChainSpecStyle;
using NUnit.Framework;
using ZstdSharp;

namespace Nethermind.Specs.Test.ChainSpecStyle;

[TestFixture]
public class ZstdChainSpecLoaderTests
{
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
