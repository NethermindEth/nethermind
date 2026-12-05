/*
 * SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
 * SPDX-License-Identifier: LGPL-3.0-only
 *
 * nevm: the Nethermind EVM as a C library.
 *
 * Runs Ethereum transactions with the Nethermind transaction processor over an in-memory state or over a state that
 * the host serves through callbacks. It does no block processing: no system contracts, withdrawals, receipts or roots.
 *
 * Linking: link libnevm dynamically (libnevm.so, libnevm.dylib or libnevm.dll; on Windows the import library
 * libnevm.lib is in the native build output, artifacts/obj/Nevm.Native/release_<rid>/native, not the publish
 * directory) and ship it in one directory with the files published next to it: the native libraries of the
 * precompiles and kzg_trusted_setup.txt. libnevm finds them in its own directory, wherever the host process lives.
 * The library is built from src/Nethermind/Nevm.Native:
 *     dotnet publish src/Nethermind/Nevm.Native -c release -r <rid> -p:PublishAot=true
 * for linux-x64, linux-arm64, osx-x64, osx-arm64, win-x64 or win-arm64, on a host of that operating system.
 *
 * Conventions:
 * - Every function except nevm_abi_version and nevm_last_error returns a nevm_status. On anything but NEVM_OK,
 *   nevm_last_error() describes the failure, and output parameters are zeroed (handles set to NULL) when they could
 *   be written.
 * - The last error belongs to the calling thread, and any later library call on that thread may replace it, including
 *   one a callback makes. Read it right after the failing call returns, before any other nevm call on the thread.
 * - No function lets an error escape in any other way: a failure inside the library, or in a host callback, is
 *   reported as a status. Hosts must treat a nevm_status or nevm_exec_status value they do not know as a failure:
 *   later versions may add values.
 * - Integers wider than 64 bits (balances, values, fees, storage keys and values) are 32-byte big-endian buffers.
 *   Addresses are 20 bytes, hashes 32 bytes.
 * - A pointer parameter must be non-NULL unless documented otherwise. A NULL pointer with a non-zero length, or a
 *   NULL required pointer, is rejected with NEVM_ERROR_INVALID_ARGUMENT. Any other invalid pointer is undefined
 *   behaviour, as in C.
 * - Input buffers are read during the call only: the library copies what it keeps and never holds a host pointer
 *   after the call returns, except the callbacks and context pointers given to nevm_create.
 * - Handles (nevm_engine, nevm_result) are opaque values, not addresses. A handle that was never returned, or was
 *   already destroyed or freed, is rejected with NEVM_ERROR_INVALID_HANDLE; handles are never reused.
 *
 * Threads: an engine runs one call at a time. A call on an engine that is already running one (on another thread,
 * or from inside one of its own callbacks) fails with NEVM_ERROR_BUSY instead of corrupting it; use one engine per
 * thread. Different engines are independent and may run concurrently. Results may be read and freed on any thread.
 *
 * Process: libnevm carries the .NET NativeAOT runtime, which starts at the first call to any nevm function, stays
 * until the process exits (do not dlclose it), runs its own threads (garbage collector, finalizer), and changes
 * process-wide state. On Linux it sets SIGPIPE to SIG_IGN, and installs handlers for SIGSEGV and SIGFPE (to turn
 * faults in managed code into exceptions) and for SIGRTMIN (to suspend threads for the garbage collector); they pass
 * signals they do not own to the handlers installed before them, so a host that installs handlers for these signals
 * afterwards must do the same. macOS and Windows have the equivalent handlers of the runtime on those systems.
 *
 * ABI versioning: NEVM_ABI_VERSION changes whenever a declaration in this header changes incompatibly. Compare it
 * with nevm_abi_version() before any other call.
 */

#ifndef NEVM_H
#define NEVM_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#define NEVM_API __declspec(dllimport)
#else
#define NEVM_API
#endif

#define NEVM_ABI_VERSION 2u

/* The largest nevm_options.code_cache_size. */
#define NEVM_MAX_CODE_CACHE_SIZE 134217728u

/* Status of a library call: one of the NEVM_OK and NEVM_ERROR_* values. A fixed-width integer rather than an enum,
 * so that its size is the same with every compiler. */
typedef int32_t nevm_status;

#define NEVM_OK 0
/* A NULL or out-of-range argument, an unknown fork name or flag, a non-zero reserved field, or a malformed callback
 * reply. */
#define NEVM_ERROR_INVALID_ARGUMENT 1
/* The engine or result handle is unknown, destroyed or freed. */
#define NEVM_ERROR_INVALID_HANDLE 2
/* The engine is already running a call. */
#define NEVM_ERROR_BUSY 3
/* A host callback returned an error, or a reply the library rejected; the call was abandoned. */
#define NEVM_ERROR_CALLBACK 4
/* An unexpected failure inside the library. */
#define NEVM_ERROR_INTERNAL 5
/* A native library that the precompiles need cannot be loaded (nevm_create checks those of the fork; a call can still
 * meet one, such as c-kzg). The message names the libraries; nothing changed. Ship the files published next to
 * libnevm with it. */
#define NEVM_ERROR_NATIVE_LIBRARY 6

/* How an executed transaction ended (nevm_result_info.status): one of the NEVM_EXEC_* values. Later versions may add
 * values; treat an unknown one as a failure. */
typedef int32_t nevm_exec_status;

/* Ran to completion. */
#define NEVM_EXEC_SUCCESS 0
/* The top-level frame executed REVERT: state changes discarded, gas charged, output is the revert data. */
#define NEVM_EXEC_REVERT 1
/* Halted exceptionally (out of gas, invalid opcode, ...): state changes discarded, all gas charged. */
#define NEVM_EXEC_HALT 2
/* Rejected before execution (wrong nonce, unaffordable fee, ...): nothing ran, nothing was charged. */
#define NEVM_EXEC_INVALID 3

typedef struct nevm_engine nevm_engine;
typedef struct nevm_result nevm_result;

/* An account as the state holds it. */
typedef struct nevm_account {
    uint64_t nonce;
    uint8_t balance[32];
    /* Keccak-256 of the code. All zeros, or the hash of empty input, means no code. */
    uint8_t code_hash[32];
} nevm_account;

/*
 * Host state callbacks: the engine reads accounts, storage and code through them, and keeps its own writes
 * (nevm_transact, nevm_set_*) in an overlay inside the engine that later reads see first. Nothing is written back
 * through the callbacks, and nothing read through them is cached across calls except code, which is keyed by its hash.
 * All three callbacks are required: nevm_create rejects a NULL one. (Only nevm_options.block_hash is optional.)
 *
 * Every callback receives the ctx given in nevm_state_callbacks. Pointer arguments are valid only until the callback
 * returns. A callback must not call into the library with the same engine (that fails with NEVM_ERROR_BUSY); any
 * library call it makes replaces the thread's last error. Returning an error abandons the transaction: the nevm_call
 * or nevm_transact that triggered the callback returns NEVM_ERROR_CALLBACK and changes nothing.
 */

/* Fills *account and returns 1 if the account exists, returns 0 if it does not, and any other value on error.
 * *account is zeroed before the call. */
typedef int32_t (*nevm_get_account_fn)(void *ctx, const uint8_t address[20], nevm_account *account);

/* Writes the value of a storage slot to value, zeroed before the call (leave it for an unset slot), and returns 0;
 * any other value is an error. */
typedef int32_t (*nevm_get_storage_fn)(void *ctx, const uint8_t address[20], const uint8_t key[32], uint8_t value[32]);

/* Sets *code and *code_len to the code whose Keccak-256 is code_hash and returns 0; any other value is an error.
 * The library asks only for code that an account has, so it must be known: leaving *code_len 0 (both are zeroed
 * before the call) is reported as NEVM_ERROR_CALLBACK. The memory must stay valid until the callback returns; the
 * library copies it before using it. At most 16 MiB, and the code must hash to code_hash (see nevm_keccak256). */
typedef int32_t (*nevm_get_code_fn)(void *ctx, const uint8_t code_hash[32], const uint8_t **code, size_t *code_len);

typedef struct nevm_state_callbacks {
    /* Passed to every callback; never dereferenced by the library. */
    void *ctx;
    nevm_get_account_fn get_account;
    nevm_get_storage_fn get_storage;
    nevm_get_code_fn get_code;
} nevm_state_callbacks;

/* Writes the hash of block `number` to hash and returns 1, returns 0 when it is unknown (BLOCKHASH then reads zero),
 * and any other value on error. Called only for the 256 blocks before the current one. */
typedef int32_t (*nevm_block_hash_fn)(void *ctx, uint64_t number, uint8_t hash[32]);

/* Chain configuration, fixed for the life of an engine. */
typedef struct nevm_options {
    /* NUL-terminated fork name such as "Cancun", "Prague" or "Osaka", at most 63 bytes; NULL for the latest fork
     * active on Ethereum mainnet. */
    const char *fork;
    /* The chain id returned by CHAINID (1 for Ethereum mainnet). */
    uint64_t chain_id;
    /* Analysed contracts kept by code hash; 0 for the default of 1024, at most NEVM_MAX_CODE_CACHE_SIZE. */
    uint64_t code_cache_size;
    /* Serves BLOCKHASH; optional: NULL reads every block hash as zero. Forks with EIP-7709 read the EIP-2935 history
     * contract from the state instead. */
    nevm_block_hash_fn block_hash;
    /* Passed to block_hash; never dereferenced by the library. */
    void *block_hash_ctx;
    /* NEVM_OPTION_* bits; any other bit is rejected. 0 for the defaults. */
    uint64_t flags;
    /* Room for later options; must be zero. */
    uint64_t reserved[4];
} nevm_options;

/* nevm_options.flags */
/* nevm_transact skips the stateless rules a node applies to a transaction (see nevm_transact). */
#define NEVM_OPTION_SKIP_TX_VALIDATION 0x1u

/* The block environment of the following transactions. Every field is used as given. */
typedef struct nevm_block {
    uint64_t number;
    /* Seconds since the Unix epoch. */
    uint64_t timestamp;
    /* Caps the gas limit of a transaction. */
    uint64_t gas_limit;
    /* The beacon chain slot returned by SLOTNUM (EIP-7843). */
    uint64_t slot_number;
    /* EIP-1559 base fee per gas, in wei. */
    uint8_t base_fee[32];
    /* PREVRANDAO (DIFFICULTY before the merge). */
    uint8_t prev_randao[32];
    /* EIP-4844 base fee per blob gas, in wei. */
    uint8_t blob_base_fee[32];
    uint8_t coinbase[20];
} nevm_block;

/* nevm_tx.flags */
/* A contract creation: data is the init code and `to` is ignored. */
#define NEVM_TX_CREATE 0x1u
/* An EIP-1559 transaction: max_fee_per_gas is the fee cap and gas_price the priority fee. Otherwise legacy. */
#define NEVM_TX_EIP1559 0x2u

/* An unsigned transaction. The signature is not checked; the sender is taken as given. */
typedef struct nevm_tx {
    /* Call data, or the init code of a creation; may be NULL when data_len is 0. Copied during the call. */
    const uint8_t *data;
    size_t data_len;
    uint64_t nonce;
    uint64_t gas_limit;
    uint8_t sender[20];
    uint8_t to[20];
    /* Wei transferred to the recipient. */
    uint8_t value[32];
    /* Legacy gas price, or the EIP-1559 max priority fee per gas, in wei. */
    uint8_t gas_price[32];
    /* EIP-1559 max fee per gas in wei; ignored without NEVM_TX_EIP1559. */
    uint8_t max_fee_per_gas[32];
    /* NEVM_TX_* bits; any other bit is rejected. */
    uint32_t flags;
} nevm_tx;

/* The outcome of a transaction. Every pointer is owned by the result and valid until nevm_free(result). */
typedef struct nevm_result_info {
    /* Return data, revert data, or the deployed code of a successful creation; NULL when output_len is 0. */
    const uint8_t *output;
    size_t output_len;
    /* NUL-terminated UTF-8 reason the transaction did not succeed; NULL when it did. */
    const char *error;
    /* Gas charged to the sender after refunds and the EIP-7623 floor, as a receipt reports it. */
    uint64_t gas_used;
    /* The refund applied to gas_used. */
    uint64_t gas_refunded;
    /* Logs emitted; 0 unless the transaction succeeded. Read them with nevm_result_log. */
    size_t log_count;
    nevm_exec_status status;
    /* 1 when created_address holds the address of the contract a successful creation deployed, 0 otherwise. */
    int32_t has_created_address;
    uint8_t created_address[20];
} nevm_result_info;

/* A log. Every pointer is owned by the result and valid until nevm_free(result). */
typedef struct nevm_log {
    /* topic_count topics of 32 bytes each, back to back; NULL when topic_count is 0. */
    const uint8_t *topics;
    size_t topic_count;
    /* NULL when data_len is 0. */
    const uint8_t *data;
    size_t data_len;
    uint8_t address[20];
} nevm_log;

/* The NEVM_ABI_VERSION the library was built with. */
NEVM_API uint32_t nevm_abi_version(void);

/* Describes the last failed call on the calling thread, as NUL-terminated UTF-8; NULL if none failed yet. Owned by
 * the library; valid until the next library call on the same thread, which may replace it. */
NEVM_API const char *nevm_last_error(void);

/* Creates an engine. options may be NULL for the defaults (chain id 1, latest mainnet fork, transactions validated).
 * callbacks NULL gives an empty in-memory state; otherwise all three callbacks are required, the struct is copied,
 * and the functions and ctx must stay valid until nevm_destroy. On success *engine is a handle to release with
 * nevm_destroy. Returns NEVM_ERROR_NATIVE_LIBRARY when a native library the fork's precompiles need cannot be loaded. */
NEVM_API nevm_status nevm_create(const nevm_options *options, const nevm_state_callbacks *callbacks, nevm_engine **engine);

/* Destroys an engine; its handle is invalid afterwards. Results it returned stay valid. NULL is a no-op.
 * Returns NEVM_ERROR_BUSY, and destroys nothing, while a call is running on the engine: when called from one of the
 * engine's own callbacks, or (against the threading rules above) during a call on another thread. */
NEVM_API nevm_status nevm_destroy(nevm_engine *engine);

/* Sets the block environment of the following transactions. A new engine runs in block 1 at timestamp 1 with a
 * gas limit of 60,000,000, a zero base fee, prevrandao and coinbase, a blob base fee of 1 and slot 0. */
NEVM_API nevm_status nevm_set_block(nevm_engine *engine, const nevm_block *block);

/* Set the state directly. On a callback engine they write to its overlay. */

/* Sets the balance and nonce of an account, creating it if it does not exist. */
NEVM_API nevm_status nevm_set_account(nevm_engine *engine, const uint8_t address[20], const uint8_t balance[32], uint64_t nonce);
/* Sets the code of an account, creating it if it does not exist; code may be NULL when code_len is 0. */
NEVM_API nevm_status nevm_set_code(nevm_engine *engine, const uint8_t address[20], const uint8_t *code, size_t code_len);
/* Sets a storage slot, creating the account if it does not exist; a zero value clears the slot. */
NEVM_API nevm_status nevm_set_storage(nevm_engine *engine, const uint8_t address[20], const uint8_t key[32], const uint8_t value[32]);

/* Read the state as the engine sees it: on a callback engine, the overlay, then the callbacks. */

/* Fills *account and sets *exists to 1 if the account exists; zeroes *account and sets *exists to 0 if not. */
NEVM_API nevm_status nevm_get_account(nevm_engine *engine, const uint8_t address[20], nevm_account *account, int32_t *exists);
/* Writes the value of a storage slot (zero when unset) to value. */
NEVM_API nevm_status nevm_get_storage(nevm_engine *engine, const uint8_t address[20], const uint8_t key[32], uint8_t value[32]);

/* Runs a transaction and discards its state changes, as eth_call does: the nonce is not checked, and a transaction
 * whose fee fields are all zero pays no gas. On NEVM_OK, *result is a handle to release with nevm_free; how the
 * transaction ended, including being rejected, is in the result. Returns NEVM_ERROR_NATIVE_LIBRARY when a precompile
 * it runs cannot load its native library. */
NEVM_API nevm_status nevm_call(nevm_engine *engine, const nevm_tx *tx, nevm_result **result);

/* Runs a transaction and writes its state changes, including fees, to the state (the overlay on a callback engine).
 * Unless the engine was created with NEVM_OPTION_SKIP_TX_VALIDATION, the transaction first meets the stateless
 * rules a node applies: chain id (an unsigned transaction is taken to be for the engine's chain), a priority fee
 * above the fee cap, the EIP-7825 gas limit cap, intrinsic gas and the like. Then it is validated as in a block:
 * nonce, balance, fee caps against the base fee and gas limit against the block's. A transaction that fails either is
 * NEVM_EXEC_INVALID in the result, with the reason in its error. Results as for nevm_call. */
NEVM_API nevm_status nevm_transact(nevm_engine *engine, const nevm_tx *tx, nevm_result **result);

/* Fills *info. Its pointers are owned by the result and valid until nevm_free(result). */
NEVM_API nevm_status nevm_result_get(const nevm_result *result, nevm_result_info *info);

/* Fills *log with log `index`, below nevm_result_info.log_count. Its pointers are owned by the result and valid
 * until nevm_free(result). */
NEVM_API nevm_status nevm_result_log(const nevm_result *result, size_t index, nevm_log *log);

/* Frees a result and everything its accessors returned; its handle is invalid afterwards. NULL is a no-op. */
NEVM_API nevm_status nevm_free(nevm_result *result);

/* Writes the Keccak-256 of data[0..len) to hash, as code hashes are computed; data may be NULL when len is 0. */
NEVM_API nevm_status nevm_keccak256(const uint8_t *data, size_t len, uint8_t hash[32]);

#ifdef __cplusplus
}
#endif

#endif /* NEVM_H */
