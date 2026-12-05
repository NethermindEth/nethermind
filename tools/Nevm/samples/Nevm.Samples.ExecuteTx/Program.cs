// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nevm;

// Executes transactions against an in-memory state: a value transfer, a contract deployment, and calls to the contract.

Address alice = new("0x00000000000000000000000000000000000a11ce");
Address bob = new("0x0000000000000000000000000000000000000b0b");

InMemoryDb db = new InMemoryDb().WithAccount(alice, 10 * Unit.Ether);
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, db);
engine.Block = new NevmBlock { Number = 1, Timestamp = 12 };

// 1. Send 1 ether to Bob. Transact commits the changes to the db.
ExecutionResult transfer = engine.Transact(new TxBuilder().WithSender(alice).WithTo(bob).WithValue(1 * Unit.Ether).Build());
Console.WriteLine($"transfer: {transfer.Status}, gas {transfer.GasUsed}, bob has {db.GetAccount(bob)?.Balance} wei");

// 2. Deploy a counter. Its runtime code increments storage slot 0 and returns the new value:
//    PUSH1 0 SLOAD PUSH1 1 ADD DUP1 PUSH1 0 SSTORE PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
// The init code copies those 18 bytes from offset 12 into memory and returns them:
//    PUSH1 18 PUSH1 12 PUSH1 0 CODECOPY PUSH1 18 PUSH1 0 RETURN
byte[] initCode = Convert.FromHexString("6012600c60003960126000f3" + "6000546001018060005560005260206000f3");
ExecutionResult deploy = engine.Transact(new TxBuilder().WithSender(alice).WithNonce(1).WithData(initCode).Build());
Address counter = deploy.CreatedAddress!;
Console.WriteLine($"deploy: {deploy.Status}, gas {deploy.GasUsed}, counter at {counter}");

// 3. Increment it twice; each Transact persists the new count.
for (ulong nonce = 2; nonce <= 3; nonce++)
{
    ExecutionResult increment = engine.Transact(new TxBuilder().WithSender(alice).WithNonce(nonce).WithTo(counter).Build());
    Console.WriteLine($"increment: {increment.Status}, gas {increment.GasUsed}, returned {new UInt256(increment.Output, isBigEndian: true)}");
}

// 4. Call runs the same transaction and throws its changes away, like eth_call: it returns 3, but slot 0 stays 2.
ExecutionResult call = engine.Call(new TxBuilder().WithSender(alice).WithTo(counter).Build());
Console.WriteLine($"call: {call.Status}, returned {new UInt256(call.Output, isBigEndian: true)}, slot 0 is still {db.GetStorage(counter, 0)}");

return transfer.IsSuccess && deploy.IsSuccess && call.IsSuccess ? 0 : 1;
