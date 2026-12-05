# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
#
# Builds and runs smoke.c against a published libnevm:
#
#   dotnet publish src/Nethermind/Nevm.Native -c release -r linux-x64 -p:PublishAot=true
#   make -C tools/Nevm/bindings/c run
#
# NEVM_DIR is the publish directory: libnevm and the native libraries published next to it, which it loads from there.
#
# `make check` (Linux) also runs the smoke test where libnevm has to find that directory the hard way, and where it
# cannot find what it needs:
#   - through a symbolic link to libnevm in another directory;
#   - loaded with dlopen by a relative path, with the working directory changed before the first call (load_check.c);
#   - copied alone, without the native libraries: nevm_create reports NEVM_ERROR_NATIVE_LIBRARY;
#   - copied without c-kzg, which nevm_create does not check: the point evaluation precompile reports it during a call.

RID ?= linux-x64
NEVM_DIR ?= ../../../../src/Nethermind/artifacts/publish/Nevm.Native/release_$(RID)
OUT ?= ../../../artifacts/bindings/c
CC ?= cc
CFLAGS ?= -std=c11 -O2 -Wall -Wextra -Wpedantic -Werror

LIB_DIR := $(abspath $(NEVM_DIR))
CHECK_DIR := $(abspath $(OUT))/check
SMOKE := $(OUT)/smoke

.PHONY: all run check clean

all: $(SMOKE)

$(SMOKE): smoke.c nevm.h
	mkdir -p $(OUT)
	$(CC) $(CFLAGS) -o $@ smoke.c -L$(LIB_DIR) -lnevm -Wl,-rpath,$(LIB_DIR)

run: $(SMOKE)
	$(SMOKE)

check: run smoke.c load_check.c nevm.h
	rm -rf $(CHECK_DIR)
	mkdir -p $(CHECK_DIR)/link $(CHECK_DIR)/dlopen/lib $(CHECK_DIR)/alone $(CHECK_DIR)/no-kzg
	ln -s $(LIB_DIR)/libnevm.so $(CHECK_DIR)/link/libnevm.so
	$(CC) $(CFLAGS) -o $(CHECK_DIR)/link/smoke smoke.c -L$(CHECK_DIR)/link -lnevm -Wl,-rpath,$(CHECK_DIR)/link
	$(CHECK_DIR)/link/smoke
	ln -s $(LIB_DIR)/libnevm.so $(CHECK_DIR)/dlopen/lib/libnevm.so
	$(CC) $(CFLAGS) -D_DEFAULT_SOURCE -o $(CHECK_DIR)/dlopen/load_check load_check.c -ldl
	cd $(CHECK_DIR)/dlopen && ./load_check lib/libnevm.so /
	cp $(LIB_DIR)/libnevm.so $(CHECK_DIR)/alone/
	$(CC) $(CFLAGS) -o $(CHECK_DIR)/alone/smoke smoke.c -L$(CHECK_DIR)/alone -lnevm -Wl,-rpath,$(CHECK_DIR)/alone
	$(CHECK_DIR)/alone/smoke missing-libraries
	find $(LIB_DIR) -maxdepth 1 -type f ! -name '*.dbg' ! -name '*.pdb' ! -name '*ckzg*' -exec cp {} $(CHECK_DIR)/no-kzg/ \;
	$(CC) $(CFLAGS) -o $(CHECK_DIR)/no-kzg/smoke smoke.c -L$(CHECK_DIR)/no-kzg -lnevm -Wl,-rpath,$(CHECK_DIR)/no-kzg
	$(CHECK_DIR)/no-kzg/smoke missing-kzg
	rm -rf $(CHECK_DIR)

clean:
	rm -rf $(SMOKE) $(CHECK_DIR)
