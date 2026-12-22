#!/bin/sh
#
# libripcord: build the Mbed TLS ECP/MPI layer, for the host or a cross target, and nothing else.
#
# ports/libripcord/crypto/rc_ecdh.c delegates ECDH over P-256/P-521 to Mbed TLS (rc_ecdh.h says why).
# A build without a packaged library makes its own with this script. Mbed TLS is not vendored: the
# source is fetched from a pinned, hash-verified upstream release at build time into a gitignored
# directory.
#
# The version is pinned to 2.28.8 to match devkitPro's 3ds-mbedtls. 3.x moved struct fields behind
# accessors, so rc_ecdh.c would need a second code path.
#
#     PREFIX=<dir> ./build-mbedtls.sh                       cross-build for the Vita (the default)
#     PREFIX=<dir> CROSS= ./build-mbedtls.sh                 build for this machine, for the host tests
#     PREFIX=<dir> CROSS=arm-none-eabi- ./build-mbedtls.sh   some other toolchain
#
# Callers: the host test suite, whose Makefile runs this with CROSS= (empty); the PS3 port, built by
# hand with CROSS=powerpc64-ps3-elf- (its Makefile gives the command); and a Vita build, which is not
# in this tree. The 3DS does not need it.

set -eu

VERSION=2.28.8
SHA256=4fef7de0d8d542510d726d643350acb3cdb9dc76ad45611b59c9aa08372b4213
URL="https://codeload.github.com/Mbed-TLS/mbedtls/tar.gz/refs/tags/v${VERSION}"

# The default names vitasdk's triple. Every caller in this tree sets CROSS explicitly.
CROSS="${CROSS-arm-vita-eabi-}"   # CROSS= (empty) means the host compiler, not the default
TOOLS=$(cd "$(dirname "$0")" && pwd)
PREFIX="${PREFIX:?set PREFIX to where the library should be installed}"
WORK="$PREFIX/src"
CONFIG="$TOOLS/ripcord-mbedtls-config.h"

# The translation units the ECP/MPI layer needs: bignum (mbedtls_mpi_*), ecp + ecp_curves
# (mbedtls_ecp_*), platform_util (mbedtls_platform_zeroize) and constant_time (helpers the others call).
MODULES="bignum ecp ecp_curves platform_util constant_time"

if [ -f "$PREFIX/lib/libmbedcrypto.a" ] && [ "$PREFIX/lib/libmbedcrypto.a" -nt "$CONFIG" ]; then
    echo "mbedtls: up to date ($PREFIX/lib/libmbedcrypto.a)"
    exit 0
fi

command -v "${CROSS}gcc" >/dev/null 2>&1 || {
    echo "error: ${CROSS}gcc not on PATH - is VITASDK/bin exported?" >&2; exit 1; }

mkdir -p "$WORK" "$PREFIX/lib"

TARBALL="$WORK/mbedtls-${VERSION}.tar.gz"
if [ ! -f "$TARBALL" ]; then
    echo "mbedtls: fetching ${VERSION}"
    curl -fsSL -o "$TARBALL.part" "$URL"
    mv "$TARBALL.part" "$TARBALL"
fi

# Verify before extracting.
echo "mbedtls: verifying"
ACTUAL=$(sha256sum "$TARBALL" | cut -d' ' -f1)
if [ "$ACTUAL" != "$SHA256" ]; then
    echo "error: sha256 mismatch for $TARBALL" >&2
    echo "  expected $SHA256" >&2
    echo "  actual   $ACTUAL" >&2
    echo "  refusing to build. Delete the file to re-fetch, or check why upstream changed." >&2
    exit 1
fi

SRC="$WORK/mbedtls-${VERSION}"
[ -d "$SRC" ] || tar xzf "$TARBALL" -C "$WORK"

echo "mbedtls: building $MODULES for ${CROSS%-}"
mkdir -p "$WORK/obj"
CFLAGS="-O2 -std=c99 -Wall -ffunction-sections -fdata-sections"
CFLAGS="$CFLAGS -I$SRC/include -I$TOOLS -DMBEDTLS_CONFIG_FILE=<ripcord-mbedtls-config.h>"
OBJS=""
for m in $MODULES; do
    "${CROSS}gcc" $CFLAGS -c "$SRC/library/$m.c" -o "$WORK/obj/$m.o"
    OBJS="$OBJS $WORK/obj/$m.o"
done

rm -f "$PREFIX/lib/libmbedcrypto.a"
"${CROSS}ar" rcs "$PREFIX/lib/libmbedcrypto.a" $OBJS

# Headers: rc_ecdh.c includes <mbedtls/ecp.h> and friends. Copying them keeps the include path
# independent of where the source was unpacked.
rm -rf "$PREFIX/include"
mkdir -p "$PREFIX/include"
cp -r "$SRC/include/mbedtls" "$PREFIX/include/"
cp "$CONFIG" "$PREFIX/include/"

echo "mbedtls: $(${CROSS}size -t "$PREFIX/lib/libmbedcrypto.a" 2>/dev/null | tail -1 | awk '{print $1" bytes text"}')"
echo "mbedtls: installed to $PREFIX"
