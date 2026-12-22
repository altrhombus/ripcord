#!/bin/sh
#
# ripcord-ps3: cross-build openh264's H.264 decoder for the PS3's PPE, and nothing else.
#
# openh264 is not vendored: it is fetched from a pinned, hash-verified upstream release at build time
# into a gitignored directory. DECODE.md section 1 covers the choice of decoder.
#
# Nothing in openh264 is patched. Two things it expects are missing on a bare newlib target and are
# handled from outside: <stdio.h> is force-included, and <sys/sysctl.h> is supplied by tools/shim.
#
# One file is not built: WelsThread.cpp, which does not compile against PSL1GHT's pthreads-embedded.
# Nothing the decoder needs refers to it. ProcessorCount resolves to 1 through openh264's own fallback.
#
#     PS3DEV=... PSL1GHT=... ./build-openh264.sh [output-dir]
#
# Produces libopenh264dec.a plus the include paths a caller needs, and prints them.
#
# [X] Not yet run on a console. The library builds and links for the PPE, and openh264 decodes this
# project's capture bit-exactly on big-endian PowerPC64 under qemu (DECODE.md section 1). Whether it
# decodes on the PPE itself, within the PS3's memory, is not established.

set -eu

VERSION=2.6.0
SHA256=558544ad358283a7ab2930d69a9ceddf913f4a51ee9bf1bfb9e377322af81a69
URL="https://codeload.github.com/cisco/openh264/tar.gz/refs/tags/v${VERSION}"

: "${PS3DEV:?set PS3DEV - see ports/ripcord-ps3/SETUP.md}"
: "${PSL1GHT:?set PSL1GHT - it is the same directory as PS3DEV}"

HERE=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
OUT=${1:-"$HERE/../third-party/openh264"}
mkdir -p "$OUT"
OUT=$(CDPATH= cd -- "$OUT" && pwd)

PREFIX="$PS3DEV/ppu/bin/powerpc64-ps3-elf-"
CXX="${PREFIX}g++"
CC="${PREFIX}gcc"
AR="${PREFIX}ar"

TARBALL="$OUT/openh264-${VERSION}.tar.gz"
SRC="$OUT/openh264-${VERSION}"

if [ ! -d "$SRC" ]; then
    [ -f "$TARBALL" ] || curl -sSL -o "$TARBALL" "$URL"
    echo "$SHA256  $TARBALL" | sha256sum -c - >/dev/null
    tar xzf "$TARBALL" -C "$OUT"
fi

INC="-I$SRC/codec/decoder/core/inc -I$SRC/codec/decoder/plus/inc -I$SRC/codec/common/inc \
     -I$SRC/codec/api/wels -I$SRC/codec/api -I$HERE/shim -I$PSL1GHT/ppu/include"

# -O2 only: openh264 is the file probe's decoder and the live path's fallback; the stream is decoded by
# the console's own decoder (source/media/rc_decode_vdec.c).
# -std=gnu++11, not -std=c++11: strict ISO mode defines __STRICT_ANSI__, under which newlib hides
# vsnprintf, which openh264 calls.
FLAGS="-O2 -std=gnu++11 -include stdio.h $INC"

OBJ="$OUT/obj"
mkdir -p "$OBJ"
rm -f "$OBJ"/*.o

for f in "$SRC"/codec/decoder/core/src/*.cpp \
         "$SRC"/codec/decoder/plus/src/*.cpp \
         "$SRC"/codec/common/src/*.cpp; do
    b=$(basename "$f" .cpp)
    # WelsThread.cpp cannot build here: CWelsThread constructs a pte_handle_t from an int, and PSL1GHT's
    # pthreads-embedded defines that as a struct with no such constructor. Nothing the decoder needs
    # refers to it. WelsThreadLib.cpp, which provides the mutex and event primitives the decoder calls,
    # builds once tools/shim supplies <sys/sysctl.h>.
    case "$b" in WelsThread) continue ;; esac
    $CXX -c $FLAGS -o "$OBJ/$b.o" "$f"
done

$CC -c -O2 -I"$HERE/shim" -o "$OBJ/rc_sysctl_stub.o" "$HERE/shim/rc_sysctl_stub.c"

rm -f "$OUT/libopenh264dec.a"
$AR crs "$OUT/libopenh264dec.a" "$OBJ"/*.o

cat <<EOF
openh264 ${VERSION} decoder built for the PPE.

  library   $OUT/libopenh264dec.a
  includes  -I$SRC/codec/api/wels -I$SRC/codec/api
  link      -lpthread   (PSL1GHT's, for openh264's mutexes and condition variables)
EOF
