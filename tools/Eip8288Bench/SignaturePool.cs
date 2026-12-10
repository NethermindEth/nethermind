// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using Ethereum.PostQuantum;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Tools.Eip8288Bench;

/// <summary>Distinct leanSPHINCS claims signed in-process under one key derived from a fixed seed, generated once and outside
/// every timed section.</summary>
/// <remarks>File layout: per record a 32-byte message then its <see cref="Eip8141Constants.LeanSphincsSignatureSize"/>-byte
/// signature. Claims differ by message only; the guest binds each (message, key) claim the same way, so a distinct-key set
/// costs the same circuit work per signature.</remarks>
internal sealed class SignaturePool
{
    private const int RecordBytes = 32 + Eip8141Constants.LeanSphincsSignatureSize;

    /// <summary>The seed the builder benchmark signs under too, so both benchmarks prove the same claims.</summary>
    private static readonly byte[] Seed = ValueKeccak.Compute("eip8288-bench-v2"u8).ToByteArray();

    private SignaturePool(byte[] publicKey, List<(ValueHash256 Message, byte[] Signature)> records)
    {
        PublicKey = publicKey;
        Records = records;
    }

    /// <summary>The 36-byte leanSPHINCS public key every record is signed under.</summary>
    public byte[] PublicKey { get; }
    public List<(ValueHash256 Message, byte[] Signature)> Records { get; }

    /// <summary>Loads <paramref name="path"/>, signing the missing tail so it holds at least <paramref name="count"/> claims.</summary>
    public static SignaturePool LoadOrCreate(string path, int count, int parallelism)
    {
        byte[] key;
        using (SphincsSecretKey secretKey = SphincsSecretKey.FromSeed(Seed)) key = secretKey.GetPublicKey();

        List<(ValueHash256, byte[])> records = [];
        if (File.Exists(path))
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length % RecordBytes != 0) throw new InvalidDataException($"{path} is not a signature pool; delete it to regenerate");
            for (int offset = 0; offset < bytes.Length; offset += RecordBytes)
                records.Add((new ValueHash256(bytes.AsSpan(offset, 32)), bytes.AsSpan(offset + 32, Eip8141Constants.LeanSphincsSignatureSize).ToArray()));
        }
        if (records.Count < count)
        {
            Stopwatch watch = Stopwatch.StartNew();
            (ValueHash256, byte[])[] generated = new (ValueHash256, byte[])[count - records.Count];
            int start = records.Count;
            // One native key per worker, so no key is shared across threads.
            Parallel.For(0, generated.Length, new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                () => SphincsSecretKey.FromSeed(Seed),
                (i, _, secretKey) =>
                {
                    ValueHash256 message = Message(start + i);
                    generated[i] = (message, secretKey.Sign(Eip8288Dependencies.Map(key, message).SignedMessage));
                    return secretKey;
                },
                static secretKey => secretKey.Dispose());
            using (FileStream stream = new(path, FileMode.Append))
                foreach ((ValueHash256 message, byte[] signature) in generated)
                {
                    stream.Write(message.Bytes);
                    stream.Write(signature);
                }
            records.AddRange(generated);
            Console.Error.WriteLine($"signed {generated.Length} claims in {watch.Elapsed.TotalSeconds:F1} s with {parallelism} workers");
        }
        SignaturePool pool = new(key, records);
        // A pool from another seed or package version would fail inside the timed run; check one claim up front.
        if (!NativeLeanSphincsVerifier.Instance.Verify(key, Eip8288Dependencies.Map(key, pool.Records[0].Message).SignedMessage, pool.Records[0].Signature))
            throw new InvalidDataException($"{path} does not verify under the benchmark's leanSPHINCS key; delete it to regenerate");
        return pool;
    }

    private static ValueHash256 Message(int index)
    {
        Span<byte> seed = stackalloc byte[4 + 16];
        "eip8288-bench-v1"u8.CopyTo(seed);
        BinaryPrimitives.WriteInt32BigEndian(seed[16..], index);
        return ValueKeccak.Compute(seed);
    }
}
