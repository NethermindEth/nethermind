# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only
#
# Settings shared by every zkVM guest (zisk, sp1, openvm, airbender); each guest's Makefile
# adds only what differs: the libc, the runtime package, the harness and the
# exit protocol. Shared rather than copied because they have to agree - cycle
# counts are comparable across targets only if the same closure is built by the
# same toolchain, and BFLAT_REFS drifting in one guest would break that silently.

# A guest's directory name is also its project name, its csproj and its artifacts
# directory, so derive it rather than repeat it.
GUEST_PROJECT := $(notdir $(MAKEFILE_DIR))

# The runtime package of the guest's zkVM. bflat gets the .nupkg that restore
# put in the NuGet cache, not the files that the build copied out of it: bflat
# checks the signature of a package, and does not check a local manifest. The
# package has the platform (entry, linker script, manifest) and the bindings.
# dotnet gives the folder that restore uses: $(HOME) can be unset (a test agent
# runs make with no HOME) while dotnet still finds the home of the user.
NUGET_PACKAGES ?= $(patsubst %/,%,$(shell dotnet nuget locals global-packages --list | sed -n 's/^global-packages: //p'))
GUEST_PACKAGE_ID := $(shell echo '$(GUEST_PACKAGE)' | tr '[:upper:]' '[:lower:]')
GUEST_PACKAGE_VERSION := $(shell sed -n 's/.*Include="$(GUEST_PACKAGE)" Version="\[\([^]]*\)\]".*/\1/p' $(MAKEFILE_DIR)/../../../Directory.Packages.props)
GUEST_NUPKG := $(GUEST_PACKAGE_ID).$(GUEST_PACKAGE_VERSION).nupkg
GUEST_NUPKG_PATH := $(NUGET_PACKAGES)/$(GUEST_PACKAGE_ID)/$(GUEST_PACKAGE_VERSION)/$(GUEST_NUPKG)
PACKAGE_DIR := /nethermind/package
COMMA := ,

# The bflat RISC-V64 compiler and .NET runtime, pinned by digest because :latest
# moves with every CI run there; the tag records the bflat-riscv64 commit.
#
# The PERF variant is required, not preferred: the min profile does not lower
# atomics to load/modify/store, so a guest built from it trips --error-on-atomic
# below with ~240 A instructions, which no zkVM here implements.
#
# .NET 11, not 10: both pass the soft-float suite, but 11 is the line it is
# maintained on. It costs ~2.6% more SP1 cycles and ~2.5% more ZisK steps over
# the nine stateless-tests blocks, and gives ~6.5% smaller binaries.
BFLAT_IMAGE ?= nethermindeth/bflat-riscv64-11:144e9282c2c08c98b2897b6a0ce1c5bf26d3bcaf@sha256:6d959464a352344b5885e246f0c7b84e01dcf3c8d6aa906526bd99d26e51d9c4

# Every rv64 target decodes rv64im only and reads the whole .text up front, so even
# unreachable F/D/C/A instructions reject the guest - fail at build time instead.
# Floating point in the IL is not an error: the guest is soft-float (lp64), and
# --error-on-float-binary checks that no F/D instruction is in the image.
ISA_GATES ?= --error-on-float-binary --error-on-compressed --error-on-atomic

# Extra bflat options, such as --codegenopt Name=Value.
BFLAT_EXTRA_FLAGS ?=

# The guest has no instruction cache, so favouring speed over size is near free.
# Requires the TrieNode seqlock collapse: -Ot over the seqlock built a guest whose
# success flag was 0, unconfirmed but suspected to be the Interlocked/Volatile it
# used lowering to non-atomic sequences under --error-on-atomic. PatriciaTree.Set
# and Microsoft.Extensions.ObjectPool carry the same constructs, so suspect those
# first if the guest ever starts failing silently again.
OPT_FLAGS ?= -Ot

# The guest reads neither the stack-trace name table nor the symbol tables.
# Worth roughly 45% of the image on the sp1 and openvm guests.
TRIM_FLAGS ?= --no-stacktrace-data --ldflags=--strip-all

# Objects a guest links besides the managed closure and its bindings library, each
# assembled from the .S of the same name in the guest's directory.
GUEST_OBJECTS ?=

# Flags a guest adds to bflat's, and a command that finishes the linked image,
# Program, before it replaces bin/$(GUEST_NAME).
GUEST_LINK_FLAGS ?=
GUEST_POST_LINK ?=

# What a guest whose toolchain is not the default image overrides: the target
# architecture, its bindings and the docker arguments that bring
# its bindings into the image (the Airbender guest, which has no runtime package
# and so leaves GUEST_PACKAGE unset).
GUEST_ARCH ?= riscv64
GUEST_EXTLIB ?= $(PACKAGE_DIR)/$(GUEST_NUPKG)
BFLAT_DOCKER_ARGS ?=

# Main, the ZkvmThrow export and the failure protocol are one file shared by all
# guests; each guest's Program.cs supplies only WriteOutput. bflat compiles
# sources, not the managed assembly, so the shared file has to be mounted and
# named on its command line - the csproj <Compile Include> only covers the
# solution build.
#
# SHARED_DIR is this file's own directory, so it must stay `:=`: MAKEFILE_LIST
# ends with this file only while it is being read.
SHARED_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
SHARED_SRC_DIR := /nethermind/shared
SHARED_MOUNT := --mount type=bind,source="$(SHARED_DIR)",target=$(SHARED_SRC_DIR),readonly
# The input the guest takes - Ssz, the spec StatelessInput, or Trusted, the trusted-input format - picks the shared
# file that implements Execute, and the guest's name.
GUEST_INPUT ?= Ssz
GUEST_NAME ?= $(if $(filter Trusted,$(GUEST_INPUT)),nethermind-trusted,nethermind)
GUEST_SOURCES := $(SHARED_SRC_DIR)/Program.cs $(SHARED_SRC_DIR)/Input.$(GUEST_INPUT).cs $(SRC_DIR)/Program.cs
# Pinned rather than derived: with more than one source bflat names the output
# after the first, which is the shared one.
GUEST_OUT := -o $(SRC_DIR)/Program

# Every guest applies the shared substitutions; one that has its own substitutions.xml
# applies that on top.
GUEST_SUBSTITUTIONS := --substitution $(SHARED_SRC_DIR)/substitutions.xml \
  $(if $(wildcard $(GUEST_DIR)/substitutions.xml),--substitution $(SRC_DIR)/substitutions.xml)

# The managed closure. BIN_DIR is the guest's own artifacts directory, bound in
# by its build target.
BFLAT_REFS := \
  -r {std}/System.Diagnostics.StackTrace.dll \
  -r {std}/System.Diagnostics.Tracing.dll \
  -r {std}/System.Memory.dll \
  -r {std}/System.Runtime.dll \
  -r {std}/System.Runtime.InteropServices.dll \
  -r $(BIN_DIR)/BouncyCastle.Cryptography.dll \
  -r $(BIN_DIR)/Microsoft.Extensions.ObjectPool.dll \
  -r $(BIN_DIR)/Nethermind.Abi.dll \
  -r $(BIN_DIR)/Nethermind.Blockchain.dll \
  -r $(BIN_DIR)/Nethermind.Config.dll \
  -r $(BIN_DIR)/Nethermind.Consensus.dll \
  -r $(BIN_DIR)/Nethermind.Core.dll \
  -r $(BIN_DIR)/Nethermind.Crypto.dll \
  -r $(BIN_DIR)/Nethermind.Db.dll \
  -r $(BIN_DIR)/Nethermind.Evm.dll \
  -r $(BIN_DIR)/Nethermind.Evm.Precompiles.dll \
  -r $(BIN_DIR)/Nethermind.Int256.dll \
  -r $(BIN_DIR)/Nethermind.Logging.dll \
  -r $(BIN_DIR)/Nethermind.Serialization.FluentRlp.dll \
  -r $(BIN_DIR)/Nethermind.Serialization.Rlp.dll \
  -r $(BIN_DIR)/Nethermind.Serialization.Ssz.dll \
  -r $(BIN_DIR)/Nethermind.Specs.dll \
  -r $(BIN_DIR)/Nethermind.State.dll \
  -r $(BIN_DIR)/Nethermind.Stateless.Executor.dll \
  -r $(BIN_DIR)/Nethermind.Trie.dll \
  -r $(BIN_DIR)/Nethermind.TxPool.dll \
  -r $(BIN_DIR)/Nethermind.Zkvm.Abstractions.dll

# A recipe that dies mid-write otherwise leaves partial output that the next run
# reuses, being newer than its prerequisite.
.DELETE_ON_ERROR:

# --- Targets shared by every guest ---------------------------------------
#
# Parameterised by GUEST_LIBC, which each guest sets before the include, and
# by GUEST_PROJECT/GUEST_NUPKG derived above. Note MAKEFILE_DIR here is the
# GUEST's directory, set by its Makefile; only SHARED_DIR points at this file.

.DEFAULT_GOAL := build

# Extra properties of the guest's managed build, given on the command line so that
# every referenced project sees them too.
GUEST_DOTNET_FLAGS ?=

# What a guest profile adds to them. Apart from them, as make ignores what a Makefile adds to a variable that is set on
# its command line.
GUEST_PROFILE_FLAGS ?=

dotnet-build:
	dotnet build -c release -p:EnableZkEvm=true -p:GuestInput=$(GUEST_INPUT) $(GUEST_DOTNET_FLAGS) $(GUEST_PROFILE_FLAGS) $(GUEST_DIR)/$(GUEST_PROJECT).csproj

# ILC embeds every manifest resource of every input assembly and the guest reads
# none, so they are dead weight (6.9 MB of chainspecs once rode along).
build: dotnet-build $(addprefix $(GUEST_DIR)/,$(GUEST_OBJECTS))
	@[ -z "$(GUEST_PACKAGE)" ] || [ -n "$(GUEST_PACKAGE_VERSION)" ] || { echo "error: no version of $(GUEST_PACKAGE) in Directory.Packages.props; the pin must be exact: Version=\"[x]\"" >&2; exit 1; }
	@[ -z "$(GUEST_PACKAGE)" ] || [ -f "$(GUEST_NUPKG_PATH)" ] || { echo "error: $(GUEST_NUPKG_PATH) is not there; restore puts it in NUGET_PACKAGES" >&2; exit 1; }
	docker run --platform linux/amd64 --rm \
		-e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
		-e DOTNET_TYPELOADER_TRACE_INTERFACE_RESOLUTION=0 \
		-w $(SRC_DIR) \
		--mount type=bind,source="$(ARTIFACTS_DIR)/$(GUEST_PROJECT)/release",target=$(BIN_DIR) \
		--mount type=bind,source="$(GUEST_DIR)",target=$(SRC_DIR) \
		$(if $(GUEST_PACKAGE),--mount type=bind$(COMMA)source="$(GUEST_NUPKG_PATH)"$(COMMA)target=$(PACKAGE_DIR)/$(GUEST_NUPKG)$(COMMA)readonly) \
		$(SHARED_MOUNT) \
		$(BFLAT_DOCKER_ARGS) \
		$(BFLAT_IMAGE) \
		bflat build --arch $(GUEST_ARCH) --os linux --stdlib dotnet --libc $(GUEST_LIBC) \
		$(OPT_FLAGS) \
		$(TRIM_FLAGS) \
		--no-pie \
		--no-pthread \
		--no-globalization \
		--nostdlibrefs \
		$(GUEST_SUBSTITUTIONS) \
		$(BFLAT_REFS) \
		--extlib $(GUEST_EXTLIB) \
		$(foreach object,$(GUEST_OBJECTS),--ldflags=$(SRC_DIR)/$(object)) \
		--map $(SRC_DIR)/Program.map.xml \
		$(ISA_GATES) \
		$(GUEST_LINK_FLAGS) \
		$(BFLAT_EXTRA_FLAGS) \
		$(GUEST_OUT) \
		$(GUEST_SOURCES)
	@len=$$(sed -n 's/.*Name="__embedded_resourcedata" Length="\([0-9]*\)".*/\1/p' $(GUEST_DIR)/Program.map.xml); \
	rm -f $(GUEST_DIR)/Program.map.xml; \
	if [ -z "$$len" ]; then echo "error: could not read __embedded_resourcedata from the ILC map" >&2; exit 1; fi; \
	if [ "$$len" != "0" ]; then echo "error: the guest image embeds $$len bytes of manifest resources; the guest reads none, find the assembly that added them" >&2; exit 1; fi; \
	echo "Resource verification: OK - no manifest resources in the guest image"
	mkdir -p $(GUEST_DIR)/bin
	$(GUEST_POST_LINK)
	mv -f $(GUEST_DIR)/Program $(GUEST_DIR)/bin/$(GUEST_NAME)
	@# The flat ROM image and instruction section bflat writes beside an Airbender ELF.
	@for ext in bin text; do \
		if [ -f $(GUEST_DIR)/Program.$$ext ]; then mv -f $(GUEST_DIR)/Program.$$ext $(GUEST_DIR)/bin/$(GUEST_NAME).$$ext; fi; \
	done
	@# Logged so a change's effect on the ROM budget shows in CI.
	@for ext in bin text; do \
		if [ -f $(GUEST_DIR)/bin/$(GUEST_NAME).$$ext ]; then echo "Guest image size: $(GUEST_NAME).$$ext $$(wc -c < $(GUEST_DIR)/bin/$(GUEST_NAME).$$ext | tr -d ' ') bytes"; fi; \
	done

# Assembled by the bflat image's own clang, for the ISA the gates above allow.
$(GUEST_DIR)/%.o: $(GUEST_DIR)/%.S
	docker run --platform linux/amd64 --rm \
		-w $(SRC_DIR) \
		--mount type=bind,source="$(GUEST_DIR)",target=$(SRC_DIR) \
		--entrypoint clang \
		$(BFLAT_IMAGE) \
		--target=riscv64-unknown-elf -march=rv64im -mabi=lp64 -mno-relax -c $*.S -o $*.o

# SP1 and OpenVM take the SSZ payload as-is; the shared fixtures are framed for
# ZisK (8-byte little-endian length, payload, padding to 8), so the frame is
# stripped here. Unused by ZisK, which reads the framed fixture directly.
# The length is asserted rather than sliced: a slice would clamp a truncated or
# unframed file to a short payload and exit 0, and the guest would then fail deep
# inside SSZ decoding, reading as a broken guest rather than a bad fixture.
$(GUEST_DIR)/bin/%.raw: $(GUEST_DIR)/bin/%
	python3 -c "import struct,sys; b=open(sys.argv[1],'rb').read(); n=struct.unpack_from('<Q',b,0)[0]; assert 8+n <= len(b), f'framed length {n} exceeds the {len(b)}-byte file'; open(sys.argv[2],'wb').write(b[8:8+n])" $< $@

# Every runner needs INPUT. Checked in the recipe rather than as a conditional:
# a conditional is evaluated while reading the file and would abort `make build`
# too.
REQUIRE_INPUT = [ -n "$(INPUT)" ] || { echo "error: INPUT is not set - make run INPUT=<fixture>.ssz" >&2; exit 1; }

build-run: build run

clean:
	rm -rf \
		$(GUEST_DIR)/bin/** \
		$(GUEST_DIR)/Program \
		$(GUEST_DIR)/Program.bin \
		$(GUEST_DIR)/Program.text \
		$(GUEST_DIR)/Program.o \
		$(GUEST_DIR)/Program.map.xml \
		$(addprefix $(GUEST_DIR)/,$(GUEST_OBJECTS))
	dotnet clean -c release $(MAKEFILE_DIR)/../Stateless.slnx

.PHONY: \
	build \
	build-run \
	dotnet-build \
	run \
	clean
