/*
 * SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
 * SPDX-License-Identifier: LGPL-3.0-only
 *
 * Smoke test of the nevm C ABI: runs a transfer, the compute-loop workload and precompiles with exact gas, over the
 * in-memory state and over host callbacks, checks transaction validation, then checks that bad arguments, bad handles
 * and failing callbacks are reported as status codes. Exits non-zero on any mismatch.
 *
 * Usage: smoke [all | missing-libraries | missing-kzg]. The last two expect a libnevm copied without its native
 * libraries, or without c-kzg only, and check that their absence is reported as NEVM_ERROR_NATIVE_LIBRARY.
 */

#include "nevm.h"

#include <stddef.h>
#include <stdio.h>
#include <string.h>

/* The layout every binding must mirror, on 64-bit targets (LP64 and LLP64 alike). */
#define SIZE_ON_64_BIT(type, size) _Static_assert(sizeof(void *) != 8 || sizeof(type) == (size), #type " size")
#define OFFSET_ON_64_BIT(type, field, offset) \
    _Static_assert(sizeof(void *) != 8 || offsetof(type, field) == (offset), #type "." #field " offset")
SIZE_ON_64_BIT(nevm_account, 72);
SIZE_ON_64_BIT(nevm_state_callbacks, 32);
SIZE_ON_64_BIT(nevm_options, 80);
OFFSET_ON_64_BIT(nevm_options, flags, 40);
OFFSET_ON_64_BIT(nevm_options, reserved, 48);
SIZE_ON_64_BIT(nevm_block, 152);
OFFSET_ON_64_BIT(nevm_block, coinbase, 128);
SIZE_ON_64_BIT(nevm_tx, 176);
OFFSET_ON_64_BIT(nevm_tx, flags, 168);
SIZE_ON_64_BIT(nevm_result_info, 80);
OFFSET_ON_64_BIT(nevm_result_info, created_address, 56);
SIZE_ON_64_BIT(nevm_log, 56);
_Static_assert(sizeof(nevm_status) == 4 && sizeof(nevm_exec_status) == 4, "status size");

static int failures;

#define CHECK(cond, ...)                                                    \
    do {                                                                    \
        if (!(cond)) {                                                      \
            failures++;                                                     \
            fprintf(stderr, "FAIL %s:%d: ", __FILE__, __LINE__);            \
            fprintf(stderr, __VA_ARGS__);                                   \
            fprintf(stderr, "\n");                                          \
        }                                                                   \
    } while (0)

/* Checks the status of a call; on a mismatch prints what nevm_last_error says. */
#define EXPECT(call, expected)                                                                          \
    do {                                                                                                \
        nevm_status status_ = (call);                                                                   \
        if (status_ != (expected)) {                                                                    \
            const char *error_ = nevm_last_error();                                                     \
            CHECK(0, "%s returned %d, expected %d (%s)", #call, status_, expected, error_ ? error_ : ""); \
        }                                                                                               \
    } while (0)

#define CALL_GAS_LIMIT 16000000u
#define TRANSFER_GAS 21000u
#define COMPUTE_LOOP_GAS 13021003u
#define BN254_ADD_GAS 22280u

static const uint8_t SENDER[20] = {[17] = 0x0a, [18] = 0x11, [19] = 0xce};
static const uint8_t RECIPIENT[20] = {[18] = 0x0b, [19] = 0x0b};
static const uint8_t LOOP[20] = {[18] = 0xc0, [19] = 0xde};
static const uint8_t LOGGER[20] = {[18] = 0x10, [19] = 0x65};
static const uint8_t SLOADER[20] = {[18] = 0x51, [19] = 0x06};
static const uint8_t HASHER[20] = {[18] = 0xb1, [19] = 0x0c};
static const uint8_t BN254_ADD[20] = {[19] = 0x06};
static const uint8_t POINT_EVALUATION[20] = {[19] = 0x0a};

/* 500k iterations of JUMPDEST PUSH1 1 SWAP1 SUB DUP1 PUSH1 4 JUMPI (26 gas each), as Nevm.Spike runs it. */
static const uint8_t LOOP_CODE[] = {0x62, 0x07, 0xa1, 0x20, 0x5b, 0x60, 0x01, 0x90, 0x03, 0x80, 0x60, 0x04, 0x57, 0x00};
/* mstore(0, 42); log1(0, 32, 0xff); return(0, 32) */
static const uint8_t LOGGER_CODE[] = {0x60, 0x2a, 0x60, 0x00, 0x52, 0x60, 0xff, 0x60, 0x20, 0x60,
                                      0x00, 0xa1, 0x60, 0x20, 0x60, 0x00, 0xf3};
/* mstore(0, sload(0)); return(0, 32) */
static const uint8_t SLOADER_CODE[] = {0x60, 0x00, 0x54, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3};
/* mstore(0, blockhash(0)); return(0, 32) */
static const uint8_t HASHER_CODE[] = {0x60, 0x00, 0x40, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3};

static const uint64_t ETHER = 1000000000000000000ull;

static void word_from_u64(uint8_t word[32], uint64_t value) {
    memset(word, 0, 32);
    for (int i = 0; i < 8; i++) word[31 - i] = (uint8_t)(value >> (8 * i));
}

static int word_is_u64(const uint8_t word[32], uint64_t value) {
    uint8_t expected[32];
    word_from_u64(expected, value);
    return memcmp(word, expected, 32) == 0;
}

static nevm_options osaka(void) {
    nevm_options options = {.fork = "Osaka", .chain_id = 1};
    return options;
}

static void set_block(nevm_engine *engine) {
    nevm_block block = {.number = 1, .timestamp = 12, .gas_limit = 60000000};
    word_from_u64(block.blob_base_fee, 1);
    EXPECT(nevm_set_block(engine, &block), NEVM_OK);
}

static nevm_tx call_tx(const uint8_t to[20], const uint8_t *data, size_t data_len) {
    nevm_tx tx = {.data = data, .data_len = data_len, .gas_limit = CALL_GAS_LIMIT};
    memcpy(tx.sender, SENDER, 20);
    memcpy(tx.to, to, 20);
    return tx;
}

static nevm_tx transfer_tx(uint64_t nonce) {
    nevm_tx tx = call_tx(RECIPIENT, NULL, 0);
    tx.nonce = nonce;
    tx.gas_limit = TRANSFER_GAS;
    word_from_u64(tx.value, ETHER);
    return tx;
}

/* A valid point evaluation: the zero polynomial is zero at zero, with the point at infinity as commitment and proof. */
static nevm_tx point_evaluation_tx(void) {
    /* 0x01 ++ sha256(commitment)[1..32] */
    static const uint8_t versioned_hash[32] = {0x01, 0x06, 0x57, 0xf3, 0x75, 0x54, 0xc7, 0x81, 0x40, 0x2a, 0x22,
                                               0x91, 0x7d, 0xee, 0x2f, 0x75, 0xde, 0xf7, 0xab, 0x96, 0x6d, 0x7b,
                                               0x77, 0x09, 0x05, 0x39, 0x8e, 0xba, 0x3c, 0x44, 0x40, 0x14};
    static uint8_t input[192];
    memcpy(input, versioned_hash, 32);
    input[96] = 0xc0;  /* commitment */
    input[144] = 0xc0; /* proof */
    return call_tx(POINT_EVALUATION, input, sizeof input);
}

/* Runs tx and checks that it succeeded with the expected gas (any when expect_gas is 0); returns the result. */
static nevm_result *run(nevm_engine *engine, const char *name, const nevm_tx *tx, int commit, uint64_t expect_gas,
                        nevm_result_info *info) {
    nevm_result *result = NULL;
    nevm_status status = commit ? nevm_transact(engine, tx, &result) : nevm_call(engine, tx, &result);
    if (status != NEVM_OK) {
        CHECK(0, "%s: status %d (%s)", name, status, nevm_last_error());
        return NULL;
    }
    EXPECT(nevm_result_get(result, info), NEVM_OK);
    CHECK(info->status == NEVM_EXEC_SUCCESS, "%s: exec status %d (%s)", name, info->status,
          info->error ? info->error : "");
    CHECK(expect_gas == 0 || info->gas_used == expect_gas, "%s: gas %llu, expected %llu", name,
          (unsigned long long)info->gas_used, (unsigned long long)expect_gas);
    printf("%-22s gas=%10llu %s\n", name, (unsigned long long)info->gas_used,
           info->status == NEVM_EXEC_SUCCESS ? "ok" : "MISMATCH");
    return result;
}

/* Transfer, compute-loop and the BN254 ADD precompile, which loads a native library published next to libnevm. */
static void run_workloads(nevm_engine *engine, const char *label) {
    char name[64];
    nevm_result_info info;
    nevm_account account;
    int32_t exists;

    nevm_tx transfer = transfer_tx(0);
    snprintf(name, sizeof name, "%s transfer", label);
    EXPECT(nevm_free(run(engine, name, &transfer, 1, TRANSFER_GAS, &info)), NEVM_OK);
    EXPECT(nevm_get_account(engine, RECIPIENT, &account, &exists), NEVM_OK);
    CHECK(exists == 1 && word_is_u64(account.balance, ETHER), "%s: recipient balance after the transfer", label);
    EXPECT(nevm_get_account(engine, SENDER, &account, &exists), NEVM_OK);
    CHECK(exists == 1 && account.nonce == 1 && word_is_u64(account.balance, 9 * ETHER), "%s: sender after the transfer",
          label);

    nevm_tx loop = call_tx(LOOP, NULL, 0);
    snprintf(name, sizeof name, "%s compute-loop", label);
    EXPECT(nevm_free(run(engine, name, &loop, 0, COMPUTE_LOOP_GAS, &info)), NEVM_OK);

    static const uint8_t points[128];
    static const uint8_t infinity[64];
    nevm_tx add = call_tx(BN254_ADD, points, sizeof points);
    snprintf(name, sizeof name, "%s bn254-add", label);
    nevm_result *result = run(engine, name, &add, 0, BN254_ADD_GAS, &info);
    CHECK(info.output_len == 64 && memcmp(info.output, infinity, 64) == 0, "%s: bn254-add output", label);
    EXPECT(nevm_free(result), NEVM_OK);
}

static void in_memory_engine(void) {
    nevm_options options = osaka();
    nevm_engine *engine = NULL;
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_OK);
    set_block(engine);
    uint8_t balance[32];
    word_from_u64(balance, 10 * ETHER);
    EXPECT(nevm_set_account(engine, SENDER, balance, 0), NEVM_OK);
    EXPECT(nevm_set_code(engine, LOOP, LOOP_CODE, sizeof LOOP_CODE), NEVM_OK);
    EXPECT(nevm_set_code(engine, LOGGER, LOGGER_CODE, sizeof LOGGER_CODE), NEVM_OK);
    run_workloads(engine, "memory");

    /* Logs and output through the result accessors. */
    nevm_result_info info;
    nevm_tx tx = call_tx(LOGGER, NULL, 0);
    nevm_result *result = run(engine, "memory log", &tx, 0, 0, &info);
    CHECK(info.output_len == 32 && info.output[31] == 0x2a, "log: output");
    CHECK(info.log_count == 1, "log: %zu logs", info.log_count);
    nevm_log log;
    EXPECT(nevm_result_log(result, 0, &log), NEVM_OK);
    CHECK(memcmp(log.address, LOGGER, 20) == 0, "log: address");
    CHECK(log.topic_count == 1 && log.topics[31] == 0xff, "log: topic");
    CHECK(log.data_len == 32 && log.data[31] == 0x2a, "log: data");
    EXPECT(nevm_result_log(result, 1, &log), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_free(result), NEVM_OK);

    /* Storage through the setters and getters. */
    uint8_t key[32], value[32], read[32];
    word_from_u64(key, 0);
    word_from_u64(value, 7);
    EXPECT(nevm_set_code(engine, SLOADER, SLOADER_CODE, sizeof SLOADER_CODE), NEVM_OK);
    EXPECT(nevm_set_storage(engine, SLOADER, key, value), NEVM_OK);
    EXPECT(nevm_get_storage(engine, SLOADER, key, read), NEVM_OK);
    CHECK(memcmp(read, value, 32) == 0, "get_storage");
    tx = call_tx(SLOADER, NULL, 0);
    result = run(engine, "memory sload", &tx, 0, 0, &info);
    CHECK(info.output_len == 32 && memcmp(info.output, value, 32) == 0, "sload: output");
    EXPECT(nevm_free(result), NEVM_OK);

    /* The point evaluation precompile, which loads c-kzg and the trusted setup published next to libnevm; it returns
     * FIELD_ELEMENTS_PER_BLOB (4096) and the BLS modulus. */
    nevm_tx kzg = point_evaluation_tx();
    result = run(engine, "memory point-eval", &kzg, 0, 0, &info);
    CHECK(info.output_len == 64 && info.output[30] == 0x10 && info.output[31] == 0, "point evaluation: output");
    EXPECT(nevm_free(result), NEVM_OK);

    EXPECT(nevm_destroy(engine), NEVM_OK);
}

/* nevm_transact applies the stateless rules of a node unless the engine opts out: here, a priority fee above the fee
 * cap, which execution itself tolerates. */
static void transaction_validation(void) {
    nevm_tx tx = transfer_tx(0);
    tx.flags = NEVM_TX_EIP1559;
    word_from_u64(tx.gas_price, 2);
    word_from_u64(tx.max_fee_per_gas, 1);
    uint8_t balance[32];
    word_from_u64(balance, 10 * ETHER);
    for (int skip = 0; skip <= 1; skip++) {
        const char *name = skip ? "tip > cap unvalidated" : "tip > cap validated";
        nevm_options options = osaka();
        options.flags = skip ? NEVM_OPTION_SKIP_TX_VALIDATION : 0;
        nevm_engine *engine = NULL;
        EXPECT(nevm_create(&options, NULL, &engine), NEVM_OK);
        set_block(engine);
        EXPECT(nevm_set_account(engine, SENDER, balance, 0), NEVM_OK);
        nevm_result *result = NULL;
        nevm_result_info info = {0};
        EXPECT(nevm_transact(engine, &tx, &result), NEVM_OK);
        EXPECT(nevm_result_get(result, &info), NEVM_OK);
        int expected = skip ? NEVM_EXEC_SUCCESS : NEVM_EXEC_INVALID;
        CHECK(info.status == expected, "%s: exec status %d, expected %d (%s)", name, info.status, expected,
              info.error ? info.error : "");
        printf("%-22s status=%d (%s)\n", name, info.status, info.error ? info.error : "");
        EXPECT(nevm_free(result), NEVM_OK);
        EXPECT(nevm_destroy(engine), NEVM_OK);
    }
}

/* A host database: a few accounts with code, and slot 0 of every account. */
typedef struct host_account {
    const uint8_t *address;
    nevm_account account;
    const uint8_t *code;
    size_t code_len;
} host_account;

typedef struct host {
    host_account accounts[4];
    size_t count;
    uint8_t slot0[32];
    nevm_engine *engine;
    /* Failure injection. */
    int account_rc;
    int storage_rc;
    int code_null;
    int code_wrong;
    int code_unknown;
    int block_hash_rc;
    /* Re-entrancy probe: get_account calls back into its own engine and records the status here. */
    int reenter;
    nevm_status reenter_status;
} host;

static const host_account *host_find(const host *state, const uint8_t address[20]) {
    for (size_t i = 0; i < state->count; i++)
        if (memcmp(state->accounts[i].address, address, 20) == 0) return &state->accounts[i];
    return NULL;
}

static int32_t host_get_account(void *ctx, const uint8_t address[20], nevm_account *account) {
    host *state = ctx;
    if (state->account_rc) return state->account_rc;
    if (state->reenter) {
        nevm_account other;
        int32_t exists;
        state->reenter = 0;
        state->reenter_status = nevm_get_account(state->engine, address, &other, &exists);
    }
    const host_account *found = host_find(state, address);
    if (!found) return 0;
    *account = found->account;
    return 1;
}

static int32_t host_get_storage(void *ctx, const uint8_t address[20], const uint8_t key[32], uint8_t value[32]) {
    host *state = ctx;
    static const uint8_t zero[32];
    (void)address;
    if (state->storage_rc) return state->storage_rc;
    if (memcmp(key, zero, 32) == 0) memcpy(value, state->slot0, 32);
    return 0;
}

static int32_t host_get_code(void *ctx, const uint8_t code_hash[32], const uint8_t **code, size_t *code_len) {
    host *state = ctx;
    if (state->code_null) {
        *code_len = 10;
        return 0;
    }
    if (state->code_unknown) return 0;
    for (size_t i = 0; i < state->count; i++) {
        if (memcmp(state->accounts[i].account.code_hash, code_hash, 32) != 0) continue;
        *code = state->code_wrong ? LOGGER_CODE : state->accounts[i].code;
        *code_len = state->code_wrong ? sizeof LOGGER_CODE : state->accounts[i].code_len;
        return 0;
    }
    return 0;
}

static int32_t host_block_hash(void *ctx, uint64_t number, uint8_t hash[32]) {
    host *state = ctx;
    if (state->block_hash_rc) return state->block_hash_rc;
    memset(hash, 0x11, 32);
    return number == 0 ? 1 : 0;
}

static void host_init(host *state) {
    memset(state, 0, sizeof *state);
    host_account *sender = &state->accounts[state->count++];
    sender->address = SENDER;
    word_from_u64(sender->account.balance, 10 * ETHER);
    const struct {
        const uint8_t *address;
        const uint8_t *code;
        size_t len;
    } contracts[] = {{LOOP, LOOP_CODE, sizeof LOOP_CODE},
                     {SLOADER, SLOADER_CODE, sizeof SLOADER_CODE},
                     {HASHER, HASHER_CODE, sizeof HASHER_CODE}};
    for (size_t i = 0; i < sizeof contracts / sizeof contracts[0]; i++) {
        host_account *contract = &state->accounts[state->count++];
        contract->address = contracts[i].address;
        contract->code = contracts[i].code;
        contract->code_len = contracts[i].len;
        EXPECT(nevm_keccak256(contract->code, contract->code_len, contract->account.code_hash), NEVM_OK);
    }
    word_from_u64(state->slot0, 7);
}

static nevm_engine *host_engine(host *state) {
    static const nevm_state_callbacks prototype = {
        .get_account = host_get_account, .get_storage = host_get_storage, .get_code = host_get_code};
    nevm_state_callbacks callbacks = prototype;
    callbacks.ctx = state;
    nevm_options options = osaka();
    options.block_hash = host_block_hash;
    options.block_hash_ctx = state;
    state->engine = NULL;
    EXPECT(nevm_create(&options, &callbacks, &state->engine), NEVM_OK);
    if (state->engine) set_block(state->engine);
    return state->engine;
}

static void callback_engine(void) {
    host state;
    host_init(&state);
    nevm_engine *engine = host_engine(&state);
    run_workloads(engine, "callbacks");
    CHECK(host_find(&state, RECIPIENT) == NULL && word_is_u64(state.accounts[0].account.balance, 10 * ETHER),
          "callbacks: the transfer wrote to the host");

    nevm_result_info info;
    nevm_tx tx = call_tx(SLOADER, NULL, 0);
    nevm_result *result = run(engine, "callbacks sload", &tx, 0, 0, &info);
    CHECK(info.output_len == 32 && memcmp(info.output, state.slot0, 32) == 0, "callbacks: sload output");
    EXPECT(nevm_free(result), NEVM_OK);

    uint8_t hash[32];
    memset(hash, 0x11, 32);
    tx = call_tx(HASHER, NULL, 0);
    result = run(engine, "callbacks blockhash", &tx, 0, 0, &info);
    CHECK(info.output_len == 32 && memcmp(info.output, hash, 32) == 0, "callbacks: blockhash output");
    EXPECT(nevm_free(result), NEVM_OK);

    /* A callback that calls into its own engine is refused, and the outer call still completes. */
    state.reenter = 1;
    tx = call_tx(LOOP, NULL, 0);
    EXPECT(nevm_free(run(engine, "callbacks re-entered", &tx, 0, COMPUTE_LOOP_GAS, &info)), NEVM_OK);
    CHECK(state.reenter_status == NEVM_ERROR_BUSY, "re-entry: status %d", state.reenter_status);

    EXPECT(nevm_destroy(engine), NEVM_OK);
}

/* Runs tx on a fresh callback engine with one failure injected; expects NEVM_ERROR_CALLBACK and no result. */
static void expect_callback_failure(const char *name, const nevm_tx *tx, int commit, void (*inject)(host *)) {
    host state;
    host_init(&state);
    nevm_engine *engine = host_engine(&state);
    inject(&state);
    nevm_result *result = (nevm_result *)1;
    nevm_status status = commit ? nevm_transact(engine, tx, &result) : nevm_call(engine, tx, &result);
    const char *error = nevm_last_error();
    CHECK(status == NEVM_ERROR_CALLBACK && result == NULL, "%s: status %d", name, status);
    printf("%-22s status=%d (%s)\n", name, status, error ? error : "");

    /* The failure abandoned the transaction only: the engine runs the next one as usual. */
    memset(&state.account_rc, 0, sizeof state - offsetof(host, account_rc));
    nevm_account account;
    int32_t exists;
    EXPECT(nevm_get_account(engine, SENDER, &account, &exists), NEVM_OK);
    CHECK(exists == 1 && account.nonce == 0 && word_is_u64(account.balance, 10 * ETHER), "%s: sender changed", name);
    nevm_result_info info;
    nevm_tx loop = call_tx(LOOP, NULL, 0);
    char label[64];
    snprintf(label, sizeof label, "%s, then loop", name);
    EXPECT(nevm_free(run(engine, label, &loop, 0, COMPUTE_LOOP_GAS, &info)), NEVM_OK);
    EXPECT(nevm_destroy(engine), NEVM_OK);
}

static void fail_account(host *state) { state->account_rc = 7; }
static void fail_storage(host *state) { state->storage_rc = -7; }
static void fail_code_null(host *state) { state->code_null = 1; }
static void fail_code_wrong(host *state) { state->code_wrong = 1; }
static void fail_block_hash(host *state) { state->block_hash_rc = -1; }
static void fail_code_unknown(host *state) { state->code_unknown = 1; }

static void negative(void) {
    nevm_engine *engine = (nevm_engine *)1;
    nevm_result *result = (nevm_result *)1;
    nevm_result_info info;
    nevm_tx tx = call_tx(LOOP, NULL, 0);
    uint8_t word[32] = {0};

    /* NULL pointers. */
    EXPECT(nevm_create(NULL, NULL, NULL), NEVM_ERROR_INVALID_ARGUMENT);
    CHECK(nevm_last_error() != NULL && strlen(nevm_last_error()) > 0, "last error after a NULL argument");
    nevm_state_callbacks incomplete = {.get_account = host_get_account, .get_storage = host_get_storage};
    EXPECT(nevm_create(NULL, &incomplete, &engine), NEVM_ERROR_INVALID_ARGUMENT);
    CHECK(engine == NULL, "engine handle after a failed create");

    nevm_options options = {.fork = "Nonsense"};
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_ERROR_INVALID_ARGUMENT);
    char long_name[80];
    memset(long_name, 'A', sizeof long_name);
    options.fork = long_name; /* not NUL-terminated within the 63 bytes allowed */
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_ERROR_INVALID_ARGUMENT);
    options = osaka();
    options.code_cache_size = NEVM_MAX_CODE_CACHE_SIZE + 1ull;
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_ERROR_INVALID_ARGUMENT);
    options = osaka();
    options.flags = 0x80;
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_ERROR_INVALID_ARGUMENT);
    options = osaka();
    options.reserved[3] = 1;
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_ERROR_INVALID_ARGUMENT);

    static const uint8_t empty_hash[32] = {0xc5, 0xd2, 0x46, 0x01, 0x86, 0xf7, 0x23, 0x3c, 0x92, 0x7e, 0x7d,
                                           0xb2, 0xdc, 0xc7, 0x03, 0xc0, 0xe5, 0x00, 0xb6, 0x53, 0xca, 0x82,
                                           0x27, 0x3b, 0x7b, 0xfa, 0xd8, 0x04, 0x5d, 0x85, 0xa4, 0x70};
    uint8_t hash[32];
    EXPECT(nevm_keccak256(NULL, 0, hash), NEVM_OK);
    CHECK(memcmp(hash, empty_hash, 32) == 0, "keccak256 of empty input");
    memset(hash, 0xff, sizeof hash);
    EXPECT(nevm_keccak256(NULL, 3, hash), NEVM_ERROR_INVALID_ARGUMENT);
    CHECK(memcmp(hash, word, 32) == 0, "keccak256 output after a NULL input");
    EXPECT(nevm_keccak256(word, 32, NULL), NEVM_ERROR_INVALID_ARGUMENT);

    EXPECT(nevm_create(NULL, NULL, &engine), NEVM_OK);
    EXPECT(nevm_call(engine, NULL, &result), NEVM_ERROR_INVALID_ARGUMENT);
    CHECK(result == NULL, "result handle after a failed call");
    EXPECT(nevm_call(engine, &tx, NULL), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_set_block(engine, NULL), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_set_account(engine, NULL, word, 0), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_set_account(engine, SENDER, NULL, 0), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_set_code(engine, LOOP, NULL, 5), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_set_code(engine, LOOP, NULL, 0), NEVM_OK);
    EXPECT(nevm_set_storage(engine, LOOP, NULL, word), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_get_account(engine, SENDER, NULL, NULL), NEVM_ERROR_INVALID_ARGUMENT);
    nevm_account account;
    int32_t exists = 5;
    EXPECT(nevm_get_account(engine, SENDER, NULL, &exists), NEVM_ERROR_INVALID_ARGUMENT);
    CHECK(exists == 0, "exists after a NULL account");
    memset(&account, 0xff, sizeof account);
    exists = 5;
    EXPECT(nevm_get_account(engine, NULL, &account, &exists), NEVM_ERROR_INVALID_ARGUMENT);
    CHECK(exists == 0 && account.nonce == 0 && account.balance[0] == 0, "account after a NULL address");
    EXPECT(nevm_get_storage(engine, SENDER, word, NULL), NEVM_ERROR_INVALID_ARGUMENT);
    EXPECT(nevm_result_get(NULL, NULL), NEVM_ERROR_INVALID_ARGUMENT);

    nevm_tx bad = tx;
    bad.data = NULL;
    bad.data_len = 3;
    EXPECT(nevm_call(engine, &bad, &result), NEVM_ERROR_INVALID_ARGUMENT);
    bad = tx;
    bad.flags = 0x80;
    EXPECT(nevm_transact(engine, &bad, &result), NEVM_ERROR_INVALID_ARGUMENT);

    /* Bad handles: forged, of the wrong kind, used after release. */
    EXPECT(nevm_call((nevm_engine *)(uintptr_t)0xdeadbeef, &tx, &result), NEVM_ERROR_INVALID_HANDLE);
    CHECK(result == NULL, "result handle after a bad engine handle");
    EXPECT(nevm_result_get((nevm_result *)(uintptr_t)0x1234, &info), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_free((nevm_result *)engine), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_call(engine, &tx, &result), NEVM_OK);
    EXPECT(nevm_destroy((nevm_engine *)result), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_free(result), NEVM_OK);
    EXPECT(nevm_free(result), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_result_get(result, &info), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_free(NULL), NEVM_OK);
    EXPECT(nevm_destroy(engine), NEVM_OK);
    EXPECT(nevm_destroy(engine), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_set_block(engine, &(nevm_block){0}), NEVM_ERROR_INVALID_HANDLE);
    EXPECT(nevm_destroy(NULL), NEVM_OK);

    /* Failing callbacks. */
    nevm_tx sload = call_tx(SLOADER, NULL, 0);
    nevm_tx hasher = call_tx(HASHER, NULL, 0);
    expect_callback_failure("fail get_account", &tx, 0, fail_account);
    expect_callback_failure("fail get_storage", &sload, 1, fail_storage);
    expect_callback_failure("fail get_code NULL", &tx, 0, fail_code_null);
    expect_callback_failure("fail get_code hash", &tx, 0, fail_code_wrong);
    expect_callback_failure("fail block_hash", &hasher, 1, fail_block_hash);
    expect_callback_failure("fail get_code unknown", &tx, 0, fail_code_unknown);
}

/* libnevm alone: nevm_create reports the native libraries of the fork's precompiles that it cannot load. */
static void missing_libraries(void) {
    nevm_options options = osaka();
    nevm_engine *engine = (nevm_engine *)1;
    nevm_status status = nevm_create(&options, NULL, &engine);
    const char *error = nevm_last_error();
    CHECK(status == NEVM_ERROR_NATIVE_LIBRARY && engine == NULL, "missing libraries: status %d", status);
    CHECK(error != NULL && strstr(error, "[libraries: ") != NULL, "missing libraries: none named");
    printf("missing libraries      status=%d (%s)\n", status, error ? error : "");

    /* The library itself still works. */
    uint8_t hash[32];
    EXPECT(nevm_keccak256(NULL, 0, hash), NEVM_OK);
}

/* Without c-kzg, which nevm_create does not check, the point evaluation precompile reports it during the call; the
 * transaction changes nothing, and the engine runs the next one as usual. */
static void missing_kzg(void) {
    nevm_options options = osaka();
    nevm_engine *engine = NULL;
    EXPECT(nevm_create(&options, NULL, &engine), NEVM_OK);
    set_block(engine);
    uint8_t balance[32];
    word_from_u64(balance, 10 * ETHER);
    EXPECT(nevm_set_account(engine, SENDER, balance, 0), NEVM_OK);

    nevm_tx kzg = point_evaluation_tx();
    nevm_result *result = (nevm_result *)1;
    nevm_status status = nevm_transact(engine, &kzg, &result);
    const char *error = nevm_last_error();
    CHECK(status == NEVM_ERROR_NATIVE_LIBRARY && result == NULL, "missing c-kzg: status %d", status);
    printf("missing c-kzg          status=%d (%s)\n", status, error ? error : "");

    nevm_account account;
    int32_t exists;
    EXPECT(nevm_get_account(engine, SENDER, &account, &exists), NEVM_OK);
    CHECK(exists == 1 && account.nonce == 0 && word_is_u64(account.balance, 10 * ETHER), "missing c-kzg: sender changed");
    nevm_result_info info;
    nevm_tx transfer = transfer_tx(0);
    EXPECT(nevm_free(run(engine, "no c-kzg, then transfer", &transfer, 1, TRANSFER_GAS, &info)), NEVM_OK);
    EXPECT(nevm_destroy(engine), NEVM_OK);
}

int main(int argc, char **argv) {
    if (nevm_abi_version() != NEVM_ABI_VERSION) {
        fprintf(stderr, "FAIL: libnevm ABI version %u, nevm.h %u\n", nevm_abi_version(), NEVM_ABI_VERSION);
        return 1;
    }

    const char *mode = argc > 1 ? argv[1] : "all";
    if (strcmp(mode, "all") == 0) {
        in_memory_engine();
        callback_engine();
        transaction_validation();
        negative();
    } else if (strcmp(mode, "missing-libraries") == 0) {
        missing_libraries();
    } else if (strcmp(mode, "missing-kzg") == 0) {
        missing_kzg();
    } else {
        fprintf(stderr, "usage: %s [all | missing-libraries | missing-kzg]\n", argv[0]);
        return 2;
    }

    printf("%s (%d failures)\n", failures == 0 ? "PASS" : "FAIL", failures);
    return failures == 0 ? 0 : 1;
}
