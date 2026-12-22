# ripcord-ps3: the PlayStation 3 build.
#
# Produces ripcord-ps3.self, runnable from a homebrew-enabled console. Requires PSL1GHT and the ps3dev
# PPU toolchain: https://github.com/ps3dev/PSL1GHT. Set $PS3DEV and $PSL1GHT.
#
#     make            build ripcord-ps3.self
#     make clean
#     make test       run the host-side tests (no PS3 involved): tests/Makefile and ports/libripcord/tests
#
# Written against ps3dev nightly-2026-07-26 (GCC 7.2.0, PSL1GHT f649a08) on Ubuntu 26.04.
#
# Before editing the packaging rules below, read SETUP.md section 6.
#
# Not in Ripcord.slnx and not buildable by dotnet.

ifeq ($(strip $(PS3DEV)),)
$(error PS3DEV is not set. Install the ps3dev toolchain and export PS3DEV - see the URL above)
endif
ifeq ($(strip $(PSL1GHT)),)
$(error PSL1GHT is not set. Install PSL1GHT and export PSL1GHT - see the URL above)
endif

# Pinned so the order of the rules below cannot change the default goal.
.DEFAULT_GOAL := all

PREFIX := $(PS3DEV)/ppu/bin/powerpc64-ps3-elf-
CC     := $(PREFIX)gcc
CXX    := $(PREFIX)g++
AS     := $(PREFIX)as
STRIP  := $(PREFIX)strip

# The SPU toolchain. spu/ is built by SPU_CC into an ELF, the ELF becomes a binary blob, and the PPU
# assembler assembles the blob into the PPU binary.
SPU_PREFIX := $(PS3DEV)/spu/bin/spu-
SPU_CC     := $(SPU_PREFIX)gcc
BIN2S      := $(PS3DEV)/bin/bin2s

# Packaging tools, all from $(PS3DEV)/bin. A plain `make` needs sprxlinker, make_self and fself; `make
# pkg` uses the rest.
SPRX           := $(PS3DEV)/bin/sprxlinker
SELF           := $(PS3DEV)/bin/make_self
FSELF          := $(PS3DEV)/bin/fself
SELF_NPDRM     := $(PS3DEV)/bin/make_self_npdrm
SFO            := $(PS3DEV)/bin/sfo
PKG            := $(PS3DEV)/bin/pkg
PKG_FINALIZE   := $(PS3DEV)/bin/package_finalize
SFOXML         := $(PS3DEV)/bin/sfo.xml

# The icon the XMB shows, drawn from brand/ripcord-ground.svg and brand/ripcord-mark-ondark.svg by
# tools/make-icon.py. Deferred (=) because $(BUILD) is defined further down.
ICON0           = $(BUILD)/ICON0.PNG

# APPID is what creates /dev_hdd0/game/RIPC00003/ on install. CONTENTID follows the
# UP0001-<appid>_00-<16 chars> shape, and the NPDRM output filename must be exactly EBOOT.BIN.
#
# The build number appears in three places that must agree: the version the XMB shows, the beacon file,
# and the first line of both logs. Its counter lives in .buildno at the port root, not under build/, so
# `make clean` does not reset it. It is gitignored.
BUILDNO_FILE := .buildno
BUILD_NO      = $(shell cat $(BUILDNO_FILE) 2>/dev/null || echo 0)

# Appended to the build id. Empty for a developer build; CI passes BUILD_ORIGIN=ci, which keeps a CI
# "b35ci" distinct from a local "b35". The suffix does not reach the XMB, which shows APP_VER: the
# log's first line is the authoritative answer. A release build does not use the counter: see
# RELEASE_TAG below.
BUILD_ORIGIN ?=

# APP_VER is an NN.NN string made from the build number: b432 is 04.32. It is recursively expanded (=)
# so the number is read when the packaging recipe runs, after the compile step has bumped it.
TITLE     = Ripcord

# A release is versioned by its tag. Pass RELEASE_TAG=ps3-v1.0 and the package carries 01.00; leave it
# unset and APP_VER comes from the build counter. Two digits each: ps3-v1.1 -> 01.01, ps3-v2.0 -> 02.00.
# A tag that does not parse is an error. The tag namespace is the port's own, independent of the dotnet
# client's versions.
#
# A counter past 9999 produces a package that installs, refuses to launch, and blocks every later
# install until the title is deleted by hand.
RELEASE_TAG ?=
ifneq ($(strip $(RELEASE_TAG)),)
RELEASE_MAJOR := $(shell printf '%s' '$(RELEASE_TAG)' | sed -n 's/^ps3-v\([0-9][0-9]*\)\.\([0-9][0-9]*\)$$/\1/p')
RELEASE_MINOR := $(shell printf '%s' '$(RELEASE_TAG)' | sed -n 's/^ps3-v\([0-9][0-9]*\)\.\([0-9][0-9]*\)$$/\2/p')
ifeq ($(strip $(RELEASE_MAJOR)),)
$(error RELEASE_TAG='$(RELEASE_TAG)' is not of the form ps3-v<major>.<minor>, e.g. ps3-v1.0)
endif
APP_VER    = $(shell printf '%02d.%02d' $(RELEASE_MAJOR) $(RELEASE_MINOR))
RELEASE_ID := v$(RELEASE_MAJOR).$(RELEASE_MINOR)
else
APP_VER    = $(shell printf '%02d.%02d' $$(( $(BUILD_NO) / 100 )) $$(( $(BUILD_NO) % 100 )))
RELEASE_ID :=
endif
APPID     := RIPC00003
CONTENTID := UP0001-$(APPID)_00-0000000000000000

# The portable protocol core. source/platform/rc_platform_ps3.c implements its seam,
# ports/libripcord/platform/rc_platform.h.
CORE  := ../libripcord
BUILD := build
APP   := ripcord-ps3
NOTICES := $(BUILD)/THIRD-PARTY-NOTICES.txt

# Architecture flags, as PSL1GHT's own projects compile: -mcpu=cell plus MACHDEP, the float ABI and
# scheduling flags every PSL1GHT library is built with. The -f*-sections half of MACHDEP is in CFLAGS
# below.
ARCH := -mcpu=cell -mhard-float -fmodulo-sched

# The log directory of last resort, used only when none of main.c's RC_PS3_LOG_DIRS accepts a file.
# /dev_hdd0/ exists on every PS3 however the program was started; the install directory exists only for
# a `make pkg` install.
LOG_DIR := /dev_hdd0/

# The network log: every log line is also sent as a UDP datagram here (source/net/rc_netlog.h).
# Override on the command line: make RC_NETLOG_HOST=192.168.1.10
# Listen for it with:  nc -u -l -p 9000      (or: socat -u UDP-RECV:9000 -)
RC_NETLOG_HOST ?= 192.168.1.10
RC_NETLOG_PORT ?= 9000

# -Wframe-larger-than guards the stack: the deepest path, the audio loss-concealment chain, is deep by
# cumulative call depth, not by one oversized local. See "The main thread's stack" in BRINGUP.md.
#
# -std=gnu99, not -std=c99: PSL1GHT's headers use `asm`, which is not a keyword in strict ISO mode.
# tests/Makefile stays on -std=c99: nothing it builds touches the SDK.
#
# -MMD -MP write header dependencies as .d files, included at the bottom of this file.
DEPFLAGS := -MMD -MP

CFLAGS := $(ARCH) -std=gnu99 -O2 -g \
          -Wall -Wextra -Werror -Wshadow -Wconversion -Wsign-conversion \
          -Wframe-larger-than=8192 \
          -ffunction-sections -fdata-sections \
          -DRC_PROGRAM_DIR_FALLBACK='"$(LOG_DIR)"' \
          -DRC_PS3_APPID='"$(APPID)"' \
          -DRC_NETLOG_HOST='"$(RC_NETLOG_HOST)"' -DRC_NETLOG_PORT=$(RC_NETLOG_PORT) \
          -I$(CORE) -I$(BUILD) -Isource/platform -Isource/video -Isource/spu -Isource/net -Isource/media -Isource/coretest \
          -Isource/discovery -Isource/connect -Isource/input -Isource/ui -I$(CORE)/discovery -I$(CORE)/session -I$(CORE)/input -I$(CORE)/ui -I$(CORE)/net \
          -I$(CORE)/halyard -I$(CORE)/crypto -I$(CORE)/net -I$(CORE)/takion -I$(CORE)/stream -I$(CORE)/util -I$(CORE)/platform -Ispu \
          -I$(PSL1GHT)/ppu/include

# ps3dev's portlibs carry a standalone FreeType, used to read the console's own typefaces from
# /dev_flash/data/font at runtime (source/video/rc_sysfont.c). No font data is redistributed.
PORTLIBS := $(PS3DEV)/portlibs/ppu

LDFLAGS := $(ARCH) -Wl,--gc-sections -L$(PSL1GHT)/ppu/lib -L$(PORTLIBS)/lib

# FreeType and zlib for the console's typefaces, the pad, the RSX, sysutil, the console's video decoder,
# audio, the network, pthreads for openh264, and lv2.
# -lsysmodule is required beside -lnet: netInitialize() calls sysModuleLoad.
LIBS := -lfreetype -lz -lio -lrsx -lgcm_sys -lsysutil -lvdec -laudio -lnetctl -lnet -lsysmodule -lpthread -lrt -llv2

# Everything the application compiles as C: this port's own sources and the libripcord sources they
# call. rc_random_ps3.c is the only implementation of the CSPRNG seam; the file records what is
# confirmed and what is still [X].
SOURCES := \
	$(CORE)/util/rc_log.c \
	$(CORE)/util/rc_program_dir.c \
	source/platform/rc_platform_ps3.c \
	source/platform/rc_thermal.c \
	source/input/rc_pad_ps3.c \
	source/input/rc_chord.c \
	source/input/rc_osk_ps3.c \
	$(CORE)/ui/rc_session_state.c \
	$(CORE)/ui/rc_menu.c \
	source/ui/rc_shell.c \
	source/ui/rc_wave.c \
	source/platform/rc_random_ps3.c \
	source/platform/rc_stack_ps3.c \
	source/video/rc_video_ps3.c \
	source/video/rc_overlay.c \
	source/video/rc_status_screen.c \
	source/video/rc_sysfont.c \
	source/spu/rc_spu.c \
	source/spu/rc_spu_yuv.c \
	source/net/rc_netlog.c \
	source/media/rc_h264_annexb.c \
	source/media/rc_h264_bits.c \
	source/media/rc_h264_params.c \
	source/media/rc_vdec_probe.c \
	source/media/rc_decode_vdec.c \
	source/media/rc_decode_live.c \
	source/media/rc_audio_ps3.c \
	source/discovery/rc_discover.c \
	source/connect/rc_connect.c \
	source/connect/rc_pair_ps3.c \
	source/connect/rc_account_ps3.c \
	$(CORE)/discovery/halyard_discovery.c \
	$(CORE)/discovery/halyard_wake.c \
	$(CORE)/session/halyard_pairing_file.c \
	$(CORE)/session/halyard_control_probe.c \
	$(CORE)/session/halyard_regist_flow.c \
	$(CORE)/session/halyard_regist_message.c \
	$(CORE)/session/halyard_account_id.c \
	$(CORE)/halyard/halyard_registration.c \
	$(CORE)/session/halyard_control_session.c \
	$(CORE)/net/rc_tcp.c \
	$(CORE)/net/rc_udp.c \
	$(CORE)/takion/takion_message.c \
	$(CORE)/takion/takion_handshake.c \
	$(CORE)/takion/takion_data_chunk.c \
	$(CORE)/takion/takion_sack_chunk.c \
	$(CORE)/takion/takion_reassembler.c \
	$(CORE)/takion/takion_reliable_channel.c \
	$(CORE)/takion/takion_control_proto.c \
	$(CORE)/takion/takion_session_negotiator.c \
	$(CORE)/takion/senkusha_echo.c \
	$(CORE)/takion/takion_control_sealer.c \
	$(CORE)/stream/stream_packet_crypto.c \
	$(CORE)/stream/stream_demux.c \
	$(CORE)/stream/stream_header.c \
	$(CORE)/stream/fec_galois.c \
	$(CORE)/stream/fec_reed_solomon.c \
	$(CORE)/session/halyard_launch_spec.c \
	$(CORE)/stream/stream_key_schedule.c \
	$(CORE)/crypto/rc_ecdh.c \
	$(CORE)/util/rc_base64.c \
	$(CORE)/util/rc_hex.c \
	$(CORE)/util/rc_text.c \
	source/app/main.c

# openh264, and the one C++ translation unit in this port: ISVCDecoder is an abstract class, so the file
# that drives it is C++ and everything it exposes is extern "C". tools/build-openh264.sh produces the
# library; run it once. It sits outside $(BUILD), gitignored, so `make clean` leaves it alone and
# `make distclean` removes it.
# Opus, the audio decoder, on the same terms: fetched and built by tools/build-opus.sh into a gitignored
# directory, never vendored. BSD-3-Clause.
OPUS_DIR ?= third-party/opus
OPUS_LIB := $(OPUS_DIR)/lib/libopus.a
OPUS_INC := -I$(OPUS_DIR)/include/opus

OPENH264_DIR ?= third-party/openh264
OPENH264_LIB := $(OPENH264_DIR)/libopenh264dec.a
OPENH264_SRC := $(OPENH264_DIR)/openh264-2.6.0
OPENH264_INC := -I$(OPENH264_SRC)/codec/api/wels -I$(OPENH264_SRC)/codec/api

CXXSOURCES := source/media/rc_decode_probe.cpp

# ---------------------------------------------------------------------------------------------------
# libripcord's own test suites, cross-compiled and run on the console. See source/coretest/.
#
# Each runner keeps its own main(), renamed at compile time with a -D so they can share one binary.
CORE_TEST_DIR := $(CORE)/tests
# Seven carry their own expectations; three more, and vector_runner (the control crypto), check against
# .kat vectors.
CORE_TEST_RUNNERS := discovery session takion fec stream_header stream_demux input \
                     stream_crypto ecdh control_proto
CORE_TEST_EXTRA_OBJS := $(BUILD)/ct_vector_runner.o

# The core sources the runners need, minus every one that SOURCES already compiles: a source in both
# lists would define the same symbols twice. The runners link the application's strict objects, so the
# relaxed CORE_TEST_CFLAGS never build application code.
CORE_TEST_SUPPORT := \
	$(CORE)/crypto/rc_aes.c $(CORE)/crypto/rc_gcm.c $(CORE)/crypto/rc_modes.c \
	$(CORE)/crypto/rc_sha256.c \
	$(CORE)/halyard/halyard_control_crypto.c \
	$(CORE)/input/halyard_input.c \
	$(CORE)/session/halyard_control_arm.c $(CORE)/session/halyard_ctrl_message.c \
	$(CORE)/session/halyard_sess_fields.c $(CORE)/session/halyard_sess_request.c \


# ECDH delegates elliptic-curve arithmetic to mbedtls (see rc_ecdh.h). Cross-build it with:
#
#     PREFIX=third-party/mbedtls CROSS=powerpc64-ps3-elf- sh ../libripcord/tools/build-mbedtls.sh
MBEDTLS_PREFIX := third-party/mbedtls
MBEDTLS_LIB    := $(MBEDTLS_PREFIX)/lib/libmbedcrypto.a
ECDH_CFLAGS    := -DRC_CRYPTO_MBEDTLS -isystem $(MBEDTLS_PREFIX)/include \
                  -DMBEDTLS_CONFIG_FILE='<ripcord-mbedtls-config.h>'

# Appended here because CFLAGS is a `:=` assignment made before ECDH_CFLAGS exists. CFLAGS_SDK_SOCKETS,
# defined below, inherits these.
CFLAGS += $(ECDH_CFLAGS) $(OPUS_INC) -isystem $(PORTLIBS)/include -isystem $(PORTLIBS)/include/freetype2

CORE_TEST_OBJS := $(BUILD)/ct_halyard_v1_constants.g.o \
                  $(addprefix $(BUILD)/ct_,$(notdir $(CORE_TEST_SUPPORT:.c=.o))) \
                  $(addprefix $(BUILD)/ct_,$(addsuffix _test.o,$(CORE_TEST_RUNNERS))) \
                  $(CORE_TEST_EXTRA_OBJS) \
                  $(BUILD)/rc_core_tests.o

# The runners build with -Wall alone: they are the core's tests, and this port's flag set is stricter
# than the one ports/libripcord/tests uses. The per-directory includes mirror that Makefile's INCLUDES:
# the core's sources include each other by bare filename.
CORE_TEST_CFLAGS := $(ARCH) -std=gnu99 -O2 -g -Wall -I$(CORE) -I$(CORE_TEST_DIR) \
                    -I$(CORE)/crypto -I$(CORE)/halyard -I$(CORE)/platform \
                    -Isource/coretest -I$(PSL1GHT)/ppu/include $(ECDH_CFLAGS)

# ---------------------------------------------------------------------------------------------------
# The SPE program.
#
# SPU_ARCH is spu_rules' MACHDEP for the SPU. -lsputhread provides spu_thread_exit.
#
# Warnings are the port's usual set minus -Wconversion and -Wsign-conversion: spu_mfcio.h's inline
# intrinsics mix widths by design.
SPU_ARCH   := -mdual-nops -fmodulo-sched -ffunction-sections -fdata-sections
SPU_CFLAGS := $(SPU_ARCH) -std=gnu99 -O2 -Wall -Wextra -Werror -Wshadow \
              -Ispu -I$(PSL1GHT)/spu/include
SPU_LDFLAGS := $(SPU_ARCH) -L$(PSL1GHT)/spu/lib
SPU_LIBS    := -lsputhread

SPU_SOURCES := spu/rc_spu_probe.c
SPU_NAME    := rc_spu_probe

# The second SPE image, the colour conversion. The probe is a one-shot that exits; this one waits on a
# mailbox forever.
SPU2_SOURCES := spu/rc_spu_yuv.c
SPU2_NAME    := rc_spu_yuv

.PHONY: all clean distclean test pkg run

all: $(APP).self

# SPE ELF -> raw blob -> assembled object, plus a header. bin2s derives its symbol names from the
# filename (rc_spu_probe.bin -> rc_spu_probe_bin).
$(BUILD)/$(SPU_NAME).elf: $(SPU_SOURCES)
	@mkdir -p $(@D)
	@test -x "$(SPU_CC)" || { echo "ERROR: spu-gcc not found at $(SPU_CC) - the SPU half of the toolchain is missing"; exit 1; }
	$(SPU_CC) $(SPU_CFLAGS) $(SPU_LDFLAGS) -o $@ $(SPU_SOURCES) $(SPU_LIBS)

# The heartbeat's local-store address, read from the linked SPU image. The PPE reads that address with
# sysSpuThreadReadLocalStorage when a job does not complete; see spu/rc_spu_phase.h.
$(BUILD)/rc_spu_symbols.h: $(BUILD)/$(SPU_NAME).elf
	@addr=$$($(SPU_PREFIX)nm $< | awk '$$3 == "g_rc_spu_heartbeat" { print $$1 }'); \
	 args=$$($(SPU_PREFIX)nm $< | awk '$$3 == "g_rc_spu_args" { print $$1 }'); \
	 if [ -z "$$addr" ] || [ -z "$$args" ]; then echo "ERROR: probe symbols not found in $<"; exit 1; fi; \
	 entry=$$($(SPU_PREFIX)readelf -h $< | awk '/Entry point/ { print $$4 }'); \
	 printf '/* Generated by the Makefile from the linked SPU image. Not checked in. */\n' > $@; \
	 printf '#define RC_SPU_HEARTBEAT_ADDR 0x%s\n#define RC_SPU_ARGS_ADDR 0x%s\n#define RC_SPU_IMAGE_ENTRY %s\n' \
	        "$$addr" "$$args" "$$entry" >> $@; \
	 echo "  spu heartbeat 0x$$addr, args 0x$$args, entry $$entry"

$(BUILD)/$(SPU_NAME).bin: $(BUILD)/$(SPU_NAME).elf
	cp $< $@

$(BUILD)/$(SPU2_NAME).elf: $(SPU2_SOURCES)
	@mkdir -p $(@D)
	@test -x "$(SPU_CC)" || { echo "ERROR: spu-gcc not found at $(SPU_CC)"; exit 1; }
	$(SPU_CC) $(SPU_CFLAGS) $(SPU_LDFLAGS) -o $@ $(SPU2_SOURCES) $(SPU_LIBS)

$(BUILD)/$(SPU2_NAME).bin: $(BUILD)/$(SPU2_NAME).elf
	cp $< $@

$(BUILD)/$(SPU2_NAME)_bin.o: $(BUILD)/$(SPU2_NAME).bin
	$(BIN2S) -a 64 $< | $(AS) -o $@
	@printf 'extern const unsigned char %s_bin_end[];\nextern const unsigned char %s_bin[];\nextern const unsigned int %s_bin_size;\n' \
	        $(SPU2_NAME) $(SPU2_NAME) $(SPU2_NAME) > $(BUILD)/$(SPU2_NAME)_bin.h

$(BUILD)/$(SPU_NAME)_bin.o: $(BUILD)/$(SPU_NAME).bin
	$(BIN2S) -a 64 $< | $(AS) -o $@
	@printf 'extern const unsigned char %s_bin_end[];\nextern const unsigned char %s_bin[];\nextern const unsigned int %s_bin_size;\n' \
	        $(SPU_NAME) $(SPU_NAME) $(SPU_NAME) > $(BUILD)/$(SPU_NAME)_bin.h

# Regenerated, and the counter bumped, whenever a source file changes, so an unchanged tree keeps its
# number. The SPU sources count too, or a changed SPE kernel ships under the old build id.
$(BUILD)/rc_build_id.h: $(SOURCES) $(SPU_SOURCES) $(SPU2_SOURCES) $(CXXSOURCES)
	@mkdir -p $(@D)
	@if [ -n '$(RELEASE_ID)' ]; then \
	   id='$(RELEASE_ID)'; ver='$(RELEASE_MAJOR).$(RELEASE_MINOR)'; \
	 else \
	   n=$$(( $$(cat $(BUILDNO_FILE) 2>/dev/null || echo 0) + 1 )); \
	   echo $$n > $(BUILDNO_FILE); \
	   id="b$${n}$(BUILD_ORIGIN)"; \
	   ver=$$(printf '%d.%02d' $$(( $$n / 100 )) $$(( $$n % 100 ))); \
	 fi; \
	 printf '/* Generated by the Makefile. Not checked in. */\n' > $@; \
	 printf '#define RC_PS3_BUILD_ID "%s"\n' "$$id" >> $@; \
	 printf '#define RC_PS3_VERSION "%s"\n' "$$ver" >> $@; \
	 echo "  build id: $$id"

# The interoperability constants, generated at build time from the one committed JSON file and never
# committed as C. See NOTICE. halyard_control_crypto.c needs them.
#
# These must be defined above the rule that uses them: make expands a prerequisite list when it reads
# the file, and a variable defined further down yields an empty prerequisite.
BUNDLE    := ../../engine/data/halyard-v1-constants.json
GENERATED := $(BUILD)/halyard_v1_constants.g.c
PYTHON    ?= python3

$(GENERATED): $(BUNDLE) $(CORE)/tools/gen_constants.py
	@mkdir -p $(@D)
	$(PYTHON) $(CORE)/tools/gen_constants.py --registration --for ripcord-ps3 $(BUNDLE) $@

$(BUILD)/ct_halyard_v1_constants.g.o: $(GENERATED)
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<

$(BUILD)/ct_%.o: $(CORE)/crypto/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/discovery/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/halyard/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/input/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/session/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/stream/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/takion/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<
$(BUILD)/ct_%.o: $(CORE)/util/%.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<

# The runners themselves, each with its main() renamed so they can share a binary.
$(BUILD)/ct_%_test.o: $(CORE_TEST_DIR)/%_test.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -Dmain=$*_test_main -c -o $@ $<

# vector_runner does not follow the *_test.c naming, so it has its own rule.
$(BUILD)/ct_vector_runner.o: $(CORE_TEST_DIR)/vector_runner.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -Dmain=vector_runner_main -c -o $@ $<

$(BUILD)/rc_core_tests.o: source/coretest/rc_core_tests.c
	@mkdir -p $(@D)
	$(CC) $(CORE_TEST_CFLAGS) $(DEPFLAGS) -c -o $@ $<

$(BUILD)/rc_decode_probe.o: $(CXXSOURCES) $(OPENH264_LIB)
	@mkdir -p $(@D)
	$(CXX) -c $(ARCH) -std=gnu++11 -O2 -g -Wall -Isource/media -I$(CORE) $(OPENH264_INC) \
	       -I$(PSL1GHT)/ppu/include -o $@ $(CXXSOURCES)

# Fetched and hash-verified, not vendored. See tools/build-openh264.sh.
$(OPENH264_LIB):
	@echo "ERROR: $(OPENH264_LIB) missing - run tools/build-openh264.sh first"; exit 1

# Per-file objects: the C sources are compiled by $(CC) with -std=gnu99, and the link is $(CXX) so
# libstdc++ and its static initialisers come in.
#
# vpath works because the basenames across these directories are unique. Every source directory must
# appear here: one that is missing stops make with "No rule to make target" and leaves the previous
# package in place.
vpath %.c source/video $(CORE)/util $(CORE)/discovery $(CORE)/session $(CORE)/net $(CORE)/takion \
          $(CORE)/crypto $(CORE)/stream $(CORE)/halyard \
          source/platform source/spu source/net source/media source/discovery source/connect \
          source/app source/input source/ui $(CORE)/ui

COBJS := $(addprefix $(BUILD)/,$(notdir $(SOURCES:.c=.o)))

# The generated headers are order-only prerequisites (after the |): the build id changes on every
# source change, and a normal prerequisite would rebuild every object each time.
#
# Files that include PSL1GHT's socket headers get a relaxed flag set here, because the SDK's inline
# syscall wrappers convert int to u64. -Wno-sign-conversion is appended, not filtered out, because
# -Wconversion implies -Wsign-conversion for C. -include sys/time.h because PSL1GHT's <sys/socket.h>
# uses `struct timeval` without including it.
CFLAGS_SDK_SOCKETS := $(CFLAGS) -Wno-sign-conversion -include sys/time.h

# Every object that needs the relaxed flags. A list, not a wildcard: the relaxation drops a real
# warning class, so a file joins it deliberately. rc_stack_ps3.o is here for a thread syscall and
# rc_audio_ps3.o for the audio ones; the cause is the same.
SDK_SOCKET_OBJS := \
	$(BUILD)/halyard_control_session.o \
	$(BUILD)/halyard_control_probe.o \
	$(BUILD)/rc_pair_ps3.o \
	$(BUILD)/rc_tcp.o \
	$(BUILD)/rc_udp.o \
	$(BUILD)/rc_connect.o \
	$(BUILD)/takion_reliable_channel.o \
	$(BUILD)/rc_stack_ps3.o \
	$(BUILD)/rc_audio_ps3.o \
	$(BUILD)/rc_video_ps3.o \
	$(BUILD)/rc_spu_yuv.o

$(SDK_SOCKET_OBJS): CFLAGS := $(CFLAGS_SDK_SOCKETS)

$(BUILD)/%.o: %.c | $(BUILD)/rc_build_id.h $(BUILD)/rc_spu_symbols.h $(BUILD)/$(SPU_NAME)_bin.o $(BUILD)/$(SPU2_NAME)_bin.o
	@mkdir -p $(@D)
	$(CC) $(CFLAGS) $(DEPFLAGS) -c -o $@ $<

$(BUILD)/$(APP).elf: $(COBJS) $(BUILD)/$(SPU_NAME)_bin.o $(BUILD)/$(SPU2_NAME)_bin.o $(BUILD)/rc_decode_probe.o $(CORE_TEST_OBJS)
	@mkdir -p $(@D)
	$(CXX) $(LDFLAGS) -o $@ $(COBJS) $(BUILD)/$(SPU_NAME)_bin.o $(BUILD)/$(SPU2_NAME)_bin.o \
	       $(BUILD)/rc_decode_probe.o $(CORE_TEST_OBJS) $(OPENH264_LIB) $(OPUS_LIB) $(MBEDTLS_LIB) $(LIBS)

# The prepared ELF: strip, then sprxlinker, in that order. sprxlinker patches the PRX import stubs in
# .sceStub.text; without it the program dies before its first instruction and produces no output. It
# rewrites its argument, so it runs on a copy.
$(BUILD)/$(APP).ready.elf: $(BUILD)/$(APP).elf
	@test -x "$(SPRX)" || { echo "ERROR: sprxlinker not found at $(SPRX) - the build would silently produce an unrunnable binary. See this rule's comment."; exit 1; }
	cp $< $@
	$(STRIP) -g $@
	$(SPRX) $@

# elf -> self, following $(PSL1GHT)/ppu_rules' %.self rule: make_self produces the primary artifact and
# fself a secondary .fake.self beside it. Do not use fself for the primary: a fake SELF transfers to
# the ps3load listener and then does not launch.
$(APP).self: $(BUILD)/$(APP).ready.elf
	$(SELF) $< $@
	$(FSELF) $< $(APP).fake.self

# `make` alone gives ripcord-ps3.self, which ps3load sends over the network and most file-manager
# homebrew runs in place. `make pkg` gives ripcord-ps3.pkg, which installs through the console's own
# package installer, appears on the XMB, and creates /dev_hdd0/game/$(APPID)/. See SETUP.md section 6.
#
# The steps are the %.pkg rule in $(PSL1GHT)/ppu_rules, spelled out here because including ppu_rules
# would replace the warning and architecture flags set above.
$(ICON0): tools/make-icon.py ../../brand/ripcord-ground.svg ../../brand/ripcord-mark-ondark.svg
	@mkdir -p $(BUILD)
	python3 tools/make-icon.py $@

# The package must carry the notices: openh264, Opus and Mbed TLS each require their licence to travel
# with a binary distribution. The generator exits non-zero rather than emit a partial file.
$(NOTICES): tools/gen-third-party-notices.sh
	@mkdir -p $(@D)
	sh tools/gen-third-party-notices.sh $@

notices: $(NOTICES)

# The Makefile is a prerequisite so that a change to how PARAM.SFO is written rebuilds the package.
$(APP).pkg: $(BUILD)/$(APP).ready.elf $(ICON0) $(NOTICES) Makefile
	@rm -rf $(BUILD)/pkg
	@mkdir -p $(BUILD)/pkg/USRDIR
	cp $(ICON0) $(BUILD)/pkg/ICON0.PNG
	cp $(NOTICES) $(BUILD)/pkg/USRDIR/THIRD-PARTY-NOTICES.txt
	$(SELF_NPDRM) $< $(BUILD)/pkg/USRDIR/EBOOT.BIN $(CONTENTID) > /dev/null
	@sed 's/01\.00/$(APP_VER)/g' $(SFOXML) > $(BUILD)/sfo.xml
	$(SFO) --title "$(TITLE)" --appid "$(APPID)" -f $(BUILD)/sfo.xml $(BUILD)/pkg/PARAM.SFO
	$(PKG) --contentid $(CONTENTID) $(BUILD)/pkg/ $@ > /dev/null
	@cp $@ $(APP).gnpdrm.pkg
	$(PKG_FINALIZE) $(APP).gnpdrm.pkg

pkg: $(APP).pkg

.PHONY: notices

# The fast loop: sends the program to a ps3load listener on the console over TCP 4299 and relays its
# stdout back. The listener is multiMAN, or PSL1GHT's own samples/network/ps3load built and installed.
#
# Sends the .self, not the ELF: a raw ELF arrives intact and then does not start. The listener is
# one-shot and has to be launched again on the console before each run; "connection refused" usually
# means the last run consumed it.
#
#     make run PS3LOAD=tcp:192.168.1.42
run: $(APP).self
	@test -n "$(PS3LOAD)" || { echo "ERROR: set PS3LOAD, e.g. make run PS3LOAD=tcp:<console-ip>"; exit 1; }
	PS3LOAD=$(PS3LOAD) $(PS3DEV)/bin/ps3load $<

# This port's host tests, then libripcord's own suites. All run on the host with no console.
test:
	$(MAKE) -C tests
	$(MAKE) -C $(CORE)/tests

# clean leaves $(BUILDNO_FILE) and $(OPENH264_DIR) in place.
clean:
	rm -f $(APP).self $(APP).fake.self $(APP).pkg $(APP).gnpdrm.pkg
	rm -rf $(BUILD)

# Everything clean removes, plus the fetched openh264 tree.
distclean: clean
	rm -rf $(OPENH264_DIR)

# The dependency files DEPFLAGS produces. Not included for `clean`, which would rebuild them only to
# delete them.
ifeq (,$(filter clean distclean,$(MAKECMDGOALS)))
-include $(wildcard $(BUILD)/*.d)
endif
