# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

MAKEFILE_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
ARTIFACTS_DIR := $(abspath $(MAKEFILE_DIR)/../artifacts/bin)
GUEST_DIR := $(MAKEFILE_DIR)
BIN_DIR := /nethermind/bin
SRC_DIR := /nethermind/src

GUEST_LIBC := zisk
BFLAT_IMAGE ?= nethermindeth/bflat-riscv64-11:144e9282c2c08c98b2897b6a0ce1c5bf26d3bcaf@sha256:6d959464a352344b5885e246f0c7b84e01dcf3c8d6aa906526bd99d26e51d9c4
# The runtime package of ZisK; build.mk gives its .nupkg to bflat.
GUEST_PACKAGE := Nethermind.ZiskOS.Runtime

# BIN_DIR must be set before the include - BFLAT_REFS expands it.
include $(MAKEFILE_DIR)/../Nethermind.Stateless.Guest/build.mk

# A larger inlining budget and inlinee size limits (values in hex): code size costs
# a zkVM next to nothing. Measured flat on OpenVM, which does not set them.
# JitInlineAdditionalMultiplier adds to the inliner's profitability multiplier, so more
# low-gain candidates are inlined. It replaces the runtime package's 3 (zisk.bflat.manifest).
# The final field of each thunk is its register write mask. In ZisK 1.4's ziskasm/zisklib/zkvm/,
# u256_le.zisk writes t0 and a0 (420), plus a4-a7 for signed division (3c420).
# keccak.zisk writes t0, t1, a0 and a1 (c60). Recheck the masks when updating ZisK.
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
	--codegenopt JitOptRepeatCount=2 \
	--codegenopt JitEnableHeadTailMerge=0

ZISK_IMAGE ?= nethermindeth/zisk:1.4.0-alpha@sha256:76bc753857e1807b724979a119ba919af0d857b3ea5deda982fd84b1be2cb930

run:
	@$(REQUIRE_INPUT)
	docker run --rm -e RUST_BACKTRACE=full \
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
