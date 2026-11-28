// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using ZstdSharp;

namespace Nethermind.Specs.ChainSpecStyle;

public class ZstdChainSpecLoader(IChainSpecLoader decompressedLoader) : IChainSpecLoader
{
    public ChainSpec Load(Stream streamData)
    {
        using DecompressionStream decompressedStream = new(streamData);
        return decompressedLoader.Load(decompressedStream);
    }
}
