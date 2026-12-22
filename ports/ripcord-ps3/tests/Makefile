# ripcord-ps3: host-side self-tests.
#
# Builds for this machine, not the PS3: plain C99, no PSL1GHT, no SPU toolchain, no console.
#
#     make            build and run
#     make build      build only
#     make clean
#
# No vector file: the parameter sets under test are literals in h264_test.c, and its slice headers are
# built by a bit writer in the same file.
#
# Override the compiler the usual way (CC=clang, CC=gcc-13, ...).

CC     ?= cc

# -Werror, with the same set ripcord-3ds uses.
CFLAGS ?= -std=c99 -O2 -g -Wall -Wextra -Werror -Wshadow -Wconversion -Wsign-conversion

PORT_ROOT := ..
BUILD     := build

H264_TARGET := $(BUILD)/h264_test
H264_SOURCES := \
	$(PORT_ROOT)/source/media/rc_h264_bits.c \
	$(PORT_ROOT)/source/media/rc_h264_params.c \
	$(PORT_ROOT)/source/media/rc_h264_annexb.c \
	h264_test.c

# The CSPRNG seam's platform-independent half: chunking, partial-failure handling, the init gate, and
# the mbedtls inversion. rc_random_ps3.c is built unmodified against stub-sdk/, which stands in for
# PSL1GHT's <lv2/system.h>; random_test.c supplies sysGetRandomNumber itself. This does not test lv2:
# the two [X] facts about the real call are settled on hardware.
#
# -I$(CORE) reaches libripcord for util/rc_random.h.
RANDOM_TARGET := $(BUILD)/random_test
RANDOM_SOURCES := \
	$(PORT_ROOT)/source/platform/rc_random_ps3.c \
	random_test.c

CORE := $(PORT_ROOT)/../libripcord

# The background's twelve colours. rc_wave.c is plain arithmetic over a pixel buffer, so it is asserted
# here. It needs the host platform seam from ports/libripcord/tests for its clock, and a stub for rc_log.
WAVE_TARGET := $(BUILD)/wave_test
WAVE_SOURCES := \
	$(PORT_ROOT)/source/ui/rc_wave.c \
	$(CORE)/tests/rc_platform_host.c \
	wave_test.c

CHORD_TARGET := $(BUILD)/chord_test
CHORD_SOURCES := \
	$(PORT_ROOT)/source/input/rc_chord.c \
	chord_test.c

.PHONY: all check build clean

all: check

check: $(H264_TARGET) $(RANDOM_TARGET) $(WAVE_TARGET) $(CHORD_TARGET)
	./$(H264_TARGET)
	./$(RANDOM_TARGET)
	./$(WAVE_TARGET)
	./$(CHORD_TARGET)

build: $(H264_TARGET) $(RANDOM_TARGET) $(WAVE_TARGET) $(CHORD_TARGET)

$(H264_TARGET): $(H264_SOURCES)
	@mkdir -p $(@D)
	$(CC) $(CFLAGS) -o $@ $(H264_SOURCES)

$(RANDOM_TARGET): $(RANDOM_SOURCES) stub-sdk/lv2/system.h
	@mkdir -p $(@D)
	$(CC) $(CFLAGS) -I stub-sdk -I $(CORE) -o $@ $(RANDOM_SOURCES)

$(WAVE_TARGET): $(WAVE_SOURCES)
	@mkdir -p $(@D)
	$(CC) $(CFLAGS) -I $(PORT_ROOT)/source/ui -I $(CORE)/util -I $(CORE)/platform \
		-o $@ $(WAVE_SOURCES) -lm

$(CHORD_TARGET): $(CHORD_SOURCES)
	@mkdir -p $(@D)
	$(CC) $(CFLAGS) -I $(PORT_ROOT)/source/input -I $(CORE)/input -o $@ $(CHORD_SOURCES)

clean:
	rm -rf $(BUILD)
