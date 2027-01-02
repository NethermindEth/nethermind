// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    private static readonly Address BundleCoinbase = TestItem.AddressF;

    [Test]
    public async Task Eth_callBundle_reports_payments_in_the_relay_format()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        Transaction toCoinbase = BundleTransaction(0, BundleCoinbase, value: 42_000);
        Transaction toOther = BundleTransaction(1, TestItem.AddressB, value: 1);

        string serialized = await ctx.Test.TestEthRpc("eth_callBundle", new
        {
            txs = new[] { Raw(toCoinbase), Raw(toOther) },
            blockNumber = (head.Number + 1).ToHexString(true),
            stateBlockNumber = "latest",
            timestamp = head.Timestamp + 5,
            coinbase = BundleCoinbase,
            baseFee = "0x0"
        });

        // Gas price 2 and 21000 gas for each transfer; the gas prices of the response also count the payment to the coinbase.
        JToken expected = JToken.Parse($$"""
            {
              "bundleHash": "{{Keccak.Compute(Bytes.Concat(toCoinbase.Hash!.Bytes, toOther.Hash!.Bytes))}}",
              "bundleGasPrice": "3",
              "coinbaseDiff": "126000",
              "ethSentToCoinbase": "42000",
              "gasFees": "84000",
              "results": [
                { "coinbaseDiff": "84000", "ethSentToCoinbase": "42000", "fromAddress": "{{TestItem.AddressC}}", "gasFees": "42000", "gasPrice": "4", "gasUsed": 21000, "toAddress": "{{BundleCoinbase}}", "txHash": "{{toCoinbase.Hash}}", "value": "0x" },
                { "coinbaseDiff": "42000", "ethSentToCoinbase": "0", "fromAddress": "{{TestItem.AddressC}}", "gasFees": "42000", "gasPrice": "2", "gasUsed": 21000, "toAddress": "{{TestItem.AddressB}}", "txHash": "{{toOther.Hash}}", "value": "0x" }
              ],
              "stateBlockNumber": {{head.Number}},
              "totalGasUsed": 42000
            }
            """);
        Assert.That(JToken.Parse(serialized)["result"], Is.EqualTo(expected).Using(JToken.EqualityComparer), serialized);
    }

    [TestCase(Instruction.REVERT, 32, "execution reverted", "0x000000000000000000000000000000000000000000000000000000000000002a")]
    [TestCase(Instruction.REVERT, 0, "execution reverted", null)]
    [TestCase(Instruction.INVALID, 0, "invalid instruction", null)]
    public async Task Eth_callBundle_reports_a_failed_transaction_and_goes_on(Instruction instruction, int outputLength, string error, string? revert)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        byte[] initCode = Prepare.EvmCode.PushData(0x2a).PushData(0).Op(Instruction.MSTORE).PushData(outputLength).PushData(0).Op(instruction).Done;

        JToken results = await CallBundle(ctx, Bundle(ctx, BundleCreation(0, initCode), BundleTransaction(1, TestItem.AddressB)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)results[0]!["error"], Is.EqualTo(error));
            Assert.That((string?)results[0]!["revert"], Is.EqualTo(revert));
            Assert.That(results[0]!["value"], Is.Null);
            Assert.That((string?)results[0]!["toAddress"], Is.EqualTo("0x"));
            Assert.That((string?)results[1]!["value"], Is.EqualTo("0x"));
            Assert.That(results[1]!["error"], Is.Null);
        }
    }

    [Test]
    public async Task Eth_callBundle_reports_blob_gas_and_leaves_the_sidecar_out_of_the_block_size()
    {
        OverridableReleaseSpec spec = new(Osaka.Instance);
        using Context ctx = await Context.Create(new TestSpecProvider(spec));
        MempoolTransaction blob = Build.A.Transaction.WithShardBlobTxTypeAndFields(spec: spec).WithMaxFeePerGas(2).WithMaxPriorityFeePerGas(2).WithMaxFeePerBlobGas(1000)
            .WithGasLimit(21_000).To(TestItem.AddressB).SignedAndResolved(TestItem.PrivateKeyC).MempoolTestObject;
        CallBundleRequest request = Bundle(ctx);
        request.Txs = [MempoolTxDecoder.Instance.Encode(blob, RlpBehaviors.SkipTypedWrapping)];
        spec.Eip7934MaxRlpBlockSize = 10_000;

        JToken results = await CallBundle(ctx, request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Txs[0], Has.Length.GreaterThan(spec.Eip7934MaxRlpBlockSize));
            Assert.That((ulong?)results[0]!["blobGasUsed"], Is.EqualTo(Eip4844Constants.GasPerBlob));
            Assert.That((ulong?)results.Root["result"]!["totalBlobGasUsed"], Is.EqualTo(Eip4844Constants.GasPerBlob));
        }
    }

    [Test]
    public async Task Eth_callBundle_runs_a_frame_transaction()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));

        JToken results = await CallBundle(ctx, Bundle(ctx, BundleFrameTransaction(ctx, 1.Ether)));

        Assert.That((string?)results[0]!["fromAddress"], Is.EqualTo(TestItem.AddressC.ToString()));
    }

    [Test]
    public async Task Eth_callBundle_reports_the_fees_a_frame_transaction_paid()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));

        // The budget pays less than one wei per gas.
        JToken results = await CallBundle(ctx, Bundle(ctx, BundleFrameTransaction(ctx, maxFee: 1)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)results[0]!["coinbaseDiff"], Is.EqualTo("1"));
            Assert.That((string?)results[0]!["gasFees"], Is.EqualTo("1"));
            Assert.That((string?)results[0]!["ethSentToCoinbase"], Is.EqualTo("0"));
        }
    }

    [Test]
    public async Task Eth_callBundle_counts_the_intrinsic_gas_of_a_frame_transaction_against_the_gas_cap([Values] bool fits)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        Transaction frameTx = BundleFrameTransaction(ctx, 1.Ether);
        Assert.That(FrameTxValidation.TryCalculateGasBudget(frameTx, Eip8141Prototype.Instance, out _, out _, out ulong maxGas), Is.True);
        ctx.Test.RpcConfig.GasCap = fits ? maxGas : maxGas - 1;

        ResultWrapper<CallBundleResponse> result = ctx.Test.EthRpcModule.eth_callBundle(Bundle(ctx, frameTx));

        Assert.That(result.Result.Error, fits ? Is.Null : Does.Contain("exceeds the gas left for the bundle"));
    }

    [Test]
    public async Task Eth_callBundle_counts_a_frame_transaction_against_the_block_gas([Values] bool fits)
    {
        const ulong blockGasLimit = 1_000_000;
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        CallBundleRequest request = Bundle(ctx, BundleFrameTransaction(ctx, 1.Ether), BundleTransaction(1, TestItem.AddressB, gasLimit: fits ? blockGasLimit / 2 : blockGasLimit));
        request.GasLimit = blockGasLimit;

        ResultWrapper<CallBundleResponse> result = ctx.Test.EthRpcModule.eth_callBundle(request);

        Assert.That(result.Result.Error, fits ? Is.Null : Does.Contain(TransactionResult.BlockGasLimitExceeded.ErrorDescription));
    }

    /// <summary>EIP-8037: a transaction needs room in the execution and in the state gas of the block, not for the sum the ones before it used.</summary>
    [Test]
    public async Task Eth_callBundle_reserves_the_block_gas_per_dimension([Values] bool fits)
    {
        const ulong blockGasLimit = 1_000_000;
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        Prepare code = Prepare.EvmCode;
        for (int i = 1; i <= 3; i++) code = code.PushData(1).PushData(i).Op(Instruction.SSTORE);
        Transaction creation = BundleCreation(0, code.Op(Instruction.STOP).Done, gasLimit: blockGasLimit);
        CallBundleRequest request = Bundle(ctx, creation);
        request.GasLimit = blockGasLimit;
        ulong gasUsed = (ulong)(await CallBundle(ctx, request))[0]!["gasUsed"]!;

        request.Txs = [RawBytes(creation), RawBytes(BundleTransaction(1, TestItem.AddressB, gasLimit: fits ? blockGasLimit - gasUsed + 1 : blockGasLimit))];
        ResultWrapper<CallBundleResponse> result = ctx.Test.EthRpcModule.eth_callBundle(request);

        Assert.That(result.Result.Error, fits ? Is.Null : Does.Contain(TransactionResult.BlockGasLimitExceeded.ErrorDescription));
    }

    private static IEnumerable<TestCaseData> BundleBlockContexts()
    {
        yield return Case("Next block number", Instruction.NUMBER, 1, static (_, head) => head.Number + 1);
        yield return Case("Later block number", Instruction.NUMBER, 3, static (_, head) => head.Number + 3);
        yield return Case("Timestamp", Instruction.TIMESTAMP, 1, static (chain, head) => head.Timestamp + SecondsPerSlot(chain));
        yield return Case("Gas limit", Instruction.GASLIMIT, 1, static (_, head) => head.GasLimit);
        yield return Case("State block hash from the next block", Instruction.BLOCKHASH, 1, HeadHash);
        yield return Case("State block hash from a later block", Instruction.BLOCKHASH, 3, HeadHash);
        yield return Case("State block hash at its own height", Instruction.BLOCKHASH, 0, static (_, _) => UInt256.Zero);
        yield return Case("State block parent hash at the state block's height", Instruction.BLOCKHASH, 0, HeadParentHash, blocksBelowHead: 1);
        yield return Case("State block parent hash from the next block", Instruction.BLOCKHASH, 1, HeadParentHash, blocksBelowHead: 1);
        yield return Case("State block parent hash from a later block", Instruction.BLOCKHASH, 3, HeadParentHash, blocksBelowHead: 1);
        yield return Case("State block hash in the history contract from the next block", Instruction.BLOCKHASH, 1, HeadHash, spec: BlockhashFromState());
        yield return Case("State block hash in the history contract from a later block", Instruction.BLOCKHASH, 3, HeadHash, spec: BlockhashFromState());
        // A ring of two blocks holds the hash of the block below the head in the slot of the block above it.
        yield return Case("Unknown block between the state block and a later block", Instruction.BLOCKHASH, 2, static (_, _) => UInt256.Zero, blocksBelowHead: -1, spec: BlockhashFromState(ringBufferSize: 2));
        yield return Case("State block hash in a history contract the later block has gone around", Instruction.BLOCKHASH, 3, static (_, _) => UInt256.Zero, spec: BlockhashFromState(ringBufferSize: 2));
        yield return Case("Slot of the timestamp", Instruction.SLOTNUM, 1, static (_, _) => 13, spec: Amsterdam.Instance, prepare: static (chain, specProvider, head, request) =>
        {
            specProvider.BeaconChainGenesisTimestamp = head.Timestamp - 10 * SecondsPerSlot(chain);
            request.Timestamp = head.Timestamp + 3 * SecondsPerSlot(chain);
        });
        yield return Case("Randomness after the terminal block", Instruction.PREVRANDAO, 1, static (_, head) => new UInt256(head.MixHash!.Bytes, isBigEndian: true), prepare: EndProofOfWorkAtHead);
        yield return Case("Difficulty at the terminal block's height", Instruction.PREVRANDAO, 0, static (_, head) => head.Difficulty, prepare: EndProofOfWorkAtHead);

        static UInt256 HeadHash(TestRpcBlockchain chain, BlockHeader head) => new(head.Hash!.Bytes, isBigEndian: true);
        static UInt256 HeadParentHash(TestRpcBlockchain chain, BlockHeader head) => new(head.ParentHash!.Bytes, isBigEndian: true);
        static ulong SecondsPerSlot(TestRpcBlockchain chain) => chain.Container.Resolve<IBlocksConfig>().SecondsPerSlot;
        static IReleaseSpec BlockhashFromState(ulong? ringBufferSize = null) =>
            new OverridableReleaseSpec(Prague.Instance) { IsEip7709Enabled = true, Eip2935RingBufferSize = ringBufferSize ?? Eip2935Constants.RingBufferSize };
        static void EndProofOfWorkAtHead(TestRpcBlockchain chain, TestSpecProvider specProvider, BlockHeader head, CallBundleRequest request) =>
            specProvider.TerminalTotalDifficulty = chain.BlockTree.GetTotalDifficulty(head);

        static TestCaseData Case(string name, Instruction instruction, int distance, Func<TestRpcBlockchain, BlockHeader, UInt256> expected, int blocksBelowHead = 0,
            IReleaseSpec? spec = null, Action<TestRpcBlockchain, TestSpecProvider, BlockHeader, CallBundleRequest>? prepare = null) =>
            new TestCaseData(instruction, distance, expected, blocksBelowHead, spec ?? London.Instance, prepare).SetName("Bundle block context: " + name);
    }

    [TestCaseSource(nameof(BundleBlockContexts))]
    public async Task Eth_callBundle_runs_in_the_requested_block(Instruction instruction, int distance, Func<TestRpcBlockchain, BlockHeader, UInt256> expected, int blocksBelowHead,
        IReleaseSpec spec, Action<TestRpcBlockchain, TestSpecProvider, BlockHeader, CallBundleRequest>? prepare)
    {
        TestSpecProvider specProvider = new(spec);
        using Context ctx = await Context.Create(specProvider);
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        Prepare code = Prepare.EvmCode;
        if (instruction == Instruction.BLOCKHASH) code = code.PushData((byte)((long)head.Number - blocksBelowHead));
        CallBundleRequest request = Bundle(ctx, BundleCreation(0, code.Op(instruction).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done, gasLimit: 1_000_000));
        request.BlockNumber = head.Number + (ulong)distance;
        prepare?.Invoke(ctx.Test, specProvider, head, request);

        ResultWrapper<CallBundleResponse> result = ctx.Test.EthRpcModule.eth_callBundle(request);

        Assert.That(result.Data?.Results[0].Value, Is.EqualTo(expected(ctx.Test, head).ToBigEndian()), result.Result.Error);
    }

    private static IEnumerable<TestCaseData> RejectedBundles()
    {
        yield return Case("No transactions", ErrorCodes.InvalidParams, static request => request.Txs = []);
        yield return Case("No block number", ErrorCodes.InvalidParams, static request => request.BlockNumber = null);
        yield return Case("Unknown state block", ErrorCodes.ResourceNotFound, static request => request.StateBlockNumber = new BlockParameter(1000UL), isRequestError: false);
        yield return Case("Invalid RLP", ErrorCodes.TransactionRejected, static request => request.Txs = [[1, 2, 3]]);
        yield return Case("Used nonce", ErrorCodes.TransactionRejected, static request => request.Txs = [RawBytes(BundleTransaction(0, TestItem.AddressB)), RawBytes(BundleTransaction(0, TestItem.AddressC))]);
        yield return Case("Nonce gap", ErrorCodes.TransactionRejected, static request => request.Txs = [RawBytes(BundleTransaction(0, TestItem.AddressB)), RawBytes(BundleTransaction(2, TestItem.AddressB))]);
        yield return Case("Fee below the base fee", ErrorCodes.TransactionRejected, static request => request.BaseFee = 1000);
        yield return Case("Gas limits above the block's", ErrorCodes.TransactionRejected, static request => request.GasLimit = 20_000);
        yield return Case("Block gas limit above the gas cap", ErrorCodes.InvalidInput, static request => request.GasLimit = ulong.MaxValue, isRequestError: false);
        yield return Case("Block gas limit above the maximum without a gas cap", ErrorCodes.InvalidInput, static request => request.GasLimit = (ulong)long.MaxValue + 1, isRequestError: false, gasCap: 0);
        yield return Case("Encoding above the block size limit", ErrorCodes.TransactionRejected, static request =>
            request.Txs = [RawBytes(BundleCreation(0, new byte[2_000])), RawBytes(BundleCreation(1, new byte[2_000]))], spec: new OverridableReleaseSpec(Osaka.Instance) { Eip7934MaxRlpBlockSize = 4_000 });
        yield return Case("Unfunded sender", ErrorCodes.TransactionRejected, static request =>
            request.Txs = [RawBytes(Build.A.Transaction.WithGasPrice(2).WithGasLimit(21_000).SignedAndResolved(TestItem.PrivateKeyF).TestObject)]);
        yield return Case("Signed for another chain", ErrorCodes.TransactionRejected, static request =>
            request.Txs = [RawBytes(Build.A.Transaction.WithGasPrice(2).WithGasLimit(21_000).SignedAndResolved(new EthereumEcdsa(99), TestItem.PrivateKeyC).TestObject)]);

        static TestCaseData Case(string name, int errorCode, Action<CallBundleRequest> change, bool isRequestError = true, ulong? gasCap = null, IReleaseSpec? spec = null) =>
            new TestCaseData(errorCode, change, isRequestError, gasCap, spec ?? London.Instance).SetName("Rejected bundle: " + name);
    }

    [TestCaseSource(nameof(RejectedBundles))]
    public async Task Eth_callBundle_rejects(int errorCode, Action<CallBundleRequest> change, bool isRequestError, ulong? gasCap, IReleaseSpec spec)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(spec));
        if (gasCap is not null) ctx.Test.RpcConfig.GasCap = gasCap;
        CallBundleRequest request = Bundle(ctx, BundleTransaction(0, TestItem.AddressB));
        change(request);

        ResultWrapper<CallBundleResponse> result = ctx.Test.EthRpcModule.eth_callBundle(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(errorCode), result.Result.Error);
            Assert.That(result.IsRequestError || ErrorCodes.IsRequestError(result.ErrorCode), Is.EqualTo(isRequestError));
        }
    }

    /// <summary>Runs the bundle over JSON-RPC and returns the <c>results</c> of the response.</summary>
    private static async Task<JToken> CallBundle(Context ctx, CallBundleRequest request)
    {
        string serialized = await ctx.Test.TestEthRpc("eth_callBundle", new
        {
            txs = Array.ConvertAll(request.Txs!, static tx => tx.ToHexString(true)),
            blockNumber = request.BlockNumber,
            gasLimit = request.GasLimit,
            baseFee = request.BaseFee
        });
        return JToken.Parse(serialized)["result"]?["results"] ?? throw new InvalidOperationException(serialized);
    }

    private static CallBundleRequest Bundle(Context ctx, params Transaction[] transactions) => new()
    {
        Txs = Array.ConvertAll(transactions, RawBytes),
        BlockNumber = ctx.Test.BlockTree.Head!.Number + 1,
        BaseFee = 0
    };

    private static Transaction BundleTransaction(ulong nonce, Address to, uint value = 0, ulong gasLimit = 21_000) =>
        Build.A.Transaction.WithNonce(nonce).To(to).WithValue(value).WithGasPrice(2).WithGasLimit(gasLimit).SignedAndResolved(TestItem.PrivateKeyC).TestObject;

    private static Transaction BundleCreation(ulong nonce, byte[] initCode, ulong gasLimit = 200_000) =>
        Build.A.Transaction.WithNonce(nonce).WithCode(initCode).WithGasPrice(2).WithGasLimit(gasLimit).SignedAndResolved(TestItem.PrivateKeyC).TestObject;

    private static Transaction BundleFrameTransaction(Context ctx, UInt256 maxFee)
    {
        Transaction frameTx = FrameTxTestFrames.FrameTx(TestItem.AddressC, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressC), FrameTxTestFrames.SelfVerify(100_000));
        frameTx.ChainId = ctx.Test.SpecProvider.ChainId;
        frameTx.MaxFee = maxFee;
        frameTx.GasPrice = 1;
        FrameTxTestFrames.SignSecp256k1(frameTx, TestItem.PrivateKeyC);
        return frameTx;
    }

    private static byte[] RawBytes(Transaction transaction) => TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);

    private static string Raw(Transaction transaction) => RawBytes(transaction).ToHexString(true);
}
