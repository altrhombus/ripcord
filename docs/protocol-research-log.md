# Protocol research log

This is the index of the evidence the protocol specs cite: each spec section's `*Evidence:*` line names rows
here. The files themselves are private, kept in the gitignored captures folder and never committed;
`docs/protocol/README.md` ("Provenance & method") describes the method. Everything listed is first-party: the
authors' own consoles, accounts, networks and installed copies of the vendor client.

**Redaction.** Values tied to a console, account or session never appear here or in the specs. The
placeholders that stand in for them are listed in `docs/README.md` ("Redaction placeholders").

## Vendor binaries

| Name | Kind | What it is |
|---|---|---|
| `dll-5.5` | DLL, x86 | The control DLL from the 5.5.0.8250 installer, FileVersion 5.5.0.08250, SHA-256 `271fa4e2…fddb4`; from an archived copy of the vendor's official installer; carries a valid timestamped vendor signature (checked 2026-10-01) |
| `dll-8.5` | DLL, x64 | The control DLL of the 8.5 vendor client |
| `client-current` | application | The current vendor release for Windows, packed and protected against debugging |
| `client-9.0` | installer | The 9.0.0.2120 installer, from an archived copy of the vendor's official installer; obtained and installed, and no analysis of it is recorded |
| `client-macos` | application | The vendor's macOS client, read beside `dll-8.5` |
| `managed-host` | application | The managed host that loads the control DLL in the installed vendor client |

## Captures and analyses

The date is the day the capture was taken where that was recorded, otherwise the day it was first read. A
clause of "not described" marks a name the specs cite that was never described in this log.

| Name | Date | Kind | What it is |
|---|---|---|---|
| `app-startup-checking-nat` | 2026-07-10 | capture | vendor client starting and opening its NAT-status panel, no console contacted |
| `app-startup-connect-and-pair-online-first-time-no-pin` | 2026-07-10 | capture | a previously unused client device connecting to a PS5 for the first time through the account, no code |
| `connecting-to-known-console-locally` | 2026-07-10 | capture | vendor client connecting to a known PS5 on the LAN with the console's internet access blocked |
| `remote-connect-search-internet-pair` | 2026-07-10 | capture | vendor client reaching a PS5 from another network, scripted inputs, console put to sleep at the end |
| `fiddler-remoteplay-launch-and-console-login-and-console-rest` | 2026-07-12 | decrypted capture | TLS-terminating proxy: vendor client launch, sign-in, connect, disconnect to rest mode |
| `session5-fiddler` | 2026-07-12 | decrypted capture | TLS-terminating proxy side of two connect cycles on the home LAN, taken with `session5-wireshark` |
| `session5-wireshark` | 2026-07-12 | capture | packet side of the same two connect cycles, taken with `session5-fiddler` |
| `session6-new-sign-in-with-remoteplay` | 2026-07-13 | decrypted capture | TLS-terminating proxy: cold sign-in from signed out, console list, connect to a PS5 |
| `session11-full-handshake.pcap` | 2026-07-17 | capture | current vendor client's control handshake with a PS5; two more handshakes from the same day are unnamed |
| `streaminfo_reimpl` | 2026-07-19 | script | our reference reimplementation of the launch spec cipher |
| `rudp_control_setup` | 2026-07-21 | capture | vendor client against a PS5: version negotiation, bandwidth probe and disconnect on the transport |
| `cap3` | 2026-07-22 | capture | folder `20260722-1`: vendor client connection attempt to a PS5 that carried control traffic only |
| `cap4` | 2026-07-22 | capture | folder `20260722-1`: vendor client registering with a console through the account, no code |
| `hkstruct.bin` | 2026-07-22 | memory dump | folder `20260722-1`: the handshake key dumped from the vendor client during the `cap3` attempt |
| `recvcrypt.bin` | 2026-07-22 | memory dump | folder `20260722-1`: the vendor client's receive-direction stream cipher object from the `cap3` attempt |
| `secret66.bin` | 2026-07-22 | memory dump | folder `20260722-1`: the stream key agreement's shared secret dumped from the vendor client |
| `sendcrypt.bin` | 2026-07-22 | memory dump | folder `20260722-1`: the vendor client's send-direction stream cipher object from the `cap3` attempt |
| `streaminfo_config_decrypted.json` | 2026-07-22 | decrypted capture | our decrypted copy of the launch spec the vendor client sent |
| `cap5` | 2026-07-23 | capture | folder `20260722-1`: vendor client pairing a PS5 by PIN |
| `cap12` | 2026-07-23 | capture | folder `20260722-1`: vendor client pairing a PS5 by PIN, taken with a hook log |
| `cap19` | 2026-07-23 | hook log | vendor client pairing a PS5 by PIN, its registration field cipher hooked |
| `pin-regist/hook_regist_fieldcrypt.js` | 2026-07-23 | script | the hook on the vendor client's registration field cipher used for `cap19` |
| `pin-regist/ps4_pairing.txt` | 2026-07-23 | hook log | a PS4 pairing record read out of the vendor client by a hook |
| `rgst_keyexchange_reimpl` | 2026-07-23 | script | our reference reimplementation of the PIN registration key exchange |
| `cap48` | 2026-07-29 | capture | vendor client streaming from a PS5 on the LAN with scripted input, ended by rest mode, stream keys dumped |
| `decrypt_feedback.py` | 2026-07-29 | script | decrypts the input packets of a keyed capture |
| `pin-regist/feedback_decrypted.txt` | 2026-07-29 | decrypted capture | the input packets of `cap48`, decrypted with that session's dumped stream keys |
| `cap47` | 2026-08-01 | capture | folder `20260722-1`: vendor client streaming from a PS5 on a clean LAN, no keys held |
| `gmac_aad_rule.py` | 2026-08-02 | script | recomputes the authentication tags of a keyed capture's control packets |
| `session8-wireshark` | 2026-08-02 | capture | a session with a PS5 on the LAN, read for packet type, direction, size and timing only |
| `stream_crypto_reimpl` | 2026-08-02 | script | our reference reimplementation of the stream key schedule |
| `validate_stream_keys.py` | 2026-08-02 | script | tries each dumped secret and handshake key pair against the dumped stream cipher objects |
| `cap49` | 2026-08-03 | capture | vendor client waking a PS5 over the LAN with the console's internet access blocked |
| `cap50` | 2026-08-03 | capture | vendor client waking a PS5, signing in by passcode and streaming; then our client waking it and failing |
| `cap51` | 2026-08-03 | capture | vendor client submitting six wrong login passcodes to a locked PS5 |
| `cap52` | 2026-08-03 | capture | two back-to-back vendor sessions with a PS5, the first ending without rest mode, the second with |
| `cap53` | 2026-08-03 | capture | vendor client logging in to a PS4, three LAN reconnects, wake attempts with network wake disabled |
| `cap54` | 2026-08-03 | capture | vendor client waking and streaming from a PS4, loss added, taken with a hook dump of the handshake key |
| `cap55` | 2026-08-03 | capture | vendor client waking a PS4 twice, with loss added: one connect that gave up, then one that streamed |
| `cap56` | 2026-08-03 | capture | vendor client waking and streaming from a PS4, taken with a heap dump of the client |
| `cap57` | 2026-08-03 | capture | vendor client waking and streaming from a PS4, taken with a chunked heap dump of the client |
| `cap58` | 2026-08-03 | capture | vendor client session on the LAN; named only inside the range `cap49`-`cap59` |
| `cap59` | 2026-08-03 | capture | vendor client session on the LAN; named only inside the range `cap49`-`cap59` |
| `field_iv_reimpl` | 2026-08-03 | script | our reference reimplementation of the control field IV derivation |
| `frida_ps4_heapdump.js` | 2026-08-03 | script | dumps every writable memory range of the vendor client while it streams |
| `frida_ps4_streamkeys.js` | 2026-08-03 | script | hook on the vendor client's stream-enable path that dumps the handshake key |
| `handshake_9303` | 2026-08-03 | capture | an earlier session's control handshake with a PS5 |
| `kdf_reimpl` | 2026-08-03 | script | our reference reimplementation of the control key derivation |
| `parse_sr` | 2026-08-03 | script | protobuf scanner that finds and prints the stream session request and reply in a capture |
| `ps4_kdf.py` | 2026-08-03 | script | our reimplementation of the PS4 control key derivation |
| `ps4_streamkey_search.py` | 2026-08-03 | script | searches a heap dump for a stream key by verifying a capture's packet tags |
| `rp_auth_reimpl` | 2026-08-03 | script | our reference reimplementation of the `RP-Auth` field encryption |
| `verify_ps4_hk.py` | 2026-08-03 | script | checks a dumped handshake key against the key signature in a capture |
| `verify_ps4_session_crypto.py` | 2026-08-03 | script | sweeps control key derivation variants against a PS4 session's control fields |
| `xref.py` | 2026-08-03 | script | whole-image cross-reference search over `dll-5.5` |
| `cap60` | 2026-08-04 | capture | vendor client pairing a PS4 |
| `cap61` | 2026-08-04 | capture | vendor client pairing a PS4 |
| `cap62` | 2026-08-04 | capture | vendor client pairing a PS4 |
| `frida_ps4_regist.js` | 2026-08-04 | script | hook on the vendor client's field cipher during a PS4 pairing |
| `ps4_keyfn.py` | 2026-08-04 | script | an attempt at the PS4 registration key function |
| `cap63` | 2026-08-05 | capture | two descriptions on record: a PS4 pairing (2026-08-05); a no-code registration reply from a second client device (2026-08-20) |
| `cap64` | 2026-08-05 | capture | two descriptions on record: a PS4 pairing (2026-08-05); vendor client adding a PS5 found by search, no code (2026-12-17) |
| `frida_ps4_regist_kdf.py` | 2026-08-05 | script | hook on the vendor client's PS4 registration key derivation |
| `frida_ps4_regist_pathB.py` | 2026-08-05 | script | hook tracing the registration path the vendor client takes for a PS4 |
| `probe_regist_runtime.py` | 2026-08-05 | script | compares a routine in the running vendor client with its bytes on disk |
| `cap66` | 2026-08-20 | capture | an earlier dump of the account's push channel, taken with `cap67`, and the same session's UDP 9303 traffic |
| `cap67` | 2026-08-20 | capture | an earlier dump of the account's push channel, taken with `cap66` |
| `cap71` | 2026-08-20 | decrypted capture | push channel of a freshly installed Windows VM connecting to a paired PS5, through a proxy |
| `cap71`-`cap81` | 2026-08-20 | memory dump | the run of attempts to read the no-code registration reply key out of the vendor client's memory |
| `cap72` | 2026-08-20 | decrypted capture | a second connect from the same VM to the same PS5, push channel through a proxy |
| `cap73` | 2026-08-20 | decrypted capture | vendor client in a VM reaching a PS5 over the WAN: cloud calls, push channel and the console-leg packets |
| `cap76` | 2026-08-20 | hook log | vendor client forced into a fresh no-code account registration with a PS5, its reply decrypt hooked |
| `cap82` | 2026-08-20 | hook log | a no-code registration with the reply decrypt hooked and the wire reply captured (`nopin_response_key_cap82.json`) |
| `dump_ws.py` | 2026-08-20 | script | proxy addon that writes out the push channel's messages |
| `frida_nopin_registkey.js` | 2026-08-20 | script | hook on the vendor client's registration reply decrypt |
| `cap85` | 2026-08-21 | hook log | vendor client decrypting a PS5's no-code registration reply, its field decrypt hooked |
| `frida_fielddecrypt.js` | 2026-08-21 | script | hook on the vendor client's field decrypt, used for `cap85` |
| `cap87` | 2026-08-24 | hook log | a fresh no-code registration of the vendor client with a PS5, the stored pairing deleted first |
| `cap89` | 2026-08-24 | hook log | a fresh no-code registration of the vendor client with a PS5, the stored pairing deleted first |
| `cap91` | 2026-08-24 | hook log | a fresh no-code registration of the vendor client with a PS5, the stored pairing deleted first |
| `cap92` | 2026-08-24 | hook log | a fresh no-code registration with the key derivation hooked and the wire request captured |
| `cap93` | 2026-08-24 | hook log | a no-code registration with the key derivation hooked; named only inside the range `cap92`-`cap94` |
| `cap94` | 2026-08-24 | hook log | a fresh no-code registration with the client's random-number outputs hooked and the packets captured |
| `cap95` | 2026-08-24 | hook log | vendor client pairing a PS5 once, then connecting twice with the stored pairing kept |
| `cap96` | 2026-08-24 | decrypted capture | vendor client's account registration through a proxy scoped to PSN hosts, sign-in hosts excluded, with a hook |
| `frida_fce90.js` | 2026-08-24 | script | hook used for `cap92`-`cap94`, on the registration key derivation |
| `frida_kdf_inputs.js` | 2026-08-24 | script | hook used for `cap92`-`cap94`, on the key derivation's inputs |
| `frida_seed_origin.js` | 2026-08-24 | script | hook used for `cap92`-`cap94`, tracing where the registration seed comes from |
| `frida_seed_stable.js` | 2026-08-24 | script | hook used for `cap95`, watching the registration seed read |
| `cap105` | 2026-08-31 | memory dump | vendor client's no-code registration with its certificate check forced to accept, memory dumped |
| `cap106` | 2026-08-31 | hook log | a no-code registration with the certificate check forced; named only inside the range `cap105`-`cap107` |
| `cap107` | 2026-08-31 | decrypted capture | the same registration with the account's signaling recorded through a proxy |
| `cap97` | 2026-09-03 | decrypted capture | vendor client's cloud calls for an account session, through a proxy |
| `cap65` | 2026-09-04 | capture | vendor client adding a PS4 found by search, through the account, no code |
| `cq_control_timeline.py` | 2026-10-02 | script | reads a keyed capture's stream control messages into a timeline |
| `frida_cq_streamkeys.js` | 2026-10-02 | script | hook that dumps the vendor client's stream keys; the key-dump half of `pin-regist/hook_feedback_state.js` |
| `hevc_vui_range.py` | 2026-10-02 | script | reads the parameter sets, and later the SEI messages, of a decrypted HEVC dump |
| `stream-quality/01` | 2026-10-02 | capture | vendor client in a VM streaming from a PS5 on the LAN, loss added partway, stream keys dumped |
| `001`, `002`, `003`, `004`, `009` | 2026-10-15 | capture | sessions of the 8.5 vendor client with a PS5, session keys from our hook logs |
| `010` | 2026-10-15 | capture | three consecutive sessions of the 8.5 vendor client with a PS5 |
| `rp_input_labels` | 2026-10-19 | capture | 8.5 vendor client streaming from a PS5 while named buttons are pressed in a known order, keys hooked |
| `rp_input_v2` | 2026-10-19 | capture | 8.5 vendor client streaming from a PS5 while buttons are pressed in a known order, keys hooked |
| `rp_input_v2b` | 2026-10-19 | capture | a keyed session of the 8.5 vendor client with a PS5, kept with `rp_input_v2` |
| `rp_motion_cal2` | 2026-10-19 | capture | a keyed session of the 8.5 vendor client with a PS5, kept with `rp_input_v2` |
| `rp_ps4` | 2026-10-19 | capture | 8.5 vendor client connecting to a PS4 on the LAN |
| `rp_token_roll_2` | 2026-10-19 | capture | 8.5 vendor client connecting to a PS5 in a later session, without pairing again |
| `rp_wan` | 2026-10-19 | capture | 8.5 vendor client connecting to a PS5 over a phone hotspot |
| `rp_wan_ps4` | 2026-10-19 | capture | 8.5 vendor client connecting to a PS4 over a phone hotspot |
| `rp_cdd` | 2026-10-21 | hook log | one account session of the 8.5 vendor client with a PS5, its cloud calls, random-number outputs and cipher calls hooked |
| `rp_v2handshake` | 2026-10-22 | hardware run | the dotnet client's own attempt on the v2 control plane against a PIN-paired PS5, captured |
| `rp_v2stream*` | 2026-10-22 | hardware run | stream captures from the same dotnet client attempts as `rp_v2handshake` |
| `rp_aeskey` | 2026-10-26 | hook log | one session of the 8.5 vendor client with its stream key agreement hooked |
| `rp_sethk` | 2026-11-13 | capture | vendor client session with a PS5 on the LAN over the v2 control plane |
| `rp_sethk8` | 2026-11-13 | capture | vendor client session with a PS5 on the LAN over the v2 control plane |
| `rp_sethk9` | 2026-11-13 | capture | vendor client session with a PS5 on the LAN over the v2 control plane |
| `cap22` | 2026-11-16 | capture | vendor client session with a PS5, its control fields decrypted later |
| `arm_probe_survey.py` | 2026-12-16 | script | surveys every capture in the folder for arm probes, their replies and the control connect that follows |
| `cap112` | 2026-12-21 | capture | vendor client adding a PS4 through the account, no code |
| `cap124` | 2026-12-21 | capture | vendor client pairing a PS4 through the account, with the push channel recorded |
| `cap130` | 2026-12-21 | hardware run | the engine's PS4 account pairing attempt that the console refused |
| `cap131` | 2026-12-21 | hardware run | the engine pairing a PS4 through the account and streaming |
| `cap132` | 2026-12-28 | capture | vendor client, then the engine, each opening a LAN session to a PS4 |
| `cap133` | 2026-12-28 | capture, dynamic analysis | vendor client opening a LAN session to a PS4, with the cipher keys it set up logged (`FUN_1801d04c0`) |

## Hardware runs of our own clients

| Name | Date | Client | What it was |
|---|---|---|---|
| `run-2026-08-02a` | 2026-08-02 | dotnet client | a PS5 session requesting HDR, the decoder's output colour metadata read back |
| `run-2026-08-02b` | 2026-08-02 | dotnet client | a PS5 session with console HDR always on and an HDR title, media type and bitstream scanned for metadata |
| `run-2026-08-05` | 2026-08-05 | dotnet client | the first PS4 pairing whose request Ripcord originated itself, driven from the UI |
| `run-2026-08-12` | 2026-08-12 | 3DS port | sessions with a PS5 on the LAN, logged on the handheld (`session.log`, `connect.log`) |
| `run-2026-09-03` | 2026-09-03 | ProtocolLab | `accountpair` runs: account pairing attempts against a PS5 |
| `run-2026-09-04` | 2026-09-04 | ProtocolLab | `accountconnect` runs against a PS5 over the account route, with packet captures |
| `run-2026-09-05` | 2026-09-05 | ProtocolLab | harness runs against a PS5 over the account route and the LAN, back to back |
| `run-2026-09-14` | 2026-09-14 | 3DS port | two PS5 sessions with the decrypted video written out as Annex-B dumps |
| `run-2026-09-25` | 2026-09-25 | `ripcord-lab` on the Mac, C core | sessions with a PS5 on the LAN and over a phone hotspot |
| `run-2026-09-26` | 2026-09-26 | `ripcord-lab`, Rust engine | a LAN connect to a PS5, plus one arm probe sent by hand |
| `run-2026-10-02a` | 2026-10-02 | dotnet client | PS5 sessions on the LAN with 5% inbound loss added, then on a clean link, with session traces |
| `run-2026-10-02b` | 2026-10-02 | dotnet client | a PS5 session on the LAN reading the console's connection-quality reports |
| `run-2026-10-02c` | 2026-10-02 | dotnet client | a PS5 session with the decrypted HEVC video dumped (`RIPCORD_DUMP_VIDEO`) |
| `run-2026-10-03` | 2026-10-03 | dotnet client | PS5 sessions with video dumped, console HDR off and on |
| `run-2026-10-05` | 2026-10-05 | dotnet client | PS5 sessions with video dumped, console HDR set to "On When Supported" |
| `run-2026-12-16a` | 2026-12-16 | dotnet client, Rust engine | the engine's PIN registration against a PS5 and a PS4 |
| `run-2026-12-16b` | 2026-12-16 | not recorded | arm probes sent to a PS5 and a PS4 from several source ports, then TCP connects without a probe |
| `run-2026-12-16c` | 2026-12-16 | dotnet client, Rust engine | a v2 control plane session attempt with a PS5 on the LAN, after a fresh PIN pairing |
| `run-2026-12-28` | 2026-12-28 | dotnet client, Rust engine | LAN sessions with a PS5, a PS4 Pro and a PS4 that is not a Pro, each console's server type logged |
| `run-2026-12-28b` | 2026-12-28 | ProtocolLab | `profile`: the account's profile asked for its avatar alone, and the image fetched |

## Public references

| Date | Reference | Used for |
|---|---|---|
| 2026-07-10 | The vendor's official Remote Play support page (remoteplay.dl.playstation.net, "When Remote Play isn't available") | the session port it publishes for router and firewall set-up |
| 2026-07-10 | Public router and port-forwarding guides (portforward.com Remote Play pages, MikroTik and Netgate community forum threads) | the published port list, as the capture filter |
| 2026-07-13 | FIPS 180 (SHA-256 round constants) and SEC 2 (P-256 curve parameters) | anchoring the constant search in `client-current` |
| 2026-08-01 | Public Reed-Solomon and GF(2^8) background | reading the forward error correction code in `dll-5.5` |
| 2026-08-02 | Public AES-GCM | recomputing authentication tags in `gmac_aad_rule.py` |
| 2026-08-02 | Media Foundation and DXGI documentation | reading colour metadata off the decoder and the display in `run-2026-08-02a` and `run-2026-08-02b` |
| 2026-08-02 | ITU-T H.265 SEI definitions, SMPTE ST 2086, CTA-861.3 | the HDR static metadata looked for in `run-2026-08-02b` |
| 2026-09-14 | ITU-T H.264 / ISO-IEC 14496-10 | the syntax and Annex A level table behind the H.264 parameter-set reader |
| 2026-09-27 | RFC 9382 (SPAKE2), from rfc-editor.org | the design of Ripcord's own port-to-desktop hand-off (`docs/port-pairing.md`); not a Remote Play reference |
| 2026-10-02 | ITU-T H.265 | the parameter-set syntax `hevc_vui_range.py` follows |
| 2026-11-16 | A public description of the DualSense's reports, its source not recorded | the Bluetooth full report in `dualsense-hid-report.md` |
