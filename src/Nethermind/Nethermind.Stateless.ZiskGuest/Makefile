# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

MAKEFILE_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
ARTIFACTS_DIR := $(abspath $(MAKEFILE_DIR)/../artifacts/bin)
GUEST_DIR := $(MAKEFILE_DIR)
BIN_DIR := /nethermind/bin
SRC_DIR := /nethermind/src

GUEST_LIBC := zisk
GUEST_OBJECTS := merkle.o
# The runtime package of ZisK; build.mk gives its .nupkg to bflat.
GUEST_PACKAGE := Nethermind.ZiskOS.Runtime

# BIN_DIR must be set before the include - BFLAT_REFS expands it.
include $(MAKEFILE_DIR)/../Nethermind.Stateless.Guest/build.mk

# A larger inlining budget and inlinee size limits (values in hex): code size costs
# a zkVM next to nothing. Measured flat on OpenVM, which does not set them.
# JitInlineAdditionalMultiplier adds to the inliner's profitability multiplier, so more
# low-gain candidates are inlined. It replaces the runtime package's 3 (zisk.bflat.manifest).
# The last field of each JitZkThunkCallPInvokes entry is the mask of registers the routine writes (420: t0, a0;
# 3c420: also a4-a7; c60: t0, t1, a0, a1), from ziskasm/zisklib/zkvm/u256_le.zisk and keccak.zisk of ZisK 1.5 (the same as in 1.4).
# The JIT keeps every other register live across the call, so check the masks again on a ZisK bump.
OPT_FLAGS += \
	--codegenopt JitInlineBudget=100 \
	--codegenopt JitExtDefaultPolicyMaxIL=400 \
	--codegenopt JitExtDefaultPolicyMaxILRoot=800 \
	--codegenopt JitExtDefaultPolicyMaxBB=40 \
	--codegenopt JitInlineAdditionalMultiplier=6 \
	--codegenopt JitZkInlineCallPInvokes=U256Add:886,U256Sub:887,U256Mul:888,DivisionHint:8c0,CompareWords:814 \
	--codegenopt JitZkThunkCallPInvokes=zkvm_u256_le_div:880:420,zkvm_u256_le_sdiv:883:3c420,zkvm_u256_le_smod:884:3c420,zisklib_keccak256:850:c60 \
	--codegenopt JitZkNoGSCookie=1

# Fewer executed instructions for more compile time and code size (values in hex).
# Tracking every local is most of the gain: the default 0x400 leaves locals of the
# largest methods out of register allocation.
OPT_FLAGS += \
	--codegenopt JitMaxLocalsToTrack=10000 \
	--codegenopt JitCloneLoopsSizeLimit=1000 \
	--codegenopt JitLoopInversionSizeLimit=400 \
	--codegenopt 'JitOptRepeat=*' \
	--codegenopt JitOptRepeatCount=3 \
	--codegenopt JitEnableHeadTailMerge=0

# The EVM handlers (eight arguments, the first a ref EvmStack) take their arguments in
# s1-s8 and never save them, so the interpreter state stays in registers across calls.
# On the pinned blocks: 1.1% fewer steps, 0.4% less cost.
OPT_FLAGS += --codegenopt JitZkHandlerConv=1

ZISK_IMAGE ?= nethermindeth/zisk:1.5.0-alpha@sha256:95361ed21d67e0c340c4a97fd4ca023a15b7e9bab5aaed85f96563c9c4ea0c26

# The guest decoding every input as where libziskos's tries have no memory for the witness state nodes, and
# reporting the trie provider it ran on. CI compares it with the guest on malformed witnesses.
.PHONY: build-no-memory-guest
build-no-memory-guest: dotnet-build
	$(MAKE) -o dotnet-build build GUEST_NAME=nethermind-no-memory \
		GUEST_SUBSTITUTIONS='$(GUEST_SUBSTITUTIONS) --substitution $(SRC_DIR)/no-memory.xml'

# The ROM optimizer passes of ziskemu (bflat-libziskos's image): unset, ZisK's defaults, which give the ROM a
# proof runs. ZisK 1.5 optimizes the ROM at every start, about 20 s on this guest, so the CI runs that check
# outputs on many inputs set ZISK_ROM_OPT=none. stats keeps the defaults, as only they give the proven cost.
# Exported and passed by name, so a list with spaces stays one value.
ZISK_ROM_OPT ?=
export ZISK_ROM_OPT

run:
	@$(REQUIRE_INPUT)
	docker run --rm -e RUST_BACKTRACE=full $(if $(ZISK_ROM_OPT),-e ZISK_ROM_OPT) \
		--mount type=bind,source="$(GUEST_DIR)/bin",target=/n \
		$(ZISK_IMAGE) \
		ziskemu -e /n/$(GUEST_NAME) -i /n/$(INPUT)

# Step count and the prover cost model for one input. Both are exact - the emulator is
# deterministic - so a single run is the measurement, with no warm-up or repetition.
stats:
	@$(REQUIRE_INPUT)
	docker run --rm -e RUST_BACKTRACE=full \
		--mount type=bind,source="$(GUEST_DIR)/bin",target=/n \
		$(ZISK_IMAGE) \
		ziskemu -e /n/$(GUEST_NAME) -i /n/$(INPUT) -X --no-thousands-sep

.PHONY: stats
