# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

MAKEFILE_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
ARTIFACTS_DIR := $(abspath $(MAKEFILE_DIR)/../artifacts/bin)
GUEST_DIR := $(MAKEFILE_DIR)
BIN_DIR := /nethermind/bin
SRC_DIR := /nethermind/src

GUEST_LIBC := zisk
GUEST_OBJECTS := merkle.o

# The guest profile (see tools/GuestProfile): the hot paths of its codes run compiled, and a witness code it knows takes
# its hash from it instead of hashing. It adds about 100 MB of generated C# to the build, so only CI, whose guests are
# measured and released, takes it by default; GUEST_PROFILE=mainnet builds that guest elsewhere, GUEST_PROFILE=<path>
# takes another profile, and GUEST_PROFILE= builds without one. The known codes' bytes are linked from known-codes.S; set before the include,
# which reads GUEST_OBJECTS.
GUEST_PROFILE ?= $(if $(filter true,$(CI)),mainnet)
# The mainnet profile: a release of NethermindEth/nethermind-profiles, which also holds the statistics it was selected
# from. It decides the guest's verification key, so the download is checked against MAINNET_PROFILE_SHA256.
MAINNET_PROFILE_VERSION := mainnet-26747804-26748852
MAINNET_PROFILE_SHA256 := bd2b27158981320d1075876a5490db69674b1b8c17eda4cebf275dc8e3db0326
MAINNET_PROFILE := $(GUEST_DIR)/obj/profile-$(MAINNET_PROFILE_VERSION)/mainnet.nmgp
ifeq ($(GUEST_PROFILE),mainnet)
override GUEST_PROFILE := $(MAINNET_PROFILE)
endif
GUEST_OBJECTS += $(if $(GUEST_PROFILE),known-codes.o)
# The runtime package of ZisK; build.mk gives its .nupkg to bflat.
GUEST_PACKAGE := Nethermind.ZiskOS.Runtime

# BIN_DIR must be set before the include - BFLAT_REFS expands it.
include $(MAKEFILE_DIR)/../Nethermind.Stateless.Guest/build.mk

# A larger inlining budget and inlinee size limits (values in hex): code size costs
# a zkVM next to nothing. Measured flat on OpenVM, which does not set them.
# JitInlineAdditionalMultiplier adds to the inliner's profitability multiplier, so more
# low-gain candidates are inlined. It replaces the runtime package's 3 (zisk.bflat.manifest).
# The last field of each JitZkThunkCallPInvokes entry is the mask of registers the routine writes (420: t0, a0;
# 3c420: also a4-a7; c60: t0, t1, a0, a1), from ziskasm/zisklib/zkvm/u256_le.zisk and keccak.zisk of ZisK 1.4.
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

GUEST_PROFILE_FLAGS := $(if $(GUEST_PROFILE),-p:ZkGuestProfile=$(abspath $(GUEST_PROFILE)))

AOT_GENERATOR := $(MAKEFILE_DIR)/../Nethermind.Stateless.AotGenerator/Nethermind.Stateless.AotGenerator.csproj

# The guest's build runs the generator outside its zkEVM build, where that build's restore does not reach: built first
# here, in the configuration the guest's build references it in.
dotnet-build: $(if $(GUEST_PROFILE),aot-generator $(GUEST_PROFILE))
aot-generator:
	dotnet build -c release $(AOT_GENERATOR)
.PHONY: aot-generator

$(MAINNET_PROFILE):
	mkdir -p $(@D)
	curl -fsSL --retry 3 -o $@.tmp https://github.com/NethermindEth/nethermind-profiles/releases/download/$(MAINNET_PROFILE_VERSION)/$(@F)
	echo "$(MAINNET_PROFILE_SHA256)  $@.tmp" | sha256sum -c --quiet
	mv $@.tmp $@

# Rendered every build, as the profile may change without its file getting newer; the generator rewrites a file only
# when its bytes change, so known-codes.o is assembled again only then. It writes known-codes.inc along with the .bin, and
# either can change alone: codes split elsewhere are the same bytes under another name. FORCE on the .inc makes a parallel
# make look at it after the generator ran, rather than before.
$(GUEST_DIR)/known-codes.o: $(GUEST_DIR)/known-codes.bin $(GUEST_DIR)/known-codes.inc
$(GUEST_DIR)/known-codes.inc: $(GUEST_DIR)/known-codes.bin FORCE
	@test -f $@
$(GUEST_DIR)/known-codes.bin: FORCE aot-generator $(GUEST_PROFILE)
	dotnet run -c release --no-build --project $(AOT_GENERATOR) -- $(abspath $(GUEST_PROFILE)) known-code-bytes $@

.PHONY: FORCE
FORCE:

ZISK_IMAGE ?= nethermindeth/zisk:1.4.0-alpha@sha256:76bc753857e1807b724979a119ba919af0d857b3ea5deda982fd84b1be2cb930

# The guest decoding every input as where libziskos's tries have no memory for the witness state nodes, and
# reporting the trie provider it ran on. CI compares it with the guest on malformed witnesses.
.PHONY: build-no-memory-guest
build-no-memory-guest: dotnet-build
	$(MAKE) -o dotnet-build build GUEST_NAME=nethermind-no-memory \
		GUEST_SUBSTITUTIONS='$(GUEST_SUBSTITUTIONS) --substitution $(SRC_DIR)/no-memory.xml'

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
