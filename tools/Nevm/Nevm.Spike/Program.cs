// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nevm;

// Smoke run: executes each workload [runs=1] times and checks exact gas and output; exits non-zero on mismatch.
int runs = args.Length > 0 ? int.Parse(args[0]) : 1;

Address sender = new("0x00000000000000000000000000000000000a11ce");
Address loop = new("0x000000000000000000000000000000000000c0de");
Address hashes = new("0x000000000000000000000000000000000000babe");

// 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each).
byte[] loopCode = Convert.FromHexString("6207A1205B6001900380600457" + "00");
// 200k iterations of mem[0] = i; keccak256(mem[0..32]) (79 gas each).
byte[] hashCode = Convert.FromHexString("62030D405B806000526020600020506001900380600457" + "00");

InMemoryDb db = new InMemoryDb()
    .WithAccount(sender, 1_000 * Unit.Ether)
    .WithCode(loop, loopCode)
    .WithCode(hashes, hashCode);
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, db);
engine.Block = new NevmBlock { Number = 1, Timestamp = 12, GasLimit = 60_000_000 };

int failures = 0;
Run("compute-loop", Call(loop, []), 13_021_003, []);
Run("keccak-loop", Call(hashes, []), 15_821_006, []);
// BN254 ADD (0x06) of two points at infinity: exercises a native-backed precompile; gas includes the EIP-7623 floor.
Run("bn254-add", Call(new Address("0x0000000000000000000000000000000000000006"), new byte[128]), 22_280, new byte[64]);
return failures == 0 ? 0 : 1;

void Run(string name, Transaction tx, ulong expectGas, byte[] expectOutput)
{
    for (int i = 0; i < runs; i++)
    {
        ExecutionResult result = engine.Call(tx);
        bool ok = result.IsSuccess && result.GasUsed == expectGas && expectOutput.AsSpan().SequenceEqual(result.Output);
        if (!ok || i == 0)
            Console.WriteLine($"{name,-14} gas={result.GasUsed,10} {(ok ? "ok" : $"MISMATCH (expected gas={expectGas}, output={Convert.ToHexString(expectOutput)}; got {result.Status}, output={Convert.ToHexString(result.Output)} {result.Error})")}");
        if (!ok)
        {
            failures++;
            return;
        }
    }
}

Transaction Call(Address to, byte[] data) => new TxBuilder().WithSender(sender).WithTo(to).WithData(data).WithGasLimit(16_000_000).Build();
