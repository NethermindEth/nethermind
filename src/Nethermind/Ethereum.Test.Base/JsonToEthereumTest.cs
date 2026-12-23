// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Test;

namespace Ethereum.Test.Base
{
    public static class JsonToEthereumTest
    {
        private static ulong ParseULong(string? hex) =>
            Bytes.FromHexString(hex!).ToULongFromBigEndianByteArrayWithoutLeadingZeros();

        private static ulong? ParseULongNullable(string? hex) =>
            hex is null ? null : (ulong?)Bytes.FromHexString(hex).ToULongFromBigEndianByteArrayWithoutLeadingZeros();

        // EIP-7668: "0x" is the zero-length bloom.
        private static Bloom ParseBloom(string hex)
        {
            byte[] bytes = Bytes.FromHexString(hex);
            return bytes.Length == 0 ? Bloom.ZeroLength : new Bloom(bytes);
        }

        private static ForkActivation TransitionForkActivation(string transitionInfo)
        {
            const string timestampPrefix = "Time";
            const char kSuffix = 'k';
            if (!transitionInfo.StartsWith(timestampPrefix))
            {
                return new ForkActivation(ulong.Parse(transitionInfo));
            }

            transitionInfo = transitionInfo.Remove(0, timestampPrefix.Length);
            if (!transitionInfo.EndsWith(kSuffix))
            {
                return ForkActivation.TimestampOnly(ulong.Parse(transitionInfo));
            }

            transitionInfo = transitionInfo.RemoveEnd(kSuffix);
            return ForkActivation.TimestampOnly(ulong.Parse(transitionInfo) * 1000);
        }

        /// <summary>
        /// Reads the terminal total difficulty of a retesteth <c>AtDiff</c> transition, such as <c>DiffC0000</c> in
        /// <c>ArrowGlacierToParisAtDiffC0000</c>: hex digits without a <c>0x</c> prefix.
        /// </summary>
        /// <exception cref="FormatException">The suffix starts with <c>Diff</c> but is not followed by hex digits.</exception>
        private static bool TryParseTerminalTotalDifficulty(string transitionInfo, out UInt256 terminalTotalDifficulty)
        {
            const string totalDifficultyPrefix = "Diff";
            terminalTotalDifficulty = default;
            if (!transitionInfo.StartsWith(totalDifficultyPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            string digits = transitionInfo[totalDifficultyPrefix.Length..];
            if (digits.Length == 0 || digits.Length > 64 || !digits.All(Uri.IsHexDigit))
            {
                throw new FormatException($"Total difficulty transition '{transitionInfo}' is not 'Diff' followed by hex digits.");
            }

            terminalTotalDifficulty = UInt256.Parse(digits, NumberStyles.HexNumber);
            return true;
        }

        public static BlockHeader Convert(TestBlockHeaderJson? headerJson)
        {
            if (headerJson is null)
            {
                throw new InvalidDataException("Header JSON was null when constructing test.");
            }

            BlockHeader header = new(
                new Hash256(headerJson.ParentHash),
                new Hash256(headerJson.UncleHash),
                new Address(headerJson.Coinbase),
                Bytes.FromHexString(headerJson.Difficulty).ToUInt256(),
                ParseULong(headerJson.Number),
                ParseULong(headerJson.GasLimit),
                ParseULong(headerJson.Timestamp),
                Bytes.FromHexString(headerJson.ExtraData),
                ParseULongNullable(headerJson.BlobGasUsed),
                ParseULongNullable(headerJson.ExcessBlobGas),
                headerJson.ParentBeaconBlockRoot is null ? null : new Hash256(headerJson.ParentBeaconBlockRoot),
                headerJson.RequestsHash is null ? null : new Hash256(headerJson.RequestsHash),
                headerJson.SlotNumber is null ? null : ParseULong(headerJson.SlotNumber)
            )
            {
                Bloom = ParseBloom(headerJson.Bloom),
                GasUsed = ParseULong(headerJson.GasUsed),
                Hash = new Hash256(headerJson.Hash),
                MixHash = new Hash256(headerJson.MixHash),
                Nonce = ParseULong(headerJson.Nonce),
                ReceiptsRoot = new Hash256(headerJson.ReceiptTrie),
                StateRoot = new Hash256(headerJson.StateRoot),
                TxRoot = new Hash256(headerJson.TransactionsTrie),
                WithdrawalsRoot = headerJson.WithdrawalsRoot is null ? null : new Hash256(headerJson.WithdrawalsRoot),
                BlockAccessListHash = headerJson.BlockAccessListHash is null ? null : new Hash256(headerJson.BlockAccessListHash),
            };

            if (headerJson.BaseFeePerGas is not null)
            {
                header.BaseFeePerGas = ParseULong(headerJson.BaseFeePerGas);
            }

            return header;
        }

        public static string? ParseValidationError(TestEngineNewPayloadsJson engineNewPayload, int newPayloadVersion)
        {
            if (engineNewPayload.ValidationError is not null)
            {
                return engineNewPayload.ValidationError;
            }

            // An inline validation error trails the real arguments, and newPayloadV6 adds a fifth one,
            // so index 4 there is the inclusion list rather than the error.
            int validationErrorParamIndex = newPayloadVersion >= 6 ? 5 : newPayloadVersion >= 4 ? 4 : 3;
            if (engineNewPayload.Params.Length <= validationErrorParamIndex)
            {
                return null;
            }

            JsonElement validationError = engineNewPayload.Params[validationErrorParamIndex];
            return validationError.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => validationError.Deserialize<string>(EthereumJsonSerializer.JsonOptions),
                JsonValueKind.Array => string.Join("|", validationError.Deserialize<string[]?>(EthereumJsonSerializer.JsonOptions) ?? []),
                _ => null,
            };
        }

        /// <summary>
        /// Parses the JSON-RPC error code an engine fixture expects <c>engine_newPayloadV*</c> to
        /// answer with, or null when it expects the payload to be validated.
        /// </summary>
        /// <exception cref="FormatException">The fixture carries an <c>errorCode</c> that is not an integer.</exception>
        public static int? ParseErrorCode(TestEngineNewPayloadsJson engineNewPayload)
        {
            if (engineNewPayload.ErrorCode is null)
            {
                return null;
            }

            return int.TryParse(engineNewPayload.ErrorCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out int errorCode)
                ? errorCode
                : throw new FormatException($"Invalid engine payload errorCode: '{engineNewPayload.ErrorCode}'");
        }

        public static Transaction Convert(PostStateJson postStateJson, TransactionJson transactionJson, ulong chainId = BlockchainIds.Mainnet)
        {
            // A fixture that pins an explicit v/r/s carries no secret key that could reproduce it.
            PrivateKey? privateKey = transactionJson.SecretKey is null ? null : new PrivateKey(transactionJson.SecretKey);

            // Invalid-tx state tests carry the actual signed tx in txbytes; the template below is
            // re-signed pre-EIP-155, which cannot reproduce signature-level invalidity (e.g. INVALID_CHAINID).
            // EIP-8141 frame transactions are always taken from txbytes: the template has no frames, and
            // the sender is part of the payload rather than recovered from a signature.
            bool isFrameTx = postStateJson.Txbytes is [(byte)TxType.FrameTx, ..];
            bool undecodableFrameTx = false;
            if ((postStateJson.ExpectException is not null || isFrameTx) && postStateJson.Txbytes is not null)
            {
                try
                {
                    Transaction decoded = Rlp.Decode<Transaction>(postStateJson.Txbytes, RlpBehaviors.SkipTypedWrapping)!;
                    decoded.SenderAddress ??= privateKey?.Address ?? new EthereumEcdsa(chainId).RecoverAddress(decoded);
                    return decoded;
                }
                catch (RlpReaderException)
                {
                    // Undecodable txbytes: fall back to the template; non-signature invalidity
                    // (e.g. intrinsic gas) is still caught by tx validation at execution time.
                    // A frame transaction that does not decode (e.g. a fee past 2^256) is rejected as such.
                    undecodableFrameTx = isFrameTx;
                }
            }

            // Without a secret key the template cannot be signed back into the transaction the fixture
            // describes, and the only fixtures that omit one are the ones asserting a bad signature, so
            // mark it intentionally invalid rather than hand the named sender a valid transfer. The same
            // goes for a frame transaction, which the template cannot describe at all.
            Address senderAddress = undecodableFrameTx ? Address.Zero : privateKey?.Address ?? Address.Zero;
            Transaction transaction = new()
            {
                Type = transactionJson.Type,
                Value = transactionJson.Value![postStateJson.Indexes.Value],
                GasLimit = transactionJson.GasLimit![postStateJson.Indexes.Gas],
                GasPrice = transactionJson.GasPrice ?? transactionJson.MaxPriorityFeePerGas ?? 0,
                DecodedMaxFeePerGas = transactionJson.MaxFeePerGas ?? 0,
                Nonce = transactionJson.Nonce,
                To = transactionJson.To,
                Data = transactionJson.Data![postStateJson.Indexes.Data],
                SenderAddress = senderAddress,
                Signature = new Signature(1, 1, 27),
                BlobVersionedHashes = transactionJson.BlobVersionedHashes,
                MaxFeePerBlobGas = transactionJson.MaxFeePerBlobGas
            };
            transaction.Hash = transaction.CalculateHash();

            bool hasAccessListField = transactionJson.AccessLists is not null || transactionJson.AccessList is not null;
            AccessList.Builder builder = new();
            ProcessAccessList(transactionJson.AccessLists is not null
                ? transactionJson.AccessLists[postStateJson.Indexes.Data]
                : transactionJson.AccessList, builder);
            transaction.AccessList = builder.Build();

            if (hasAccessListField)
            {
                transaction.Type = TxType.AccessList;
            }
            else if (transaction.AccessList.IsEmpty)
            {
                transaction.AccessList = null;
            }

            if (transactionJson.MaxFeePerGas is not null)
            {
                transaction.Type = TxType.EIP1559;
                // For EIP-1559+ transactions, GasPrice is aliased to MaxPriorityFeePerGas.
                // Use maxPriorityFeePerGas from JSON, falling back to maxFeePerGas per go-ethereum behavior.
                transaction.GasPrice = transactionJson.MaxPriorityFeePerGas ?? transactionJson.MaxFeePerGas.Value;
            }

            if (transaction.BlobVersionedHashes?.Length > 0)
                transaction.Type = TxType.Blob;

            if (transactionJson.AuthorizationList is not null)
            {
                transaction.AuthorizationList =
                    [.. transactionJson.AuthorizationList
                    .Select(i =>
                    {
                        if (i.Nonce > ulong.MaxValue)
                        {
                            i.Nonce = 0;
                            transaction.SenderAddress = Address.Zero;
                        }
                        UInt256 s = UInt256.Zero;
                        if (i.S.Length > 66)
                        {
                            i.S = "0x0";
                            transaction.SenderAddress = Address.Zero;
                        }
                        else
                        {
                            s = UInt256.Parse(i.S);
                        }
                        UInt256 r = UInt256.Zero;
                        if (i.R.Length > 66)
                        {
                            i.R = "0x0";
                            transaction.SenderAddress = Address.Zero;
                        }
                        else
                        {
                            r = UInt256.Parse(i.R);
                        }
                        if (i.V > byte.MaxValue)
                        {
                            i.V = 0;
                            transaction.SenderAddress = Address.Zero;
                        }
                        return new AuthorizationTuple(
                            i.ChainId,
                            i.Address,
                            i.Nonce.u0,
                            (byte)i.V,
                            r,
                            s);
                    })];
                if (transaction.AuthorizationList.Any())
                {
                    transaction.Type = TxType.SetCode;
                }
            }

            // State tests identify the sender via `secretKey`, so sign with that key for the
            // signature to recover to the same sender; otherwise, whenever the sender account is
            // absent from the pre-state, TransactionProcessor.RecoverSenderIfNeeded re-recovers a
            // bogus sender from the placeholder signature and then crashes incrementing its nonce.
            // Address.Zero marks an intentionally-invalid transaction, so leave those as-is.
            if (privateKey is not null && transaction.SenderAddress != Address.Zero)
            {
                new EthereumEcdsa(chainId).Sign(privateKey, transaction, isEip155Enabled: false);
                transaction.Hash = transaction.CalculateHash();
            }

            return transaction;
        }

        public static void ProcessAccessList(AccessListItemJson[]? accessList, AccessList.Builder builder)
        {
            foreach (AccessListItemJson accessListItemJson in accessList ?? Array.Empty<AccessListItemJson>())
            {
                builder.AddAddress(accessListItemJson.Address);
                foreach (byte[] storageKey in accessListItemJson.StorageKeys)
                {
                    builder.AddStorage(new UInt256(storageKey, true));
                }
            }
        }

        public static Transaction Convert(LegacyTransactionJson transactionJson)
        {
            Transaction transaction = new()
            {
                Value = transactionJson.Value,
                GasLimit = transactionJson.GasLimit,
                GasPrice = transactionJson.GasPrice,
                Nonce = transactionJson.Nonce,
                To = transactionJson.To,
                Data = transactionJson.Data,
                Signature = new Signature(transactionJson.R, transactionJson.S, transactionJson.V)
            };
            transaction.Hash = transaction.CalculateHash();
            return transaction;
        }

        public static IEnumerable<GeneralStateTest> Convert(string name, string category, GeneralStateTestJson testJson) =>
            Convert(name, category, testJson, FrozenDictionary<string, string>.Empty);

        public static IEnumerable<GeneralStateTest> Convert(string name, string category, GeneralStateTestJson testJson, FrozenDictionary<string, string> forkAliases)
        {
            if (testJson.LoadFailure is not null)
            {
                return Enumerable.Repeat(new GeneralStateTest { Name = name, Category = category, LoadFailure = testJson.LoadFailure }, 1);
            }

            List<GeneralStateTest> blockchainTests = [];
            ulong chainId = LoadChainId(testJson.Config);
            foreach (KeyValuePair<string, PostStateJson[]> postStateBySpec in testJson.Post!)
            {
                int iterationNumber = 0;
                IReleaseSpec fork = LoadSpec(postStateBySpec.Key, testJson.Config?.BlobSchedule, forkAliases);
                foreach (PostStateJson stateJson in postStateBySpec.Value)
                {
                    GeneralStateTest test = new()
                    {
                        Name = Path.GetFileName(name) +
                                    $"_d{stateJson.Indexes.Data}g{stateJson.Indexes.Gas}v{stateJson.Indexes.Value}_",
                        Category = category,
                        ForkName = postStateBySpec.Key,
                        Fork = fork,
                        ChainId = chainId,
                        PreviousHash = testJson.Env!.PreviousHash,
                        CurrentCoinbase = testJson.Env.CurrentCoinbase,
                        CurrentDifficulty = testJson.Env.CurrentDifficulty,
                        CurrentGasLimit = testJson.Env.CurrentGasLimit,
                        CurrentNumber = testJson.Env.CurrentNumber,
                        CurrentTimestamp = testJson.Env.CurrentTimestamp,
                        CurrentBaseFee = testJson.Env.CurrentBaseFee,
                        CurrentRandom = testJson.Env.CurrentRandom,
                        CurrentBeaconRoot = testJson.Env.CurrentBeaconRoot,
                        CurrentWithdrawalsRoot = testJson.Env.CurrentWithdrawalsRoot,
                        CurrentExcessBlobGas = testJson.Env.CurrentExcessBlobGas,
                        CurrentSlotNumber = testJson.Env.SlotNumber,
                        PostReceiptsRoot = stateJson.Logs,
                        PostHash = stateJson.Hash,
                        Pre = testJson.Pre!.ToDictionary(p => p.Key, p => p.Value),
                        Transaction = Convert(stateJson, testJson.Transaction!, chainId)
                    };

                    if (testJson.Info?.Labels?.ContainsKey(iterationNumber.ToString()) ?? false)
                    {
                        test.Name += testJson.Info?.Labels?[iterationNumber.ToString()]?.Replace(":label ", string.Empty);
                    }
                    blockchainTests.Add(test);
                    ++iterationNumber;
                }
            }

            return blockchainTests;
        }

        public static BlockchainTest Convert(string name, string category, BlockchainTestJson testJson)
        {
            if (testJson.LoadFailure is not null)
            {
                return new BlockchainTest { Name = name, Category = category, LoadFailure = testJson.LoadFailure };
            }

            if (testJson.Pre is null && testJson.PreHash is null)
            {
                return new BlockchainTest { Name = name, Category = category, LoadFailure = "Missing pre-state: neither pre nor preHash is set." };
            }

            BlockchainTest test = new()
            {
                Name = name,
                Category = category,
                ForkName = testJson.Network,
                Network = testJson.EthereumNetwork,
                NetworkAfterTransition = testJson.EthereumNetworkAfterTransition,
                TransitionForkActivation = testJson.TransitionForkActivation,
                TransitionTerminalTotalDifficulty = testJson.TransitionTerminalTotalDifficulty,
                LastBlockHash = new Hash256(testJson.LastBlockHash!),
                GenesisRlp = testJson.GenesisRlp is null ? null : Bytes.FromHexString(testJson.GenesisRlp),
                GenesisBlockHeader = testJson.GenesisBlockHeader,
                Blocks = testJson.Blocks,
                EngineNewPayloads = testJson.EngineNewPayloads,
                Pre = testJson.Pre?.ToDictionary(p => p.Key, p => p.Value),
                PreHash = testJson.PreHash,
                PostStateDiff = testJson.PostStateDiff
            };

            HalfBlockchainTestJson? half = testJson as HalfBlockchainTestJson;
            if (half is not null)
            {
                test.PostStateRoot = half.PostState;
            }
            else
            {
                test.PostState = testJson.PostState?.ToDictionary(p => p.Key, p => p.Value);
                test.PostStateRoot = testJson.PostStateHash;
            }

            return test;
        }

        private static readonly EthereumJsonSerializer _serializer = new();
        private static readonly ConcurrentDictionary<SpecOverrideCacheKey, IReleaseSpec> _overriddenSpecs = new();
        private const string NeitherShapeMessage = "Fixture matches neither the standard nor the trimmed blockchain test shape.";

        public static IEnumerable<GeneralStateTest> ConvertStateTest(string json) =>
            ConvertStateTests(_serializer.Deserialize<Dictionary<string, GeneralStateTestJson>>(json), FrozenDictionary<string, string>.Empty);

        public static IEnumerable<GeneralStateTest> ConvertStateTest(ReadOnlySpan<byte> json) =>
            ConvertStateTests(_serializer.Deserialize<Dictionary<string, GeneralStateTestJson>>(json), FrozenDictionary<string, string>.Empty);

        public static IEnumerable<GeneralStateTest> ConvertStateTest(ReadOnlySpan<byte> json, FrozenDictionary<string, string> forkAliases) =>
            ConvertStateTests(_serializer.Deserialize<Dictionary<string, GeneralStateTestJson>>(json), forkAliases);
            ConvertStateTests(_serializer.Deserialize<Dictionary<string, GeneralStateTestJson>>(json)!);

        public static IEnumerable<GeneralStateTest> ConvertStateTest(ReadOnlySpan<byte> json) =>
            ConvertStateTests(_serializer.Deserialize<Dictionary<string, GeneralStateTestJson>>(json)!);

        private static List<GeneralStateTest> ConvertStateTests(Dictionary<string, GeneralStateTestJson> testsInFile, FrozenDictionary<string, string> forkAliases)
        {
            List<GeneralStateTest> tests = [];
            foreach (KeyValuePair<string, GeneralStateTestJson> namedTest in testsInFile)
            {
                (string name, string category) = GetNameAndCategory(namedTest.Key);
                tests.AddRange(Convert(name, category, namedTest.Value, forkAliases));
            }

            return tests;
        }

        public static IEnumerable<TransactionTest> ConvertTransactionTests(string json) =>
            ConvertTransactionTests(_serializer.Deserialize<Dictionary<string, TransactionTestJson>>(json)!);

        public static IEnumerable<TransactionTest> ConvertTransactionTests(ReadOnlySpan<byte> json) =>
            ConvertTransactionTests(_serializer.Deserialize<Dictionary<string, TransactionTestJson>>(json)!);

        private static List<TransactionTest> ConvertTransactionTests(Dictionary<string, TransactionTestJson> testsInFile)
        {
            List<TransactionTest> tests = [];
            foreach ((string testName, TransactionTestJson testSpec) in testsInFile)
            {
                if (testSpec.Result is null)
                {
                    continue;
                }

                (string name, string category) = GetNameAndCategory(testName);
                foreach ((string fork, TransactionTestResultJson result) in testSpec.Result)
                {
                    tests.Add(new TransactionTest
                    {
                        Name = $"{name}::{fork}",
                        Category = category,
                        Fork = fork,
                        TxBytes = testSpec.TxBytes,
                        ExpectedException = result.Exception,
                        ExpectedIntrinsicGas = result.IntrinsicGas,
                    });
                }
            }

            return tests;
        }

        public static IEnumerable<BlockchainTest> ConvertToBlockchainTests(string json) =>
            ConvertToBlockchainTests(Encoding.UTF8.GetBytes(json));

        /// <remarks>Only deserialization falls back between shapes, so a conversion failure surfaces as itself.</remarks>
        public static IEnumerable<BlockchainTest> ConvertToBlockchainTests(ReadOnlySpan<byte> json) => ConvertToBlockchainTests(json, FrozenDictionary<string, string>.Empty);

        public static IEnumerable<BlockchainTest> ConvertToBlockchainTests(ReadOnlySpan<byte> json, FrozenDictionary<string, string> forkAliases)
        {
            Dictionary<string, BlockchainTestJson> tests;
            try
            {
                tests = _serializer.Deserialize<Dictionary<string, BlockchainTestJson>>(json)!;
            }
            catch (Exception standardShapeException)
            {
                try
                {
                    tests = CoerceFromHalf(_serializer.Deserialize<Dictionary<string, HalfBlockchainTestJson>>(json)!);
                }
                catch (Exception trimmedShapeException)
                {
                    throw new AggregateException(NeitherShapeMessage, standardShapeException, trimmedShapeException);
                }
            }
            return ConvertToBlockchainTests(tests, forkAliases);
        }

        // Some BAL fixtures use the trimmed HalfBlockchainTestJson shape; coerce on demand.
        private static Dictionary<string, BlockchainTestJson> CoerceFromHalf(Dictionary<string, HalfBlockchainTestJson> half)
        {
            Dictionary<string, BlockchainTestJson> result = [];
            foreach (KeyValuePair<string, HalfBlockchainTestJson> pair in half) result[pair.Key] = pair.Value;
            return result;
        }

        private static List<BlockchainTest> ConvertToBlockchainTests(Dictionary<string, BlockchainTestJson> testsInFile, FrozenDictionary<string, string> forkAliases)
        {
            List<BlockchainTest> testsByName = [];
            foreach ((string testName, BlockchainTestJson testSpec) in testsInFile)
            {
                ResolveNetworks(testSpec, forkAliases);
                (string name, string category) = GetNameAndCategory(testName);
                BlockchainTest test = Convert(name, category, testSpec);
                test.FixtureId = testName;
                testsByName.Add(test);
            }

            return testsByName;
        }

        public static IEnumerable<BlockchainTest> ConvertToEngineReorgTests(ReadOnlySpan<byte> json) =>
            ConvertToEngineReorgTests(json, []);

        public static IEnumerable<BlockchainTest> ConvertToEngineReorgTests(ReadOnlySpan<byte> json, FrozenDictionary<string, string> forkAliases)
        {
            List<BlockchainTest> tests = [];
            foreach ((string testName, EngineReorgTestJson testSpec) in _serializer.Deserialize<Dictionary<string, EngineReorgTestJson>>(json)!)
            {
                ResolveNetworks(testSpec, forkAliases);
                (string name, string category) = GetNameAndCategory(testName);
                tests.Add(new EngineReorgTest
                {
                    Name = name,
                    Category = category,
                    FixtureId = testName,
                    ForkName = testSpec.Network,
                    Network = testSpec.EthereumNetwork,
                    NetworkAfterTransition = testSpec.EthereumNetworkAfterTransition,
                    TransitionForkActivation = testSpec.TransitionForkActivation,
                    GenesisBlockHeader = testSpec.GenesisBlockHeader,
                    Pre = testSpec.Pre,
                    ReorgBlocks = testSpec.Blocks ?? [],
                    Steps = testSpec.Steps ?? [],
                });
            }

            return tests;
        }

        private static void ResolveNetworks(BlockchainTestJson testSpec, FrozenDictionary<string, string> forkAliases)
        {
            string[] transitionInfo = testSpec.Network!.Split("At");
            string[] networks = transitionInfo[0].Split("To");

            testSpec.EthereumNetwork = WithZeroNonceStorageAccounts(LoadSpec(networks[0], testSpec.Config?.BlobSchedule, forkAliases), testSpec.Config);
            if (transitionInfo.Length > 1)
            {
                if (TryParseTerminalTotalDifficulty(transitionInfo[1], out UInt256 terminalTotalDifficulty))
                    testSpec.TransitionTerminalTotalDifficulty = terminalTotalDifficulty;
                else
                    testSpec.TransitionForkActivation = TransitionForkActivation(transitionInfo[1]);
                testSpec.EthereumNetworkAfterTransition = WithZeroNonceStorageAccounts(LoadSpec(TransitionTarget(networks[0], networks[1]), testSpec.Config?.BlobSchedule, forkAliases), testSpec.Config);
            }
        }

        private static IReleaseSpec WithZeroNonceStorageAccounts(IReleaseSpec spec, ConfigJson? config) =>
            config?.ZeroNonceStorageAccounts is { Length: > 0 } accounts ? new OverridableReleaseSpec(spec) { Eip8253Accounts = accounts } : spec;

        private static ulong LoadChainId(ConfigJson? config) =>
            config?.Chainid is null ? MainnetSpecProvider.Instance.ChainId : System.Convert.ToUInt64(config.Chainid, 16);

        /// <summary>The full name of the fork a transition network named <c>{from}To{to}</c> moves to.</summary>
        /// <remarks>A transition into a BPO scenario of <paramref name="from"/> drops that fork's prefix, as in
        /// <c>AmsterdamToBPOIncreaseAtTime15k</c>, while its blob schedule stays keyed by the full name.</remarks>
        private static string TransitionTarget(string from, string to) =>
            to is BpoIncreaseScenario or BpoDecreaseScenario ? from + to : to;

        /// <remarks>
        /// EEST derives a <c>{Fork}BPOIncrease</c> and a <c>{Fork}BPODecrease</c> from every fork from Amsterdam on.
        /// Each keeps the rules of its fork and only changes the blob schedule, which the fixture carries.
        /// </remarks>
        private static IReleaseSpec ParseSpec(string name, FrozenDictionary<string, string> forkAliases) =>
            SpecNameParser.Parse(forkAliases.TryGetValue(name, out string? target) ? target : name);

        private const string BpoIncreaseScenario = "BPOIncrease";
        private const string BpoDecreaseScenario = "BPODecrease";

        private static IReleaseSpec LoadSpec(string name, Dictionary<string, BlobScheduleEntryJson>? blobSchedule, FrozenDictionary<string, string> forkAliases)
        {
            string baseName = name.EndsWith(BpoIncreaseScenario, StringComparison.Ordinal) ? name[..^BpoIncreaseScenario.Length]
                : name.EndsWith(BpoDecreaseScenario, StringComparison.Ordinal) ? name[..^BpoDecreaseScenario.Length]
                : name;
            IReleaseSpec spec = ParseSpec(baseName, forkAliases);
            // The blob schedule stays keyed by the name the fixture declares, not by the alias target.
            if (blobSchedule is null || !blobSchedule.TryGetValue(name, out BlobScheduleEntryJson? blobCount))
            {
                return spec;
            }

            SpecOverrideCacheKey key = new(name, blobCount.Max, blobCount.Target, blobCount.BaseFeeUpdateFraction, forkAliases);
            return _overriddenSpecs.GetOrAdd(key, static key =>
            {
                string baseName = key.Name.EndsWith(BpoIncreaseScenario, StringComparison.Ordinal) ? key.Name[..^BpoIncreaseScenario.Length]
                    : key.Name.EndsWith(BpoDecreaseScenario, StringComparison.Ordinal) ? key.Name[..^BpoDecreaseScenario.Length]
                    : key.Name;
                IReleaseSpec spec = ParseSpec(baseName, key.ForkAliases);
                return new OverridableReleaseSpec(spec)
                {
                    MaxBlobCount = System.Convert.ToUInt64(key.MaxBlobCount, 16),
                    TargetBlobCount = System.Convert.ToUInt64(key.TargetBlobCount, 16),
                    BlobBaseFeeUpdateFraction = System.Convert.ToUInt64(key.BlobBaseFeeUpdateFraction, 16)
                };
            });
        }

        private readonly record struct SpecOverrideCacheKey(
            string Name,
            string? MaxBlobCount,
            string? TargetBlobCount,
            string? BlobBaseFeeUpdateFraction,
            FrozenDictionary<string, string> ForkAliases);

        private static (string name, string category) GetNameAndCategory(string key)
        {
            key = key.Replace('\\', '/');
            int index = key.IndexOf(".py::");
            if (index < 0)
            {
                return (key, "");
            }
            string name = key.Substring(index + 5);
            string category = key.Substring(0, index);
            int startIndex = 0;
            for (int i = 0; i < 3; i++)
            {
                int newIndex = category.IndexOf("/", startIndex);
                if (newIndex < 0)
                {
                    break;
                }
                if (index + 1 < category.Length)
                {
                    startIndex = newIndex + 1;
                }
                else
                {
                    break;
                }
            }
            category = category.Substring(startIndex);
            return (name, category);
        }
    }
}
