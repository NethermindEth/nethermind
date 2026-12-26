// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Network.Test;

namespace Nethermind.Network.Benchmarks
{
    public class HandshakeBenchmarks
    {
        [GlobalSetup]
        public void SetUp()
        {
            _trueCryptoRandom = new CryptoRandom();

            _testRandom = new BenchmarkTestRandom(_trueCryptoRandom, 6);

            _messageSerializationService = new MessageSerializationService(
                SerializerInfo.Create(new AuthMessageSerializer()),
                SerializerInfo.Create(new AuthEip8MessageSerializer()),
                SerializerInfo.Create(new AckMessageSerializer()),
                SerializerInfo.Create(new AckEip8MessageSerializer())
            );

            _eciesCipher = new EciesCipher(_trueCryptoRandom); // TODO: provide a separate test random with specific IV and ephemeral key for testing

            _initiatorService = new HandshakeService(_messageSerializationService, _eciesCipher, _testRandom, _ecdsa, NetTestVectors.StaticKeyA, NullLogManager.Instance);
            _recipientService = new HandshakeService(_messageSerializationService, _eciesCipher, _testRandom, _ecdsa, NetTestVectors.StaticKeyB, NullLogManager.Instance);
        }

        private class BenchmarkTestRandom : ICryptoRandom
        {
            private readonly int _mod;
            private byte[][] responses;
            private int _i;

            public BenchmarkTestRandom(ICryptoRandom trueRandom, int mod)
            {
                responses = new byte[6][];
                _mod = mod;
                _i = -1;

                // WARN: order reflects the internal implementation of the service (tests may fail after any refactoring)
                responses[0] = NetTestVectors.NonceA;
                responses[1] = NetTestVectors.EphemeralKeyA.KeyBytes;
                responses[2] = trueRandom.GenerateRandomBytes(100);
                responses[3] = NetTestVectors.NonceB;
                responses[4] = NetTestVectors.EphemeralKeyB.KeyBytes;
                responses[5] = trueRandom.GenerateRandomBytes(100);
            }

            public byte[] GenerateRandomBytes(int length)
            {
                _i = (_i + 1) % _mod;
                return (byte[])responses[_i].Clone();
            }

            public void GenerateRandomBytes(Span<byte> bytes) => GenerateRandomBytes(bytes.Length).CopyTo(bytes);

            public int NextInt(int max) => max / 2;

            /// <summary>
            /// Restarts the sequence, so that each handshake gets the responses in the order listed.
            /// </summary>
            public void Reset() => _i = -1;

            public void Dispose()
            {

            }
        }

        private readonly IEthereumEcdsa _ecdsa = new EthereumEcdsa(BlockchainIds.Sepolia); // TODO: separate general crypto signer from Ethereum transaction signing

        private IMessageSerializationService _messageSerializationService = null!;

        private BenchmarkTestRandom _testRandom = null!;

        private ICryptoRandom _trueCryptoRandom = null!;

        private IEciesCipher _eciesCipher = null!;

        private IHandshakeService _initiatorService = null!;

        private IHandshakeService _recipientService = null!;

        private EncryptionHandshake _initiatorHandshake = null!;

        private Packet _auth = null!;

        private Packet _ack = null!;

        private void Auth()
        {
            _testRandom.Reset();
            _initiatorHandshake = new EncryptionHandshake(); // 80B
            _auth = _initiatorService.Auth(NetTestVectors.StaticKeyB.PublicKey, _initiatorHandshake); // 64B
        }

        private void Ack() => _ack = _recipientService.Ack(new EncryptionHandshake(), _auth);

        private void Agree() => _initiatorService.Agree(_initiatorHandshake, _ack);

        [Benchmark(Baseline = true)]
        public void Current()
        {
            Auth();
            Ack();
            Agree();
        }

        [Benchmark]
        public void CurrentAuth() => Auth();

        [Benchmark]
        public void CurrentAuthAck()
        {
            Auth();
            Ack();
        }
    }
}
