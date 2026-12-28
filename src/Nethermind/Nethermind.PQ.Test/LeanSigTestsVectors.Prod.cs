// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Ethereum.LeanSig;
using NUnit.Framework;

namespace Nethermind.PQ.Test;

internal static partial class LeanSigTestsVectors
{
    // An excerpt of the first PROD_CONFIG key of the leanSpec key archive: leanEthereum/leansig-test-keys, release
    // "latest", prod_scheme.tar.gz (SHA-256 a40aa60fc0c0d1b4c761f19fb1678039400ae318da85f782dd57bc8cc0eb617d, the
    // hash pinned in leanSpec packages/testing/src/consensus_testing/keys_cli.py), file prod_scheme/0.json,
    // "attestation_keypair": the public key, the PRF key from the secret key, its top tree (SSZ, as in the secret
    // key), and four leaves of its bottom trees. Activation epoch 0, 131,072 active epochs, bottom trees 0 and 1.

    private const string ProdPublicKey =
        "6c9dc94cb124fd7eac91680ca6f7c131d7b02f1629ca842b0e714d557da1276b2e5f3d110aab9d6eb8c10c7d1ba0f93cd849c82e";

    private const string ProdPrfKey = "5D2213D7C5DA7E6616974F3EB9ABCD95D763A4C3658AB5F6D3C13B10DBF944C5";

    private const string ProdTopTree =
        "20000000000000001000000000000000140000004400000090000000DC0000002801000074010000C00100000C02000058020000A4020000" +
        "F00200003C03000088030000D4030000200400006C040000B80400000405000000000000000000000C00000042679B7719992F75B812CC64" +
        "684DC5517559C0411FA8D40E8F344111A07F0D084C68D404872D5B058547420A2AC9492D3909465470F3ED7874B4240EDFB9401C00000000" +
        "000000000C0000009792AE747096941E72706E30F44ED94845DA69464EE0B87B7FA8212816A56A6DFF9E354A8B9CC24364ABC557D08B521C" +
        "91BCAA29EDEB15157E28092420F61E1500000000000000000C0000008E180623D263F868B07C0521D50F5B74B081C521B7F2854936FAFE00" +
        "F750E201BC2F08037753AC1D1EA1902D7D39D17CB6E15670FDACC04AB9A0042B13AB364C00000000000000000C000000897B2435FBA8DD35" +
        "EAB58C7797258D72BAC7D12D4A42A3177355004704A1CF5512A876541B10BE70F6BACD2C99B583239D24361F221CF2559CA5501076AE2033" +
        "00000000000000000C000000D9FE0E57E77EA3164C51A602B5196D7CD8AE14031FC41B58504D9D33C8561E484E7BE91C10EB256E06D93662" +
        "B36ECC01BEDFD40552189A5535157F1BD67C3C7100000000000000000C000000F0209E140BFB542E805FBE6AB181057834C817700D1AC604" +
        "DF19AC5EEDBFC603EDEC82211904D23CC5A931164B7F456AEFDE270EBA123D6B61C44F4C106D986900000000000000000C000000E45DF62C" +
        "187BD840E1C12F4E59AA357A87597E6BD8C8BF4E71A67A0A797C2236C52401648D350E2FF9053C2662BE7C57E5A27609246E8D27FA991559" +
        "2CE23B1600000000000000000C000000430D8C6A17D5642D6B5A1C2B897DE118C496FF0FE9A48E2E5D93E353624AB429ECEE9602BCD03553" +
        "1215634A21D18A2AB1D14A726D101575EC129F23A456716C00000000000000000C000000AA6B5D3FAA5B4A76438FD82484651563C5AD7220" +
        "DC5EC27CBA3EA33986DBE543FBFF7A4F68771D63E23C6514996D890285D72972593396672662E54060BED76000000000000000000C000000" +
        "FE749E0E11675E4CD696371AF66BDC0E50C8923068545E3CEA73746EAD5C0D63DFDB4F68BD24F31F3E0414653C969B5C6596F361CFCC6E79" +
        "B99D653011904D7000000000000000000C00000031DE9B53D794585626B128090F60F124E7756100A8FB4B6F1C65780317AC466424A1344A" +
        "9FF54370DF18327365D9FF776AA2AE47117B8A4643EB524DDA68016B00000000000000000C000000C4C82B73283B727251BB232533FA0D3C" +
        "C45B4F183F736F05263A0C76E8D1E0227E8DB40A83D42753A1E36D652D83C50F6E5E9E4E94747B430D7911719F9E7C740000000000000000" +
        "0C0000000E79EF10A7AF1A14EE76301A864D6C6E6BEBB95CE36D8561D126BB4D4C9F2F1CD56A6C1CCEE5D640C2985E65CA9940442B892733" +
        "CE5352004001B31FFBD63D6000000000000000000C000000FCCFF9538C58D32809799E391166AE146DD4A47EAC640C5ECAE75933EF39695A" +
        "3797AA1DD036CE189976B041ECC45F0DDA074313A872BD0F8EEB694845D0421600000000000000000C000000B057A703F6E84E28A87B7B27" +
        "0FF4F362056B7637406BB927383AE8664CCC520507CD19585A9F3C1D00A2504000B9B3432E77B227393ECF166D2486534ABBD42600000000" +
        "000000000C000000769AE720A498E7085C66FE312E28C1206994D75A0E576B637DAADF2B4ABA9E533EDEA60B17462368A974824FAD9F6E32" +
        "29B2D262A66ACE497BC98B729C850C4E00000000000000000C0000006C9DC94CB124FD7EAC91680CA6F7C131D7B02F1629CA842B0E714D55" +
        "7DA1276B027B7E3FA3BB496CC58D3E17A829342DE2F68464AB7B652C69595D6E9360381C";

    /// <summary>Leaves (canonical elements) of the excerpt key by epoch: 0, 1 and 65,535 of bottom tree 0, 65,536 of tree 1.</summary>
    private static readonly (ulong Epoch, uint[] Leaf)[] ProdLeaves =
    [
        (0, [2043678049, 2121625381, 1357437834, 255859434, 822943895, 2033347763, 2051185335, 1377748030]),
        (1, [1819225830, 722734957, 1545357430, 955258705, 1925653318, 1837826712, 1920337252, 2076124178]),
        (65535, [1510792044, 1635120872, 1908585715, 1142730635, 862312315, 178424286, 1787404862, 615942986]),
        (65536, [919171599, 1117927636, 709394170, 1330734157, 1434839923, 1313881407, 1748637398, 514850362]),
    ];

    /// <summary>
    /// The PROD excerpt: the top tree decodes and rehashes to the public root; the leaves follow from the PRF key.
    /// </summary>
    internal static void CheckProdExcerpt()
    {
        LeanSigParameters prod = LeanSigParameters.Prod;
        byte[] pkBytes = Convert.FromHexString(ProdPublicKey), prfKey = Convert.FromHexString(ProdPrfKey);
        LeanSigPublicKey? pk = LeanSigPublicKey.FromBytes(prod, pkBytes);
        LeanSigSubTree? top = LeanSigSubTree.Read(Convert.FromHexString(ProdTopTree), prod);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pk, Is.Not.Null, "PROD excerpt public key decodes");
            Assert.That(top, Is.Not.Null, "PROD excerpt top tree decodes");
        }

        byte[] topBytes = new byte[top!.SerializedLength];
        top.Write(topBytes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(topBytes, Is.EqualTo(Convert.FromHexString(ProdTopTree)), "PROD excerpt top tree re-encodes");
            Assert.That(pk!.ToBytes(), Is.EqualTo(pkBytes), "PROD excerpt public key re-encodes");
            Assert.That(top.Root.SequenceEqual(pk.Root), Is.True, "PROD excerpt top root is the public root");
        }

        LeanSigHasher hasher = new(prod, pk.Parameter);
        LeanSigTests.CheckTopTree(hasher, top);

        uint[] leaves = new uint[8 * 16];
        foreach ((ulong epoch, uint[] leaf) in ProdLeaves)
        {
            ulong first = epoch / 16 * 16;
            LeanSigScheme.ComputeLeaves(hasher, prfKey, first, 16, leaves, 1);
            Assert.That(leaves.AsSpan(8 * (int)(epoch - first), 8).SequenceEqual(leaf), Is.True, $"PROD excerpt leaf {epoch}");
        }
    }

    /// <summary>Both bottom trees rebuilt from the PRF key give the roots stored in the top tree.</summary>
    internal static void CheckProdBottomTrees()
    {
        LeanSigParameters prod = LeanSigParameters.Prod;
        LeanSigPublicKey pk = LeanSigPublicKey.FromBytes(prod, Convert.FromHexString(ProdPublicKey))!;
        LeanSigSubTree top = LeanSigSubTree.Read(Convert.FromHexString(ProdTopTree), prod)!;
        LeanSigHasher hasher = new(prod, pk.Parameter);
        byte[] prfKey = Convert.FromHexString(ProdPrfKey);
        for (ulong index = 0; index < 2; index++)
        {
            LeanSigSubTree bottom = LeanSigScheme.BuildBottomTree(hasher, prfKey, index, Environment.ProcessorCount);
            Assert.That(bottom.Root.SequenceEqual(top.Layers[0].Node((int)(index - top.Layers[0].StartIndex))), Is.True, $"PROD excerpt bottom tree {index} root");
        }
    }
}
