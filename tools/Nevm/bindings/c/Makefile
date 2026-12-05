# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
#
# Builds and runs smoke.c against a published libnevm:
#
#   dotnet publish src/Nethermind/Nevm.Native -c release -r linux-x64 -p:PublishAot=true
#   make -C tools/Nevm/bindings/c run
#
# NEVM_DIR is the publish directory: libnevm and the native libraries published next to it, which it loads from there.

RID ?= linux-x64
NEVM_DIR ?= ../../../../src/Nethermind/artifacts/publish/Nevm.Native/release_$(RID)
OUT ?= ../../../artifacts/bindings/c
CC ?= cc
CFLAGS ?= -std=c11 -O2 -Wall -Wextra -Wpedantic -Werror

LIB_DIR := $(abspath $(NEVM_DIR))
SMOKE := $(OUT)/smoke

.PHONY: all run clean

all: $(SMOKE)

$(SMOKE): smoke.c nevm.h
	mkdir -p $(OUT)
	$(CC) $(CFLAGS) -o $@ smoke.c -L$(LIB_DIR) -lnevm -Wl,-rpath,$(LIB_DIR)

run: $(SMOKE)
	$(SMOKE)

clean:
	rm -f $(SMOKE)
