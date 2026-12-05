// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

// The consumer that tools/Nevm/smoke-packages.cs builds outside the repository against the packed Nevm packages:
// a value transfer, the compute-loop workload of Nevm.Spike, and a BN254 addition, which loads a native library.
// Checks exact gas and output, and exits non-zero on any mismatch.

using System.Reflection;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nevm;

Address alice = new("0x00000000000000000000000000000000000a11ce");
Address bob = new("0x0000000000000000000000000000000000000b0b");
Address loop = new("0x000000000000000000000000000000000000c0de");
// 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each).
byte[] loopCode = Convert.FromHexString("6207A1205B6001900380600457" + "00");

InMemoryDb db = new InMemoryDb().WithAccount(alice, 10 * Unit.Ether).WithCode(loop, loopCode);
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, db);
engine.Block = new NevmBlock { Number = 1, Timestamp = 12 };

Console.WriteLine($"Nevm {typeof(NevmEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion} on {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");

int failures = 0;
ExecutionResult transfer = engine.Transact(new TxBuilder().WithSender(alice).WithTo(bob).WithValue(1 * Unit.Ether).Build());
Check("transfer", transfer, 21_000, [], db.GetAccount(bob)?.Balance == 1 * Unit.Ether);
Check("compute-loop", engine.Call(Call(loop, [])), 13_021_003, [], true);
// BN254 ADD (0x06) of two points at infinity; gas includes the EIP-7623 floor.
Check("bn254-add", engine.Call(Call(new Address("0x0000000000000000000000000000000000000006"), new byte[128])), 22_280, new byte[64], true);
return failures == 0 ? 0 : 1;

void Check(string name, ExecutionResult result, ulong expectedGas, byte[] expectedOutput, bool stateOk)
{
    bool ok = result.IsSuccess && result.GasUsed == expectedGas && expectedOutput.AsSpan().SequenceEqual(result.Output) && stateOk;
    Console.WriteLine($"{name,-13} gas={result.GasUsed,10} {(ok ? "ok" : $"MISMATCH (expected gas {expectedGas}; got {result.Status} {result.Error}, output {Convert.ToHexString(result.Output)})")}");
    if (!ok)
        failures++;
}

Transaction Call(Address to, byte[] data) => new TxBuilder().WithSender(alice).WithTo(to).WithData(data).WithGasLimit(16_000_000).Build();
