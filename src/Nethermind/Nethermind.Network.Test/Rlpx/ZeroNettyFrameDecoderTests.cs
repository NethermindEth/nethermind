// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using DotNetty.Buffers;
using DotNetty.Codecs;
using DotNetty.Common.Utilities;
using DotNetty.Transport.Channels.Embedded;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Test.Rlpx.Sockets;
using Nethermind.Network.Test.Rlpx.TestWrappers;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.Rlpx;

public class ZeroNettyFrameDecoderTests
{
    public enum Delivery { ByteByByte, AllAtOnce, AllAtOnceWithCorruptedHeader, BlockByBlock }
    private const string ShortNewBlockSingleFrame = "96cd2d950a261eae89f0e0cd0432c7d142d19e629f6b6d653a1424b0b7dcd1a6fc75caed4bbbb6d3c888618db2453158b06548d9bdb1b8208b70e0075d675bbe80268afff07570005454467c0c3e85a3468e3225015521fecb9a0c1a2092fd445f14552e33d4ebb4d7b533606989210b4c702662b4d2417f293b2701ee4336624916cddefb4c3777d1a144e1df66162b60bcaed3319becbbe19062f7e3715505dc84fa23a531d7dfd35b9ad95042a85faa643a40365d52d0b57e67cc428676cc364567a6c8cf7fda48bd4c54fd2c8fad1e504f3c2451f538793c022fcdfaef9d8fdafae2c989a7e61dba88879cc9062b774bc3f999b0cdece9aab3d34fafc1513e2de18e6c297d07a5992cc68adb27ce3de39c290884e2f6f0f8b24645c622b2cd9d396498e689a44dc775c22f4baa6b5c1685c19b020110c5788b0e61ebf1794f05df9237d61ca95f49f00fa0217c6a0935f5674c32f8eb7b9c5fe351d429ba0383761d980b53b1187a9a367f80075c020fcc71a75689a4a9e74b8c6137ab267ce6e697008ff5f8c29af53fd4f97018da197f990181f112be738fd0f57bcfc72a78dda731b64aecdd3f83586f1fcfdbdf2c58eff42b38fed19730a1fd0dd21d248d78a396689a508561590543dbe62b44475bec724f2c13678dc877d6cc15099634c10ee4206b339e45c4829c8d81537c3b57fab792929f79a391c29d4f10f6db8318d9f2bffffdafb3038f005ab5e9ce4bf46960f7cf078cebc4287da0330f6a02555851db05eb28dab481313b43dd64eb9a70e8b4460da9955c39e5c24d2d3432189911b6bbdc05c5c6d50fc8e2422a833c3b9ff407ed69cf8fa55248cddddab62951b60c822588ae6b22c67bd9126a5a84cb5723a3079d52972341bcf216";
    private const string ShortNewBlockSingleFrameDecrypted = "000247c180000000000000000000000007f90243f9023ff901f9a0ff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09ca01dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347940000000000000000000000000000000000000000a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421b9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000830f424080833d090080830f424083010203a02ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e28800000000000003e8f840df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080c080000000000000000000";
    private const string BigNewBlockSingleFrame = "96c562950a261eae89f0e0cd0432c7d16fad96fcd58ca3b1c831155745e98a77fc75c2aa4bb389d3c888618db2453158b06548d9bdb1b8208b70e0075d675bbe80268afff07570005454467c0c3e85a3468e3225015521fecb9a0c1a2092fd445f14552e33d4ebb4d7b533606989210b4c702662b4d2417f293b2701ee4336624916cddefb4c3777d1a144e1df66162b60bcaed3319becbbe19062f7e3715505dc84fa23a531d7dfd35b9ad95042a85faa643a40365d52d0b57e67cc428676cc364567a6c8cf7fda48bd4c54fd2c8fad1e504f3c2451f538793c022fcdfaef9d8fdafae2c989a7e61dba88879cc9062b774bc3f999b0cdece9aab3d34fafc1513e2de18e6c297d07a5992cc68adb27ce3de39c290884e2f6f0f8b24645c622b2cd9d396498e689a44dc775c22f4baa6b5c1685c19b020110c5788b0e61ebf1794f05df9237d61ca95f49f00fa0217c6a0935f5674c32f8eb7b9c5fe351d429ba0383761d980b53b1187a9a367f80075c020fcc71a75689a4a9e74b8c6137ab267ce6e697008ff5f8c29af53fd4f97018da197f990181f112be738fd0f57bcfc72a78dda731b64aecdd3f83586f1fcfdbdf2c58eff42b38fed19730a1fd0dd21d248d78a396689a508561590543dbe62b44475bec724f2c13678dc877d6cc15099634c10ee4206b339e45c4829c8d81537c3b57fab792929f79a391c29d4f10f6db8318d9f2bffffdafb3038f005ab5e9ce4bf46960f7cf078cebc4287da0330f6a02555919045a6aab0aee1da53b43dd64eb9a70e8b4460da9955c39e5c24d2d35b3189911e9e45d86159c499bc8e2422a833c3b9ff407ed69cf8fa55248cddddb372951b64cdda5892c392a527bd91230dcb9cf21cbfbc878157866b430e709954d08d53b7e689c01477956bf697eca8dd24a3f51b16c6b15c930500b3c9b9e99620e6cbfbd4c01a35593292b3ab35452c30bd03e44719d96d501b097721f55e5316c0fa3f6eb2cc70965f9798bbd424350a4ce0bb43f9666cb89a710db9ce1f248445d949d8d5b87e4f01ba6f41638dfb200a1788e99f85a896e77fe7a86a17e607d708ca623920705e363e390d0b0025c9b9a5e2ae9e00e34bc1b358e4a787cfa54cfad9384da899bae3887fc745f9e08a21244228c033769c8cadd0215549381282d7f4961c91b2238f8e98310b6953ec92869415c772dfc4581c5bb0aaaf0f65a3e6755d74fdfa49d7eff6154b638e27be6cd9942fefdc615fa93d6b2d66a56aec3c71ba81dd15ec8215048d40b07eeda996a631064b3086520acdaf126b541f4632c63d9822cd6a005d79b1532504211d854e6cad01cf85ff380499909638efc2877b9a2b50f5fc297f620462e314ac10d9bf5b040f27db2df66286318485af830c8af931b300272525aef5c33e7bfaf62622f3575ef9c6e9018209188e1ff3168bf88dd4b1958133eb6a5879fe681868112002df79ee13cdcf5776e04ac6d6b6a461015aee706bc775d335c515703ceda47d59594c883003bb8adcbeed53f188d8e80419bf04dfb13eb23ba7eac216dc71d1af54d6b2c3db2db586b18f544349a00afa8fa64654c8daa5690927c0b0411a06d331023dd2f89670b5779f552c04d333794abf8cac90efc2e0bd8f868a7fc34d8e7ff7cac26e3f01c37f77e8a92383d0a28328767747bada2972f6bcb6eed6e4ec98cb69579a98581c15777408eebffc7ca3167c7b281a8fe4e26d46f337dcbfca91de5785b7556cd2748b4cbc708e90178ca1666a9098fdcd9a10ee65ca37ae9eb5e606e5e2379f116aa345999d82d98f9c0b51a3a132c16d09cb67e4cffb0b36b6e58650062539aa49273e4e64bd05ee720feb0f822707ae29395de5252b7f25e783520273cecf1c1d06a71dfec0abfdec99c34c7ebf708bc800246f17393d218a241191106dfa20891272e7a100e1e8d90d49e18bbbb4f9cea2a0c7de3f6a83f43f76927ec701aab5658fd0f29da7b21855f8c75855b0af8f7a0f6111728c84ac72ecddd365a99840e1b8d5d24e82209bb1017159d4d424e3543b27efbe8dd76e002c308886857667d6ba17f1698f19c144617e225bb9283973934fda3270f4952488ae773f7e79c02009ba604692602d5da3988172f7a5ddbfa5fa5a1471995bc783a96c5f27d0b6d728cbc5ba991a08cd30ee1a9c88530fb1d09662ae5718fed61e0e9668669c75ee4d6eb793b329140c8e39c0e795c2a00ae8688e170883c3af91f0acd34574e9aa5eeb593aed1c623b73f00cc3fcb6807df486731a8e872bd46ad4ab1670fe76134c9eb4de7cf3ded7a7e6bd386d60cfe162b9e5d8f80d1fc9a549afc34f05ee2ca328a367949f375bb2183ecd7f31545cc87b6b19ce3e834d3a98156a71db69484e2213f15b750bb5e9c8e96ebc33abae12c269931dcf380d1f4a861eb4c768b93e751371b9ae211f210d381883976c5c587e9a6e674039a4b486c9fecae2025908cf05c7c88229abefa06a58a558c5fef9908fb546fad3489fb25b4ec62a75b0bc2aa2996bbbf89f6244f9ecbfd2e1e584a38b47c40f169c1612079ac83bfd8995c4154b440e5b02bf803a416ff3444f2e4b7398adcc8df331a210cc4fae101d06f533987fa59293e365361dfd6769b5a71fded46c7a360b5ddc2e8b16f76e5f0b67d696eeb0f9a01543f3aecb9c5b03b55da78e86adc59c8d57479ef9ae4bb86be4734e7587c023eefd7779180c316d4ae6fce63dc11c223c0f02fcf5190f336cab5b4845f050b6ef2eceab22638d7902b58886267c6662fc68102bae8bc7c78c329529251a3fe26a2c047b7910b8c1f874d623b3c2339cbbfe872d63a2ddd230f1cf2d45dc5731fd52641fd99176f3b7ed4fe072cd45b24efc4b0313719c720833e9b6bbb57533a2c1314f2266c1e4ea4fe4f4a8b5cdc46b6ef00e953ef9b3b453a3651ab2c2c96b2b928e239a37c76bfed66d405a88bb0597ca427492f4fc173a944bb6f2515609bd48e1b61b2be163f0f16e845de5f6c309f2c4ac49a9bd198c48b76cd56cc529fbc5fe31e04e5f499589c00957e260dad493a2abdd8487fc6d846bd7d63ed4a80b5b9ce2acebafc60eb9f295e260c51628bc511bbf4fd623690ea63ec2b725921a9927bae4d2ccf5fb07ee995c03e03bcf2d6e89d93db406eaa765f55114edc3b3f3de37f86064f92d045b47d3c53ebf219850b01acb1451f0adc2ca5028aa9ba565481866c55acc76e5c96f0d1b3d933960cc42229ea6d7539a8408c239d4bb324c5fcf7fc2950fd8001d0f02d9f4e25117e80037b3798afcfbcb9b6727b42ca4a50c77cdd3a9e0daaaea571e73a58be0cd5b1260d1d99a9968bb3fed510e567ec8a0bfcc9142ab7b43c03255fa85bf65fc5bf2c7826716597b4dc4df791c7f511f848f08dbb9f7da34f5c998a0f8a02892a243995842f5259175436c03985c5888ac4f4a2e6b9282048c1833226a51dcac1a988fcb099e4fa9a86494d58c010ae9214021f283c6760299b13c89cc8e4b1b98d412debb2c9a79fc7ed444b26a711b93b822cde0328c21530fbf2a075c190bb2eebc8d08ce1eb9cb37e784599db199d97a8c97824cbae8e48e781a82c4bba90f430739ec2d48488895313ccdb77301bdcac2e1465cd0cb3968ac941760795a06e67559d12b7d232854206be25c29fb9cd147dd07ba50536f694461b7d4e357724c9f6f9";
    private const string BigNewBlockSingleFrameDecrypted = "000a08c180000000000000000000000007f90a04f90a00f901f9a0ff483e972a04a9a62bb4b7d04ae403c615604e4090521ecc5bb7af67f71be09ca01dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347940000000000000000000000000000000000000000a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421a056e81f171bcc55a6ff8345e692c0f86e5b48e01b996cadc001622fb5e363b421b9010000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000830f424080833d090080830f424083010203a02ba5557a4c62a513c7e56d1bf13373e0da6bec016755483e91589fe1c6d212e28800000000000003e8f90800df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080df80018252089400000000000000000000000000000000000000000180808080c0800000000000000000";

    private const int LongFrameSize = 48;
    private const int ShortFrameSize = 32;

    private byte[] _frame = null!;
    private byte[] _shortFrame = null!;
    private IFrameCipher _frameCipher = null!;
    private FrameMacProcessor _macProcessor = null!;

    [SetUp]
    public void Setup()
    {
        (EncryptionSecrets _, EncryptionSecrets B) = NetTestVectors.GetSecretsPair();

        _frameCipher = new FrameCipher(B.AesSecret);
        _macProcessor = new FrameMacProcessor(B);

        _frame = new byte[16 + 16 + LongFrameSize + 16]; //  header | header MAC | packet type | data | padding | frame MAC
        _frame[2] = LongFrameSize - 15; // size (total - padding)

        _shortFrame = new byte[16 + 16 + 1 + ShortFrameSize + 15 + 16]; //  header | header MAC | packet type | data | padding | frame MAC
        _shortFrame[2] = ShortFrameSize - 15; // size (total - padding)
    }

    [TearDown]
    public void TearDown() => _macProcessor?.Dispose();

    private static IEnumerable<TestCaseData> CheckAndDecryptCases()
    {
        yield return new TestCaseData(ShortNewBlockSingleFrame, Delivery.ByteByByte, ShortNewBlockSingleFrameDecrypted)
            .SetName("Short frame byte by byte");
        yield return new TestCaseData(BigNewBlockSingleFrame, Delivery.ByteByByte, BigNewBlockSingleFrameDecrypted)
            .SetName("Big frame byte by byte");
        yield return new TestCaseData(BigNewBlockSingleFrame, Delivery.AllAtOnce, BigNewBlockSingleFrameDecrypted)
            .SetName("Big frame all at once");
        yield return new TestCaseData(BigNewBlockSingleFrame, Delivery.AllAtOnceWithCorruptedHeader, BigNewBlockSingleFrameDecrypted)
            .SetName("Big frame all at once followed by corrupted header");
        yield return new TestCaseData(BigNewBlockSingleFrame, Delivery.BlockByBlock, BigNewBlockSingleFrameDecrypted)
            .SetName("Big frame block by block");
    }

    [TestCaseSource(nameof(CheckAndDecryptCases))]
    public void Check_and_decrypt(string frame, Delivery delivery, string expectedOutput) => Test(frame, delivery, expectedOutput);

    [Test]
    public void Complete_and_fragmented_frames_preserve_plaintext_and_ownership(
        [Values(0, 16, 32, 48, -1)] int split, [Values] bool shared, [Values] bool pooled)
    {
        using PooledBufferLeakDetector detector = new();
        EmbeddedChannel channel = new(new ZeroFrameDecoder(_frameCipher, _macProcessor));
        IByteBufferAllocator allocator = pooled ? detector.Allocator : UnpooledByteBufferAllocator.Default;
        channel.Configuration.Allocator = allocator;
        byte[] wire = Bytes.FromHexString(ShortNewBlockSingleFrame);
        byte[] expected = Bytes.FromHexString(ShortNewBlockSingleFrameDecrypted);
        int firstLength = split == 0 ? wire.Length : split == -1 ? wire.Length - 1 : split;
        IByteBuffer input = allocator.Buffer(firstLength + 7).WriteZero(7).WriteBytes(wire, 0, firstLength).SkipBytes(7);
        // Keep the cumulation alive when the decoded frame is delivered downstream.
        if (split == 0) input.WriteByte(0);
        byte[] backing = input.Array;
        int arrayOffset = input.ArrayOffset + 7;
        bool wrapped = input.Unwrap() is not null;
        if (shared) input.Retain();
        try
        {
            channel.WriteInbound(input);
            if (split != 0)
            {
                Assert.That(channel.ReadInbound<IByteBuffer>(), Is.Null, "partial frames must not be published");
                channel.WriteInbound(allocator.Buffer(wire.Length - firstLength).WriteBytes(wire, firstLength, wire.Length - firstLength));
            }
            using DisposableByteBuffer decoded = channel.ReadInbound<IByteBuffer>().AsDisposable();
            Assert.That(decoded.AsSpan(), Is.SequenceEqualTo(expected));
            Assert.That(decoded.ReferenceCount, Is.EqualTo(1), "the merger requires independently owned frames");
            if (split == 0)
                Assert.That(ReferenceEquals(decoded.Array, backing) && decoded.ArrayOffset == arrayOffset + Frame.MacSize, Is.EqualTo(pooled && !shared && !wrapped));
            if (shared)
                Assert.That(backing.AsSpan(arrayOffset, firstLength), Is.SequenceEqualTo(wire.AsSpan(0, firstLength)), "shared ciphertext must not be modified");
        }
        finally
        {
            channel.FinishAndReleaseAll();
            if (shared) input.Release();
        }
    }

    [Test]
    public void In_place_decode_does_not_modify_or_publish_unauthenticated_payload()
    {
        using PooledBufferLeakDetector detector = new();
        EmbeddedChannel channel = new(new ZeroFrameDecoder(_frameCipher, _macProcessor));
        channel.Configuration.Allocator = detector.Allocator;
        byte[] wire = Bytes.FromHexString(ShortNewBlockSingleFrame);
        wire[^1] ^= 1;
        IByteBuffer input = detector.Allocator.Buffer(wire.Length).WriteBytes(wire);
        byte[] backing = input.Array;
        int offset = input.ArrayOffset;
        try
        {
            Assert.That(() => channel.WriteInbound(input), Throws.InstanceOf<DecoderException>());
            Assert.That(channel.ReadInbound<IByteBuffer>(), Is.Null);
            Assert.That(backing.AsSpan(offset, wire.Length), Is.SequenceEqualTo(wire));
        }
        finally
        {
            // Discard the failed frame rather than asking DecodeLast to retry its invalid MAC.
            channel.Pipeline.Remove<ZeroFrameDecoder>();
            channel.FinishAndReleaseAll();
        }
    }

    [Test]
    public void Rejects_frame_exceeding_configured_limit()
    {
        byte[] frameBytes = Bytes.FromHexString(BigNewBlockSingleFrame);
        IByteBuffer input = ReferenceCountUtil.ReleaseLater(Unpooled.WrappedBuffer(frameBytes));
        ZeroFrameDecoderTestWrapper zeroFrameDecoderTestWrapper = new(_frameCipher, _macProcessor, Frame.DefaultMaxFrameSize);

        Assert.Throws<CorruptedFrameException>(() => zeroFrameDecoderTestWrapper.Decode(input));
    }

    [Test]
    public void Authenticated_header_enforces_default_frame_limit([Range(-1, 1)] int delta)
    {
        using PooledBufferLeakDetector detector = new();
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        int length = ZeroFrameDecoder.DefaultMaxInboundFrameSize + delta;
        byte[] header = new byte[Frame.HeaderSize + Frame.MacSize];
        header[0] = (byte)(length >> 16);
        header[1] = (byte)(length >> 8);
        header[2] = (byte)length;
        header[3] = 0xc2;
        header[4] = header[5] = 0x80;
        new FrameCipher(a.AesSecret).Encrypt(header.AsSpan(0, Frame.HeaderSize), header.AsSpan(0, Frame.HeaderSize));
        outboundMac.AddMac(header.AsSpan(0, Frame.HeaderSize), header.AsSpan(Frame.HeaderSize, Frame.MacSize), true);
        EmbeddedChannel channel = new(new ZeroFrameDecoder(new FrameCipher(b.AesSecret), inboundMac));
        IByteBufferAllocator allocator = Substitute.For<IByteBufferAllocator>();
        IByteBuffer? frameBuffer = null;
        allocator.Buffer(Arg.Any<int>()).Returns(call => frameBuffer = detector.Allocator.Buffer(call.Arg<int>()));
        channel.Configuration.Allocator = allocator;
        try
        {
            IByteBuffer input = detector.Allocator.Buffer(header.Length).WriteBytes(header);
            if (delta > 0)
                Assert.That(() => channel.WriteInbound(input), Throws.InstanceOf<DecoderException>());
            else
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(channel.WriteInbound(input), Is.False, "a valid header alone must not publish a frame");
                    Assert.That(frameBuffer, Is.Null, "a header alone must not allocate its frame");
                }
                channel.WriteInbound(detector.Allocator.Buffer(64 * 1024).WriteZero(64 * 1024));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(frameBuffer!.Capacity, Is.GreaterThan(64 * 1024).And.LessThanOrEqualTo(128 * 1024));
                    Assert.That(frameBuffer.WriterIndex, Is.EqualTo(Frame.HeaderSize + 64 * 1024));
                }
            }
            Assert.That(channel.ReadInbound<IByteBuffer>(), Is.Null);
        }
        finally
        {
            channel.Pipeline.Remove<ZeroFrameDecoder>();
            channel.FinishAndReleaseAll();
        }
    }

    [Test]
    public void Rejects_zero_size_frame()
    {
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor encoderMac = new(a);
        using FrameMacProcessor decoderMac = new(b);
        ZeroFrameEncoderTestWrapper encoder = new(new FrameCipher(a.AesSecret), encoderMac);
        ZeroFrameDecoderTestWrapper decoder = new(new FrameCipher(b.AesSecret), decoderMac);

        byte[] zeroSizeHeader = new byte[Frame.HeaderSize];
        zeroSizeHeader[3] = 0xc1;
        zeroSizeHeader[4] = 0x80;

        IByteBuffer rawFrame = ReferenceCountUtil.ReleaseLater(Unpooled.WrappedBuffer(zeroSizeHeader));
        IByteBuffer encoded = ReferenceCountUtil.ReleaseLater(Unpooled.Buffer(64));
        encoder.Encode(rawFrame, encoded);

        Assert.Throws<CorruptedFrameException>(() => decoder.Decode(encoded));
    }

    [Test]
    public void Growing_fragmented_frame_preserves_payload_mac_and_ownership([Values] bool corruptMac)
    {
        using PooledBufferLeakDetector detector = new();
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        const int payloadSize = 65537;
        byte[] plaintext = new byte[Frame.HeaderSize + payloadSize + Frame.CalculatePadding(payloadSize)];
        plaintext[0] = 1;
        plaintext[2] = 1;
        plaintext[3] = 0xc1;
        plaintext[4] = 0x80;
        plaintext.AsSpan(Frame.HeaderSize, payloadSize).Fill(0x5a);
        using DisposableByteBuffer raw = detector.Allocator.Buffer(plaintext.Length).WriteBytes(plaintext).AsDisposable();
        using DisposableByteBuffer wire = detector.Allocator.Buffer(plaintext.Length + 2 * Frame.MacSize).AsDisposable();
        new ZeroFrameEncoderTestWrapper(new FrameCipher(a.AesSecret), outboundMac).Encode(raw, wire);
        if (corruptMac) wire.SetByte(wire.WriterIndex - 1, wire.GetByte(wire.WriterIndex - 1) ^ 1);

        EmbeddedChannel channel = new(new ZeroFrameDecoder(new FrameCipher(b.AesSecret), inboundMac));
        channel.Configuration.Allocator = detector.Allocator;
        try
        {
            while (wire.ReadableBytes > Frame.MacSize)
            {
                int length = Math.Min(4096, wire.ReadableBytes - Frame.MacSize);
                Assert.That(channel.WriteInbound(wire.ReadBytes(length)), Is.False);
            }
            IByteBuffer mac = wire.ReadBytes(Frame.MacSize);
            if (corruptMac)
            {
                Assert.That(() => channel.WriteInbound(mac), Throws.InstanceOf<DecoderException>());
                Assert.That(channel.ReadInbound<IByteBuffer>(), Is.Null);
            }
            else
            {
                Assert.That(channel.WriteInbound(mac), Is.True);
                using DisposableByteBuffer decoded = channel.ReadInbound<IByteBuffer>().AsDisposable();
                Assert.That(decoded.AsSpan(), Is.SequenceEqualTo(plaintext));
            }
        }
        finally
        {
            channel.Pipeline.Remove<ZeroFrameDecoder>();
            channel.FinishAndReleaseAll();
        }
    }

    [Test]
    public void Rejects_frame_with_tampered_payload()
    {
        Assert.Throws<CorruptedFrameException>(() => DecodeTamperedPayload(throwOnCorruptedFrames: true));
        Assert.That(DecodeTamperedPayload(throwOnCorruptedFrames: false), Is.Null, "unverified plaintext was forwarded");
    }

    [Test]
    public void Frames_split_at_every_offset_decode_to_original_payload([Values] bool pooled)
    {
        using PooledBufferLeakDetector detector = new();
        IByteBufferAllocator allocator = pooled ? detector.Allocator : UnpooledByteBufferAllocator.Default;
        AssertSplitFramesDecode(allocator, allocator);
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void Frames_split_at_every_offset_decode_from_buffers_without_array(bool arraylessInbound, bool arraylessFrame)
    {
        IByteBufferAllocator heap = UnpooledByteBufferAllocator.Default;
        ArraylessByteBufferAllocator arrayless = new();
        IByteBuffer probe = arrayless.Buffer(Frame.BlockSize);
        bool probeHasArray = probe.HasArray;
        probe.Release();
        Assert.That(probeHasArray, Is.False);
        AssertSplitFramesDecode(arraylessInbound ? arrayless : heap, arraylessFrame ? arrayless : heap);
    }

    private sealed class ArraylessByteBufferAllocator() : AbstractByteBufferAllocator(false)
    {
        public override bool IsDirectBufferPooled => false;

        protected override IByteBuffer NewHeapBuffer(int initialCapacity, int maxCapacity) => new ArraylessByteBuffer(this, initialCapacity, maxCapacity);

        protected override IByteBuffer NewDirectBuffer(int initialCapacity, int maxCapacity) => new ArraylessByteBuffer(this, initialCapacity, maxCapacity);
    }

    private sealed class ArraylessByteBuffer(IByteBufferAllocator allocator, int initialCapacity, int maxCapacity)
        : UnpooledHeapByteBuffer(allocator, initialCapacity, maxCapacity)
    {
        public override bool HasArray => false;
    }

    private static void AssertSplitFramesDecode(IByteBufferAllocator inbound, IByteBufferAllocator channel)
    {
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        EmbeddedChannel encoder = new(new ZeroPacketSplitter(new FrameCipher(a.AesSecret), outboundMac));
        EmbeddedChannel decoder = new(new ZeroFrameDecoder(new FrameCipher(b.AesSecret), inboundMac));
        decoder.Configuration.Allocator = channel;
        byte[] payload = new byte[SplitPayloadLength];
        new Random(7).NextBytes(payload);
        payload[0] = 2;
        try
        {
            for (int split = 1; split < SplitWireLength; split++)
            {
                byte[] wire = EncodeFrame(encoder, payload);
                Assert.That(wire, Has.Length.EqualTo(SplitWireLength));
                decoder.WriteInbound(inbound.Buffer(split).WriteBytes(wire, 0, split));
                Assert.That(decoder.ReadInbound<IByteBuffer>(), Is.Null, $"partial frame published at split {split}");
                decoder.WriteInbound(inbound.Buffer(wire.Length - split).WriteBytes(wire, split, wire.Length - split));
                using DisposableByteBuffer decoded = decoder.ReadInbound<IByteBuffer>().AsDisposable();
                byte[] decodedPayload = new byte[payload.Length];
                decoded.GetBytes(decoded.ReaderIndex + Frame.HeaderSize, decodedPayload);
                Assert.That(decodedPayload, Is.EqualTo(payload), $"split {split}");
            }
        }
        finally
        {
            encoder.FinishAndReleaseAll();
            decoder.FinishAndReleaseAll();
        }
    }

    [Test]
    public void Split_frame_with_corrupted_mac_is_not_published(
        [Values(Frame.HeaderSize, SplitWireLength - 1)] int corruptedIndex, [Values(17, 64, SplitWireLength - 1)] int split)
    {
        using PooledBufferLeakDetector detector = new();
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        EmbeddedChannel encoder = new(new ZeroPacketSplitter(new FrameCipher(a.AesSecret), outboundMac));
        EmbeddedChannel decoder = new(new ZeroFrameDecoder(new FrameCipher(b.AesSecret), inboundMac));
        decoder.Configuration.Allocator = detector.Allocator;
        byte[] payload = new byte[SplitPayloadLength];
        payload[0] = 2;
        try
        {
            byte[] wire = EncodeFrame(encoder, payload);
            wire[corruptedIndex] ^= 1;
            Assert.That(() =>
            {
                decoder.WriteInbound(detector.Allocator.Buffer(split).WriteBytes(wire, 0, split));
                decoder.WriteInbound(detector.Allocator.Buffer(wire.Length - split).WriteBytes(wire, split, wire.Length - split));
            }, Throws.InstanceOf<DecoderException>());
            Assert.That(decoder.ReadInbound<IByteBuffer>(), Is.Null);
        }
        finally
        {
            encoder.FinishAndReleaseAll();
            decoder.Pipeline.Remove<ZeroFrameDecoder>();
            decoder.FinishAndReleaseAll();
        }
    }

    [Test]
    public void Fragmented_frame_buffer_grows_from_a_small_allocation_to_the_frame_size([Values] PartialFrameEnd end)
    {
        using PooledBufferLeakDetector detector = new();
        RecordingByteBufferAllocator allocator = new(detector.Allocator);
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        // One doubling from the initial size, then the cap at a frame size that is not a power of two.
        byte[] packet = new byte[3 * Frame.InitialPartialFrameBufferSize + 1001];
        new Random(7).NextBytes(packet);
        byte[] wire = EncryptSingleFrame(a, outboundMac, packet);
        if (end == PartialFrameEnd.CorruptedMac)
        {
            wire[^1] ^= 1;
        }

        const int headerLength = Frame.HeaderSize + Frame.MacSize;
        int frameBufferLength = wire.Length - Frame.MacSize - Frame.MacSize;
        // Whole blocks only, so the decoder consumes each input and its cumulator allocates nothing.
        int split = headerLength + Frame.InitialPartialFrameBufferSize;
        EmbeddedChannel channel = new(new ZeroFrameDecoder(new FrameCipher(b.AesSecret), inboundMac));
        channel.Configuration.Allocator = allocator;
        try
        {
            channel.WriteInbound(detector.Allocator.Buffer(headerLength).WriteBytes(wire, 0, headerLength));
            Assert.That(allocator.Requested, Is.Empty, "the decoder waits for the first payload block to rent a buffer");
            channel.WriteInbound(detector.Allocator.Buffer(split - headerLength).WriteBytes(wire, headerLength, split - headerLength));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(channel.ReadInbound<IByteBuffer>(), Is.Null);
                Assert.That(allocator.Allocated[0].Capacity, Is.EqualTo(Frame.HeaderSize + split - headerLength),
                    "the first buffer holds the header and the payload received");
            }
            if (end == PartialFrameEnd.Truncated)
            {
                return;
            }

            IByteBuffer rest = detector.Allocator.Buffer(wire.Length - split).WriteBytes(wire, split, wire.Length - split);
            if (end == PartialFrameEnd.CorruptedMac)
            {
                Assert.That(() => channel.WriteInbound(rest), Throws.InstanceOf<DecoderException>());
                Assert.That(channel.ReadInbound<IByteBuffer>(), Is.Null);
                return;
            }

            channel.WriteInbound(rest);
            using DisposableByteBuffer decoded = channel.ReadInbound<IByteBuffer>().AsDisposable();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded.AsSpan().Slice(Frame.HeaderSize, packet.Length), Is.SequenceEqualTo(packet));
                Assert.That(decoded.Capacity, Is.EqualTo(frameBufferLength), "the buffer grows no larger than the frame");
            }
        }
        finally
        {
            channel.Pipeline.Remove<ZeroFrameDecoder>();
            channel.FinishAndReleaseAll();
        }
    }

    [Test]
    public void Fragmented_frame_buffer_starts_at_the_bytes_already_received()
    {
        using PooledBufferLeakDetector detector = new();
        RecordingByteBufferAllocator allocator = new(detector.Allocator);
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        byte[] packet = new byte[3 * Frame.InitialPartialFrameBufferSize + 1001];
        new Random(7).NextBytes(packet);
        byte[] wire = EncryptSingleFrame(a, outboundMac, packet);
        const int headerLength = Frame.HeaderSize + Frame.MacSize;
        // More than the initial size, in whole blocks so the cumulator allocates nothing.
        int split = headerLength + 2 * Frame.InitialPartialFrameBufferSize + 1024;
        EmbeddedChannel channel = new(new ZeroFrameDecoder(new FrameCipher(b.AesSecret), inboundMac));
        channel.Configuration.Allocator = allocator;
        try
        {
            channel.WriteInbound(detector.Allocator.Buffer(split).WriteBytes(wire, 0, split));
            Assert.That(allocator.Requested, Is.EqualTo(new[] { Frame.HeaderSize + split - headerLength }), "the buffer starts with room for the payload already received");
            channel.WriteInbound(detector.Allocator.Buffer(wire.Length - split).WriteBytes(wire, split, wire.Length - split));
            using DisposableByteBuffer decoded = channel.ReadInbound<IByteBuffer>().AsDisposable();
            Assert.That(decoded.AsSpan().Slice(Frame.HeaderSize, packet.Length), Is.SequenceEqualTo(packet));
        }
        finally
        {
            channel.Pipeline.Remove<ZeroFrameDecoder>();
            channel.FinishAndReleaseAll();
        }
    }

    /// <summary>Records each buffer allocated and its initial capacity, and allocates it from another allocator.</summary>
    private sealed class RecordingByteBufferAllocator(IByteBufferAllocator inner) : AbstractByteBufferAllocator(false)
    {
        private readonly List<int> _requested = [];
        private readonly List<IByteBuffer> _allocated = [];

        public int[] Requested => [.. _requested];

        /// <summary>Gets the buffers allocated, which grow in place, so their capacity can be read while they are live.</summary>
        public IByteBuffer[] Allocated => [.. _allocated];

        public override bool IsDirectBufferPooled => false;

        protected override IByteBuffer NewHeapBuffer(int initialCapacity, int maxCapacity)
        {
            _requested.Add(initialCapacity);
            IByteBuffer buffer = inner.HeapBuffer(initialCapacity, maxCapacity);
            _allocated.Add(buffer);
            return buffer;
        }

        protected override IByteBuffer NewDirectBuffer(int initialCapacity, int maxCapacity) => NewHeapBuffer(initialCapacity, maxCapacity);
    }

    /// <summary>Encrypts a packet as one frame of any size, where <see cref="ZeroPacketSplitter"/> would split it into chunks.</summary>
    private static byte[] EncryptSingleFrame(EncryptionSecrets secrets, FrameMacProcessor mac, byte[] packet)
    {
        FrameCipher cipher = new(secrets.AesSecret);
        int paddedLength = packet.Length + Frame.CalculatePadding(packet.Length);
        byte[] wire = new byte[Frame.HeaderSize + Frame.MacSize + paddedLength + Frame.MacSize];
        Span<byte> header = wire.AsSpan(0, Frame.HeaderSize);
        cipher.Encrypt(ScriptedRlpxPeer.CreateSinglePacketHeader(packet.Length), header);
        mac.AddMac(header, wire.AsSpan(Frame.HeaderSize, Frame.MacSize), true);
        Span<byte> payload = wire.AsSpan(Frame.HeaderSize + Frame.MacSize, paddedLength);
        packet.CopyTo(payload);
        cipher.Encrypt(payload, payload);
        mac.AddMac(payload, wire.AsSpan(Frame.HeaderSize + Frame.MacSize + paddedLength, Frame.MacSize), false);
        return wire;
    }

    private const int SplitPayloadLength = 1000;
    private const int SplitWireLength = Frame.HeaderSize + Frame.MacSize + 1008 + Frame.MacSize;

    private static byte[] EncodeFrame(EmbeddedChannel encoder, byte[] payload)
    {
        encoder.WriteOutbound(Unpooled.WrappedBuffer(payload));
        using DisposableByteBuffer wire = encoder.ReadOutbound<IByteBuffer>().AsDisposable();
        return wire.AsSpan().ToArray();
    }

    private static IByteBuffer DecodeTamperedPayload(bool throwOnCorruptedFrames)
    {
        // Both the cipher and the MAC processor carry per-connection state, so each decode
        // needs its own pair rather than the ones built in SetUp.
        (EncryptionSecrets _, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor decoderMac = new(b);
        ZeroFrameDecoderTestWrapper decoder = new(new FrameCipher(b.AesSecret), decoderMac);

        byte[] frame = Bytes.FromHexString(BigNewBlockSingleFrame);
        frame[Frame.HeaderSize + Frame.MacSize] ^= 0xff; // first byte of the frame ciphertext

        IByteBuffer input = ReferenceCountUtil.ReleaseLater(Unpooled.WrappedBuffer(frame));
        return decoder.Decode(input, throwOnCorruptedFrames)!;
    }

    private void Test(string frame, Delivery delivery, string expectedOutput)
    {
        byte[] frameBytes = Bytes.FromHexString(frame);
        IByteBuffer input = ReferenceCountUtil.ReleaseLater(Unpooled.Buffer(256));
        ZeroFrameDecoderTestWrapper zeroFrameDecoderTestWrapper = new(_frameCipher, _macProcessor);

        IByteBuffer result = ReferenceCountUtil.ReleaseLater(delivery switch
        {
            Delivery.ByteByByte => DeliverByteByByte(frameBytes, input, zeroFrameDecoderTestWrapper),
            Delivery.AllAtOnce => DeliverAllAtOnce(frameBytes, input, zeroFrameDecoderTestWrapper),
            Delivery.AllAtOnceWithCorruptedHeader => DeliverAllAtOnceFollowedByACorruptedHeader(frameBytes, input, zeroFrameDecoderTestWrapper),
            Delivery.BlockByBlock => DeliverBlockByBlock(frameBytes, input, zeroFrameDecoderTestWrapper),
            _ => throw new System.ArgumentOutOfRangeException(nameof(delivery))
        });
        Assert.That(result, Is.Not.Null, "did not decode frame");

        byte[] resultBytes = new byte[result.ReadableBytes];
        result.ReadBytes(resultBytes);
        TestContext.Out.WriteLine(resultBytes.ToHexString());
        string expected = expectedOutput;
        TestContext.Out.WriteLine(resultBytes.ToHexString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultBytes.ToHexString(), Is.EqualTo(expected));
            Assert.That(input.WriterIndex, Is.EqualTo(input.ReaderIndex), "reader index == writer index");
        }
    }

    private static IByteBuffer DeliverAllAtOnce(byte[] frame, IByteBuffer input, ZeroFrameDecoderTestWrapper zeroFrameDecoderTestWrapper)
    {
        input.WriteBytes(frame);
        return zeroFrameDecoderTestWrapper.Decode(input)!;
    }

    private static IByteBuffer DeliverAllAtOnceFollowedByACorruptedHeader(byte[] frame, IByteBuffer input, ZeroFrameDecoderTestWrapper zeroFrameDecoderTestWrapper)
    {
        byte[] corruptedHeader = new byte[32];
        input.WriteBytes(Bytes.Concat(frame, corruptedHeader));
        return zeroFrameDecoderTestWrapper.Decode(input, false)!;
    }

    private static IByteBuffer DeliverByteByByte(byte[] frame, IByteBuffer input, ZeroFrameDecoderTestWrapper zeroFrameDecoderTestWrapper)
    {
        IByteBuffer? result = null;
        for (int i = 0; i < frame.Length; i++)
        {
            input.WriteByte(frame[i]);
            result = zeroFrameDecoderTestWrapper.Decode(input);
            if (result is not null)
            {
                break;
            }
        }

        return result!;
    }

    private static IByteBuffer DeliverBlockByBlock(byte[] frame, IByteBuffer input, ZeroFrameDecoderTestWrapper zeroFrameDecoderTestWrapper)
    {
        IByteBuffer? result = null;
        for (int i = 0; i < frame.Length; i += 16)
        {
            input.WriteBytes(frame.Slice(i, 16));
            result = zeroFrameDecoderTestWrapper.Decode(input);
            if (result is not null)
            {
                break;
            }
        }

        return result!;
    }
}
