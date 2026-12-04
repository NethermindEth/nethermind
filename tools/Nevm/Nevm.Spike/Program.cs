// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Frozen;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nevm.Spike;

// Smoke run: executes each workload [runs=1] times and checks exact gas and output; exits non-zero on mismatch.
int runs = args.Length > 0 ? int.Parse(args[0]) : 1;

IReleaseSpec spec = Osaka.Instance;
ISpecProvider specProvider = new SingleReleaseSpecProvider(spec, networkId: 1, chainId: 1);

Address sender = new("0x00000000000000000000000000000000000a11ce");
Address loop = new("0x000000000000000000000000000000000000c0de");
Address hashes = new("0x000000000000000000000000000000000000babe");

// 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each).
byte[] loopCode = Convert.FromHexString("6207A1205B6001900380600457" + "00");
// 200k iterations of mem[0] = i; keccak256(mem[0..32]) (79 gas each).
byte[] hashCode = Convert.FromHexString("62030D405B806000526020600020506001900380600457" + "00");

InMemoryStateDb db = new();
IWorldState state = new WorldState(db, NullLogManager.Instance);
if (!state.TryBeginScope(null, out IDisposable? scope)) throw new InvalidOperationException("scope");
int failures = 0;
using (scope)
{
    state.CreateAccount(sender, 1_000 * Unit.Ether);
    state.CreateAccount(loop, 0);
    state.InsertCode(loop, loopCode, spec);
    state.CreateAccount(hashes, 0);
    state.InsertCode(hashes, hashCode, spec);
    state.Commit(spec);
    state.CommitTree(0);

    BlockHeader header = new(Keccak.Zero, Keccak.OfAnEmptySequenceRlp, Address.Zero, UInt256.Zero, 1, 60_000_000, 12, [],
        blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: Keccak.Zero)
    {
        BaseFeePerGas = 0,
        StateRoot = Keccak.EmptyTreeHash,
    };

    ICodeInfoRepository codeRepo = new CacheCodeInfoRepository(state, new AllPrecompiles(), new StaticCodeCache(1024));
    EthereumVirtualMachine vm = new(new ZeroBlockhashProvider(), specProvider, NullLogManager.Instance);
    EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, specProvider, state, vm, codeRepo, NullLogManager.Instance);
    processor.SetBlockExecutionContext(header);

    Run("compute-loop", Call(loop, []), 13_021_003, []);
    Run("keccak-loop", Call(hashes, []), 15_821_006, []);
    // BN254 ADD (0x06) of two points at infinity: exercises a native-backed precompile; gas includes the EIP-7623 floor.
    Run("bn254-add", Call(new Address("0x0000000000000000000000000000000000000006"), new byte[128]), 22_280, new byte[64]);

    void Run(string name, Transaction tx, ulong expectGas, byte[] expectOutput)
    {
        for (int i = 0; i < runs; i++)
        {
            ResultTracer tracer = new();
            TransactionResult result = processor.CallAndRestore(tx, tracer);
            bool ok = result.TransactionExecuted && tracer.Success && tracer.GasSpent == expectGas && expectOutput.AsSpan().SequenceEqual(tracer.Output);
            if (!ok || i == 0)
                Console.WriteLine($"{name,-14} gas={tracer.GasSpent,10} {(ok ? "ok" : $"MISMATCH (expected gas={expectGas}, output={Convert.ToHexString(expectOutput)}; got output={Convert.ToHexString(tracer.Output)} {result.ErrorDescription} {tracer.Error})")}");
            if (!ok)
            {
                failures++;
                return;
            }
        }
    }
}

return failures == 0 ? 0 : 1;

static Transaction Call(Address to, byte[] data) => new()
{
    Type = TxType.Legacy,
    SenderAddress = new Address("0x00000000000000000000000000000000000a11ce"),
    To = to,
    Data = data,
    GasLimit = 16_000_000,
    GasPrice = 0,
    ChainId = 1,
};

sealed class ResultTracer : TxTracer
{
    public ResultTracer() => IsTracingReceipt = true;
    public bool Success;
    public ulong GasSpent;
    public byte[] Output = [];
    public string? Error;

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        Success = true;
        GasSpent = gasSpent.SpentGas;
        Output = output;
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        Success = false;
        GasSpent = gasSpent.SpentGas;
        Error = error;
    }
}

sealed class ZeroBlockhashProvider : IBlockhashProvider
{
    public Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec) => Keccak.Zero;
    public Task Prefetch(BlockHeader currentBlock, CancellationToken token) => Task.CompletedTask;
}

/// <summary>Same table as Nethermind.Blockchain's EthereumPrecompileProvider, which a standalone package cannot reference.</summary>
sealed class AllPrecompiles : IPrecompileProvider
{
    private static readonly FrozenDictionary<AddressAsKey, CodeInfo> Table = new Dictionary<AddressAsKey, CodeInfo>
    {
        [ECRecoverPrecompile.Address] = new(ECRecoverPrecompile.Instance),
        [Sha256Precompile.Address] = new(Sha256Precompile.Instance),
        [Ripemd160Precompile.Address] = new(Ripemd160Precompile.Instance),
        [IdentityPrecompile.Address] = new(IdentityPrecompile.Instance),
        [BN254AddPrecompile.Address] = new(BN254AddPrecompile.Instance),
        [BN254MulPrecompile.Address] = new(BN254MulPrecompile.Instance),
        [BN254PairingCheckPrecompile.Address] = new(BN254PairingCheckPrecompile.Instance),
        [ModExpPrecompile.Address] = new(ModExpPrecompile.Instance),
        [Blake2FPrecompile.Address] = new(Blake2FPrecompile.Instance),
        [Bls12381G1AddPrecompile.Address] = new(Bls12381G1AddPrecompile.Instance),
        [Bls12381G1MsmPrecompile.Address] = new(Bls12381G1MsmPrecompile.Instance),
        [Bls12381G2AddPrecompile.Address] = new(Bls12381G2AddPrecompile.Instance),
        [Bls12381G2MsmPrecompile.Address] = new(Bls12381G2MsmPrecompile.Instance),
        [Bls12381PairingCheckPrecompile.Address] = new(Bls12381PairingCheckPrecompile.Instance),
        [Bls12381FpToG1Precompile.Address] = new(Bls12381FpToG1Precompile.Instance),
        [Bls12381Fp2ToG2Precompile.Address] = new(Bls12381Fp2ToG2Precompile.Instance),
        [KzgPointEvaluationPrecompile.Address] = new(KzgPointEvaluationPrecompile.Instance),
        [SecP256r1Precompile.Address] = new(SecP256r1Precompile.Instance),
    }.ToFrozenDictionary();

    public FrozenDictionary<AddressAsKey, CodeInfo> GetPrecompiles() => Table;
}
