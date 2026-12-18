// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using Nethermind.Core.Extensions;
using Nethermind.Crypto.Blake2;

namespace Nethermind.Benchmarks.Evm
{
    /// <summary>
    /// Times every implementation of the BLAKE2b compression function next to the one
    /// <see cref="Blake2CompressMethod.Optimal"/> resolves to, which shows whether that choice is the fastest on the host.
    /// </summary>
    public class Blake2Benchmark
    {
        private readonly Blake2Compression _blake2Compression = new();
        private readonly byte[] _output = new byte[64];

        private readonly byte[] _input = Bytes.FromHexString("0000000148c9bdf267e6096a3ba7ca8485ae67bb2bf894fe72f36e3cf1361d5f3af54fa5d182e6ad7f520e511f6c3e2b8c68059b6bbd41fbabd9831f79217e1319cde05b61626300000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000300000000000000000000000000000001");

        /// <summary>BLAKE2b itself runs 12 rounds; the larger count shows the cost of a round apart from that of a call.</summary>
        [Params(12, 1_000)]
        public int Rounds { get; set; }

        [ParamsAllValues]
        public Blake2CompressMethod Method { get; set; }

        [GlobalSetup]
        public void Setup() => BinaryPrimitives.WriteInt32BigEndian(_input, Rounds);

        [Benchmark]
        public byte[] Compress()
        {
            _blake2Compression.Compress(_input, _output, Method);
            return _output;
        }
    }
}
