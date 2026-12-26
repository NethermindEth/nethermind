# Review instructions

Nethermind is an Ethereum execution client. A wrong result can split the node from the network, corrupt its database or stop it syncing.

## What Important means here

Mark a finding Important when the change can, on any supported network:

- accept an invalid block, transaction or payload, or reject a valid one
- change a state root, receipts root, gas amount, log or Engine API response from what the spec requires
- read or persist stale, missing or wrong state
- crash the node, stall sync, or let a peer or RPC caller exhaust memory or CPU

Rate by consequence, not by how rare the trigger is. A race, restart, reorg or unusual call order that leads to one of these is still Important.

A defect in old code counts as part of this change when the change adds a new caller, path or condition that reaches it. Rate it by consequence, not as pre-existing.

Style, naming, refactoring and missing-test suggestions are Nit at most. A bug fix that lacks the regression test AGENTS.md requires is a Nit too, but always report it and do not count it toward the Nit limit.

## Spend findings on correctness first

On a large pull request, review consensus, state, storage, sync and Engine API changes before anything else. Report distinct root causes; merge findings that share one. Report at most five Nits.

After finding one defect in a method, keep checking that method for a second, unrelated one. When there are more findings than fit, keep those a normal block, peer, restart or Engine API call can trigger, and drop performance and cleanup findings first.

## Always check

- **Every entry path.** When a change adds or moves a validation, limit or side effect, list all paths that carry the same data (RLP decoding, each Engine API version, JSON-RPC, P2P, block production). Report any path that skips it.
- **New fields and forks.** When a type gains a field or a fork gains a rule, check every version switch, activation check, encoder, decoder and hash that enumerates the existing ones. An older API version must reject newer fields.
- **Each version on its own.** When one version of an Engine API method changes, open every other version of that method, older and newer. Check that each accepts, rejects and applies the same parameters its spec lists. Do this for `newPayload`, `forkchoiceUpdated` and `getPayload` separately.
- **Spec match.** For protocol changes, compare order of checks, constants, boundaries and error results with the EIP or execution-specs, not with the pull request description.
- **Untrusted numbers.** For values from blocks, peers or RPC, check overflow, wrap-around, narrowing casts and size limits before allocation or arithmetic.
- **Delete, then recreate.** When accounts or storage are removed, follow the case where the same address comes back in the same transaction, the same block and a later block. Old slots must not be readable.
- **Revert and restore.** Every state mutation must be undone by a snapshot restore and by call-only or simulated execution. Report fast paths that bypass the journal.
- **Shared caches.** When a result is written to a cache that outlives the call, check both the read and the write side. A result computed under state overrides, simulation or a replaced dependency must not reach normal validation.
- **Equivalent paths agree.** Parallel and sequential execution, cached and uncached reads, flat and trie state, and block-access-list and normal processing must give the same result for the same block.
- **Repeated and already-known input.** Follow a request for a block that is already processed, cached or in progress. The response must be as complete as the first one.
- **Persisted versus in-memory height.** After a crash, restart or concurrent persist, stored state can be ahead of or behind the block tree. Check that code selecting a state, snapshot or header bounds it against both.
- **Values not set yet.** For each new call, check what its arguments hold right after startup, at genesis and after snap sync. Hashes, headers and pivots can still be null there.
- **Removed locks and guards.** When a change removes a lock, a synchronized attribute or a check, find what it protected and show that it is still protected.
- **New throws and stricter guards.** When a change adds a throw or tightens a condition, look for valid inputs that reach it, including null hashes, inlined trie nodes, genesis and empty collections.

## Evidence

Behavior claims need a `file:line` citation in the source and a concrete input or sequence that triggers the problem, not an inference from naming.

## Do not report

- Anything CI already enforces: formatting, analyzers, compile errors
- Little-endian assumptions
