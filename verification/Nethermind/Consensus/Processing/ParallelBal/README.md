# Parallel execution from a block access list (EIP-7928)

Proofs that Nethermind's parallel execution of a block from its block access list (BAL) gives the
same result as executing it in order, and rejects any block whose list differs from the one its
execution generates.

## How the code runs a block in parallel

`BlockProcessor.ParallelBlockValidationTransactionsExecutor` runs a block in parallel when
`BlockAccessListManager.ParallelExecutionEnabled` holds: Amsterdam (Glamsterdam), not genesis, `Blocks.ParallelExecution`
set, validating rather than building, the block carries a decoded list, and the world state has a
scope and a parent reader pool. Otherwise it runs the same steps in order.

Before execution, `BlockValidator.ValidateSuggestedBlock` has checked the list on its own: canonical
decoding, ordering and uniqueness, the size limit, every index at most `txCount + 1`, and the hash in
the header (the block access list checks proved of the spec in the EIP-7928 target). The proofs here
assume that.

A block is `txCount + 2` steps, one per access index: the system calls (beacon root, block hashes)
at 0, transaction `i` at `i + 1`, the withdrawals and requests at `txCount + 1`.

- **No speculation and no retry.** Each step runs once, on a `BlockAccessListBasedWorldState` at
  its index: a read takes the account's or slot's last change in the list before that index, or
  else the value in the parent state, through a snapshot of the parent. That state is the parent
  with the rows before the index applied, so a step needs nothing from the steps before it, and the
  workers run the transactions in any order (`ParallelUnbalancedWork.For`, largest gas limit first after a
  prefix in block order).
- **Undeclared accesses fail.** A read of an account or slot that the list does not name throws an
  `InvalidBlockLevelAccessListException`. That only adds failures: a step that succeeds read what
  it would have read from the state the steps before it left.
- **Writes are only recorded.** `BlockAccessListBasedWorldState` drops writes, and
  `TracedAccessWorldState` records what the step writes and reads into a row for its index.
- **The list is applied, not the outputs.** The first iteration of the parallel loop lays the whole
  suggested list over the shared state (`IWorldState.ApplyBal`): every field takes its last change
  in the list. No step's output reaches the state.
- **Validation compares each row.** `BlockAccessListManager.IncrementalValidation` waits for each
  transaction in block order, merges its row, and calls `ValidateBlockAccessList` at its index:
  the column-index fast path (`BlockAccessListValidationIndex.ChangesEqual`) or a slow path that
  names the account. It compares every balance, nonce, code and storage change at that index, and
  rejects a change the list leaves out, a change it adds, and an account the list does not name.
  The pre-execution row is compared first, and the post-execution row in `PrepareBlockAccessList`,
  followed by `ValidateStructuralEquivalence` for the account set and the storage reads of each
  account, and a gas budget for the reads.
- **What "equal rows" means.** The comparison is not literal equality of the generated slice. It
  tolerates a generated-only `SystemUser` entry with no changes at index 0
  (`IsToleratedGeneratedOnlyAccount`, `IsSystemUserReadAt0`), and checks storage reads per row only
  by a surplus budget, with exact equality of each account's reads at the end. The model's row is
  that normalised change set: the writes at the index, which are what `ApplyBal` uses.
- **A mismatch rejects the block.** A failed comparison or step throws an `InvalidBlockException`
  (`ParallelExecutionException` around a step's own); the block is invalid. There is no fallback to
  sequential execution on that path. The only sequential retry, `BlockAccessListSequentialRetryException`,
  belongs to BAL catch-up sync (`FinalizedBlockAccessListProcessor`), which applies a finalized list
  without executing it and re-executes when the state root differs.
- A frame transaction (EIP-8141) that failed on an undeclared access is re-run once with undeclared
  reads allowed (`RetryFrame`) only to choose the error; the block is rejected either way.
- The parallel path also checks the gas of each transaction and of the block (EIP-8037 inclusion,
  the gas limit). Those checks only add rejections, so they do not affect the theorems.

Shared state between workers (the parent reader pool, `PreBlockCaches`, the prewarmer, the per-row
slots and the validation index) is out of scope: the proofs assume each step sees the state above.
Threading and cache races are left to tests and race detection.

## What is proved

### The model (`Model.lean`)

A step is a function from a state to the state it leaves and the row it generated, or an error.
`run` is the specification's step and `work` is what a parallel worker runs.

- `parallel_sound`: if every step `k`, run on the parent state with the suggested rows before `k`
  applied, succeeds and generates exactly row `k`, then running the steps in order succeeds,
  generates exactly the suggested rows, and leaves the parent state with every row applied, which is
  the state the parallel path writes.
- `parallel_rejects_mismatch`: if running the steps in order generates rows other than the
  suggested ones, the parallel path rejects the block. `parallel_rejects_failure`: so it does when
  the ordered run fails.
- `parallel_iff_sequential`: when a worker runs the specification's step itself, the parallel path
  accepts exactly the rows the ordered run generates.

Hypotheses:

- `Records run apply`: applying the row a step generated to the state it ran on gives the state it
  left, where a state is what the list describes (balances, nonces, code, storage). `Compose.lean`
  proves it of EthLib's steps (below).
- `Refines work run`: a worker's step fails or agrees with the specification's. That is the
  undeclared-access check above; `parallel_iff_sequential` takes `work = run`, a list that names
  every access.

`addStep` is a witness for both: the state is a number and step `k` adds `k + 1`. Its three-step
block is accepted from 10 and leaves 16 as the ordered run does, and a changed row is rejected.

### Against EthLib (`Rebuild.lean`)

`applyBal_eq_stateTransition`: from Glamsterdam, for a block that EthLib's `stateTransition`
(`Execution/Blocks/Transition`) accepts, a suggested list equal to the one the block's body builds,
laid over the state before the block (`balanceAfter`, `nonceAfter`, `codeHashAfter`,
`storageAfter`), gives each balance, nonce, code hash and storage word of `stateTransition`'s state
after it. It is EthLib's `stateTransition_rebuild` with the list named by the equality the parallel
path establishes, and it carries that theorem's assumptions on the calls of the body
(`KeepsFollowable`, the wipes).

### The model on EthLib's steps (`Compose.lean`)

The model's state is a `View` (each balance, nonce, code hash and storage word) and its row a `Row`
(the new value of each field an index changed). `Trace` names the body of EthLib's `applyBody` run at
the end of each position: the system calls at 0, transaction `i` at `i + 1`, the withdrawals and
requests at `n + 1`. Each of its fields is an equation of an EthLib step function, so it is the run,
not a free choice. A position's row is what EthLib's `AccessListBuilder` recorded at its index.

- `Trace.records`: `Records` holds for each position. The row, applied to the view of the block
  state the position began from, gives the view of the state it left.
- `parallel_eq_stateTransition`: from Glamsterdam, for a block that `stateTransition` accepts, the
  parallel path, each step run on the parent with the rows before it applied, accepts the rows
  EthLib's run records. Any rows it accepts are those rows, and laying them over the parent gives the
  state `stateTransition` returns. It is `parallel_sound` (through `parallel_iff_sequential`) on
  EthLib's steps.

`Records` does not hold of every call. It needs the hypothesis `stateTransition_rebuild` needs: each
call of the body keeps a property `P` and is `Followable` where a predicate `W` allows its storage
wipes (`KeepsFollowable`), the state before the block has `P`, and `W` allows every wipe of the body.
`Followable` asks three things of a call. It ran on the block state, and each code it wrote has its
account's code hash. A storage key it did not write keeps its word. The last excludes a call that
wipes storage the list cannot show: deleting an empty account that holds storage, or creating at an
address with nonce 0 and no code but with storage. EIP-7610 makes such a creation fail, but EthLib
does not prove that, so it stays a hypothesis. `followable_ofBlock` is a witness: a call that writes
nothing is `Followable`.

Two more limits. A `View` reads a missing account as the empty account, so the composition says
nothing about whether an account exists. A worker's step is EthLib's step at the state EthLib's run
reaches. That it computes the same row from a different state with the same view is EthLib's
`AccessListAgrees` and is not composed here.

`#print axioms` for every theorem: `propext`, `Classical.choice`, `Quot.sound`, as the CI audit
checks.

## Not covered

- The model's step is abstract. That each step of Nethermind's EVM, run on a
  `BlockAccessListBasedWorldState`, computes EthLib's step belongs to the interpreter, transaction
  processor and block processing proofs.
- The model compares rows as values. That the comparison code compares every lane needs the
  validation methods extracted, and `leancil blockers` at the LeanCIL pin admits none of them.

The capability column names the LeanCIL items it waits for: a, interface and virtual dispatch through
assumed contracts; b, BCL collections; d, referenced assemblies (static initialisation, `UInt256`);
i, `Nullable<T>`, the `Bytes20` layout, field addresses and `in` references; exceptions as control
flow. **New** marks a blocker not yet on that list.

| Methods | Role on the theorem's path | Blocked on | LeanCIL capability |
| --- | --- | --- | --- |
| `ReadOnlyAccountChanges.TryGetLast{Balance,Nonce,Code}ChangeBefore`, `ReadOnlySlotChanges.TryGetLastBefore`; `BlockAccessListBasedWorldState.GetBalance`, `GetNonce`, `GetCodeHash`, `Get` | the state a step sees, `prefixState` | `MemoryExtensions.BinarySearch` over a span with a comparer struct; generic method instantiations (`TryGetLastBefore<T>`); `UInt256` layout; `ref readonly` returns; `FrozenDictionary`, `Dictionary` fields; `Nullable<T>`; the parent reader interface | **new**: span `BinarySearch`; **new**: closed generic method calls; d (`UInt256`); i (`Nullable<T>`, `in`/`ref readonly`); b; a |
| `BlockAccessListValidationIndex.ChangesEqual`, `LaneStore.ChangesAtRowEqualForOrdinal`, `FindStructuralMismatch` | the row comparison (fast path) | `SpanExtensions.SliceEqual<T>` (generic call); array fields of a class (`int[]`, the lanes); `Nullable<T>` fields; the address of a class field; `UInt256` layout; `Vector<T>` | **new**: closed generic method calls; **new**: array-typed class fields; i; d |
| `GeneratedAccountChanges.ChangesAtIndexEqual`, `HasNoChangesAtIndex`; `ReadOnlyAccountChanges.HasNoChangesAtIndex` | the row comparison (slow path) | `List<T>`, `HashSet<T>`, `CollectionsMarshal.AsSpan`, `BinarySearch`; `Nullable<T>` | b; i; **new**: span `BinarySearch` |
| `BlockAccessListManager.ValidateBlockAccessList`, `TryFastPath`, `SlowPathFromColumnIndex`, `SlowPathFromGeneratedBlockAccessList`, `ValidateStructuralEquivalence`, `ValidateGeneratedStructuralEquivalence`, `PrepareBlockAccessList`, `IncrementalValidation`, `RegisterGeneratedSlice` | ordering of the comparisons, rejection | all of the above, plus `Dictionary`/`HashSet` enumeration, the `Action<T>` delegate, `Volatile`/`Interlocked`, the class's static constructor, throwing `InvalidBlockLevelAccessListException` | a, b, d, i; exceptions; **new**: delegates; threading primitives (out of scope) |
| `IsSystemContract`, `IsToleratedGeneratedOnlyAccount`, `IsSystemUserReadAt0`, `HasStateChanges`, `HasRequiredReadAccountMissing`, `ThrowIfStorageReadBudgetExceeded`, `CheckPerTxInclusion` | the account set, read budget and gas checks | `Address` equality (`Bytes20`, field address, `in` byte reference, static initialisation in Core); `Nullable<T>` fields; `HashSet<T>`; static constructor; exception constructors | i; d; b; exceptions |

So the comparison that feeds `ParallelAccepts`, and the reads that define `prefixState`, are
modelled, not extracted.
