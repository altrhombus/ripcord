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
| `session8-wireshark` | 2026-08-02 | capture | a v2 control plane session with a PS5 on the LAN, read for packet type, direction, size and timing only |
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

## Xbox references (uncommitted; rows still in the old date-first format)

| Date | What it is |
|---|---|
| 2026-12-24 | Public reference: Microsoft GDK game-streaming documentation on Microsoft Learn (Introduction to game streaming; Xbox Game Streaming vs. Xbox Remote Play; Setting up your Xbox Development Kit for streaming; Web Content Test Application), first-party vendor documentation, not reverse-engineered | Scope for the Xbox (Lanyard) backend: Remote Play (own console) is distinct from Game Streaming/xCloud (datacenter); an account-mediated path that does not require same-network exists beside a local one; the dev-kit direct path uses TCP/UDP 9002 and exposes stream-config keys (`maxBitrate`/`minBitrate`/`maxResolution`), all dev-kit data that may not carry to a retail console; streaming protocol-version negotiation exists. Consumer Remote Play wire details stay `[X]` | `xbox-remoteplay-landscape.md` (scope; public record; open questions) |
| 2026-12-24 | Public references: Microsoft Open Specifications on Microsoft Learn (`MS-RDPEUDP`, `MS-RDPEUDP2`, `MS-RDPEMT`, `MS-SRTP`, `MS-CDP`), Microsoft's own published protocol documents | Candidate published substrate for the Xbox Remote Play transport and media legs, usable as public references in the same way as an RFC. Whether Remote Play actually uses any of them is `[X]`: to be read off our own capture first, then cross-checked against the document, never assumed from a third-party description | `xbox-remoteplay-landscape.md` (what we may use; transport; crypto/media open questions) |
| 2026-12-29 | First-party packet capture on the author's own Windows PC (dumpcap on the Wi-Fi interface) of a consumer Xbox Remote Play session to the author's own Xbox over the author's own LAN: open the Xbox app, select the console, connect, a low-motion home/guide screen (only the in-app Xbox button pressed, no gameplay input), then disconnect. ~30k packets / 188 s. Raw capture gitignored (`docs/protocol/captures/xbox-cap01-lan-session.pcapng`), never committed: it holds real addresses, MACs and TLS metadata. Read with tshark (protocol hierarchy, conversations, endpoint/port histograms); no payload decrypted. | **First structural observation of consumer Xbox Remote Play `[X]`.** The media runs as a WebRTC/SRTP stack: STUN/ICE, a DTLS handshake, then SRTP/SRTCP over UDP, carried between the client and the console as local (ULA, `fd00::/8`) IPv6 addresses on the same `/64`, i.e. a direct peer-to-peer LAN session over IPv6, not through a Microsoft relay. The bulk of the capture by bytes is the Xbox app's own TCP/TLS/HTTP traffic to Microsoft and Akamai (store/CDN/telemetry, box-art images included), unrelated to the stream. Session setup and signaling (how ICE candidates and the session are negotiated, presumably over the app's TLS path), and all wire detail, remain `[X]`; one brief IPv4 LAN exchange with another host is unexplained. | `xbox-remoteplay-landscape.md` (transport; media; open questions 1, 4, 5, 6, 7) |
| 2026-12-29 | First-party packet capture (dumpcap, Wi-Fi) of waking the author's own resting Xbox from the Xbox app and streaming the dashboard briefly, over the author's own LAN. ~65k packets / 104 s. Raw capture gitignored (`docs/protocol/captures/xbox-cap02-lan-wake.pcapng`), never committed. Read with tshark (per-protocol first-seen timeline, protocol hierarchy, STUN endpoint inspection, Wake-on-LAN dissector); no payload decrypted. | **Wake is cloud-mediated, not a LAN packet `[X]`.** No Wake-on-LAN magic packet and no Xbox-specific LAN broadcast preceded the wake (the only early broadcasts were unrelated background apps). The client opened TLS to Microsoft (~t=11 s); after a ~20 s gap the console (same ULA interface id as cap01) came up, and the session then proceeded as in cap01: ICE (a STUN binding to a Microsoft server for a server-reflexive candidate, plus direct STUN connectivity checks to the console's LAN ULA), then DTLS and SRTP/SRTCP media directly over local IPv6. So a resting console is most likely woken through its standby cloud connection by a request carried inside the client's TLS to Microsoft; the request content is `[X]` pending a TLS intercept. This capture also recorded a large SRTP media stream (animated dashboard), useful for later media analysis. | `xbox-remoteplay-landscape.md` (open question 2 wake; also 4/5/6 transport/signaling/crypto) |
| 2026-12-29 | First-party packet capture (dumpcap, Wi-Fi) of a consumer Xbox Remote Play game session (a game running on the console, ~30-60 s of high-motion play) to the author's own Xbox over the author's own LAN. ~149k packets / 133 s / ~167 MB. Raw capture gitignored (`docs/protocol/captures/xbox-cap03-game-stream.pcapng`), never committed. Read with tshark (io stats, per-flow bytes, RTP decode-as on the media port, packet-size histogram); SRTP payloads not decrypted (RTP headers are in the clear under SRTP). | **Media stream structure `[X]`, corroborating the WebRTC/SRTP reading.** ~9.4 Mbps sustained SRTP, console to client over local ULA IPv6. All media multiplexes on one UDP port (rtcp-mux + BUNDLE): three RTP streams by SSRC, a video stream (dynamic payload type 96, ~134k packets, almost all >=1200 B, i.e. near-MTU video), an audio stream (payload type 111, Opus by the usual WebRTC assignment `[X]`), and a small third (payload type 97, ~130 packets, likely RTX/FEC `[X]`). The video elementary codec is not determinable from the RTP header (dynamic PT); it rides in the SDP, which is in the opaque signaling. The SRTP keys come from the DTLS handshake already observed. | `xbox-remoteplay-landscape.md` (open question 7 media; 4 transport; 6 crypto) |
| 2026-12-29 | First-party in-process plaintext capture (`xbox-frida`) of our own installed Xbox app (`Microsoft.GamingApp`) connecting to our own Xbox on our own LAN, with a parallel wire capture. A TLS proxy (mitmproxy) was tried first and broke Xbox Live auth, because the XSTS token is channel-bound; so the signaling was read in-process instead, no proxy: Frida on `XboxPcApp`/`XboxPcAppFT` hooking schannel `EncryptMessage`/`DecryptMessage` (synchronous) plus WinHTTP host/path metadata. Gitignored, never committed (XSTS token, session ids, addresses, device info): `xbox-frida.jsonl`, `-decoded.txt`, `-wire.pcapng`, and the proxy attempts `xbox-tls-wake*`; hook script and runner kept alongside. | The TLS signaling read end to end; upgrades cap01-03's signaling, codec and wake findings to `[W]`. | `xbox-remoteplay-transport.md` (signaling plane; wake; media plane) |
| 2026-12-29 | `rp-input-static` — static analysis (Ghidra headless) of our own installed copy of the Xbox app's Remote Play game-streaming module, the code behind the session's SCTP data channel. Gitignored RE work area, never committed: `xbox-remoteplay-re/` (copied modules, `decomp/`, Ghidra project, Frida hook script and runner, `NOTES.md`). | **The controller input message `[C]`.** A fixed 40-byte little-endian gamepad message built by the per-state serializer (`FUN_0x133650`): u16 controller index, a raw `GamepadButtons` bitmap, six float axes (stick Y sign-flipped, triggers clamped), and a second button bitmap remapped through `FUN_0x1311f0` into one of two mode-selected slots with axis-active bits. The snapshot struct (one byte per button + axes + a mode selector) and the full button-to-bit map are derived. The input send surface is complete (gamepad, flight stick, keyboard, mouse, touch) and has no guide/Nexus path, so that button is never sent as input. The data channel frames every message as `[u16 type][body]` (readers for u8/u16/u32); the inbound dispatcher (`FUN_0x131950`) decodes type `0x10` server metadata (8-byte body, two u32) and type `0x80` rumble/vibration (11-byte body). The rumble receive chain (parser `FUN_0x132990`, observer `FUN_0x12e270`, the vibration sink `FUN_0x148250`/`FUN_0x155000`) maps the body onto the public `GamepadVibration`/`XINPUT_VIBRATION` actuators: a gate, a target device id, four u8 actuator amplitudes as a percent (low- and high-frequency motors, left and right triggers) and three pulse-timing fields; `rp-input-live` corroborates the four amplitudes on the wire. The pointer message (one 24-byte struct for relative/absolute motion, wheel and buttons; `FUN_0x134030` and siblings), the keyboard and touch messages, and the inbound body field orders are derived. The streaming path is a ~60 Hz queued flush (`FUN_0x134570`) whose batched framing and the gamepad message's own type tag are `[X]`. Input rides a dedicated binary channel (`[u16 type][body]`, unreliable-preferred, versioned). The `mid:2` SCTP association also carries a control channel and a message channel (`FUN_0xa6d50` matches by label), both compact UTF-8 JSON built with a JSON document model (`FUN_0x561d0`) and serialized compact (`FUN_0x57350`), sent as text with a 16 KiB cap: the control channel notifies device connect/disconnect (`FUN_0xa1cb0`/`FUN_0xa2040`), the message channel carries a `(route, payload)` over a `/streaming/*` route vocabulary (`FUN_0x100570` sends, `FUN_0x101bd0` request/response). The JSON envelope field layout and per-route payloads are `[X]`. | `xbox-remoteplay-input.md` (source snapshot; message; mouse; channel framing; send paths); `xbox-remoteplay-control.md` (topology; message model; route vocabulary) |
| 2026-12-30 | `rp-input-live` — first-party in-process capture (Frida on our own installed Xbox app, `XboxPcApp`) of our own Remote Play game session to our own console, hooking the inbound data-channel handler (`FUN_0x131950`) during gameplay rumble. Gitignored RE work area, never committed: `xbox-remoteplay-re/` (`xbox-rp-capture.js`, `run-xbox-capture.py`, `NOTES.md`). | **The inbound rumble report observed on the wire `[W]`.** Type `0x80` arrives as `[u16 0x0080]` + the 11-byte body derived statically, gate byte always 0, confirming the `[u16 type][body]` framing and the body structure. The four u8 fields (wire offsets 2-5) carry the per-actuator vibration amplitudes: they ramp with the felt rumble. The two u16 and the trailing u8 held fixed within a rumble source (so the earlier "motor intensities" reading of the u16s is corrected: the amplitudes are the u8s). The actuator each u8 drives, and the u16/u8 as pulse timing, are pinned by the static sink mapping in `rp-input-static`. | `xbox-remoteplay-input.md` (channel framing; inbound messages) |
| 2026-12-29 | `sg-core-static` — static analysis (Ghidra headless + managed decompile) of our own installed copy of the legacy Xbox companion app (the SmartGlass app), a managed .NET shell over a native WinRT core that holds all transport/crypto/packet code. The managed metadata gave the API vocabulary; the native core gave the discovery/wake message framing, type codes and serializers. Gitignored RE work area, never committed: `xbox-smartglass-re/` (copied assemblies, decompiled sources, `strings.txt`, `decomp/`, Ghidra project, `NOTES.md`). | **The LAN companion protocol's discovery and wake framing `[C]`.** UDP 5050, big-endian, a 6-byte header (type/payloadLength/version) + body; type codes `0xDD00`/`0xDD01`/`0xDD02` (discovery request/response/wake); the discovery-request body (flags/deviceType/min/max version), the discovery-response body (flags/deviceType/name/deviceId/certificate) and the wake body (the target device id as a length-prefixed string); discovery and wake are plaintext. The connect/session phase is also derived from the same core `[C]`: an 8-byte connection header (type/unprotectedLen/protectedLen/version), the serialize pipeline (per-message random IV, header, unprotected payload, AES-encrypted protected payload padded to 16, appended signature), the connect-request layout (unprotected device id + client ECDH public key + IV; protected user hash + Xbox Live XSTS token + sequence), ECDH key agreement off the discovery certificate with a hash KDF and AES + HMAC, and Xbox Live authentication; byte-level specifics (curve literal, AES mode, KDF inputs, connect-response and session-message layouts) are `[X]`. | `xbox-smartglass-lan.md` (transport; framing; discovery; wake); `xbox-smartglass-session.md` (auth; framing; handshake; crypto) |
| 2026-12-29 | `sg-lan-discovery-wake` — first-party hardware tests on our own LAN: a self-derived 16-byte discovery probe (built only from `sg-core-static`) sent to our own Xbox over UDP 5050, and self-derived wake requests sent to it while resting. Tooling and the raw response (console name, device id and certificate, so gitignored, never committed) kept in `xbox-smartglass-re/` (`xbox-discover.py`, `captures/presence-response-*.hex`). | **Discovery works `[W]`; LAN wake is unconfirmed `[X]`.** The awake console answered the unicast probe with a discovery response (type `0xDD01`) carrying its name, device type (a console), an id string and its EC P-256 SmartGlass certificate (CN is a 16-hex id). It did not answer the multicast group and did not advertise `_xboxda` mDNS during these runs. For wake: the console does not honor it `[W]`. On cold standby (powered down fully, then left resting, no physical handling) it stayed asleep through repeated broadcast and unicast wake requests (type `0xDD02`), tried with both discovery-response id fields (the id string and the certificate CN), though it was otherwise reachable (answered ping). The device id was verified unchanged across the power-down (the certificate is reissued but its CN is stable), ruling out a stale id; an earlier apparent wake coincided with physical handling and is discarded. So waking this console is cloud-mediated, not a LAN packet, as with Remote Play. | `xbox-smartglass-lan.md` (transport; discovery; wake) |
| 2026-12-29 | `sg-360-static` — static analysis (Ghidra headless + managed/winmd decompile) of our own installed copy of the legacy previous-generation Xbox companion app (Xbox 360 SmartGlass / Xbox Companion), a WinJS/HTML shell over a native WinRT core that holds the wire protocol and cryptography. Gitignored RE work area, never committed: `xbox-companion-360-re/` (copied assemblies, decompiled sources, notebook). | **The previous generation's companion LAN session protocol family `[C]`.** Discovery multicast `239.255.255.250` and a local UDP transport on port 5000; the session is Xbox Live authenticated (XSTS to a SAML v2.0 token); message framing is a fixed big-endian header with magic `0xBEDABEDA` (32-byte, or 40-byte extended), a length, a version constant, a format selector and a mapped message-type code, with fixed-length UTF-8 string fields; message content is AES-128-CBC with a cloud-provisioned key. A different protocol generation from the current one, kept as a lineage reference. Header field labels past the type code, the full message-type table, the discovery port, and the SAML-to-key derivation are `[X]`. | `xbox-smartglass-360.md` (auth; transport; framing; crypto) |
