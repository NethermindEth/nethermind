// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;
using Org.BouncyCastle.Crypto;

namespace Nethermind.Network.Test.Rlpx.Handshake;

[Parallelizable(ParallelScope.Self)]
public class EncryptionHandshakeServiceTests
{
    [SetUp]
    public void SetUp()
    {
        _trueCryptoRandom = new CryptoRandom();

        _testRandom = new TestRandom();

        _messageSerializationService = new MessageSerializationService(
            SerializerInfo.Create(new AuthMessageSerializer()),
            SerializerInfo.Create(new AuthEip8MessageSerializer()),
            SerializerInfo.Create(new AckMessageSerializer()),
            SerializerInfo.Create(new AckEip8MessageSerializer())
        );

        _eciesCipher = new EciesCipher(_trueCryptoRandom); // TODO: provide a separate test random with specific IV and ephemeral key for testing

        _initiatorService = new HandshakeService(_messageSerializationService, _eciesCipher, _testRandom, _ecdsa, NetTestVectors.StaticKeyA, LimboLogs.Instance);
        _recipientService = new HandshakeService(_messageSerializationService, _eciesCipher, _testRandom, _ecdsa, NetTestVectors.StaticKeyB, LimboLogs.Instance);

        _initiatorHandshake = new EncryptionHandshake();
        _recipientHandshake = new EncryptionHandshake();

        _auth = null;
        _ack = null;
    }

    [TearDown]
    public void TearDown()
    {
        _testRandom?.Dispose();
        _trueCryptoRandom?.Dispose();
    }

    private readonly IEthereumEcdsa _ecdsa = new EthereumEcdsa(BlockchainIds.Sepolia); // TODO: separate general crypto signer from Ethereum transaction signing

    private IMessageSerializationService _messageSerializationService = null!;

    private TestRandom _testRandom = null!;

    private ICryptoRandom _trueCryptoRandom = null!;

    private IEciesCipher _eciesCipher = null!;

    private IHandshakeService _initiatorService = null!;

    private IHandshakeService _recipientService = null!;

    private EncryptionHandshake _initiatorHandshake = null!;
    private EncryptionHandshake _recipientHandshake = null!;

    private Packet? _auth;
    private Packet? _ack;

    private void Auth(bool preEip8Format = false) => _auth = _initiatorService.Auth(NetTestVectors.StaticKeyB.PublicKey, _initiatorHandshake, preEip8Format);

    private void Ack() => _ack = _recipientService.Ack(_recipientHandshake, _auth!);

    private void Agree() => _initiatorService.Agree(_initiatorHandshake, _ack!);

    private static void Decrypt(IHandshakeService service, bool authMessage, Packet packet)
    {
        if (authMessage)
        {
            service.Ack(new EncryptionHandshake(), packet);
        }
        else
        {
            service.Agree(new EncryptionHandshake(), packet);
        }
    }

    private HandshakeService CreateService(IEciesCipher cipher) => new(
        _messageSerializationService,
        cipher,
        _testRandom,
        _ecdsa,
        NetTestVectors.StaticKeyB,
        LimboLogs.Instance);

    private void InitializeRandom(bool preEip8Format = false)
    {
        // WARN: order reflects the internal implementation of the service (tests may fail after any refactoring)
        if (preEip8Format)
        {
            _testRandom.EnqueueRandomBytes(NetTestVectors.NonceA,
                NetTestVectors.EphemeralKeyA.KeyBytes,
                NetTestVectors.NonceB,
                NetTestVectors.EphemeralKeyB.KeyBytes);
        }
        else
        {
            _testRandom.EnqueueRandomBytes(NetTestVectors.NonceA,
                NetTestVectors.EphemeralKeyA.KeyBytes,
                _trueCryptoRandom.GenerateRandomBytes(100),
                NetTestVectors.NonceB,
                NetTestVectors.EphemeralKeyB.KeyBytes,
                _trueCryptoRandom.GenerateRandomBytes(100));
        }
    }

    /// <summary>
    ///     https://github.com/ethereum/EIPs/blob/master/EIPS/eip-8.md
    /// </summary>
    [Test]
    public void Aes_and_mac_secrets_as_in_test_vectors()
    {
        InitializeRandom();
        Packet auth = _initiatorService.Auth(NetTestVectors.StaticKeyB.PublicKey, _initiatorHandshake);
        // TODO: cannot recover signature from this one...
        auth.Data = Bytes.FromHexString(
            "01b304ab7578555167be8154d5cc456f567d5ba302662433674222360f08d5f1534499d3678b513b" +
            "0fca474f3a514b18e75683032eb63fccb16c156dc6eb2c0b1593f0d84ac74f6e475f1b8d56116b84" +
            "9634a8c458705bf83a626ea0384d4d7341aae591fae42ce6bd5c850bfe0b999a694a49bbbaf3ef6c" +
            "da61110601d3b4c02ab6c30437257a6e0117792631a4b47c1d52fc0f8f89caadeb7d02770bf999cc" +
            "147d2df3b62e1ffb2c9d8c125a3984865356266bca11ce7d3a688663a51d82defaa8aad69da39ab6" +
            "d5470e81ec5f2a7a47fb865ff7cca21516f9299a07b1bc63ba56c7a1a892112841ca44b6e0034dee" +
            "70c9adabc15d76a54f443593fafdc3b27af8059703f88928e199cb122362a4b35f62386da7caad09" +
            "c001edaeb5f8a06d2b26fb6cb93c52a9fca51853b68193916982358fe1e5369e249875bb8d0d0ec3" +
            "6f917bc5e1eafd5896d46bd61ff23f1a863a8a8dcd54c7b109b771c8e61ec9c8908c733c0263440e" +
            "2aa067241aaa433f0bb053c7b31a838504b148f570c0ad62837129e547678c5190341e4f1693956c" +
            "3bf7678318e2d5b5340c9e488eefea198576344afbdf66db5f51204a6961a63ce072c8926c");

        Packet ack = _recipientService.Ack(_recipientHandshake, auth);
        ack.Data = Bytes.FromHexString(
            "01ea0451958701280a56482929d3b0757da8f7fbe5286784beead59d95089c217c9b917788989470" +
            "b0e330cc6e4fb383c0340ed85fab836ec9fb8a49672712aeabbdfd1e837c1ff4cace34311cd7f4de" +
            "05d59279e3524ab26ef753a0095637ac88f2b499b9914b5f64e143eae548a1066e14cd2f4bd7f814" +
            "c4652f11b254f8a2d0191e2f5546fae6055694aed14d906df79ad3b407d94692694e259191cde171" +
            "ad542fc588fa2b7333313d82a9f887332f1dfc36cea03f831cb9a23fea05b33deb999e85489e645f" +
            "6aab1872475d488d7bd6c7c120caf28dbfc5d6833888155ed69d34dbdc39c1f299be1057810f34fb" +
            "e754d021bfca14dc989753d61c413d261934e1a9c67ee060a25eefb54e81a4d14baff922180c395d" +
            "3f998d70f46f6b58306f969627ae364497e73fc27f6d17ae45a413d322cb8814276be6ddd13b885b" +
            "201b943213656cde498fa0e9ddc8e0b8f8a53824fbd82254f3e2c17e8eaea009c38b4aa0a3f306e8" +
            "797db43c25d68e86f262e564086f59a2fc60511c42abfb3057c247a8a8fe4fb3ccbadde17514b7ac" +
            "8000cdb6a912778426260c47f38919a91f25f4b5ffb455d6aaaf150f7e5529c100ce62d6d92826a7" +
            "1778d809bdf60232ae21ce8a437eca8223f45ac37f6487452ce626f549b3b5fdee26afd2072e4bc7" +
            "5833c2464c805246155289f4");

        _initiatorService.Agree(_initiatorHandshake, ack);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_initiatorHandshake.Secrets.AesSecret, Is.EqualTo(NetTestVectors.AesSecret), "initiator AES");
            Assert.That(_recipientHandshake.Secrets.AesSecret, Is.EqualTo(NetTestVectors.AesSecret), "recipient AES");
            Assert.That(_initiatorHandshake.Secrets.MacSecret, Is.EqualTo(NetTestVectors.MacSecret), "initiator MAC");
            Assert.That(_recipientHandshake.Secrets.MacSecret, Is.EqualTo(NetTestVectors.MacSecret), "recipient MAC");
        }

        // TODO: below failing, probably different format after serialization / during encryption (only tested decryption / deserialization in EciesCoder)
        // ingress uses the auth packet which is encrypted with a random IV and ephemeral key - need to remove that randomness for tests
        byte[] fooBytes = Encoding.ASCII.GetBytes("foo");
        _recipientHandshake.Secrets.IngressMac.Update(fooBytes);

        byte[] ingressFooResult = _recipientHandshake.Secrets.IngressMac.Hash;
        Assert.That(ingressFooResult, Is.EqualTo(NetTestVectors.BIngressMacFoo), "recipient ingress foo");
    }

    [Test]
    public void Agrees_on_secrets([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Agree();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_initiatorHandshake.Secrets.AesSecret, Is.EqualTo(_recipientHandshake.Secrets.AesSecret), "AES");
            Assert.That(_initiatorHandshake.Secrets.MacSecret, Is.EqualTo(_recipientHandshake.Secrets.MacSecret), "MAC");
        }

        byte[] recipientEgress = _recipientHandshake.Secrets.EgressMac.Hash;
        byte[] recipientIngress = _recipientHandshake.Secrets.IngressMac.Hash;

        byte[] initiatorEgress = _initiatorHandshake.Secrets.EgressMac.Hash;
        byte[] initiatorIngress = _initiatorHandshake.Secrets.IngressMac.Hash;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recipientIngress, Is.EqualTo(initiatorEgress), "Egress");
            Assert.That(recipientEgress, Is.EqualTo(initiatorIngress), "Ingress");
        }
    }

    [TestCase(false, 100, Description = "Pads with at least 100 bytes")]
    [TestCase(true, 300, Description = "Pads with at most 300 bytes")]
    public void Pads_eip8_auth_with_random_bytes(bool useMaxRandom, int expectedPadding)
    {
        byte[] padding = new byte[expectedPadding];
        Array.Fill(padding, (byte)0xAB);
        Func<int, int> nextInt = useMaxRandom ? static max => max - 1 : static _ => 0;
        using TestRandom random = new(nextInt, NetTestVectors.NonceA, NetTestVectors.EphemeralKeyA.KeyBytes, padding);
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddSingleton<ICryptoRandom>(random)
            .AddSingleton(_eciesCipher)
            .Build();

        Packet auth = container.Resolve<IHandshakeService>().Auth(NetTestVectors.StaticKeyB.PublicKey, _initiatorHandshake);

        (_, byte[]? plainText) = _eciesCipher.Decrypt(NetTestVectors.StaticKeyB, auth.Data[2..], auth.Data[..2]);
        RlpReader body = new(plainText.AsSpan());
        body.EnterSequence(out int bodyLength);
        Assert.That(plainText.AsSpan(bodyLength).ToArray(), Is.EqualTo(padding));
    }

    [Test]
    public void Rejects_failed_eip8_decryption([Values] bool authMessage)
    {
        IEciesCipher cipher = Substitute.For<IEciesCipher>();
        cipher.Decrypt(Arg.Any<PrivateKey>(), Arg.Any<byte[]>(), Arg.Any<byte[]?>())
            .Returns((Success: false, PlainText: (byte[]?)null));
        HandshakeService service = CreateService(cipher);
        Packet malformedPacket = new(new byte[116]);

        Assert.Throws<NetworkingException>(() => Decrypt(service, authMessage, malformedPacket));
        cipher.Received(1).Decrypt(Arg.Any<PrivateKey>(), Arg.Any<byte[]>(), Arg.Is<byte[]?>(m => m != null && m.Length == 2));
    }

    [Test]
    public void Only_attempts_legacy_decryption_for_exact_packet_length(
        [Values(true, false)] bool authMessage, [Values(-1, 0, 1)] int lengthDifference)
    {
        IEciesCipher cipher = Substitute.For<IEciesCipher>();
        cipher.Decrypt(Arg.Any<PrivateKey>(), Arg.Any<byte[]>(), Arg.Any<byte[]?>())
            .Returns((Success: false, PlainText: (byte[]?)null));
        HandshakeService service = CreateService(cipher);
        Packet packet = new(new byte[(authMessage ? 307 : 210) + lengthDifference]);

        Assert.Throws<NetworkingException>(() => Decrypt(service, authMessage, packet));
        cipher.Received(lengthDifference == 0 ? 1 : 0).Decrypt(Arg.Any<PrivateKey>(), packet.Data, null);
        cipher.Received(1).Decrypt(Arg.Any<PrivateKey>(), Arg.Any<byte[]>(), Arg.Is<byte[]?>(m => m != null && m.Length == 2));
    }

    [Test]
    public void Only_falls_back_to_eip8_for_invalid_ciphertext(
        [Values(true, false)] bool authMessage, [Values(true, false)] bool invalidCiphertext)
    {
        Exception exception = invalidCiphertext ? new InvalidCipherTextException("Invalid MAC.") : new InvalidOperationException();
        IEciesCipher cipher = Substitute.For<IEciesCipher>();
        Packet packet = new(new byte[authMessage ? 307 : 210]);
        cipher.Decrypt(Arg.Any<PrivateKey>(), packet.Data, null).Returns(_ => throw exception);
        HandshakeService service = CreateService(cipher);

        Assert.Throws(invalidCiphertext ? typeof(NetworkingException) : typeof(InvalidOperationException),
            () => Decrypt(service, authMessage, packet));
        cipher.Received(invalidCiphertext ? 1 : 0).Decrypt(Arg.Any<PrivateKey>(), Arg.Any<byte[]>(), Arg.Is<byte[]?>(m => m != null && m.Length == 2));
    }

    [Test]
    public void Rejects_undersized_eip8_packet([Values(true, false)] bool authMessage, [Values(0, 1, 2, 113, 114, 115)] int length)
    {
        Packet malformedPacket = new(new byte[length]);

        Assert.That(() => Decrypt(authMessage ? _recipientService : _initiatorService, authMessage, malformedPacket),
            Throws.TypeOf<NetworkingException>().With.Property(nameof(NetworkingException.NetworkExceptionType)).EqualTo(NetworkExceptionType.Validation));
    }

    [Test]
    public void Rejects_mac_only_eip8_packet_before_decryption([Values(true, false)] bool authMessage)
    {
        IEciesCipher cipher = Substitute.For<IEciesCipher>();
        HandshakeService service = CreateService(cipher);
        Packet packet = new(new byte[115]);

        Assert.Throws<NetworkingException>(() => Decrypt(service, authMessage, packet));
        cipher.DidNotReceiveWithAnyArgs().Decrypt(default!, default!);
    }

    [Test]
    public void Initiator_secrets_match_the_test_vectors([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Agree();

        AssertSecrets(_initiatorHandshake);
    }

    [Test]
    public void Recipient_secrets_match_the_test_vectors([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Agree();

        AssertSecrets(_recipientHandshake);
    }

    // The nonces and ephemeral keys are fixed vectors, so the AES and MAC secrets are deterministic.
    // The MAC states also hash the packet bytes, which carry ECIES randomness. Reading .Hash finalizes them. Call this helper last.
    private static void AssertSecrets(EncryptionHandshake handshake)
    {
        const int SecretSize = 32;
        byte[] egressHash = handshake.Secrets.EgressMac.Hash;
        byte[] ingressHash = handshake.Secrets.IngressMac.Hash;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handshake.Secrets.AesSecret, Is.EqualTo(NetTestVectors.AesSecret), "AES");
            Assert.That(handshake.Secrets.MacSecret, Is.EqualTo(NetTestVectors.MacSecret), "MAC");
            Assert.That(egressHash, Has.Length.EqualTo(SecretSize), "Egress");
            Assert.That(ingressHash, Has.Length.EqualTo(SecretSize), "Ingress");
            // The egress and ingress preimages differ. A derivation collapse makes the two hashes equal.
            Assert.That(egressHash, Is.Not.EqualTo(ingressHash), "Egress vs Ingress");
        }
    }

    [Test]
    public void Sets_ephemeral_key_on_ack([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Assert.That(_recipientHandshake.EphemeralPrivateKey, Is.EqualTo(NetTestVectors.EphemeralKeyB));
    }

    [Test]
    public void Sets_ephemeral_key_on_auth([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Assert.That(_initiatorHandshake.EphemeralPrivateKey, Is.EqualTo(NetTestVectors.EphemeralKeyA));
    }

    [Test]
    public void Sets_initiator_nonce_on_ack([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Assert.That(_recipientHandshake.InitiatorNonce, Is.EqualTo(NetTestVectors.NonceA));
    }

    [Test]
    public void Sets_initiator_nonce_on_auth([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Assert.That(_initiatorHandshake.InitiatorNonce, Is.EqualTo(NetTestVectors.NonceA));
    }

    [Test]
    public void Sets_recipient_nonce_on_ack([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Assert.That(_recipientHandshake.RecipientNonce, Is.EqualTo(NetTestVectors.NonceB));
    }

    [Test]
    public void Sets_recipient_nonce_on_agree([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Agree();
        Assert.That(_initiatorHandshake.RecipientNonce, Is.EqualTo(NetTestVectors.NonceB));
    }

    [Test]
    public void Sets_remote_ephemeral_key_on_ack([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Assert.That(_recipientHandshake.RemoteEphemeralPublicKey, Is.EqualTo(NetTestVectors.EphemeralKeyA.PublicKey));
    }

    [Test]
    public void Sets_remote_ephemeral_key_on_agree([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Agree();
        Assert.That(_initiatorHandshake.RemoteEphemeralPublicKey, Is.EqualTo(NetTestVectors.EphemeralKeyB.PublicKey));
    }

    [Test]
    public void Sets_remote_public_key_on_ack([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Ack();
        Assert.That(_recipientHandshake.RemoteNodeId, Is.EqualTo(NetTestVectors.StaticKeyA.PublicKey));
    }

    [Test]
    public void Sets_remote_public_key_on_auth([Values] bool preEip8Format)
    {
        InitializeRandom(preEip8Format);
        Auth(preEip8Format);
        Assert.That(_initiatorHandshake.RemoteNodeId, Is.EqualTo(NetTestVectors.StaticKeyB.PublicKey));
    }
}
