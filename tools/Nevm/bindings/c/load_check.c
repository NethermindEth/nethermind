/*
 * SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
 * SPDX-License-Identifier: LGPL-3.0-only
 *
 * Loads libnevm with dlopen by the path given, changes the working directory, and only then makes the first call:
 * the BN254 ADD precompile, which needs a native library published next to libnevm. Checks that libnevm finds its
 * directory whatever path it was loaded by. Usage: load_check <path to libnevm> <directory to change to>.
 */

#include "nevm.h"

#include <dlfcn.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

#define BN254_ADD_GAS 22280u

/* Copies the address of export `name` into *function: ISO C has no cast from an object pointer to a function pointer. */
static int load(void *library, const char *name, void *function) {
    void *found = dlsym(library, name);
    if (!found) fprintf(stderr, "FAIL: %s: %s\n", name, dlerror());
    memcpy(function, &found, sizeof found);
    return found != NULL;
}

int main(int argc, char **argv) {
    if (argc != 3) {
        fprintf(stderr, "usage: %s <path to libnevm> <directory to change to>\n", argv[0]);
        return 2;
    }

    void *library = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "FAIL: dlopen %s: %s\n", argv[1], dlerror());
        return 1;
    }
    if (chdir(argv[2]) != 0) {
        perror("chdir");
        return 1;
    }

    const char *(*last_error)(void);
    nevm_status (*create)(const nevm_options *, const nevm_state_callbacks *, nevm_engine **);
    nevm_status (*call)(nevm_engine *, const nevm_tx *, nevm_result **);
    nevm_status (*result_get)(const nevm_result *, nevm_result_info *);
    nevm_status (*free_result)(nevm_result *);
    nevm_status (*destroy)(nevm_engine *);
    if (!load(library, "nevm_last_error", &last_error) || !load(library, "nevm_create", &create) ||
        !load(library, "nevm_call", &call) || !load(library, "nevm_result_get", &result_get) ||
        !load(library, "nevm_free", &free_result) || !load(library, "nevm_destroy", &destroy))
        return 1;

    nevm_options options = {.fork = "Osaka", .chain_id = 1};
    nevm_engine *engine = NULL;
    nevm_status status = create(&options, NULL, &engine);
    if (status != NEVM_OK) {
        fprintf(stderr, "FAIL: nevm_create: status %d (%s)\n", status, last_error());
        return 1;
    }

    static const uint8_t points[128];
    nevm_tx tx = {.data = points, .data_len = sizeof points, .gas_limit = 16000000u, .to = {[19] = 0x06}};
    nevm_result *result = NULL;
    nevm_result_info info;
    status = call(engine, &tx, &result);
    if (status != NEVM_OK || result_get(result, &info) != NEVM_OK) {
        fprintf(stderr, "FAIL: nevm_call: status %d (%s)\n", status, last_error());
        return 1;
    }

    int ok = info.status == NEVM_EXEC_SUCCESS && info.gas_used == BN254_ADD_GAS && info.output_len == 64;
    printf("%s: dlopen(\"%s\"), cwd %s: bn254-add status=%d gas=%llu\n", ok ? "PASS" : "FAIL", argv[1], argv[2],
           info.status, (unsigned long long)info.gas_used);
    free_result(result);
    destroy(engine);
    return ok ? 0 : 1;
}
