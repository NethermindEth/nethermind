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

`Transact` commits the state changes to the `db`; `Call` runs the same transaction and throws the changes away, which is what you want for `eth_call`-style reads. `ExecutionResult` carries the status, gas used and refunded, return data, logs, the created contract address and an error string when the transaction reverts or fails.

`NevmOptions` fixes the chain id, the fork (`NevmOptions.GetFork("Prague")` parses a fork name), the code cache size, a `BLOCKHASH` callback and any extra precompiles for the life of the engine. Block fields (number, timestamp, gas limit, base fee, `PREVRANDAO`, coinbase, blob base fee) live on `NevmBlock` and can change between transactions. To run against your own state, implement `IWorldStateScopeProvider` instead of using `InMemoryDb`.

## Status

These are previews. The public API can still change between versions and isn't covered by package validation baselines yet.

## License

LGPL-3.0-only, like the rest of the Nethermind client. The assemblies ship as separate, replaceable packages (`Nethermind.Evm`, `Nethermind.Core` and the rest), so an application under another license can reference them.
