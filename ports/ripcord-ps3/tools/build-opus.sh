#!/bin/sh
#
# ripcord-ps3: cross-build libopus for the PS3's PPE.
#
# The console's audio is Opus: 48 kHz stereo in 10 ms frames. ps3dev's portlibs carry no Opus, so it is
# built here: fetched from a pinned, hash-verified upstream release at build time into a gitignored
# directory, never vendored. Opus is BSD-3-Clause.
#
# Built as float, not fixed point. The 1.5 series' neural extensions (DRED, deep PLC, OSCE) are switched
# off.
#
#     PS3DEV=... PSL1GHT=... ./build-opus.sh [output-dir]
#
# Produces libopus.a and prints the include path a caller needs.

set -eu

VERSION=1.5.2
SHA256=65c1d2f78b9f2fb20082c38cbe47c951ad5839345876e46941612ee87f9a7ce1
URL="https://downloads.xiph.org/releases/opus/opus-${VERSION}.tar.gz"

: "${PS3DEV:?set PS3DEV - see ports/ripcord-ps3/SETUP.md}"
: "${PSL1GHT:?set PSL1GHT - it is the same directory as PS3DEV}"

HERE=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
OUT=${1:-"$HERE/../third-party/opus"}
mkdir -p "$OUT"
OUT=$(CDPATH= cd -- "$OUT" && pwd)

PREFIX="$PS3DEV/ppu/bin/powerpc64-ps3-elf-"

TARBALL="$OUT/opus-${VERSION}.tar.gz"
SRC="$OUT/opus-${VERSION}"

if [ ! -d "$SRC" ]; then
    [ -f "$TARBALL" ] || curl -sSL -o "$TARBALL" "$URL"
    echo "$SHA256  $TARBALL" | sha256sum -c - >/dev/null
    tar xzf "$TARBALL" -C "$OUT"
fi

BUILD="$OUT/build"
mkdir -p "$BUILD"

cd "$BUILD"
if [ ! -f Makefile ]; then
    # --host without --build is enough for autotools to treat this as a cross-compile; the rest
    # switches off everything that is not the decoder. -mcpu=cell and -mhard-float match the port's own
    # flags.
    "$SRC/configure" \
        --host=powerpc64-ps3-elf \
        --prefix="$OUT" \
        --disable-shared --enable-static \
        --disable-doc --disable-extra-programs \
        --disable-stack-protector \
        --disable-deep-plc --disable-dred --disable-osce \
        CC="${PREFIX}gcc" AR="${PREFIX}ar" RANLIB="${PREFIX}ranlib" \
        CFLAGS="-O2 -mcpu=cell -mhard-float" \
        >/dev/null
fi

make -j"$(nproc 2>/dev/null || echo 2)" >/dev/null
make install >/dev/null

echo "libopus:  $OUT/lib/libopus.a"
echo "include:  $OUT/include/opus"
