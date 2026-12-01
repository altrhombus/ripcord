#!/usr/bin/env python3
"""Generate halyard_v1_constants.g.c from the committed interoperability-constants bundle.

WHY GENERATE RATHER THAN COPY.  The bundle
(clients/windows/src/Ripcord.Protocol.Halyard/Data/halyard-v1-constants.json) is committed for a specific, narrow
reason, stated in the repository NOTICE: these are values the console computes against, identical for every user
and every console, and a client cannot speak the protocol without them.  That reason is stated once, about
one file.  A second checked-in copy of the same bytes would quietly turn one bounded exception into two,
and the second would have no stated reason at all.  So no consumer keeps a copy: each build reads the one
committed file and generates a C translation unit into its own build directory, which is gitignored.

It also means no consumer can drift.  If the bundle is ever corrected, every one of them picks up the
correction on its next build rather than on the next time somebody remembers -- and there are four now
(ripcord-3ds, ripcord-ps3, and the host test suite twice, once per switch below), which is three more
reasons for that property than the reason was first written with.

Parsing JSON on an ARM11 at 268 MHz to reach a lookup table would also be silly, which is the other half of
the reason this is a build step and not runtime code.

WHAT IS EMITTED IS NOW A CHOICE THE CALLER MAKES.  The control-plane constants are always emitted.  The
registration tables, which drive PIN pairing, are emitted only with --registration.

That switch exists because the first port to use this could not register at all: ripcord-3ds consumes a
pairing record produced by a desktop Ripcord install, so the registration path never ran on the handheld
and its constants had no business in the binary.  A port that DOES register needs them, and the right
answer is a flag rather than emitting them everywhere -- every byte in a binary that nothing can reach is
a byte somebody has to justify.

WHO ASKED.  --for names the build that invoked this, and is stamped into the generated file.  It exists
because the header used to name a fixed path, that path was this script's old home under ripcord-3ds, and
it stayed wrong in every generated file for as long as nobody followed it.  A caller that knows its own
name can say so; one that does not omits the flag and the line simply reads without it.

Usage:  gen_constants.py [--registration] [--for <name>] <bundle.json> <output.c>
"""

import json
import sys

KDF_TABLE_LENGTH = 512
CONTEXT_KEY_LENGTH = 16
REGISTRATION_TABLE_LENGTH = 512
MATERIAL_WRAP_TABLE_LENGTH = 512
REGISTRATION_AUTH_KEY_LENGTH = 16


def unhex(name, value, expected_length=None):
    if value is None:
        return None
    try:
        raw = bytes.fromhex(value)
    except ValueError as exc:
        raise SystemExit(f"{name}: not valid hex ({exc})")
    if expected_length is not None and len(raw) != expected_length:
        raise SystemExit(f"{name}: expected {expected_length} bytes, got {len(raw)}")
    return raw


def emit_array(name, data, length):
    """Emit a byte array, or an all-zero placeholder of the right size when absent.

    An absent table is represented as zeros plus a flag rather than an omitted symbol, so the C side links
    either way and fails at the one place that checks the flag -- instead of failing at link time with an
    error that says nothing about interop constants.
    """
    if data is None:
        data = bytes(length)
    lines = [f"const uint8_t {name}[{length}] = {{"]
    for offset in range(0, len(data), 12):
        chunk = data[offset:offset + 12]
        lines.append("    " + " ".join(f"0x{b:02x}," for b in chunk))
    lines.append("};")
    return "\n".join(lines)


def main(argv):
    args = list(argv[1:])
    want_registration = "--registration" in args
    if want_registration:
        args.remove("--registration")

    # --for <name>: optional. A caller that omits it gets a generated header without the name.
    requested_by = None
    if "--for" in args:
        at = args.index("--for")
        if at + 1 >= len(args):
            raise SystemExit("--for needs a name (the build asking for these constants)")
        requested_by = args[at + 1]
        del args[at:at + 2]

    if len(args) != 2:
        raise SystemExit(
            "usage: gen_constants.py [--registration] [--for <name>] <bundle.json> <output.c>")

    bundle_path, output_path = args[0], args[1]

    try:
        with open(bundle_path, "r", encoding="utf-8") as handle:
            bundle = json.load(handle)
    except FileNotFoundError:
        raise SystemExit(f"bundle not found: {bundle_path}")
    except json.JSONDecodeError as exc:
        raise SystemExit(f"bundle is not valid JSON: {exc}")

    kdf1 = unhex("kdfTable1", bundle.get("kdfTable1"), KDF_TABLE_LENGTH)
    kdf2 = unhex("kdfTable2", bundle.get("kdfTable2"), KDF_TABLE_LENGTH)
    ps4_kdf1 = unhex("ps4KdfTable1", bundle.get("ps4KdfTable1"), KDF_TABLE_LENGTH)
    ps4_kdf2 = unhex("ps4KdfTable2", bundle.get("ps4KdfTable2"), KDF_TABLE_LENGTH)

    regist = unhex("registrationTable", bundle.get("registrationTable"),
                   REGISTRATION_TABLE_LENGTH)
    wrap = unhex("materialWrapTable", bundle.get("materialWrapTable"),
                 MATERIAL_WRAP_TABLE_LENGTH)
    ps4_regist = unhex("ps4RegistrationTable", bundle.get("ps4RegistrationTable"),
                       REGISTRATION_TABLE_LENGTH)
    ps4_wrap = unhex("ps4MaterialWrapTable", bundle.get("ps4MaterialWrapTable"),
                     MATERIAL_WRAP_TABLE_LENGTH)
    selector_offset = bundle.get("selectorOffset")

    context_key = unhex("contextKey", bundle.get("contextKey"), CONTEXT_KEY_LENGTH)

    # The v2 PS5 registration-authentication key (NOTICE, "Interoperability constants"). Separate from the v1 PIN
    # registration tables above: a v1-only port needs those but not this, and the other console family's value
    # is [X] and not bundled, so it is emitted independently under its own flag.
    regist_auth = unhex("registAuthKey", bundle.get("registAuthKey"), REGISTRATION_AUTH_KEY_LENGTH)

    context_keys = bundle.get("contextKeys") or {}
    codec_in_high = unhex("codecInHigh", context_keys.get("codecInHigh"), CONTEXT_KEY_LENGTH)
    selector_one = unhex("selectorOne", context_keys.get("selectorOne"), CONTEXT_KEY_LENGTH)
    selector_zero = unhex("selectorZero", context_keys.get("selectorZero"), CONTEXT_KEY_LENGTH)
    fallback_zero = unhex("fallbackZero", context_keys.get("fallbackZero"), CONTEXT_KEY_LENGTH)

    # The bundle's top-level contextKey is BYTE-IDENTICAL to contextKeys.selectorOne, which NOTICE says
    # explicitly ("the registration context key is one of the four, stored twice under different
    # names"), and registration reads the latter rather than carrying a third copy. Verified rather than
    # assumed: if the two ever drifted, registration would use the wrong field IV, which corrupts exactly
    # the first 16 bytes of the encrypted field -- where "Client-Type: " sits -- and the console answers
    # 403 with nothing about why.
    if context_key is not None and selector_one is not None and context_key != selector_one:
        raise SystemExit(
            "contextKey and contextKeys.selectorOne differ; registration would use the wrong field IV")

    # The PS5 pair and all four context keys are the minimum for a PS5 session.  Anything less and the
    # session would silently fall back to no encryption on the .NET side; here it must be a hard, named
    # failure at build time, because a handheld has nowhere good to report it at runtime.
    control_complete = all(
        value is not None
        for value in (kdf1, kdf2, codec_in_high, selector_one, selector_zero, fallback_zero)
    )
    has_ps4 = ps4_kdf1 is not None and ps4_kdf2 is not None

    # Registration needs all five together or none of them: a partial set would build, link, and fail at
    # the one moment a user is standing in front of the console typing a PIN.
    registration_complete = all(
        value is not None
        for value in (regist, wrap, context_key, selector_one, selector_zero)
    ) and isinstance(selector_offset, int)
    if want_registration and not registration_complete:
        raise SystemExit("--registration asked for, but the bundle is missing registration constants")
    has_ps4_registration = ps4_regist is not None and ps4_wrap is not None

    parts = [
        "/*",
        " * GENERATED FILE - DO NOT EDIT, DO NOT COMMIT.",
        " *",
        f" * Produced by ports/libripcord/tools/gen_constants.py from {bundle_path}"
        + (f", for {requested_by}." if requested_by else "."),
        " * Regenerate with `make constants` (the normal build does it for you).",
        " *",
        " * These are the generic v1 interoperability constants described in the repository NOTICE:",
        " * identical for every console and every account, and required to speak the protocol at all.",
        " * No per-console, per-account or per-session material appears here, or anywhere in the build",
        " * that asked for it.",
        " */",
        '#include "halyard_v1.h"',
        "",
        f"const int halyard_v1_constants_bundled = {1 if control_complete else 0};",
        f"const int halyard_v1_has_ps4_tables = {1 if has_ps4 else 0};",
        "",
        emit_array("halyard_v1_kdf_table1", kdf1, KDF_TABLE_LENGTH),
        "",
        emit_array("halyard_v1_kdf_table2", kdf2, KDF_TABLE_LENGTH),
        "",
        emit_array("halyard_v1_ps4_kdf_table1", ps4_kdf1, KDF_TABLE_LENGTH),
        "",
        emit_array("halyard_v1_ps4_kdf_table2", ps4_kdf2, KDF_TABLE_LENGTH),
        "",
        emit_array("halyard_v1_ctx_codec_in_high", codec_in_high, CONTEXT_KEY_LENGTH),
        "",
        emit_array("halyard_v1_ctx_selector_one", selector_one, CONTEXT_KEY_LENGTH),
        "",
        emit_array("halyard_v1_ctx_selector_zero", selector_zero, CONTEXT_KEY_LENGTH),
        "",
        emit_array("halyard_v1_ctx_fallback_zero", fallback_zero, CONTEXT_KEY_LENGTH),
        "",
    ]

    if want_registration:
        parts += [
            "/* Registration - emitted because the build that asked performs PIN pairing itself. */",
            f"const int halyard_v1_registration_bundled = {1 if registration_complete else 0};",
            f"const int halyard_v1_has_ps4_registration = {1 if has_ps4_registration else 0};",
            f"const int halyard_v1_selector_offset = {selector_offset};",
            "",
            emit_array("halyard_v1_registration_table", regist, REGISTRATION_TABLE_LENGTH),
            "",
            emit_array("halyard_v1_material_wrap_table", wrap, MATERIAL_WRAP_TABLE_LENGTH),
            "",
            emit_array("halyard_v1_ps4_registration_table", ps4_regist, REGISTRATION_TABLE_LENGTH),
            "",
            emit_array("halyard_v1_ps4_material_wrap_table", ps4_wrap, MATERIAL_WRAP_TABLE_LENGTH),
            "",
            "/* v2 PS5 registration-authentication key (NOTICE, \"Interoperability constants\"); the other console",
            " * family's value is [X] and not bundled. */",
            f"const int halyard_v1_registration_auth_bundled = {1 if regist_auth else 0};",
            "",
            emit_array("halyard_v1_registration_auth_key", regist_auth, REGISTRATION_AUTH_KEY_LENGTH),
            "",
        ]
    else:
        parts += [
            "/* Registration constants deliberately NOT emitted - see the module docstring. */",
            "const int halyard_v1_registration_bundled = 0;",
            "const int halyard_v1_has_ps4_registration = 0;",
            "const int halyard_v1_selector_offset = 0;",
            "const int halyard_v1_registration_auth_bundled = 0;",
            "",
        ]

    with open(output_path, "w", encoding="utf-8") as handle:
        handle.write("\n".join(parts))

    status = "complete" if control_complete else "INCOMPLETE (control constants missing)"
    ps4_status = "with PS4 tables" if has_ps4 else "PS5 only"
    reg_status = "with registration" if want_registration else "control only"
    print(f"gen_constants: wrote {output_path} - {status}, {ps4_status}, {reg_status}")

    if not control_complete:
        raise SystemExit(
            "gen_constants: the bundle is missing control-plane constants. A build without them cannot "
            "encrypt the control session; refusing to produce one silently."
        )

    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
