# Nevm

Nevm is the Ethereum Virtual Machine from the [Nethermind](https://github.com/NethermindEth/nethermind) execution client, packaged as a library. It runs the client's own `TransactionProcessor`, interpreter and precompiles, so gas accounting and fork rules match what Nethermind does on mainnet; there's no node, database or dependency-injection container underneath.

```
dotnet add package Nevm --prerelease
```

It targets `net11.0`. Native precompile backends (secp256k1, secp256r1, BLS12-381, BN254, modexp and KZG) come in as package dependencies and land in your output directory.

## Example

```csharp
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nevm;

Address alice = new("0x00000000000000000000000000000000000a11ce");
Address bob = new("0x0000000000000000000000000000000000000b0b");

InMemoryDb db = new InMemoryDb().WithAccount(alice, 10 * Unit.Ether);
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = Osaka.Instance }, db);
engine.Block = new NevmBlock { Number = 1, Timestamp = 12 };

Transaction transfer = new TxBuilder().WithSender(alice).WithTo(bob).WithValue(1 * Unit.Ether).Build();
ExecutionResult result = engine.Transact(transfer);

Console.WriteLine($"{result.Status} gas={result.GasUsed} bob={db.GetAccount(bob)?.Balance}");
```

## Running transactions

`Transact` commits the state changes, fees included, to the state source. `Call` runs the same transaction and throws the changes away, which is what you want for `eth_call`-style reads: it skips the nonce check, and a transaction with zero fee caps pays no gas, so the sender needs no balance.

`ExecutionResult` carries:

- `Status`: `Success`, `Revert` (the top frame ran `REVERT`), `Halt` (out of gas, invalid opcode and other exceptional halts) or `Invalid` (rejected before execution, for example a wrong nonce or an unaffordable fee; nothing is charged).
- `GasUsed` as a receipt reports it, after refunds and the EIP-7623 calldata floor, and `GasRefunded`.
- `Output`: the return data, the revert data, or the deployed code of a creation.
- `Logs`, `CreatedAddress`, and `Error` when the transaction did not succeed.

Transactions are `Nethermind.Core.Transaction`s. `TxBuilder` covers legacy, EIP-2930 and EIP-1559 transactions; for blob or EIP-7702 transactions set the `Transaction` properties directly. Senders are never recovered from signatures, so set the sender with `WithSender` and no key is needed. `Transact` validates the transaction as the client's processor does inside a block (nonce, balance, fee caps against the base fees, gas limit against the block's).

Before running it, `Transact` also rejects a transaction that a Nethermind node would reject as malformed: a wrong chain id, a malformed signature, a priority fee above the fee cap, bad blob fields, a gas limit above the EIP-7825 cap and the like. Such a transaction comes back with the `Invalid` status and the node's error message, and nothing runs. A transaction from `TxBuilder` is unsigned: with no signature you vouch for `SenderAddress` yourself. An unsigned transaction is checked by the same rules except the signature, and one without a chain id counts as this chain's; a chain id that is set must still match. Set `NevmOptions.ValidateTransactions = false` to skip all of these checks. `Call` never runs them.

## Configuration

`NevmOptions` is fixed for the life of an engine:

- `ChainId`, 1 by default.
- `Spec`, the fork: any fork in `Nethermind.Specs.Forks` such as `Prague.Instance`, `NevmOptions.GetFork("Prague")` by name, or `MainnetSpecProvider.Instance.GetSpec(new ForkActivation(number, timestamp))` for the fork active at a mainnet block. It defaults to the latest fork active on mainnet.
- `CodeCacheSize`, the number of analysed contracts kept by code hash.
- `BlockhashCallback`, which answers `BLOCKHASH` for the 256 blocks before the current one; without it those read as zero. Forks with EIP-7709 read block hashes from the EIP-2935 history contract in the state instead.
- `ExtraPrecompiles`, a map from address to `IPrecompile` added to the fork's precompiles. An address must have its first 16 bytes zero, as every Ethereum precompile does, and one at an existing address replaces it.
- `ValidateTransactions`, true by default; see above.

`NevmEngine.Create` loads the native libraries that the fork's precompiles need, other than c-kzg, whose trusted setup loads in the background, and throws `NativeLibraryUnavailableException` naming each one that cannot be loaded. A precompile that `ExtraPrecompiles` replaces is not checked. A library that fails to load during a call throws the same exception from `Call` or `Transact` instead of ending the process.

`NevmBlock` is the block environment: number, timestamp, gas limit, base fee, `PREVRANDAO`, coinbase, blob base fee and slot number. Assign `engine.Block` again whenever it changes; each transaction runs alone in that block.

## State sources

The engine reads and writes state through `IWorldStateScopeProvider`. Nevm ships two:

- `InMemoryDb` holds accounts, code and storage in memory. Seed it with `WithAccount`, `WithCode` and `WithStorage`, read it back with `GetAccount`, `GetCode` and `GetStorage`, and enumerate it with `Accounts` and `EnumerateStorage`.
- `RpcForkDb` forks a live chain: it reads accounts, code and storage at a pinned block through a JSON-RPC endpoint (`eth_getBalance`, `eth_getTransactionCount`, `eth_getCode` and `eth_getStorageAt`), caches every value it reads, and keeps writes in a local overlay; nothing is sent to the chain. Pin a block by number or by hash; to replay a block's transactions, pin its parent. The node must serve state at that block, which for older blocks means an archive node. It sends its requests through the `HttpClient` you pass, so a custom `HttpMessageHandler` can add authentication, retries or a recording.

```csharp
using HttpClient client = new() { BaseAddress = new Uri("https://your-archive-node") };
NevmEngine engine = NevmEngine.Create(new NevmOptions { Spec = spec }, new RpcForkDb(client, blockNumber));
```

Neither source computes state or storage roots. Implement `IWorldStateScopeProvider` to run over your own storage.

## Tracing

`Call` and `Transact` take an optional `ITxTracer`, the tracer interface the client itself uses for `debug_trace*` and `trace_*`. Derive from `TxTracer` and turn on only what you need (`IsTracingActions` for call frames, `IsTracingInstructions` for every opcode, `IsTracingStorage`, `IsTracingLogs` and more); the VM skips the callbacks that are off.

## What it does not do

Nevm executes transactions, not blocks. There are no system contract calls (beacon roots, block-hash history, withdrawal and consolidation requests), no withdrawals or block rewards, no receipts or blooms, and no state, storage, transaction or receipt roots.

An engine is not thread-safe: use one per thread. Engines over separate state sources are independent, so threads can each run their own, but a state source must not be shared by engines that run at the same time.

## Samples

[tools/Nevm/samples](https://github.com/NethermindEth/nethermind/tree/master/tools/Nevm/samples) in the repository has runnable console apps: executing transactions, forking mainnet with `RpcForkDb` (offline, from a recording), tracing a call, and adding a custom precompile.

## Status

These are previews. The public API can still change between versions and isn't covered by package validation baselines yet.

## License

LGPL-3.0-only, like the rest of the Nethermind client. The assemblies ship as separate, replaceable packages (`Nethermind.Evm`, `Nethermind.Core` and the rest), so an application under another license can reference them.
