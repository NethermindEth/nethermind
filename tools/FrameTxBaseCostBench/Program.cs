// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace FrameTxBaseCostBench;

public static class Program
{
    private const int TouchesPerTx = 100;
    private const ulong TouchTxGasLimit = 1_000_000;
    private static readonly UInt256 MaxFeePerGas = 100_000_000_000;
    private static readonly UInt256 PriorityFeePerGas = 1;
    private static readonly Address Recipient = new("0x00000000000000000000000000000000000000ba");
    private static readonly Address Toucher = new("0x00000000000000000000000000000000000000bb");

    private static readonly byte[] ApproveCode = Bytes.FromHexString("0x600360006000aa");
    private static readonly byte[] ToucherCode = Bytes.FromHexString("0x60003580606401905b806000526020600020315060010181811060085700");

    public static int Main(string[] args)
    {
        Dictionary<string, string> options = ParseOptions(args);
        string outDir = options["out"];
        ulong chainId = ulong.Parse(options.GetValueOrDefault("chain-id", "33141"));
        int fillers = int.Parse(options.GetValueOrDefault("fillers", "1000000"));
        string groupsSpec = options["groups"];

        Directory.CreateDirectory(Path.Combine(outDir, "txs"));
        EthereumEcdsa ecdsa = new(chainId);
        List<KeyValuePair<Address, byte[]?>> funded = [];
        JsonObject manifest = new()
        {
            ["chainId"] = chainId,
            ["fillers"] = fillers,
            ["touchesPerTx"] = TouchesPerTx,
            ["recipient"] = Recipient.ToString(),
            ["toucher"] = Toucher.ToString(),
        };
        JsonObject groups = [];
        int touchCursor = 0;

        foreach (string spec in groupsSpec.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = spec.Split(':');
            string name = parts[0];
            string kind = parts[1];
            int count = int.Parse(parts[2]);
            using StreamWriter writer = new(Path.Combine(outDir, "txs", $"{name}.hex"));
            for (int i = 0; i < count; i++)
            {
                Transaction tx;
                switch (kind)
                {
                    case "legacy":
                        {
                            PrivateKey key = Key(name, i);
                            funded.Add(new(key.Address, null));
                            tx = Eip1559(ecdsa, key, Recipient, 21_000, []);
                            break;
                        }
                    case "touch":
                        {
                            PrivateKey key = Key(name, i);
                            funded.Add(new(key.Address, null));
                            byte[] data = new byte[32];
                            BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(24), touchCursor);
                            touchCursor += TouchesPerTx;
                            tx = Eip1559(ecdsa, key, Toucher, TouchTxGasLimit, data);
                            break;
                        }
                    case "frame":
                        {
                            PrivateKey key = Key(name, i);
                            funded.Add(new(key.Address, null));
                            tx = Secp256k1FrameTransfer(chainId, key);
                            break;
                        }
                    case "approve":
                        {
                            Address sender = new(Keccak.Compute(Encoding.UTF8.GetBytes($"approve/{name}/{i}")).Bytes[12..].ToArray());
                            funded.Add(new(sender, ApproveCode));
                            tx = ApprovingFrame(chainId, sender);
                            break;
                        }
                    default:
                        throw new ArgumentException($"unknown kind {kind}");
                }

                writer.WriteLine(TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping).ToHexString(true));
            }

            groups[name] = new JsonObject { ["kind"] = kind, ["count"] = count };
        }

        manifest["groups"] = groups;
        manifest["touchedFillers"] = touchCursor;
        if (touchCursor > fillers) throw new ArgumentException($"touch txs need {touchCursor} fillers, only {fillers} exist");

        WriteGenesis(options["template"], Path.Combine(outDir, "genesis.json"), chainId, ulong.Parse(options.GetValueOrDefault("gas-limit", "60000000")), fillers, funded);
        File.WriteAllText(Path.Combine(outDir, "manifest.json"), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"wrote {funded.Count} funded accounts, {fillers} fillers, groups {groupsSpec}");
        return 0;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        Dictionary<string, string> options = [];
        for (int i = 0; i + 1 < args.Length; i += 2) options[args[i].TrimStart('-')] = args[i + 1];
        return options;
    }

    private static PrivateKey Key(string group, int index) =>
        new(Keccak.Compute(Encoding.UTF8.GetBytes($"key/{group}/{index}")).Bytes.ToArray());

    public static Address Filler(long index)
    {
        byte[] word = new byte[32];
        BinaryPrimitives.WriteInt64BigEndian(word.AsSpan(24), index);
        return new Address(Keccak.Compute(word).Bytes[12..].ToArray());
    }

    private static Transaction Eip1559(EthereumEcdsa ecdsa, PrivateKey key, Address to, ulong gasLimit, byte[] data)
    {
        Transaction tx = new()
        {
            Type = TxType.EIP1559,
            ChainId = ecdsa.ChainId,
            Nonce = 0,
            To = to,
            Value = to == Recipient ? UInt256.One : UInt256.Zero,
            Data = data,
            GasLimit = gasLimit,
            GasPrice = PriorityFeePerGas,
            DecodedMaxFeePerGas = MaxFeePerGas,
        };
        ecdsa.Sign(key, tx);
        return tx;
    }

    private static Transaction FrameTx(ulong chainId, Address sender, TxFrame[] frames) => new()
    {
        Type = TxType.FrameTx,
        ChainId = chainId,
        Nonce = 0,
        SenderAddress = sender,
        Frames = frames,
        GasPrice = PriorityFeePerGas,
        MaxFee = MaxFeePerGas * 100_000,
    };

    private static Transaction Secp256k1FrameTransfer(ulong chainId, PrivateKey key)
    {
        TxFrame proof = Proof(key.Address, new byte[Eip8141Constants.Secp256k1ProofLength]);
        Transaction tx = FrameTx(chainId, key.Address,
        [
            proof,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, 20_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Sender, FrameFlags.None, Recipient, 20_000, UInt256.One, default),
        ]);
        Signature signature = new Ecdsa().Sign(key, FrameTxSigHash.ComputeValue(tx));
        byte[] raw = new byte[Eip8141Constants.Secp256k1ProofLength];
        raw[0] = signature.RecoveryId;
        signature.Bytes.CopyTo(raw.AsSpan(1));
        tx.Frames![0] = Proof(key.Address, raw);
        return tx;
    }

    private static TxFrame Proof(Address signer, byte[] proof)
    {
        byte[] data = new byte[TxFrame.ClaimLength + proof.Length];
        signer.Bytes.CopyTo(data.AsSpan(32 - Address.Size, Address.Size));
        proof.CopyTo(data.AsSpan(TxFrame.ClaimLength));
        return new TxFrame(FrameMode.Proof, FrameFlags.None, Eip8141Constants.Secp256k1VerifierAddress,
            Eip8038Constants.WarmAccess + Eip8141Constants.Secp256k1VerifierGasCost, UInt256.Zero, data);
    }

    private static Transaction ApprovingFrame(ulong chainId, Address sender) =>
        FrameTx(chainId, sender, [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, 5_000, UInt256.Zero, default)]);

    private static void WriteGenesis(string templatePath, string outPath, ulong chainId, ulong gasLimit, int fillers, List<KeyValuePair<Address, byte[]?>> funded)
    {
        JsonObject template = JsonNode.Parse(File.ReadAllText(templatePath))!.AsObject();
        JsonObject config = template["config"]!.AsObject();
        config["chainId"] = chainId;
        foreach (string key in config.Select(p => p.Key).Where(k => k.EndsWith("Time", StringComparison.Ordinal)).ToList()) config[key] = 0;
        config["eip8141PrototypeTime"] = 0;
        template["gasLimit"] = $"0x{gasLimit:x}";
        template["baseFeePerGas"] = "0x7";
        template["timestamp"] = "0x0";

        using FileStream stream = File.Create(outPath);
        using Utf8JsonWriter json = new(stream);
        json.WriteStartObject();
        foreach (KeyValuePair<string, JsonNode?> property in template)
        {
            if (property.Key == "alloc") continue;
            json.WritePropertyName(property.Key);
            property.Value!.WriteTo(json);
        }

        json.WriteStartObject("alloc");
        foreach (KeyValuePair<string, JsonNode?> account in template["alloc"]!.AsObject())
        {
            json.WritePropertyName(account.Key);
            account.Value!.WriteTo(json);
        }

        json.WriteStartObject(Recipient.ToString());
        json.WriteString("balance", "0x1");
        json.WriteEndObject();
        json.WriteStartObject(Toucher.ToString());
        json.WriteString("balance", "0x0");
        json.WriteString("code", ToucherCode.ToHexString(true));
        json.WriteEndObject();

        const string balance = "0x3635c9adc5dea00000";
        foreach (KeyValuePair<Address, byte[]?> account in funded)
        {
            json.WriteStartObject(account.Key.ToString());
            json.WriteString("balance", balance);
            if (account.Value is not null) json.WriteString("code", account.Value.ToHexString(true));
            json.WriteEndObject();
        }

        for (int i = 0; i < fillers; i++)
        {
            json.WriteStartObject(Filler(i).ToString());
            json.WriteString("balance", "0x1");
            json.WriteEndObject();
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }
}
