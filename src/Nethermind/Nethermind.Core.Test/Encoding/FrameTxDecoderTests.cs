// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>
/// Round-trips of the EIP-8141 frame transaction payload
/// <c>[chain_id, nonce, sender, frames, signatures, fees, blob_versioned_hashes]</c>, where
/// <c>fees = [max_priority_fee_per_gas, max_fee_per_gas, max_fee_per_blob_gas]</c>, and the
/// <c>compute_sig_hash</c> elision rule.
/// The generic transaction comparer does not cover frame fields, so they are asserted explicitly.
/// </summary>
[TestFixture]
public class FrameTxDecoderTests
{
    private const int BlobVersionedHashesDecodeCap = ShardBlobNetworkWrapperRlp.BlobCountLimit;
    private const int FrameDataDecodeCap = 30 * 1024 * 1024;
    // The largest RLP sequence prefix still carrying its content length inline (0xc0 + 55).
    private const int ShortSequencePrefixMax = 0xf7;

    private static readonly TxDecoder _txDecoder = TxDecoder.Instance;

    [TestCaseSource(nameof(RoundtripCases))]
    public void Roundtrip_FrameTxPayload_PreservesAllFields(Transaction tx)
    {
        Transaction decoded = EncodeDecode(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Type, Is.EqualTo(TxType.FrameTx));
            Assert.That(decoded.ChainId, Is.EqualTo(tx.ChainId));
            Assert.That(decoded.Nonce, Is.EqualTo(tx.Nonce));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.EqualTo(tx.NonceKeys));
            // The sender is explicit in the payload — no envelope signature, no ECDSA recovery.
            Assert.That(decoded.SenderAddress, Is.EqualTo(tx.SenderAddress));
            Assert.That(decoded.GasPrice, Is.EqualTo(tx.GasPrice));
            Assert.That(decoded.DecodedMaxFeePerGas, Is.EqualTo(tx.DecodedMaxFeePerGas));
            Assert.That(decoded.MaxFee, Is.EqualTo(tx.MaxFee));
            Assert.That(decoded.MaxFeePerBlobGas, Is.Null);
            Assert.That(decoded.BlobVersionedHashes ?? [], Is.EqualTo(tx.BlobVersionedHashes ?? []));
        }

        AssertFramesEqual(decoded.Frames!, tx.Frames!);
    }

    [Test]
    public void Decode_PayloadWithTrailingSignature_Throws()
    {
        // The payload is exactly 6 fields with no envelope signature, so an appended [v, r, s] triple must be
        // rejected: decoding it with a spurious signature is a divergence that also changes the transaction hash.
        byte[] payload = TypedPayload(FrameTxBody(trailing:
            [Rlp.Encode(27L), Rlp.Encode(new byte[32]), Rlp.Encode(new byte[32])]));

        void Decode()
        {
            RlpReader reader = new(payload);
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>().With.Message.Contains("trailing element"));
    }

    [Test]
    public void Decode_PayloadWithEmptySenderField_Throws()
    {
        // The sender is mandatory: a frame transaction names its payer outright rather than recovering
        // it from an envelope signature, so — unlike `to` or a frame target — an empty field has no
        // "absent" meaning and must not decode to a null sender.
        byte[] payload = TypedPayload(FrameTxBody(sender: Rlp.Encode(Array.Empty<byte>()))); // the empty string 0x80

        void Decode()
        {
            RlpReader reader = new(payload);
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        // The generic fixed-width field message, not a frame-specific one: it is the
        // FrameExceptionFragments.Decode fragment EF fixture rejects match on.
        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>()
            .With.Message.Contains("Unexpected RLP prefix").And.Message.Contains("decoding Address"));
    }

    /// <summary>A mode or flag byte outside the defined set decodes verbatim and is refused by the stateless
    /// check, not by the decoder.</summary>
    /// <remarks><see cref="FrameMode"/> and <see cref="FrameFlags"/> buy call-site safety, not wire safety: a CLR
    /// enum holds any value of its underlying type, so a peer's out-of-range byte survives the decode and the
    /// range checks in <see cref="FrameTxValidation.IsWellFormed"/> remain the only thing rejecting it.</remarks>
    [TestCase((byte)7, (byte)0, FrameTxValidation.InvalidMode, TestName = "Decode_FrameModeAboveTheDefinedRange_DecodesAndFailsValidation")]
    [TestCase((byte)1, (byte)8, FrameTxValidation.InvalidFlags, TestName = "Decode_FrameFlagsWithAnUndefinedBit_DecodesAndFailsValidation")]
    public void Decode_FrameCarryingAnUndefinedWireValue_DecodesButFailsValidation(byte mode, byte flags, string expectedError)
    {
        byte[] payload = TypedPayload(FrameTxBody(frames: RlpTestHelper.EncodeSequence(new[] { RawFrame(mode, flags) })));
        RlpReader reader = new(payload);

        Transaction decoded = _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((byte)decoded.Frames![0].Mode, Is.EqualTo(mode), "the decoder silently normalized the mode");
            Assert.That((byte)decoded.Frames[0].Flags, Is.EqualTo(flags), "the decoder silently normalized the flags");
            Assert.That(FrameTxValidation.IsWellFormed(decoded, assertEnabled: true, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    /// <summary>A frame tuple built from raw mode and flag bytes, bypassing <see cref="TxFrame"/>.</summary>
    private static byte[] RawFrame(byte mode, byte flags) =>
        RlpTestHelper.EncodeSequence([
            Rlp.Encode(mode),
            Rlp.Encode(flags),
            Rlp.Encode(TestItem.AddressB.Bytes),
            RlpTestHelper.EncodeSequence(Rlp.Encode(1_000L), Rlp.Encode(0L)), // limits
            Rlp.Encode(0L),                                 // value
            Rlp.Encode(Array.Empty<byte>())]);              // data

    [Test]
    public void ComputeSigHash_ProofBytesChange_HashUnchanged([Values] bool zeroMsg)
    {
        byte msg = zeroMsg ? (byte)0x00 : (byte)0xab;
        Transaction first = CreateFrameTx(frames: [ProofFrame(msg, FilledBytes(65, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(msg, FilledBytes(65, 0x22)), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    /// <summary>The hash covers the claim, the proof's length and the flags.</summary>
    [TestCase(65, 0x01, FrameFlags.None, TestName = "ComputeSigHash_ProofLengthChange_HashChanges")]
    [TestCase(64, 0x02, FrameFlags.None, TestName = "ComputeSigHash_ClaimChange_HashChanges")]
    public void ComputeSigHash_ElidedFieldChange_HashChanges(int proofLength, byte key, FrameFlags flags)
    {
        Transaction first = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(64, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(proofLength, 0x11), flags, key), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    /// <summary>The sig hash elides every proof frame, so the transaction hash must cover one that is not leading.</summary>
    [Test]
    public void CalculateHash_NonLeadingProofBytesChange_HashChanges()
    {
        Transaction first = CreateFrameTx(frames: [Frame(), ProofFrame(0xab, FilledBytes(65, 0x11))]);
        Transaction second = CreateFrameTx(frames: [Frame(), ProofFrame(0xab, FilledBytes(65, 0x22))]);

        Assert.That(second.CalculateHash(), Is.Not.EqualTo(first.CalculateHash()));
    }

    /// <summary>The hash is also computed before validation, so it must not throw past <c>MAX_FRAMES</c> proof frames.</summary>
    [Test]
    public void CalculateHash_MoreProofFramesThanMaxFrames_DoesNotThrow([Values(Eip8141Constants.MaxFrames, Eip8141Constants.MaxFrames + 1)] int proofCount)
    {
        TxFrame[] frames = new TxFrame[proofCount + 1];
        for (int i = 0; i < proofCount; i++) frames[i] = ProofFrame(0xab, FilledBytes(65, (byte)i));
        frames[proofCount] = Frame();

        Assert.DoesNotThrow(() => CreateFrameTx(frames).CalculateHash());
    }

    /// <summary>EIP-8141 and EIP-8250 § Test Cases: the signature hash, witness hash and transaction hash vectors.</summary>
    [TestCase("0x06f85b01c007941111111111111111111111111111111111111111f2cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0xa6fc75ff8908789307deaad9f97335506b5f87088fa8ee5b8118c2cdab720530", "0xa6fc75ff8908789307deaad9f97335506b5f87088fa8ee5b8118c2cdab720530355992042c59d285", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", "0x3f02ad41b83befd0ac185d5658615a345a598e9fe7405db8523717f8d5013b5b", "", TestName = "Vector_NoProofs")]
    [TestCase("0x06f8bf01c007941111111111111111111111111111111111111111f895f8610380942222222222222222222222222222222222222222c4821f408080b842202000000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000000cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0xebc6d691abec2dcdb8b9e576d89a1ec6f961aa10d4eac35e8771ca92e031f779", "0xebc6d691abec2dcdb8b9e576d89a1ec6f961aa10d4eac35e8771ca92e031f7792a9dfc1f3943cf8a", "0x10ca3eff73ebec87d2394fc58560afeab86dac7a21f5e402ea0a55e5c8a6758f", "0xe61db49c091acce629524a91bc226c54ee9b8deb1cd301c6e9d4cf5179a1def3", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", TestName = "Vector_EmptyProof")]
    [TestCase("0x06f9014701c007941111111111111111111111111111111111111111f8fcf8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0x75b2e1573150e3d0cc2d5b46ba13fdd7ba00df71ab5a20c435dcbfecc587859c", "0x75b2e1573150e3d0cc2d5b46ba13fdd7ba00df71ab5a20c435dcbfecc587859cca816c66b7889430", "0xef7e3d8196c47f96bce16b7384851b2f72df40e2ef39c1e3f778bc1e4e3dc9b2", "0xf047b076196e5f31371374d598e195f9aec6b4e7058a883a283de287a708fa78", "0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5,0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b", TestName = "Vector_Mixed")]
    [TestCase("0x06f9014701c007941111111111111111111111111111111111111111f8fcf8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000002f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0x75b2e1573150e3d0cc2d5b46ba13fdd7ba00df71ab5a20c435dcbfecc587859c", "0x75b2e1573150e3d0cc2d5b46ba13fdd7ba00df71ab5a20c435dcbfecc587859cca816c66b7889430", "0x529e2c9a8c1a79af4f9a0896205a1504eecab91a5702bfe38a49c75495658272", "0x49d74e9f2c09514ef008b29ca97145e8ce441f151802b62e1c3c5fae25f28e8c", "0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b,0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b", TestName = "Vector_ReplaceSigHashProof")]
    [TestCase("0x06f9014701c007941111111111111111111111111111111111111111f8fcf8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030001cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0x75b2e1573150e3d0cc2d5b46ba13fdd7ba00df71ab5a20c435dcbfecc587859c", "0x75b2e1573150e3d0cc2d5b46ba13fdd7ba00df71ab5a20c435dcbfecc587859cca816c66b7889430", "0xbaffc1e6f31bbe4c1f834a7777eaecaa1b8006fd6618056a95b7b9f2cab43773", "0xa6a1e77c07d638ba961eb0561c7e44fd7ce5f6270216c4b3962d2c3beb1800b2", "0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5,0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5", TestName = "Vector_ReplaceExplicitProof")]
    [TestCase("0x06f8c701c007941111111111111111111111111111111111111111f89df8690380942222222222222222222222222222222222222222c4821f408080b84a2820000000000000000000000000000000000000000000000000000000000000000001010101010101010000000000000000000000000000000000000000000000000000000000000000cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0x8844a76fbd8b023ed7043906b004b0d20d0ada563f75ac59004ce6b32ae3f7d3", "0x8844a76fbd8b023ed7043906b004b0d20d0ada563f75ac59004ce6b32ae3f7d3b87eaa8728a0b0d5", "0x10ca3eff73ebec87d2394fc58560afeab86dac7a21f5e402ea0a55e5c8a6758f", "0xf183979d194a567ab2a36b157ee03ec5e4b35c89333bade54cb20963cb161791", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", TestName = "Vector_VariableSigHash")]
    [TestCase("0x06f8c901c007941111111111111111111111111111111111111111f89ff86b0380942222222222222222222222222222222222222222c4821f408080b84c20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40414243444546474800fecf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0x6ade43d435bfcd89febbd84bf2a6a6fe53e0ab3bc9a8142970ee16d3870f5941", "0x6ade43d435bfcd89febbd84bf2a6a6fe53e0ab3bc9a8142970ee16d3870f5941aa85746fc4e8885d", "0x228699a20db4b7c37055cd36e36d5c758b74f9979079ef2eacb7b41b860beb1c", "0x254823e9a1926e72379ddccceb17938aea0ec9f10bc81667c48fe41266019b22", "0xd0f48d5759e85ea0f8ef919f35c7d8e212081e29dcff2b087c6bbe3194c9971c", TestName = "Vector_Variable3240")]
    [TestCase("0x06f8c901c007941111111111111111111111111111111111111111f89ff86b0380942222222222222222222222222222222222222222c4821f408080b84c28200102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40414243444546474800fecf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0x9b96a8d5243b958b6da310e95ec544723f27c1fa14306fe13e2a6ffb215fae49", "0x9b96a8d5243b958b6da310e95ec544723f27c1fa14306fe13e2a6ffb215fae4950ea979505491091", "0x228699a20db4b7c37055cd36e36d5c758b74f9979079ef2eacb7b41b860beb1c", "0xad5d9949259069bb5a46996a0e8f12f0a51eb4e5c89be3b3e8d54095a87704da", "0xd0f48d5759e85ea0f8ef919f35c7d8e212081e29dcff2b087c6bbe3194c9971c", TestName = "Vector_Variable4032")]
    [TestCase("0x06f8c701c007941111111111111111111111111111111111111111f89df8690380942222222222222222222222222222222222222222c4821f408080b84a20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2000000000000000000000000000000000000000000000000000000000000000000000000000000000cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0xd5291834143f6258b00e801b05e82ca037035ad44127fe2c0034744e2e3c17a3", "0xd5291834143f6258b00e801b05e82ca037035ad44127fe2c0034744e2e3c17a3e218115cfe6f9a51", "0x10ca3eff73ebec87d2394fc58560afeab86dac7a21f5e402ea0a55e5c8a6758f", "0x028c4d4059c574b566a06543d4ddd8356a92efed14df7fbd65878fdb16dac90d", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", TestName = "Vector_Wide40")]
    [TestCase("0x06f8c701c007941111111111111111111111111111111111111111f89df8690380942222222222222222222222222222222222222222c4821f408080b84a20280102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2000000000000000000000000000000000000000000000000000000000000000000000000000000001cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0xe7414bf8ea12e58b764bd412fac823a0b9381ae75faa610a2c5fbdb385711009", "0xe7414bf8ea12e58b764bd412fac823a0b9381ae75faa610a2c5fbdb385711009b5c81b767183572f", "0x10ca3eff73ebec87d2394fc58560afeab86dac7a21f5e402ea0a55e5c8a6758f", "0xe73b49fe27a6ec3eb0b2ecbd1e259115e450bccb91f5efb26bff32d965ae64f3", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", TestName = "Vector_Literal40")]
    [TestCase("0x06f8c801c007941111111111111111111111111111111111111111f89ef86a0380942222222222222222222222222222222222222222c4821f408080b84b20290102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f200000000000000000000000000000000000000000000000000000000000000000000000000000000000cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0xaf5a9afb4288c1c9b36df2976c81786963fd5e1d5bef743654d8c0b45adba078", "0xaf5a9afb4288c1c9b36df2976c81786963fd5e1d5bef743654d8c0b45adba078c03087227a6388dd", "0x10ca3eff73ebec87d2394fc58560afeab86dac7a21f5e402ea0a55e5c8a6758f", "0x3e1e6d5a80e769149be2a3b2d24a626e3fa4e0b586e25478be80b900add2906f", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", TestName = "Vector_Literal41")]
    [TestCase("0x06f85b01c007941111111111111111111111111111111111111111f2cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0xa6fc75ff8908789307deaad9f97335506b5f87088fa8ee5b8118c2cdab720530", "0xa6fc75ff8908789307deaad9f97335506b5f87088fa8ee5b8118c2cdab720530355992042c59d285", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", "0x3f02ad41b83befd0ac185d5658615a345a598e9fe7405db8523717f8d5013b5b", "", TestName = "Eip8250Vector_LegacyDomainNoProofs")]
    [TestCase("0x06f8c301c18080941111111111111111111111111111111111111111f898f8610380942222222222222222222222222222222222222222c4821f408080b842202000000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000000d2010380c88301388083030d40808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00c0", "0x3d56a6febe809021e7a4de413e8c8679c2fc0da62006266c67852cdbffa926e1", "0x3d56a6febe809021e7a4de413e8c8679c2fc0da62006266c67852cdbffa926e17cd6f334d6b2ce11", "0x10ca3eff73ebec87d2394fc58560afeab86dac7a21f5e402ea0a55e5c8a6758f", "0xd61a56b9a569bd2d812255c38fbdc211de27e4c7013004d165b8ba9c6972aa55", "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470", TestName = "Eip8250Vector_SingleKeyEmptyProof")]
    [TestCase("0x06f9016d01e38180a0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff80941111111111111111111111111111111111111111f8fff8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002d2010380c88301388083030d40808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0xf03353887c4d6c67ad6d332830b157fca78025c4a2c8f37424b4bb84a2737e18", "0xf03353887c4d6c67ad6d332830b157fca78025c4a2c8f37424b4bb84a2737e18c3db6a32275f8e0e", "0xef7e3d8196c47f96bce16b7384851b2f72df40e2ef39c1e3f778bc1e4e3dc9b2", "0xdebb8a6eb530b26ccb4e1c29e40fed2afb15e643fc082516021c8604413974f2", "0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5,0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b", TestName = "Eip8250Vector_Mixed")]
    [TestCase("0x06f9016c01e27fa0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff80941111111111111111111111111111111111111111f8fff8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002d2010380c88301388083030d40808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0x0be2e9a2139021df2f10071c62967b2b33a8a041584bcb906ab8dbb8d100f8d7", "0x0be2e9a2139021df2f10071c62967b2b33a8a041584bcb906ab8dbb8d100f8d7971d988a95beb368", "0xef7e3d8196c47f96bce16b7384851b2f72df40e2ef39c1e3f778bc1e4e3dc9b2", "0x6c456ba5f4d76f93c2f4d5388febda5763d15d90ff0097e099333bc4d98515e7", "0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5,0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b", TestName = "Eip8250Vector_DifferentKeys")]
    [TestCase("0x06f9017501e38180a0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff88ffffffffffffffff941111111111111111111111111111111111111111f8fff8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002d2010380c88301388083030d40808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0xe3f58bcaa95bc31bbb984fb41ac61d764beecde04b7c2d04cc2b50dfbc60beec", "0xe3f58bcaa95bc31bbb984fb41ac61d764beecde04b7c2d04cc2b50dfbc60beecdb35c2e460c97d24", "0xef7e3d8196c47f96bce16b7384851b2f72df40e2ef39c1e3f778bc1e4e3dc9b2", "0xd3ac665d4575ccdb5ca1858a72f1bd518b57baf574d2275921e67c595fc2abeb", "0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5,0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b", TestName = "Eip8250Vector_SingleUse")]
    [TestCase("0x06f9016d01e38180a0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff80941111111111111111111111111111111111111111f8fff8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000002f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002d2010380c88301388083030d40808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0xf03353887c4d6c67ad6d332830b157fca78025c4a2c8f37424b4bb84a2737e18", "0xf03353887c4d6c67ad6d332830b157fca78025c4a2c8f37424b4bb84a2737e18c3db6a32275f8e0e", "0x529e2c9a8c1a79af4f9a0896205a1504eecab91a5702bfe38a49c75495658272", "0x3db4f103e4e3c0fd5e94ca912ebb117fe390c6b981c2d85da9e6a00e28ad3877", "0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b,0x3f36a6d26b0e24b34ebff24e48cf83e846d3c7e6f8fc24b4c3536e4be3fe6e5b", TestName = "Eip8250Vector_ReplaceSigHashProof")]
    [TestCase("0x06f9016d01e38180a0ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff80941111111111111111111111111111111111111111f8fff8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8630380942222222222222222222222222222222222222222c4821f408080b8442020000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030001d2010380c88301388083030d40808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014", "0xf03353887c4d6c67ad6d332830b157fca78025c4a2c8f37424b4bb84a2737e18", "0xf03353887c4d6c67ad6d332830b157fca78025c4a2c8f37424b4bb84a2737e18c3db6a32275f8e0e", "0xbaffc1e6f31bbe4c1f834a7777eaecaa1b8006fd6618056a95b7b9f2cab43773", "0x5f370693227cd02051e2d7196f9c0bebb98ca3f518f07b81bee5f1f37416a9cd", "0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5,0x49d03a195e239b52779866b33024210fc7dc66e9c2998975c0aa45c1702549d5", TestName = "Eip8250Vector_ReplaceExplicitProof")]
    public void Decode_ComputesTheHashesOfTheVectors(string raw, string sigHash, string wideSigHash, string witnessHash, string txHash, string proofDigests)
    {
        Transaction tx = TxDecoder.Instance.Decode(Bytes.FromHexString(raw), RlpBehaviors.SkipTypedWrapping)!;
        byte[] wide = new byte[FrameTxSigHash.WideLength];
        FrameTxSigHash.Compute(tx, wide);
        Hash256[] digests = tx.Frames!.Where(static frame => frame.IsProof).Select(static frame => frame.ProofDigest).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSigHash.Compute(tx), Is.EqualTo(new Hash256(sigHash)));
            Assert.That(wide, Is.EqualTo(Bytes.FromHexString(wideSigHash)));
            Assert.That(digests, Is.EqualTo(proofDigests.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(static digest => new Hash256(digest))));
            Assert.That(Keccak.Compute(digests.SelectMany(static digest => digest.BytesToArray()).ToArray()), Is.EqualTo(new Hash256(witnessHash)));
            Assert.That(tx.FrameSigHash, Is.EqualTo(new Hash256(sigHash)));
            Assert.That(tx.Hash, Is.EqualTo(new Hash256(txHash)));
            Assert.That(tx.CalculateHash(), Is.EqualTo(new Hash256(txHash)));
            Assert.That(FrameTxHash.ComputeValue(Bytes.FromHexString(raw).AsSpan()), Is.EqualTo(new ValueHash256(txHash)));
        }
    }

    [TestCase("0x06f9014301c007941111111111111111111111111111111111111111f8f8f8610380942222222222222222222222222222222222222222c4821f408080b842000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000000001f8610380942222222222222222222222222222222222222222c4821f408080b842000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000030002cf010380c58301388080808412345678e10280943333333333333333333333333333333333333333c48275308080830080ffce880de0b6b3a7640000843b9aca00e1a0010657f37554c781402a22917dee2f75def7ab966d7b770905398eba3c444014")]
    public void ComputeValue_MemoryOverload_EqualsSpanOverload(string raw)
    {
        byte[] encoding = Bytes.FromHexString(raw);

        Assert.That(FrameTxHash.ComputeValue(encoding.AsMemory()), Is.EqualTo(FrameTxHash.ComputeValue((ReadOnlySpan<byte>)encoding)));
    }

    [Test]
    public void FrameSigHash_HashReset_Dropped([Values] bool viaCopy)
    {
        Transaction decoded = EncodeDecode(CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11)), Frame()]));
        Transaction tx = viaCopy ? new Transaction() : decoded;
        if (viaCopy) decoded.CopyTo(tx);
        else tx.Hash = null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.FrameSigHash, viaCopy ? Is.Not.Null : Is.Null);
            Assert.That(tx.FrameSigHash, Is.Null);
            Assert.That(FrameTxSigHash.GetValue(tx), Is.EqualTo(FrameTxSigHash.ComputeValue(decoded)));
        }
    }

    [Test]
    public void FrameSigHash_PreHashSet_Dropped([Values] bool memory)
    {
        Transaction tx = EncodeDecode(CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11)), Frame()]));
        byte[] encoding = EncodeConsensusPayload(tx);
        Assert.That(tx.FrameSigHash, Is.Not.Null);

        if (memory) tx.SetPreHashMemoryNoLock(encoding);
        else tx.SetPreHash(encoding);

        Assert.That(tx.FrameSigHash, Is.Null);
    }

    [Test]
    public void FrameSigHash_DecodedIntoReusedDestinationExcludingHashes_Dropped()
    {
        Transaction? tx = EncodeDecode(CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11)), Frame()]));
        Transaction other = CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x22)), Frame(gasLimit: 100_001)]);
        Assert.That(tx.FrameSigHash, Is.Not.Null);

        RlpReader reader = new(EncodeConsensusPayload(other));
        _txDecoder.Decode(ref reader, ref tx, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx!.FrameSigHash, Is.Null);
            Assert.That(FrameTxSigHash.GetValue(tx), Is.EqualTo(FrameTxSigHash.ComputeValue(other)));
        }
    }

    /// <summary>EIP-8141 § Signature Hash: a proof frame's <c>data</c> is hashed as the RLP list
    /// <c>[claim, len(proof)]</c>.</summary>
    [TestCase(0)]
    [TestCase(65)]
    [TestCase(128)]
    public void ElidedProofFrame_EncodesClaimAndLength(int proofLength)
    {
        byte[] proof = FilledBytes(proofLength, 0x33);
        TxFrame frame = ProofFrame(0xab, proof);
        TxFrame expectedFrame = Frame(FrameMode.Proof, frame.Flags, frame.Target, frame.ExecutionGasLimit);
        byte[] claim = frame.Data[..frame.ClaimLength].ToArray();
        byte[][] elided = [Rlp.Encode(claim), Rlp.Encode((ulong)proofLength)];
        byte[] expected = RlpTestHelper.EncodeSequence([
            Rlp.Encode((byte)FrameMode.Proof),
            Rlp.Encode((byte)frame.Flags),
            Rlp.Encode(frame.Target!.Bytes),
            RlpTestHelper.EncodeSequence(Rlp.Encode((long)expectedFrame.ExecutionGasLimit), Rlp.Encode(0L)),
            Rlp.Encode(0L),
            RlpTestHelper.EncodeSequence(elided)]);

        byte[] buffer = new byte[expected.Length];
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        TxFrameDecoder.Instance.Encode(ref writer, frame, elideProof: true);

        Assert.That(buffer.AsSpan(0, writer.Length).ToArray(), Is.EqualTo(expected));
    }

    /// <summary>The canonical signature hash is <c>shake256(0x06 || rlp(tx))</c> over the elided frame list.</summary>
    [Test]
    public void ComputeSigHash_IsTheHashOfTheElidedPayload()
    {
        Assume.That(Shake256.IsSupported);
        byte[] proof = FilledBytes(65, 0x44);
        Transaction tx = CreateFrameTx(frames: [ProofFrame(0x00, proof), Frame()]);
        Transaction elided = CreateFrameTx(frames: [ProofFrame(0x00, []), Frame()]);
        byte[] encoded = EncodeConsensusPayload(tx);
        FrameTxDecoder decoder = new();
        byte[] elidedEncoded = new byte[decoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping, forSigning: true)];
        RlpWriter writer = RlpWriter.ContentWriter(elidedEncoded);
        decoder.Encode(tx, ref writer, RlpBehaviors.SkipTypedWrapping, forSigning: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSigHash.ComputeValue(tx), Is.EqualTo(new ValueHash256(Shake256.HashData(elidedEncoded, 32))));
            Assert.That(FrameTxSigHash.ComputeValue(tx), Is.Not.EqualTo(new ValueHash256(Shake256.HashData(encoded, 32))));
            Assert.That(FrameTxSigHash.ComputeValue(tx), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(elided)), "the proof length is committed");
        }
    }

    [Test]
    public void ComputeSigHash_FrameFieldChanges_HashChanges()
    {
        Transaction first = CreateFrameTx(frames: [Frame(gasLimit: 100_000)]);
        Transaction second = CreateFrameTx(frames: [Frame(gasLimit: 100_001)]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [TestCaseSource(nameof(TrailingListCases))]
    public void Decode_PayloadWithTrailingList_Throws(byte[] trailing)
    {
        void Decode()
        {
            RlpReader reader = new(TypedPayload(FrameTxBody(trailing: trailing)));
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>().With.Message.Contains("trailing element"));
    }

    private static IEnumerable<TestCaseData> TrailingListCases()
    {
        yield return new TestCaseData(RlpTestHelper.OfEmptyList).SetName("Decode_PayloadWithTrailingEmptyList_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence(new[]
        {
            RlpTestHelper.EncodeSequence(new[] { Rlp.Encode(TestItem.KeccakA.BytesToArray()), Rlp.Encode(7L), Rlp.Encode(TestItem.KeccakB.BytesToArray()) })
        })).SetName("Decode_PayloadWithTrailingRecentRootReferenceList_Throws");
    }

    /// <summary>
    /// Encodes the well-formed type-6 payload body that the hand-built payload tests start from.
    /// </summary>
    /// <param name="chainId">Replaces the chain_id field; defaults to <see cref="TestBlockchainIds.ChainId"/>.</param>
    /// <param name="nonce">Replaces the nonce field; defaults to zero.</param>
    /// <param name="sender">Replaces the sender field; defaults to <see cref="TestItem.AddressA"/>.</param>
    /// <param name="signatures">Replaces the signatures field; defaults to the empty list.</param>
    /// <param name="fees">Replaces the fees field; defaults to three zero per-gas fees.</param>
    /// <param name="trailing">Extra elements appended after <c>blob_versioned_hashes</c>.</param>
    private static byte[] FrameTxBody(byte[]? chainId = null, byte[]? nonce = null, byte[]? sender = null, byte[]? frames = null, byte[]? fees = null, params byte[][] trailing) =>
        RlpTestHelper.EncodeSequence([
            chainId ?? Rlp.Encode(TestBlockchainIds.ChainId),
            RlpTestHelper.EncodeSequence(),                 // nonce_keys
            nonce ?? Rlp.Encode(0L),                        // nonce
            sender ?? Rlp.Encode(TestItem.AddressA.Bytes),  // sender
            frames ?? RlpTestHelper.EncodeSequence(),       // frames
            fees ?? RlpTestHelper.EncodeSequence(Rlp.Encode(0L), Rlp.Encode(0L)),
            RlpTestHelper.EncodeSequence(),                 // blob_versioned_hashes
            .. trailing]);

    /// <summary>Prefixes <paramref name="rlp"/> with the frame transaction type byte.</summary>
    private static byte[] TypedPayload(byte[] rlp)
    {
        byte[] payload = new byte[1 + rlp.Length];
        payload[0] = (byte)TxType.FrameTx;
        rlp.CopyTo(payload, 1);
        return payload;
    }


    [Test]
    public void ComputeSigHash_BlobVersionedHashesChange_HashChanges()
    {
        Transaction first = CreateFrameTx();
        first.BlobVersionedHashes = [FilledBytes(32, 0x01)];
        Transaction second = CreateFrameTx();
        second.BlobVersionedHashes = [FilledBytes(32, 0x02)];

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    // Selecting different keys — or none at all, which is a different envelope rather than the key 0 —
    // must not reuse another transaction's signing hash.
    [Test]
    public void ComputeSigHash_NonceKeysChange_HashChanges()
    {
        Transaction legacy = CreateFrameTx();
        Transaction legacyKey = CreateFrameTx();
        legacyKey.NonceKeys = [UInt256.Zero];
        Transaction otherKey = CreateFrameTx();
        otherKey.NonceKeys = [1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSigHash.ComputeValue(legacyKey), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(legacy)));
            Assert.That(FrameTxSigHash.ComputeValue(otherKey), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(legacyKey)));
        }
    }

    private static IEnumerable<TestCaseData> RoundtripCases()
    {
        yield return new TestCaseData(CreateFrameTx()).SetName("Roundtrip_MinimalSingleFrame");

        yield return new TestCaseData(CreateFrameTx(frames:
        [
            Frame(),
            Frame(mode: FrameMode.Verify, flags: FrameFlags.ApproveExecutionAndPayment, data: [1, 2, 3]),
            Frame(mode: FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: TestItem.AddressB, value: 123456789, data: FilledBytes(100, 0x5a)),
            Frame(),
        ])).SetName("Roundtrip_AllModesFlagsTargetsAndData");

        yield return new TestCaseData(CreateFrameTx(frames:
        [
            Frame(gasLimit: 500_000, stateGasLimit: 183_600),
            Frame(mode: FrameMode.Verify, gasLimit: 90_000, stateGasLimit: 0),
            Frame(mode: FrameMode.Sender, gasLimit: ulong.MaxValue - 1, stateGasLimit: 1),
        ])).SetName("Roundtrip_TwoDimensionalGasLimits");

        yield return new TestCaseData(CreateFrameTx(frames:
        [
            ProofFrame(0x00, FilledBytes(Eip8141Constants.Secp256k1ProofLength, 0x11)),
            ProofFrame(0xab, FilledBytes(Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsSignatureSize, 0x22)),
            ProofFrame(0x00, []),
            Frame(),
        ])).SetName("Roundtrip_ProofFrames");

        Transaction largestNonce = CreateFrameTx();
        largestNonce.Nonce = ulong.MaxValue;
        yield return new TestCaseData(largestNonce).SetName("Roundtrip_LargestNonce");

        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [UInt256.Zero];
        yield return new TestCaseData(keyed).SetName("Roundtrip_KeyedNonceEnvelope_LegacyKeyOnly");

        Transaction multiKeyed = CreateFrameTx();
        multiKeyed.NonceKeys = [1, UInt256.MaxValue];
        yield return new TestCaseData(multiKeyed).SetName("Roundtrip_KeyedNonceEnvelope_MultipleKeys");

        Transaction blobCarrying = CreateFrameTx();
        blobCarrying.BlobVersionedHashes = [FilledBytes(32, 0x01), FilledBytes(32, 0x02)];
        yield return new TestCaseData(blobCarrying).SetName("Roundtrip_WithBlobFields");

        yield return new TestCaseData(WithMaxFee(CreateFrameTx(), UInt256.MaxValue)).SetName("Roundtrip_MaxFeeAtTheUInt256Maximum");
    }

    private static Transaction WithMaxFee(Transaction tx, UInt256 maxFee)
    {
        tx.MaxFee = maxFee;
        tx.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(maxFee, FrameTxValidation.TotalGasLimit(tx.Frames));
        return tx;
    }

    // EIP-8141 fees are [max_fee, max_priority_fee_per_gas].
    [Test]
    public void Decode_FeeList_ReadsMaxFeeThenPriorityFee()
    {
        RlpReader reader = new(TypedPayload(FrameTxBody(fees: RlpTestHelper.EncodeSequence(Rlp.Encode(11L), Rlp.Encode(22L)))));

        Transaction tx = _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.MaxFee, Is.EqualTo((UInt256)11));
            Assert.That(tx.GasPrice, Is.EqualTo((UInt256)22), "max_priority_fee_per_gas");
            Assert.That(tx.MaxFeePerBlobGas, Is.Null);
        }
    }

    // A three-item list is the earlier [max_priority_fee_per_gas, max_fee_per_gas, max_fee_per_blob_gas] shape.
    [TestCase(1, TestName = "Decode_OneItemFeeList_Throws")]
    [TestCase(3, TestName = "Decode_ThreeItemFeeList_Throws")]
    [TestCase(4, TestName = "Decode_FourItemFeeList_Throws")]
    public void Decode_FeeListOfAnotherLength_Throws(int feeCount)
    {
        byte[][] fees = [Rlp.Encode(11L), Rlp.Encode(22L), Rlp.Encode(33L), Rlp.Encode(44L)];
        byte[] payload = TypedPayload(FrameTxBody(fees: RlpTestHelper.EncodeSequence(fees[..feeCount])));

        Assert.That(() => { RlpReader reader = new(payload); _txDecoder.Decode(ref reader, RlpBehaviors.SkipTypedWrapping); },
            Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void Encode_FeeList_WritesMaxFeeThenPriorityFee()
    {
        Transaction tx = WithMaxFee(CreateFrameTx(frames: []), 11);
        tx.Nonce = 0;
        tx.GasPrice = 22;

        byte[] expected = TypedPayload(FrameTxBody(fees: RlpTestHelper.EncodeSequence(Rlp.Encode(11L), Rlp.Encode(22L))));

        Assert.That(EncodeConsensusPayload(tx), Is.EqualTo(expected));
    }

    [Test]
    public void ComputeSigHash_MaxFeeChanges_HashChanges()
    {
        Transaction first = WithMaxFee(CreateFrameTx(), 7);
        Transaction second = WithMaxFee(CreateFrameTx(), 8);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    // Decoding `c1 c0` as the set [0] would move the sequence into the sender's account nonce.
    [Test]
    public void Decode_NonceKeyEncodedAsAnEmptyList_Throws()
    {
        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [1];
        byte[] bytes = new byte[_txDecoder.GetLength(keyed, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, keyed);
        // The one-byte key `01` and the empty list `c0` occupy the same slot, so no length changes.
        int keyIndex = Array.IndexOf(bytes, (byte)0xc1) + 1;
        bytes[keyIndex] = 0xc0;

        Assert.That(() => { RlpReader reader = new(bytes); _txDecoder.Decode(ref reader); }, Throws.InstanceOf<RlpReaderException>());
    }

    // An under-declared nonce_keys header consumes the same bytes as the canonical one, so without a closing
    // checkpoint one signed transaction would have two wire forms and so two hashes.
    [TestCase(false, TestName = "Decode_CanonicalNonceKeysListHeader_IsAccepted")]
    [TestCase(true, TestName = "Decode_UnderDeclaredNonceKeysListHeader_Throws")]
    public void Decode_NonceKeysListHeaderMustMatchItsContent(bool underDeclare)
    {
        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [300];
        byte[] bytes = new byte[_txDecoder.GetLength(keyed, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, keyed);

        // `c3 82 01 2c` is the whole nonce_keys list; `c1` under-declares it without moving any other byte.
        ReadOnlySpan<byte> canonical = [0xc3, 0x82, 0x01, 0x2c];
        int headerIndex = bytes.AsSpan().IndexOf(canonical);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headerIndex, Is.GreaterThanOrEqualTo(0), "canonical nonce_keys encoding not found");
            // A second occurrence would let the patch corrupt an unrelated list and still throw, i.e. pass for the wrong reason.
            Assert.That(bytes.AsSpan(headerIndex + 1).IndexOf(canonical), Is.LessThan(0), "the nonce_keys encoding is not unique");
        }

        if (underDeclare)
        {
            bytes[headerIndex] = 0xc1;
            Assert.That(() => { RlpReader reader = new(bytes); _txDecoder.Decode(ref reader); }, Throws.InstanceOf<RlpReaderException>());
        }
        else
        {
            RlpReader reader = new(bytes);
            Assert.That(_txDecoder.Decode(ref reader)!.NonceKeys, Is.EqualTo(new UInt256[] { 300 }));
        }
    }

    // RlpLimitException, not the bare RlpReaderException an out-of-range read is wrapped in: the keys are read into
    // a fixed buffer, so without the decoder's own count guard the over-cap key overruns it and throws anyway.
    [TestCase(Eip8250Constants.MaxNonceKeys, false)]
    [TestCase(Eip8250Constants.MaxNonceKeys + 1, true)]
    public void Decode_BoundsTheNonceKeyCount(int keyCount, bool rejected)
    {
        Transaction keyed = CreateFrameTx();
        UInt256[] keys = new UInt256[keyCount];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = (UInt256)(i + 1);
        }

        keyed.NonceKeys = keys;

        if (rejected)
        {
            Assert.That(() => EncodeDecode(keyed), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(keyed).NonceKeys, Is.EqualTo(keys));
        }
    }

    // Public, and reachable with an unbounded key set from a transaction built field by field over RPC: a
    // dynamic stackalloc past the bound would be an uncatchable stack overflow rather than a rejection.
    [Test]
    public void MeasureNonceCalldata_PastTheCalldataBound_Throws()
    {
        Transaction keyed = CreateFrameTx();
        UInt256[] keys = new UInt256[Eip8250Constants.MaxNonceKeys + 1];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = UInt256.MaxValue - (UInt256)i;
        }

        keyed.NonceKeys = keys;

        Assert.That(() => FrameTxNonceCalldata.Measure(keyed), Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    [TestCase(true, 1UL, 3, TestName = "MeasureNonceCalldata_SequentialKeyedNonce_PricesTheSequence")]
    [TestCase(true, Eip8250Constants.MaxNonceSeq, 2, TestName = "MeasureNonceCalldata_SingleUseKeyedNonce_ExemptsTheSequence")]
    [TestCase(false, Eip8250Constants.MaxNonceSeq, 10, TestName = "MeasureNonceCalldata_PlainNonceAtMax_PricesTheSequence")]
    public void MeasureNonceCalldata_PricesTheSequenceUnlessSingleUse(bool keyed, ulong nonceSeq, int nonZeroBytes)
    {
        Transaction tx = CreateFrameTx();
        tx.Nonce = nonceSeq;
        tx.NonceKeys = keyed ? [(UInt256)7] : null;

        Assert.That(FrameTxNonceCalldata.Measure(tx), Is.EqualTo((0, nonZeroBytes)));
    }

    [TestCase(Eip8141Constants.MaxFrames, false)]
    [TestCase(Eip8141Constants.MaxFrames + 1, true)]
    public void Decode_BoundsTheFrameCount(int frameCount, bool rejected)
    {
        TxFrame[] frames = new TxFrame[frameCount];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = Frame();
        }

        Transaction tx = CreateFrameTx(frames: frames);

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames!.Length, Is.EqualTo(frameCount));
        }
    }

    // Mirrors the blob tx cap, so the two decoders reject an oversized hash list at the same count.
    [TestCase(BlobVersionedHashesDecodeCap, false)]
    [TestCase(BlobVersionedHashesDecodeCap + 1, true)]
    public void Decode_BoundsTheBlobVersionedHashCount(int hashCount, bool rejected)
    {
        Transaction tx = CreateFrameTx();
        byte[][] hashes = new byte[hashCount][];
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = FilledBytes(Hash256.Size, 0x01);
        }

        tx.BlobVersionedHashes = hashes;

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).BlobVersionedHashes!.Length, Is.EqualTo(hashCount));
        }
    }

    [Test]
    public void Decode_ChainIdAtTwoToThe64_ThrowsRatherThanTruncatingToU64()
    {
        byte[] payload = TypedPayload(FrameTxBody(chainId: Rlp.Encode((UInt256)ulong.MaxValue + 1)));

        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.Contains("Unexpected length of integer"));
    }

    // EIP-8141 requires nonce < 2^64. A wider nonce gets the NonceTooWide error the other transaction types report.
    [Test]
    public void Decode_NonceAtTwoToThe64_ThrowsNonceTooWide()
    {
        byte[] payload = TypedPayload(FrameTxBody(nonce: Rlp.Encode((UInt256)ulong.MaxValue + 1)));

        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.Contains("NonceTooWide"));
    }

    [TestCase(FrameDataDecodeCap, false)]
    [TestCase(FrameDataDecodeCap + 1, true)]
    public void Decode_BoundsTheFrameDataLength(int dataLength, bool rejected)
    {
        Transaction tx = CreateFrameTx(frames: [Frame(data: new byte[dataLength])]);

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLocalLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames![0].Data.Length, Is.EqualTo(dataLength));
        }
    }

    [Test]
    public void Decode_DeclaredLengthOverrunsTheBuffer_ThrowsRlpException([Range(1, 4)] int overrun)
    {
        byte[] payload = EncodeConsensusPayload(CreateFrameTx());
        // Byte 0 is the transaction type, byte 1 the payload sequence prefix.
        Assert.That(payload[1] + overrun, Is.LessThanOrEqualTo(ShortSequencePrefixMax),
            "the overrun must keep the short-form prefix, or it declares a length of length instead");
        payload[1] += (byte)overrun;

        Assert.That(() => DecodeConsensusPayload(payload), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("payload is incomplete"));
    }

    [TestCaseSource(nameof(TruncatedPayloadCases))]
    public void Decode_InputEndingBeforeThePayloadDoes_ThrowsTruncated(byte[] payload) =>
        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.EqualTo("RLP data is truncated: frame transaction payload is incomplete."));

    /// <summary>Inputs that stop before the payload is complete, every header declaring only the bytes present.</summary>
    private static IEnumerable<TestCaseData> TruncatedPayloadCases()
    {
        byte[] chainId = Rlp.Encode(TestBlockchainIds.ChainId);
        byte[] nonceKeys = RlpTestHelper.EncodeSequence();
        byte[] nonce = Rlp.Encode(0L);
        byte[] sender = Rlp.Encode(TestItem.AddressA.Bytes);

        yield return new TestCaseData(new[] { (byte)TxType.FrameTx }).SetName("Decode_TypeByteAlone_ThrowsTruncated");
        yield return new TestCaseData(new[] { (byte)TxType.FrameTx, Rlp.EmptyListByte })
            .SetName("Decode_EmptyPayloadList_ThrowsTruncated");
        yield return new TestCaseData(TypedPayload(RlpTestHelper.EncodeSequence([
                chainId, nonceKeys, nonce, sender,
                RlpTestHelper.EncodeSequence(),                     // frames
                RlpTestHelper.EncodeSequence(Rlp.Encode(0L), Rlp.Encode(0L))]))) // fees; no blob_versioned_hashes
            .SetName("Decode_PayloadWithoutItsLastField_ThrowsTruncated");

        // The execution gas limit declares eight bytes and one follows it, so the input ends inside the frame.
        byte[] frameEndingInItsGasLimit = RlpTestHelper.EncodeSequence([
            Rlp.Encode((byte)FrameMode.Default),
            Rlp.Encode((byte)FrameFlags.None),
            Rlp.Encode(TestItem.AddressB.Bytes),
            RlpTestHelper.EncodeSequence([[0x88, 0x01]])]);  // limits
        yield return new TestCaseData(TypedPayload(RlpTestHelper.EncodeSequence([chainId, nonceKeys, nonce, sender, RlpTestHelper.EncodeSequence([frameEndingInItsGasLimit])])))
            .SetName("Decode_InputEndingInsideAFrame_ThrowsTruncated");
    }

    private static Transaction DecodeConsensusPayload(byte[] payload, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(payload);
        return _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping | rlpBehaviors);
    }

    internal static Transaction EncodeDecode(Transaction tx)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx);
        RlpReader reader = new(bytes);
        return _txDecoder.Decode(ref reader)!;
    }

    private static byte[] EncodeConsensusPayload(Transaction tx)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx, RlpBehaviors.SkipTypedWrapping);
        return bytes;
    }

    private static void AssertFramesEqual(TxFrame[] actual, TxFrame[] expected)
    {
        Assert.That(actual.Length, Is.EqualTo(expected.Length));
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(actual[i].Mode, Is.EqualTo(expected[i].Mode), $"frame {i} mode");
                Assert.That(actual[i].Flags, Is.EqualTo(expected[i].Flags), $"frame {i} flags");
                Assert.That(actual[i].Target, Is.EqualTo(expected[i].Target), $"frame {i} target");
                Assert.That(actual[i].ExecutionGasLimit, Is.EqualTo(expected[i].ExecutionGasLimit), $"frame {i} execution gas limit");
                Assert.That(actual[i].StateGasLimit, Is.EqualTo(expected[i].StateGasLimit), $"frame {i} state gas limit");
                Assert.That(actual[i].Value, Is.EqualTo(expected[i].Value), $"frame {i} value");
                Assert.That(actual[i].Data, Is.SequenceEqualTo(expected[i].Data), $"frame {i} data");
            }
        }
    }

    internal static Transaction CreateFrameTx(TxFrame[]? frames = null) =>
        WithMaxFee(new Transaction
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 42,
            SenderAddress = TestItem.AddressA,
            Frames = frames ?? [Frame()],
            GasPrice = 1.GWei, // max_priority_fee_per_gas
        }, 3.GWei);

    private static TxFrame Frame(FrameMode mode = FrameMode.Default, FrameFlags flags = FrameFlags.None, Address? target = null, ulong gasLimit = 100_000, ulong stateGasLimit = 0, UInt256 value = default, byte[]? data = null) =>
        new(mode, flags, target, gasLimit, stateGasLimit, value, data ?? Array.Empty<byte>());

    /// <summary>A secp256k1-verifier proof frame keyed by <paramref name="key"/> over the one-byte <paramref name="msg"/>,
    /// zero standing for the canonical signature hash.</summary>
    private static TxFrame ProofFrame(byte msg, byte[] proof, FrameFlags flags = FrameFlags.None, byte key = 0x01)
    {
        byte[] data = new byte[TxFrame.MinClaimLength + proof.Length];
        data[0] = TxFrame.MinClaimFieldLength;
        data[1] = TxFrame.MinClaimFieldLength;
        data[TxFrame.ClaimHeaderLength + 31] = key;
        data[TxFrame.ClaimHeaderLength + 63] = msg;
        proof.CopyTo(data, TxFrame.MinClaimLength);
        return Frame(FrameMode.Proof, flags, Eip8141Constants.Secp256k1VerifierAddress, 3_100, data: data);
    }

    private static byte[] FilledBytes(int length, byte fill)
    {
        byte[] bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        return bytes;
    }
}
