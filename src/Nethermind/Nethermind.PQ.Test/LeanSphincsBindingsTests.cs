using Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The 32-byte-key, 7,740-byte-signature draft of leanSPHINCS against the test vectors of NethermindEth/lean-bindings
/// (https://github.com/NethermindEth/lean-bindings, MIT): 33 signatures under 17 keys that its fixtures tool
/// made with the leanSPHINCS of leanVM. The files in Data/LeanBindings are those of
/// src/bindings/Nethermind.Crypto.Lean/testing/lean-vectors at commit 8dbfc66e4bf0dd7723e531e62bc316c2f416eb53
/// (branch feature/eip8288-draft-alignment), unchanged.
/// </summary>
internal static class LeanSphincsBindingsTests
{
    private const int SignatureOffset = LeanSphincs.MessageSize + LeanSphincs.PublicKeySize;
    private const int RecordSize = SignatureOffset + LeanSphincs.SignatureSize;

    internal static void Run()
    {
        // The files are the published ones.
        byte[] singleKey = Read("sphincs-key.bin", "8099edbe2649cc165c124574f9ca44b94abec4c7b13a09c80961c1dc538033cf");
        byte[] singleMessage = Read("sphincs-message.bin", "4bb06f8e4e3a7715d201d573d0aa423762e55dabd61a2c02278fa56cc6d294e0");
        byte[] witness = Read("sphincs-signature.bin", "4e3d6ebe11eb16794328bbd032b4b38948a8b09993d67b0fd3bd8d0daf2f8cc2");
        byte[] oneKey = Read("sphincs-multi.bin", "ee16a990bcf42ed5e522f4ec580e53ca13e20f679926fe819c470e92a36d74be");
        byte[] manyKeys = Read("sphincs-multi-keys.bin", "19ae4f5b003f2533f1fb4c133d688cddac31a99103f9ebb04340d6e36d355a6b");

        // One signature: the witness is the key, then the signature.
        Check.Equal(LeanSphincs.PublicKeySize, singleKey.Length, "bindings: the length of the key");
        Check.Equal(LeanSphincs.MessageSize, singleMessage.Length, "bindings: the length of the message");
        Check.Equal(LeanSphincs.PublicKeySize + LeanSphincs.SignatureSize, witness.Length, "bindings: the length of the witness");
        Check.Equal(singleKey, witness.AsSpan(0, LeanSphincs.PublicKeySize), "bindings: the witness starts with the key");

        // Two files of 16 records each (message, key, signature): one key for all, and a key for each.
        Check.Equal(16 * RecordSize, oneKey.Length, "bindings: the length of sphincs-multi.bin");
        Check.Equal(16 * RecordSize, manyKeys.Length, "bindings: the length of sphincs-multi-keys.bin");

        var keys = new List<byte[]> { singleKey };
        var messages = new List<byte[]> { singleMessage };
        var signatures = new List<byte[]> { witness[LeanSphincs.PublicKeySize..] };
        foreach (byte[] records in new[] { oneKey, manyKeys })
        {
            for (int at = 0; at < records.Length; at += RecordSize)
            {
                messages.Add(records[at..(at + LeanSphincs.MessageSize)]);
                keys.Add(records[(at + LeanSphincs.MessageSize)..(at + SignatureOffset)]);
                signatures.Add(records[(at + SignatureOffset)..(at + RecordSize)]);
            }
        }
        Check.Equal(1, keys.Skip(1).Take(16).Select(Convert.ToHexString).Distinct().Count(), "bindings: sphincs-multi.bin has one key");
        Check.Equal(16, keys.Skip(17).Select(Convert.ToHexString).Distinct().Count(), "bindings: sphincs-multi-keys.bin has 16 keys");

        // Every signature verifies; with one byte changed it does not, and neither under the next record's message.
        int count = signatures.Count;
        for (int i = 0; i < count; i++)
        {
            Check.True(LeanSphincs.Verify(keys[i], messages[i], signatures[i]), $"bindings: signature {i} verifies");
            byte[] changed = (byte[])signatures[i].Clone();
            changed[(i * 251) % changed.Length] ^= 0x01;
            Check.True(!LeanSphincs.Verify(keys[i], messages[i], changed), $"bindings: signature {i} with a changed byte is refused");
            Check.True(!LeanSphincs.Verify(keys[i], messages[(i + 1) % count], signatures[i]), $"bindings: signature {i} under another message is refused");
        }

        // The same in one batch: all valid, then every third signature changed.
        bool[] results = new bool[count];
        byte[] allKeys = keys.SelectMany(k => k).ToArray(), allMessages = messages.SelectMany(m => m).ToArray();
        byte[] allSignatures = signatures.SelectMany(s => s).ToArray();
        LeanSphincs.VerifyBatch(allKeys, allMessages, allSignatures, results);
        for (int i = 0; i < count; i++) Check.True(results[i], $"bindings: signature {i} verifies in a batch");
        for (int i = 0; i < count; i += 3) allSignatures[i * LeanSphincs.SignatureSize + (i * 251) % LeanSphincs.SignatureSize] ^= 0x80;
        for (int i = 0; i < count; i++) results[i] = i % 3 == 0;
        LeanSphincs.VerifyBatch(allKeys, allMessages, allSignatures, results);
        for (int i = 0; i < count; i++) Check.Equal(i % 3 != 0, results[i], $"bindings: signature {i} in a batch with every third one changed");
    }

    private static byte[] Read(string name, string sha256) => Check.ReadVerifiedData(Path.Combine("LeanBindings", name), sha256);
}
