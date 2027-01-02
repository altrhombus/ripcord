#!/bin/sh
#
# Assemble THIRD-PARTY-NOTICES.txt for the .pkg from the licences the build already fetched, so the
# file carries the licence of the exact version linked.
#
# It goes in the package because openh264 (BSD-2), Opus (BSD-3) and Mbed TLS (Apache-2.0) each require
# their notice to travel with a binary distribution, and a .pkg does not carry the repository's NOTICE.
#
#   - The three fetched dependencies require reproduction. If a licence file is missing, this script
#     exits non-zero and the package is not built.
#   - FreeType's obligation for binary form is a fixed disclaimer, emitted unconditionally. FTL.TXT is
#     included as well when the toolchain has it.
#   - zlib's licence asks nothing of a binary distribution. Included when found, as a courtesy.
set -e

OUT="${1:?usage: gen-third-party-notices.sh <output file>}"
TP="$(dirname "$0")/../third-party"
: "${PS3DEV:=$HOME/ps3dev}"
: "${PSL1GHT:=$PS3DEV}"

require() {
    # $1 = display name, $2 = the fetch directory (empty if the fetch never ran), $3 = licence file
    # inside it, $4 = what to do about it.
    if [ -z "$2" ]; then
        echo "gen-third-party-notices: $1 has not been fetched - no directory under $TP" >&2
        echo "  $4" >&2
        exit 1
    fi
    if [ ! -f "$2/$3" ]; then
        echo "gen-third-party-notices: $1 was fetched but carries no $3 at $2/$3" >&2
        echo "  the tarball layout changed; this script needs updating rather than re-running" >&2
        exit 1
    fi
}

# Versions come from the directory the fetch produced, so they cannot disagree with what was linked.
OPENH264_DIR=$(ls -d "$TP"/openh264/openh264-* 2>/dev/null | head -1)
OPUS_DIR=$(ls -d "$TP"/opus/opus-* 2>/dev/null | head -1)
MBEDTLS_DIR=$(ls -d "$TP"/mbedtls/src/mbedtls-* 2>/dev/null | head -1)

require "openh264" "$OPENH264_DIR" "LICENSE" "run tools/build-openh264.sh first"
require "Opus"     "$OPUS_DIR"     "COPYING" "run tools/build-opus.sh first"
require "Mbed TLS" "$MBEDTLS_DIR"  "LICENSE" "run ../libripcord/tools/build-mbedtls.sh first"

section() { printf '\n\n%s\n%s\n\n' "$1" "$(echo "$1" | tr '[:print:]' '-')"; }

# The PSL1GHT revision the binary was built from, as " (f649a08)", read from $PS3DEV/build.txt. Prints
# nothing when build.txt is missing.
psl1ght_version() {
    [ -f "$PS3DEV/build.txt" ] || return 0
    awk '$1 == "PSL1GHT" { printf " (%s)", substr($2, 1, 7); exit }' "$PS3DEV/build.txt" 2>/dev/null || true
}

{
    cat <<'HEADER'
THIRD-PARTY NOTICES - ripcord-ps3
=================================

This package links the components below statically. Each is governed by its own
licence, reproduced here in full where that licence asks for it.

Ripcord itself is Apache-2.0; see LICENSE and NOTICE in the source repository at
https://github.com/ripcord-project/ripcord

This file is generated at package time from the licence texts shipped with the
exact versions linked into this binary. It is not maintained by hand.
HEADER

    section "openh264 $(basename "$OPENH264_DIR" | sed 's/^openh264-//') - BSD-2-Clause"
    cat "$OPENH264_DIR/LICENSE"

    section "Opus $(basename "$OPUS_DIR" | sed 's/^opus-//') - BSD-3-Clause"
    cat "$OPUS_DIR/COPYING"

    # Mbed TLS is dual-licensed, and upstream's file carries both arms in full, including the GNU
    # General Public License. It is reproduced verbatim, and the text below names the arm chosen.
    section "Mbed TLS $(basename "$MBEDTLS_DIR" | sed 's/^mbedtls-//') - Apache-2.0 (elected)"
    cat <<'MBEDTLS_ELECTION'
Mbed TLS is offered under a dual licence - Apache-2.0 or GPL-2.0-or-later - at
the choice of the user of the library. RIPCORD ELECTS THE APACHE-2.0 ARM.

The election is recorded because the two arms are not interchangeable for this
project: Apache-2.0 is the licence Ripcord itself is distributed under, and
GPL-2.0 is not compatible with it. A build that drifted into the GPL arm because
nobody chose would be a licensing problem discovered late.

Upstream's own licence file follows in full, unmodified. It carries the text of
BOTH arms, so the GNU General Public License appears below despite not being the
licence under which this package uses Mbed TLS.

MBEDTLS_ELECTION
    cat "$MBEDTLS_DIR/LICENSE"

    # FreeType: the disclaimer below is what the FTL requires of a binary distribution (FTL section 1).
    # It is fixed text, emitted whether or not the toolchain's copy of FTL.TXT can be found.
    section "FreeType - FreeType License (FTL)"
    cat <<'FREETYPE'
Portions of this software are copyright (c) 2026 The FreeType Project
(https://freetype.org). All rights reserved.

This software is based in part on the work of the FreeType Team.

Ripcord elects the FreeType License, not the GPLv2 alternative the FreeType
Project also offers. FreeType is supplied by the ps3dev toolchain's portlibs
rather than fetched by this repository.
FREETYPE
    for f in "$PS3DEV/portlibs/ppu/share/doc/freetype/FTL.TXT" \
             "$PS3DEV/portlibs/ppu/share/licenses/freetype/FTL.TXT" \
             "$PS3DEV/licenses/freetype/FTL.TXT"; do
        [ -f "$f" ] && { printf '\n'; cat "$f"; break; }
    done

    # zlib asks nothing of a binary distribution. Included when present, as a courtesy.
    for f in "$PS3DEV/portlibs/ppu/share/doc/zlib/LICENSE" \
             "$PS3DEV/portlibs/ppu/share/licenses/zlib/LICENSE"; do
        [ -f "$f" ] && { section "zlib"; cat "$f"; break; }
    done

    # PSL1GHT: the runtime this port links against. MIT requires "the above copyright notice and this
    # permission notice" in all copies, and every .self and .pkg this port produces is a copy.
    #
    # Emitted unconditionally from text held here: the ps3dev prebuilt archive ships no licence file
    # for it.
    #
    # Provenance: https://github.com/ps3dev/PSL1GHT/blob/master/LICENSE, checked 2026-09-18 and found
    # byte-identical at master and at the commit $PS3DEV/build.txt names for the pinned nightly.
    # Re-verify by diffing this heredoc against that file. Do not quote its digest here: the
    # published-tree sweep cannot tell a licence digest from key material.
    section "PSL1GHT$(psl1ght_version) - MIT"
    cat <<'PSL1GHT_MIT'
Copyright (c) 2011 PSL1GHT Development Team

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
PSL1GHT_MIT
} > "$OUT"

echo "gen-third-party-notices: wrote $OUT ($(wc -l < "$OUT") lines)"
