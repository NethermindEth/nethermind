// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using ZstdSharp;

namespace Nethermind.Specs.ChainSpecStyle;

public class ZstdChainSpecLoader(IChainSpecLoader decompressedLoader, string? dictionaryPath = null) : IChainSpecLoader
{
    public ChainSpec Load(Stream streamData)
    {
        using DecompressionStream decompressedStream = new(streamData);
        if (dictionaryPath is not null)
        {
            using FileStream dictionary = File.OpenRead(dictionaryPath);
            byte[] buffer = new byte[dictionary.Length];
            dictionary.ReadExactly(buffer);
            decompressedStream.LoadDictionary(buffer);
        }

        return decompressedLoader.Load(decompressedStream);
    }
}
