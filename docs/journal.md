# Ripcord engineering journal

**What happened, and when.** The dated working record of Ripcord's development. Newest first.

This is a *record*, not a reference. Where it states a protocol fact, [`docs/protocol/`](protocol/) is
authoritative and this file may be out of date. For what is still open see [`ROADMAP.md`](../ROADMAP.md);
for the provenance record — what external material was consulted, and what each item informed —
see [`protocol-research-log.md`](protocol-research-log.md), which is a different document with a
different purpose.

## Session log

### One engine: the switch, the fallback and the .NET vectors are gone (2026-12-21)

Owner's decision after a review of the branch: the Rust engine is the engine, the C# one goes, and the C core
stays for the console ports. The review had found the PS4 account wrap corrected in the engine only. The C
core and the .NET copy still added `0x2b` for both families, so CI's vector diff failed on `account-pairing.kat`
(24 lines) and the C core's own account-pairing test failed 20 checks against the engine's vectors.

What changed:

- **The C core's PS4 account wrap** is ported from the engine (subtract `0x29`; the unwrap adds it back).
- **No engine switch.** `HalyardAppServices.Create` builds the Rust seams only. `RIPCORD_ENGINE` is read by
  nothing, there is no fallback and no opt-out, and a library that is missing or built for another ABI is a
  message box at start-up with the reason, then exit.
- **The .NET vector generator and its CI step are removed.** The engine is the vectors' only writer.
- **`ProtocolLab` defaults to the Rust engine;** `--engine managed` stays for comparison runs.
- `cargo fmt` over three engine files that had failed CI's formatting check since 2026-12-17.

The managed protocol code is still in the tree, unreachable from the app. Its PS4 account wrap is known to be
wrong and stays that way. It is deleted after the capture-grounded tests move to the engine and the ARM64 run
passes (`engine-plan.md`, "Retiring the managed engine").

Run: MSBuild x64; native 62, presentation 636, protocol 1,132 (6 skipped); engine workspace 219 (without
`ripcord-diff`), clippy and fmt; the C core's host suite in WSL against fresh vectors. The app was launched twice: with the library set aside it shows
"Ripcord can't start" and the reason; with it in place it opens. **Not run:** ARM64, `ripcord-diff`, the Apple
clients, anything on a console.

### A PS4 pairs through the account, on hardware: the wrap was inverted (2026-12-21)

The 403 `80108b09` from the 2026-12-17 run was the PS4 account route's **material wrap**, and nothing else.
Captured the vendor client pairing a PS4 through the account with the push channel recorded, so the chain could
be checked offline the way the PS5's was: seed recovery, the field key, the field contents (`Client-Type` and
`Np-AccountId`), the headers, `localHashedId`, the stream ids and the NAT binding all matched the vendor
byte-for-byte. What did not was the **first 16 bytes of the encrypted field** — the field IV, which comes from
the per-pairing material the client wraps into the request context and the console unwraps. AES-CFB self-syncs
after its first block, so a wrong IV corrupts only those first bytes — exactly where the `Client-Type:` header
sits, so the console could not read the body.

Solved the vendor's true field IV from the known first-block plaintext, then recovered the console's unwrap:
`material[i] = ((wire[i] ^ table[i]) + 0x29 + i)` (a full-width match, not a fit). The engine had been using
*that* formula as the client's **wrap** — but it is the console's unwrap, read off the PS4 context builder; the
client must apply its inverse. Both sides applying the same non-involutive transform is why the material never
round-tripped. The PS5 account wrap (same arithmetic-first-then-XOR shape, bias `+0x2b`, already confirmed on a
console) had it right; PS4 had been made to borrow the PIN route's wrap instead. Corrected the PS4 account wrap
to `wrapped[i] = ((material[i] - i) - 0x29) ^ table[i]` and its inverse in
`engine/ripcord-proto/src/halyard/registration.rs`; now `[V]`. On hardware the PS4 paired through the account and
the session streamed. The earlier `[X]` on the wrap is retired; the seed context key and transport key were
right all along.

### A PS4 pairs through the account (2026-12-17, not yet on hardware)

From our own capture of the vendor client adding a PS4 found by search (cap65), laid out request by request
against its PS5 twin (cap64): the same session, the same OFFER/RESULT/ACCEPT exchange for registration and then
the stream, and three differences. The PS4 is woken by `remoteConsole/wakeUp?platform=PS4` on the profile service
(found by the `asm` lookup, addressed by the account's online ID, carrying the same `data1`/`data2`) instead of
`commands`; it is `PS4` in the member list and in every message's `to`; and since the wake names no console, its
id is the member that joins. The spec's 2026-08-07 claim that the PS4 "never received any `data1/2`" was wrong:
the wake carries them. Corrected in place.

Built in the dotnet client: the wake (`HalyardCloudClient.WakeLegacyConsoleAsync`), the recipient tag on the
signaling client, a PS4 counted as joining, the rendezvous learning the console's id from its membership, and the
add step leading with the account route for a PS4 at a known address. The record keeps no account id, so the card
stays home-network-only. Wire, rendezvous and flow tests added. Unconfirmed `[X]`: the push join's tag for a PS4,
the seed opening under the bundled PS4 context key, and which PS4 answers when an account has two.

On hardware, the same evening, twice (from rest, then awake): the wake woke the PS4, it joined as `PS4` within
17 s from rest and under a second awake, its `customData1` arrived and passed our format check, the PS4 that
answered was ours, and the whole OFFER/ACCEPT exchange and the 9303 association went through. Then the console
refused the registration, 403 `80108b09`: it could not read the body, as the PS5 did before its account-route
key was solved. So one of the PS4's account-route key steps is wrong: the seed's context key (`selectorZero`), the
wrap (bias and order assumed the PS5's), or the transport key. cap65 has the registration on the wire and
`data1`/`data2`, but not the `customData1` (Fiddler kept no push-channel frames), so the steps can't be checked
offline yet.

### The console flow's loose ends (2026-12-17)

What was left of steps 1 and 3 of `console-flow.md`, all in the dotnet client:

- **An unpaired console on this network is suggested** on the console list, as the account's consoles are. The
  list scans for 3 s as it builds (the account's suggestions appear first, as they answer), and offers each
  console that isn't added (by the id it reports, its address, or its name and family), isn't on the account
  (that console is the account's suggestion, which pairs without a code), and wasn't dismissed. Its **Add** opens
  the add page straight at that console's link step (`AddConsoleFlow.StartAtAsync`); Back leads to it in the
  list. "Not now" remembers the id it reports.
- **A PS4 comes this way.** The account's list is asked for PS5s, and our captures show the vendor client asking
  it the same way even in its PS4 session (cap65), waking the PS4 by a separate call. So the list carries no
  PS4s as the vendor client uses it, and nothing was sent to find out otherwise (`ps5-cloud-session-api.md`).
- **The add page hands focus to the card**: back on the list after a console was added there, or after an
  "Added" row, that console's card has focus.
- **The celebration on the card.** A suggestion's Add has no "Paired." step, so the card it became assembles as
  the mark does there: its wedge, then its trail. Not with animation effects off, and not after the add page,
  which has celebrated already.

Tests: which network consoles are suggested, the network suggestion's Add and Not now, and the add flow starting
at a console (to its link step, or to its card when already added). Presentation 632; the app builds. The focus
hand-off and the celebration are in the app's pages, which no test reaches. **Not on hardware.**

**At home, the same evening:** an Add on the PS5's suggestion paired on this network in 8 s (the console joined
in 0.4 s). The record was gone 14 s later, by a Remove as far as the store shows, and the next Add, 16 s after
that first pairing's session, went unjoined for the full 30 s: one more connect the console ignored shortly after
a session. The suggestion then showed the never-joined reason raw, a paragraph about the protocol; it has plain
words now ("If it was just in use, wait half a minute and try again").

Then the rest of the pass, on hardware: the PS4, removed, came back as a suggestion from this network, and its Add
opened the add page at its code step and paired; "Not now" kept it away. The card's celebration took three tries.
Started as the card's container was prepared, it never showed; started once the list settled, the trace showed it
running but nobody saw it, in 0.3 s under the grid's own item transition. Paced as an entrance after the card
lands, the wedge was seen sliding in. Not yet seen: the "Added" row landing on its card, and the Link dialog,
which only a console renamed since pairing would offer.

### Pairing and streaming in one session (2026-12-17)

The first account connect after a session went unjoined every time on hardware, and our captures of the vendor
client say why it never meets it. Timing every connect command in them (15 of the vendor client's, cap71 to
cap107 and two Fiddler captures) and in the day's trace (11 of ours): the vendor client's commands were all joined,
within about 1.5 s awake and 15 s from rest, and it never sent one twice; its quickest reconnect came about 39 s
after leaving the last session. Ours were ignored every time they came 2 to 24 s after a session the console had
joined, and joined every time at 38 s or more. So the console ignores a connect for somewhere between 24 and 38 s
after a session ends `[X]`; the push service's 30 s presence timeout may be the reason `[X]`. A pairing is such a
session, which is why Play after an Add from away waited.

Every account-route session registers on its own association anyway, and the engine already opened that
registration into a pairing record that the connect then threw away. Now:

- **The engine** adopts the record when its client was made without a key (`Session::adopt_registration`), so the
  same session goes on to `/sess/init` with it; `rendezvous_begin` names the reached candidate when no console
  address was configured, and the FFI accepts a rendezvous client with neither.
- **The session** (`NativeStreamingSession`) with no usable pairing on the account route starts the client keyless,
  saves the record its registration returns, and connects on it. One with a pairing keeps it, as before.
- **Add from away** stores the account's entry at once, unpaired; its first Play pairs and streams. An unpaired
  card with an account link takes the account route, here or away. Its progress line and away-failure message
  are gone with the pairing they described.

Tests: the engine's adoption rule and a keyless client pairing and connecting over loopback; the session pairing,
connecting and saving against the scripted 9303 console with no stored record or address, and keeping a stored
one; the route for an unpaired card; Add from away sending nothing. Presentation 621, protocol 1,128 (6 skipped),
native 70, the engine workspace; the app and the lab build. The Apple clients use the same engine; their
pairing-only client now adopts what it registers, which changes nothing there because it never connects.

**On hardware, from the hotspot (same day):** four Add-then-Play runs, each removing the card first. Three
paired and streamed in one session, one of them from rest with the console's passcode asked and accepted. The
first did pair and save, but then the console never answered the passcode (four submits, 8 s apart) and closed
the session 30 s later. A Play straight after, on the saved pairing and with the same requests, streamed, and
the passcode was accepted; so did the two re-adds after it. Nothing found in the engine explains it (the key
arrives before the control session is built, in the same form as a stored one), so it stays a one-off until it
happens again.

**At home, the same evening:** the card found the console by name and took its address and host id, and Play
connected on the LAN with the pairing saved from the hotspot. It took going back to the consoles page, though:
the cards checked where their consoles were only when the page built them, so after a network switch both kept
the hotspot's answers (the PS4 still "home network only"). The page now re-checks its cards when the network
changes, 3 s after Windows stops reporting address changes, without rebuilding them. Checked both ways on
hardware: to the hotspot and back, the cards updated in place each time.

**"Securing the connection" was the console getting ready.** It showed from the registration until the stream
started, and the timings say most of that wait is the console preparing its side (5 to 12 s), not securing.
It now says "Securing the connection…" for the registration itself, then "Your console is getting ready to
stream…"; "Reaching your console…" went, being a fraction of a second. Not yet seen on hardware.

**The deaf window is not the whole story.** In the second of those runs the connect command went 15 s after the
previous stream ended, and the console joined in 0.3 s. So "ignored 2–24 s after a session" holds for the
earlier runs only; what those had that this one didn't is open `[X]`.

### Step 4 on hardware, and what it found (2026-12-17)

The step 4 hardware session (`docs/console-flow.md`), from a phone hotspot, on the Rust engine with no variable
set. A PS5 paired by code and linked by name streamed through the account (H1), so change 6 isn't needed. Add from
away paired and streamed (H2), from rest mode too (H4), and the away record worked at home (H5). Two things were
slow and one was missing:

- **The first connect after a session or a pairing went unjoined**, three times out of three: the console ignored
  the command, the rendezvous waited 30 s for the join and then 30 s for a seed it couldn't get, and the
  controller's retry joined in under a second. The rendezvous now fails as soon as the join wait runs out
  (`HalyardAccountPairing.NeverJoinedReason`), so the retry comes 30 s sooner.
- **An account connect showed one line throughout**, because the route's progress is shown only at the Full
  diagnostics setting. `ConnectProgressCopy` says its milestones in plain words at every setting.
- **The away-paired card never learned its host id**, because it answered at its home address and learning ran
  only on silence. The reachability monitor now learns it when a console answers, from exactly one discovered
  console of its name and family at that address.
- **A PS4 paired by code** has no account route; the app tried its old address three times, 20 s each
  (H6). The last address from another network is now tried once (`LastAddressSession`) and fails plainly.
- The add page's code route showed an empty information bar, and the trace had every account-route line twice.
  Both are fixed.

Tests: the fail-fast rendezvous, the progress lines and what stays off screen, learning a host id on an answer
(and not from a console elsewhere, and no broadcast once known), and the last-address session (once, plainly,
keeping a refusal, still streaming when it can). Presentation 621, protocol 1,126 (6 skipped), native 68; the
app builds. The 30 s join wait itself is unchanged: a console woken from rest took 14 s to join, so shortening
it needs its own run.

**Rechecked from the hotspot the same day:** the plain progress lines showed; a reconnect straight after a
session went unjoined again, failed at the join wait and streamed on the retry, about 60 s in all where it had
taken about 90; the PS4 failed after one 20 s try with the plain sentence; the trace had each line once.

**Back home, the host id still wasn't stored**: the monitor learned it, but the app's save copied only the
address (`RipcordAppServices.CreateReachabilityMonitor`), which also dropped what change 3's relocation learned.
It now saves both, with a test through the composition root (Presentation 622). After a relaunch at home the PS5's
record had its host id, so H5 passes.

### Step 4, change 5: Link to your account (2026-12-16)

A card the account isn't linked to, because matching by name couldn't settle it, now has **Link to your
account…** in its menu. The dialog lists the account's consoles of the card's family that no other card holds,
or says why there are none (signed out, the account couldn't be asked, nothing left); picking one sets the
card's account link and nothing else, and the list refreshes so the card can read Away and the matching
suggestion goes. An entry another card took meanwhile is refused (`ConsoleLinking.Link`). Nothing is paired:
whether a code pairing streams through the account once linked is H1.

Tests: who offers Link, the choices by family and holder, the empty case, linking keeping the rest of the record,
and refusing a held entry. Presentation 606, protocol 1,121 (6 skipped), native 66; the app builds. The dialog
was not opened.

### Step 4, change 4: Add from anywhere (2026-12-16)

`AccountConsoleAdder` scans first, as before, and when the console isn't on this network it now pairs from away
(a hostless `AccountPairingRequest`, change 2) and stores the record from the account (`NewPairing.FromAccount`,
change 3). While it runs, the suggestion says the console isn't here, so this goes through the account and can
take a minute. A generic failure from away says what to check; the Halyard seam turns a failure behind a NAT
that maps per destination into a sentence saying so. `NotOnThisNetwork` is gone from the results, and its string
with it. The add page's account rows use the same adder, so they work from away too.

Tests: Add from away asking with no host, reporting progress, and storing the account record at the console's
home address; a failure from away saying what to check; the suggestion showing it. Presentation 601, protocol
1,121 (6 skipped), native 66; the app and the lab build. **Not on hardware: this is what H2 tests.**

### Step 4, change 3: what an away pairing remembers (2026-12-16)

A console paired through the account from another network was never seen by discovery, so the record can't
come from a discovery reply. `NewPairing.FromAccount` builds it from the account's entry: the account's id is
the record's id and its account link, the account's name is its reported name, and its host is the console's
LOCAL candidate from its own OFFER, its address at home, which the pairing result now carries out
(`ConsoleRegistrationResult.ConsoleLocalAddress`). The reachability monitor, which follows a moved console by its
host id, now also learns a host id it lacks: the first time discovery sees exactly one console of the reported
name and family, it takes that console's id and address and saves them. Two of one name teach it nothing.

Nothing creates such a record yet; change 4 does. Tests: the record's fields; the monitor learning the id and
address, and refusing an ambiguous name; the LOCAL candidate picked from an OFFER. Presentation 600, protocol 1,121
(6 skipped), native 66; the app builds. **Not on hardware.**

### Step 4, change 2: pairing without the console's address (2026-12-16)

`AccountPairingRequest.Host` is optional. With no host, our LOCAL candidate is the default route's address
(`DefaultRouteAddress`, a UDP connect toward an RFC 5737 address, which sends nothing), the console is named by
its account id in the registration request, and the association goes only where the console's OFFER points.
Without the engine a hostless pairing is refused at once, since the managed leg can't learn a reflexive
address. Nothing passes a null host yet; change 4 does. Tests: the candidate choice for a console offered from
another network with no known host, and the default-route address. Protocol 1,120 (6 skipped), presentation 597,
native 66; the lab builds. **Not on hardware.**

### Step 4, change 1: the pairing leg learns where the NAT puts it (2026-12-16)

The first of the six changes in [`console-flow.md`](console-flow.md) ("Step 4, worked out"). It needed no Rust:
the engine already asks STUN when it binds a control leg and has servers, as internet connects rely on, and
`NativeAccountRegistration` simply never passed any. Now it takes the resolved servers and reports the leg's
reflexive address and whether the NAT maps consistently (`Reflexive`, `EndpointIndependent`).
`HalyardAccountConsolePairing` asks for them only when the console's address isn't on one of this PC's networks,
puts the reflexive candidate in the pairing OFFER (`OurCandidates`, as a connect does), and traces what it found,
including a NAT that maps per destination.

Nothing reaches this path yet without a console address: change 2 makes the host optional and change 4 lets Add
pair from away. Tests: a loopback STUN server (RFC 5389 Binding, XOR-MAPPED-ADDRESS) answering the engine's leg,
two of them agreeing gives a consistent mapping, and no servers asks nobody. Native 66, presentation 597,
protocol 1,118 (6 skipped); the app and the lab build. **Not on hardware.**

### The add page is one list, and Remove has Undo (2026-12-16)

Step 3 of [`console-flow.md`](console-flow.md).

- **One list.** The add page's results now say where each console is: *On this network*, *On this network and
  your account*, or, for a console on the account that didn't answer here, *On your account, away from here*.
  Those last ones are rows of the same list, below the network's, and add with one press through the same
  `AccountConsoleAdder` as a suggestion (so, until step 4, only once the console is on this network). A console
  is listed once: answering here moves it out of the account rows, and a network row is re-read when the
  account answers after the scan.
- **Added consoles** say *Added*; picking one ends the flow at the console list rather than pairing it again.
- **The family question** is asked only after an address is typed, and Back from it returns to the address.
  An empty scan stays on the list with the address box open. Find is always the first step, so Back from it
  leaves.
- **When nothing answers:** signed out, the page leads with *Sign in to see your consoles wherever they are*;
  signed in with an account that lists nothing, it says so and adds how a console gets onto the account; both
  show three short checks (Remote Play on, console on or resting, same network) and the firewall line. With
  consoles on the account, it says *These are on your account* and lists them, without the checks.
- **Remove** asks nothing. The console goes at once and *"{name} removed."* offers **Undo** for 12 s, held open
  while focus is on it. Undo puts back the whole record, credential included, and focuses its card; it never
  overwrites a console added again since. Removing a console on the account forgets an earlier *Not now*, so it
  comes back as a suggestion, and the line says so.

Tests: the empty scan, the typed address asking the family and Back from it, Back from Find leaving; the
account row, a console in both places listed once, an added console leading to its card, the three
nothing-found cases; Undo restoring the whole record, once, never over a newer one, and forgetting Not now.
Presentation 597, protocol 1,118 (6 skipped), native 64; the app builds. **Not seen on screen yet.**

### Your consoles appear without asking: suggestions and one-press Add (2026-12-16)

Step 2 of [`console-flow.md`](console-flow.md). Signed in, a console on the account that Ripcord doesn't have yet
is now offered on the console list:

- **Where it shows:** a ghost tile in the grid (the add tile's dashed look, just ahead of it), at every count:
  a suggestion counts as a tile, so one console and one suggestion is a grid of two rather than the hero. With
  nothing paired, *Found on your account* with an accent *Add {name}* ahead of the generic add. "Not now" is on
  the tile's context menu and beside the button; it is kept in settings.
- **Add** (`AccountConsoleAdder`) finds the console on this network by the name it reports and its family,
  pairs it through the account, and stores it as the add flow does (`NewPairing`, now shared), with its account
  link. The page rebuilds and the new card takes focus, so the next press plays. Not on this network, it says
  so on the suggestion rather than trying: pairing from another network needs the console to reach this PC,
  which is step 4.
- **Which consoles** (`ConsoleSuggestions`): not linked to a stored console and not reporting a stored console's
  name, of a family Ripcord knows, not dismissed. Only PS5s for now: the account's list is asked for
  `platform=PS5`, which also explains the PS4 missing from it on the hardware evening.
- **Settings → Account** shows *Added* or *Add* beside each console on the account, the same Add.
- The account's list is now shared for 30 s between the console list and the reachability monitor, so opening
  the list costs one call, not two.
- Dismissals are a space-separated string in settings, not a list: the settings record's equality would
  compare a list by reference.

Tests: which consoles are suggested (linked, matched by name, dismissed, unknown family); Add finding and
pairing on this network and storing the whole record, not on this network, another family by the same name,
signed out, unavailable, a failed pairing; the suggestion handing the new console on, saying why it couldn't,
and remembering Not now. Presentation 586, protocol 1,118 (6 skipped), native 64; the app builds.

**On hardware (owner, same evening):** with the PS5 removed and the PS4 paired, the PS5 appeared as a
suggestion tile, and Add paired it through the account on this network. The first connect after it didn't
complete; the console was at its sign-in screen, the known locked-console failure, not yet told apart from a
fault in the new record.

### One console, wherever it is: the design and its groundwork (2026-12-16)

The hardware evening ended on a phone hotspot with no way to play: the card had no account link, the add page
found nothing and offered no other way in, and Settings listed the console with nothing to press. The owner and
I wrote down what the flow should be, [`console-flow.md`](console-flow.md): people think in consoles, not
pairing routes, so Ripcord shows what it already knows, never fails a connect it could have predicted, and never
makes the player remove a console to fix it. The owner chose suggestions on the main list, and Undo over a
confirmation. Its first step, the groundwork, is built:

- **A silent console is linked to the account when it matters.** The reachability monitor now gets the
  account's whole console list (still one call per refresh, only when something is silent). A console with no
  link is matched by the name it reports (`CloudConsoleMatch`, unambiguous only) and the link is saved, so a
  console paired by code shows as **Away** and connects through the account. The repair used to run only when
  Settings → Account loaded.
- **Home network only.** A silent console whose address is on none of this PC's networks, and that the account
  can't reach, is no longer "Offline", which claimed to know it was off. It says *Home network only*, neutral, and
  can't-reach, as offline does.
- **The ended screen asks the console.** When a console ends the stream, Ripcord asks it, at once and a few times
  over twelve seconds (`ConsoleEndCheck`), whether it is awake: still on → *Connect again*; in rest mode →
  *Wake & play*; silent → *Try again*. Back still leads. The console's reason stays small, because it is the same
  for a controller ending it and a console going to rest.
- **The just-paired retry** says *Finishing pairing with your console…*, and on the engine it follows only a
  refusal before the control session opens (the managed session's meaning already), not a refusal at the
  stream's `SESSION_REPLY`.

Tests: the monitor's linking, ambiguity, remote play off, home-only and on-network cases; the ended screen
following each answer and ignoring a late one; the end check's schedule, its stop on rest, a failing probe and a
cancel. The presentation suite and the protocol and native suites pass, and the app builds. **Not on hardware.**
### The managed engine retires, and the inventory for it (2026-12-16)

Owner's decisions, the day the Rust engine became the default: the managed engine is no longer maintained, so
it will not be a fallback, and the .NET second implementation of the derivations goes with it. The engine
defines the derivations and writes the vectors; the C core and the Apple clients' key agreement check against
them; the engine checks itself against our captures. Git history keeps the managed engine, and its last commit
will be tagged. `engine-plan.md` ("Retiring the managed engine") and `architecture.md` record it.

The inventory, a type-reference trace from everything outside the three managed protocol projects with the
managed seams and branches cut: about 9,200 of their 15,100 lines are unreached on the Rust path (Takion, the
managed session, demux and FEC, input packing, the packet, stream and session crypto, RPCS, the PIN
registration client); about 5,900 still are, an upper bound while two hosts carry both branches. Two gaps to
close first: the .NET suite holds nearly all our capture-grounded derivation tests (about a dozen fixtures;
the engine reads one), and `v2-control.kat` has no reader but .NET. Moving those tests to the engine and the
ARM64 run come before any deletion. Also fixed: four C test headers still said the vectors were computed by
.NET, untrue since 2026-11-30. Nothing was deleted or rebuilt; docs and comments only.

### The Rust engine is the default (2026-12-16)

Owner's call, the morning after the hardware evening that ran nearly everything on the Rust engine:
`RIPCORD_ENGINE` unset now means Rust for all four seams, and `RIPCORD_ENGINE=managed` opts back into the managed
engine, which remains the fallback for one release, and the app falls back to it when the Rust engine can't
load, as before. An unknown value means the default and the trace says so. The engine plan's exit list still
stands (the 1.0 checklist on x64 and ARM64, the LAN figures, one release with managed as fallback); flipping
first means those runs test what players get, and new work (pairing from another network, docs/console-flow.md
step 4) stops having to be balanced across two engines. Tests: the switch's cases, and the composition root
choosing Rust by default and managed when asked. The protocol lab keeps its explicit `--engine`.

### Hardware evening: seams 3 and 4, the 403 retry and v2 on the engine (2026-12-16)

The owner ran the backlog against a PS5 and a PS4 on the home network, x64, the app on each engine with the
pairing trace on. What it showed:

- **Inputs and figures on a Rust LAN stream:** every input works; the overlay's end-to-end figure reads 10-20 ms
  (the ABI 9 fix; it read ~1 ms before), and "console aims for" reads a plausible bitrate.
- **The just-paired retry works on the engine.** A connect straight after a PIN pairing, and again straight after
  an account pairing, was refused (`403`, `80108bff`); the retry 3 s later streamed. On the managed engine the
  PS4's first connect after pairing was simply accepted. The retry's line reached the screen as a detail nobody
  noticed, and it also fires after a refusal at the stream's `SESSION_REPLY`, which it shouldn't.
- **Account pairing on the engine:** the PS5 paired through the account and streamed on the LAN. The PS4 paired
  and streamed too, but **probably by code, not through the account**: the account's console list is asked for
  PS5s only (`platform=PS5`), so the add flow had no account entry to offer for it, and its stored record has no
  account link. The PS4's account route stays `[X]`, and so does how the account lists a PS4.
- **The console ending the stream from its controller** ends cleanly ("Server shutting down"), but the dialog then
  talks about rest mode and offers Wake & play to an awake console. Rest from Ripcord works and the list follows it.
- **A console at its sign-in screen still can't be connected to**, on either family: the PS5 gives sign-in
  verdict `0x01` and no `SESSION_ID` (20 s, three tries, ~70 s in all); the PS4 doesn't answer `/sess/ctrl`,
  then refuses (`80108b10`). Both stream once someone signs in on the console.
- **v2 on the engine, first time on hardware.** On a v2 pairing whose first session had run v1, both engines'
  v2 `/sess/init` was refused (`80108b26`). After a fresh PIN pairing with v2 first, the engine's v2 `/sess/init`
  (the console's `RP-Hmac` verified), init2 and `/sess/ctrl` (envelope opened) were all **accepted**; then no
  RPCS session id came in 5 s, the stream opened anyway, and the console's `SESSION_REPLY` failed its signature
  check, where the managed attempt stopped before. So the first-session key holds only for a pairing's first
  session `[X]`, and the v2 wall is the same one on both engines.
- **The arm probe from 9295 did not help** (corrected below).
- **Not tested:** the account route from a phone hotspot. A console paired by code had no account link, so its
  card tried its home address; removing it to re-add through the account found no way in from the add page. That
  evening's design, `docs/console-flow.md`, is the answer, on its own branch.

### The arm probe from 9295, and why it wasn't the answer (2026-12-16)

> **Corrected the same night, on hardware.** The finding below, that the console answers a probe from 9295,
> held for the vendor's captures and not for us: live, neither console answered a probe from 9295 or any other
> port, and both accepted the control connect in under 25 ms without one. So the source port is not the
> explanation, the ~2 s saving did not happen, and sending from 9295 stays only because it matches the vendor
> and costs nothing. The next step is not waiting for the reply (`ROADMAP.md`).

Every LAN connect and PIN pairing waited about 2.2 s for an arm-probe reply (`SRC3`/`SRC2` to UDP 9295) that
never came; whether one existed was `[X]`. A survey of every capture in the collection (113 probes, the vendor
client's and Ripcord's own; the scripts and tables are in the captures folder) settled it:

- **The vendor sends the probe from UDP 9295**, and the console answered 38 of its 39, **to 9295**, mostly in
  1-3 ms. The vendor connects TCP about 500 ms after the reply.
- **Ripcord's clients sent it from an ephemeral port**, and the console answered 4 of 42, each the first probe
  of its capture. Unanswered, the client waited out the window, and the console then accepted the connect, so
  the wait was pure delay. Where it was answered, a connect 200 ms after the reply was accepted.

So the probe now goes from 9295: in the engine's connect (the arm socket asks for the control port; refused, it
asks again for any port rather than skipping the probe) and PIN pairing, and in the managed
`HalyardControlSearch`. A loopback test (`arm_broadcast` off, the FFI's `no_arm_broadcast`) keeps an ephemeral
port beside its scripted console. The 200 ms settle after a reply stays. If the console answers as it answers
the vendor, a LAN connect is about 2 s shorter. The finding is in `ps5-local-discovery.md` and the research log.

Tests: the engine's session asks for 9295, falls back to any port and still probes, and keeps an ephemeral port
on loopback; the managed probe goes from the port it is given, a reply ends the wait, and a taken port falls back.
Engine workspace, clippy and fmt, and the protocol, presentation and native suites pass. **Not on hardware**; the
C ports still send from an ephemeral port (on the roadmap).

### v2 on the native session, and a rolled token that stays rolled (2026-12-16)

The engine has run the v2 control plane, opt-in, since its v2 work; the dotnet client's native session never
asked for it. Now:

- **The opt-in.** `NativeStreamingSession` sets the engine's `control_v2` under the same `RIPCORD_V2_HANDSHAKE`
  the managed session reads (`HalyardSessionFactory.V2HandshakeOptIn`, now public), on the LAN route to a PS5
  only: an account-route pairing never selects v2. The engine runs v2 when the pairing selects it (a rolled
  token, or `RP-SupportGcm` at pairing).
- **The token in.** The pairing's `RolledToken`, when it holds one, goes in as `rolled_token`.
- **The token kept.** Once the stream is up, the token the session rolled to (`v2_next_token`) is saved with the
  pairing through the credential store, which can now save: `PairedConsoleCredentialStore.SaveAsync` replaces
  only the credential of a console still stored. A console that refused the token (`v2_token_desync`, the
  session fell back to v1) keeps the pairing as it was, and the trace says that pairing again recovers it.
- **Nothing puts the old one back.** The console list's own writes (the last-played stamp, a rename, the
  cloud-id repair, an address move) wrote back a whole record copied when the list was shown, which would have
  restored the old credential. They now go through the new `IPairedConsoleStore.Update(id, change)`, which
  changes one field on the record as stored, and leaves a forgotten console forgotten.

For the tests, the engine's FFI gains two test-support exports, `ripcord_loopback_console_start_v2` and
`ripcord_loopback_console_v2_verify_key`. `NativeSessionTests` covers a first v2 session keeping the token the
console took in `/sess/init2`, a later one presenting the kept token and rolling on, a refused token falling
back to v1 and keeping nothing, and no v2 without the opt-in; `PairedConsoleStoreTests` covers `Update` and
the write-back. Protocol, presentation and native suites, the FFI crate's tests and the app build pass. **Not
on hardware**: v2 has still never streamed against a console.

### SRCH is sent three times a window, and the flaky discovery tests are steady (2026-12-16)

The native seam and parity tests failed now and then on one machine: 1 to 4 runs in 12-40, each a probe that
came back empty. Traced:

- The engine's scripted discovery console is not at fault. Driven from Python over loopback it answered 4,500 of
  4,500 probes, with all cores busy too, and after a miss in the suite it counted a probe sent by hand.
- Nor is the managed client on its own: in one warm process, 2,180 probes (up to 32 at once) and 300 runs of the
  failing tests passed. Misses came at a cold start, in the first tests of a run.
- At a miss the console had counted **no** probe, even 3 s later, and the probe's bytes matched. The datagram was
  sent and never delivered. Defender's network inspection and Hyper-V's container networking were running;
  which of them, if either, is unproven.

A lost SRCH is a lost datagram, and the client sent one per window, so a single loss read as a console that
isn't there: offline in the console list, nothing to wake in the wake flow. `HalyardSearchClient` now sends SRCH
at the start of a window and a third and two thirds of the way through (`SendsPerWindow`). A probe stops at its
first answer; a scan keeps on, since other consoles may still answer. Consoles answer every SRCH they hear.

`SearchClientRepeatTests` pin it with a loopback console that loses the first SRCH on purpose. The tests that
counted one SRCH per scan now accept one to three. Afterwards: 40 runs of the seam and parity tests, no failures;
the protocol, presentation and native suites pass. The 1.0 item "the console list shows a reachable console as
away or offline" gains this as a candidate cause, unconfirmed. The Apple clients still send once; that is on the
roadmap.

### A connect moments after pairing tries once more if the console refuses (2026-12-16)

A console can refuse a connect for a few seconds after a pairing (`/sess/init` 403), and a connect a few seconds
later streams; until now the refusal was final and the person retried by hand. Now:

- `PairedConsole.PairedUtc` records when a console was paired (the add-console flow stamps it; older records
  have none and are never "just paired").
- `SessionHandshakeResult.RefusedByConsole` says the console itself refused: a 401 or 403 at `/sess/init` on
  the managed engine, any of the engine's refusals on the Rust one.
- On the LAN route, a console paired in the last two minutes gets `FreshPairingSession`: a refused connect is let
  go, and after 3 s a fresh session tries once more, inside the same attempt, so the session controller still sees
  one attempt. Anything but a refusal, and any console paired earlier, is untouched.

Tested through the session source with scripted sessions: a refusal then a success, two refusals (one retry
only), an old or unrecorded pairing (no retry), and a non-refusal failure (no retry). Not yet on hardware: the next
PIN pairing followed straight away by a connect is the check.

### Seam 4, the account route on the engine, built (2026-12-16)

Under `RIPCORD_ENGINE=rust` the account route now reaches the console through the engine, in both of its uses.
The cloud half stays in .NET (`HalyardAccountPairing`: the signaling, the OFFER/ACCEPT exchange, the seed's
delivery and recovery), so the split is the Mac's: .NET talks to the account service, the engine talks to the
console.

- **Account pairing.** `NativeAccountRegistration` is a rendezvous client that only registers, like the Mac's
  `DatagramAccountTransport`. It binds its control leg when it opens, so the OFFER advertises its real port with
  no bind-and-release window, and the orchestrator's registration factory gets an `IHalyardRegistration` over it:
  `ripcord_client_rendezvous_begin`, then `ripcord_client_rendezvous_register` under the recovered seed.
- **Account sessions.** `NativeStreamingSession.ForAccount` binds the control leg on the session thread (its
  reflexive address from the engine's own STUN, against the same three servers `PRIVACY.md` names), hands a
  `NativeRendezvousLink` to the cloud half, and runs the jobs it posts (open the association, register on it)
  until the cloud half lets it proceed. It then connects over that association, and answers `poll_media` by
  starting the cloud half's negotiation of the A/V leg and polling it. The cloud session and the push channel
  stay alive until the stream ends, then are released with a bounded wait.
- **`ProtocolLab account-pair` and `account-connect` take `--engine native`,** building the same two objects
  the app does with the engine's factories, so each runs once per engine against a console.
- **The orchestrator** gains `RendezvousAsync`, the same rendezvous for an association the caller owns; the A/V
  leg's negotiation moved into a method both paths share, so the managed route is unchanged.

Tested against the engine's scripted 9303 console on loopback: a registration the console reads under the seed;
and a whole account session that registers, runs `/sess/init` and `/sess/ctrl`, signs in, asks for the A/V leg
on a second leg of its own, and ends "no media" when the cloud half has none (the scripted console offers no A/V
leg). Also a cloud half that gives up, a cancel during the rendezvous, and the link refusing work afterwards.
Native tests 60/60 (five runs), protocol 1,102 (6 skipped), presentation 561, the app builds. **None of it has met
a console.** Not in it: PS4's account route stays `[X]` on both engines, and v2 sessions.

### Seam 3's gaps closed: power to the engine, the console's target, a frame's age (ABI 9, 2026-12-16)

The three things the native session left out after its hardware run, closed without hardware:

- **Power and thermal state** reach the engine's adaptive ladder. `SessionController` reports them to the
  session's bandwidth controller as before; on the native session that controller also keeps the newest
  state, and the session thread hands it to `ripcord_client_set_power` between pump calls, the one thread the
  export allows.
- **The console's own target bitrate.** The engine now reads the console's CONNECTION_QUALITY reports
  (targetBitrate, field 1, in bits per second as the .NET stream reads it) and puts the target in the stats,
  `console_target_kbps`, so the overlay's "console aims for" line appears on the engine too.
- **A frame's age.** The demuxer tells its sink when a frame's first packet arrives, and the client's
  `video_frame` callback carries how long ago that was (`age_us`). The native session stamps a frame with its
  first packet's time, as the managed demuxer does, so the overlay's end-to-end figure means the same on both
  engines; it read 1 ms before because a frame was stamped on delivery. The Mac takes the new argument and
  ignores it for now.

Both crossings changed, so the ABI is 9: the dotnet client's bindings, its harness and the three Swift
callbacks move with it. The C core's own client header is untouched. Tests: the session test drives a
console's report and two frames 16 ms apart through the scripted console (19,400 kbps, one frame aged
16 ms); the C ABI test bounds a frame's age; the native suite runs a whole session with a battery-and-
throttling state handed over mid-stream. None of it has met a console yet.

> **↻ Attribution note — seven commits without a model trailer.**
>
> Almost every commit in this repository carries `Co-Authored-By: Claude <model>`, naming the specific
> model. Seven do not (merge commits aside), and they are recorded here because most of them are where a
> reader would most want the provenance — the commits that remove secrets and the commits that write the rules
> about secrets are exactly the ones whose authorship should not be ambiguous:
>
> - the two that widened the resource guards, 2026-08-02;
> - two 3DS port commits, 2026-08-18;
> - the pre-publication redaction pass, 2026-09-09;
> - the commit that wrote the published-tree sweep, 2026-09-09;
> - the commit that hardened that sweep after a review found it blind — and added this note, 2026-09-09.
>
> All seven were AI-assisted on the same terms as the rest of the project, as
> [`README.md`](../README.md)'s AI-assistance disclosure describes. The trailer was omitted by mistake, not
> by choice. It is recorded here rather than corrected in place because the history has been rewritten
> several times already to remove real key material, and a further rewrite for a metadata line is not worth
> putting a verified-clean history back through the machinery.
>
> A `commit-msg` hook was considered and rejected: a hook cannot tell whether a commit was AI-assisted, so
> it would either reject honest human commits or teach everyone to paste a trailer that no longer means
> anything. The list above is short, it is checkable in one `git log --format=%B | grep`, and it stops
> growing the moment someone notices — which is the property that actually matters.

### Seam 3, the LAN session on the engine, built (2026-12-16)

`NativeStreamingSession` is the LAN route's `IStreamingSession` on the Rust engine, chosen under
`RIPCORD_ENGINE=rust` through a new `LocalSessionFactory` on `HalyardStreamingSessionSource`; the account
route stays managed until seam 4. It follows the plan's hosting shape and the Mac's `ConsoleSession`: a
dedicated thread runs `connect` and then `pump`, every callback runs on it, and the rest of the app reaches it
only through atomics (the latest pad state, a commands word, a polled passcode prompt). It reads the same
pairing records the managed session does, uses CNG for the key agreement, reuses one buffer for video frames
as the managed demuxer does, and reports the same statistics and failure kinds, so `SessionController` sees no
difference. The input sink maps the neutral buttons to the engine's pad bits and scales sticks, triggers and
motion exactly as the managed writer does. A whole session against the engine's loopback console (passcode,
frames, statistics, input, goodbye) runs through `IStreamingSession` in the native tests, and
`ProtocolLab connect --engine native` runs it against a console. It has not met one yet.

The harness's loopback session had the same over-strict "connect stops at exactly STREAM_READY" check the
Rust test had; it now accepts STREAM_READY or later, as the ABI promises.

**On hardware the same day** (x64, Wi-Fi 7, one PS5 and one PS4), the app under `RIPCORD_ENGINE=rust` against a
managed baseline on the PS5:

- **The stream.** Managed: 1080p60 HEVC 10-bit, 11.7 Mb/s, 0.0% loss, RTT 3.4 ms, MTU 1454 probed, connect
  8.2 s after a wake. Rust: 1080p at 58-60 fps HEVC 10-bit, 9.7 Mb/s, 0.0% loss, 6.0 ms, MTU 1454 probed,
  connect 4.5 s on an awake console, 2.3 s of it the arm probe that is never answered.
- **The passcode:** a wrong one refused (verdict 0x01), asked again, the right one accepted.
- **Rest from Ripcord's disconnect:** the console rested and the session ended as ours.
- **The console ending it** (its own controller taking over, or rested from its menu): DISCONNECT "Server shutting
  down", reported as the console ending the stream, and no reconnect.
- **Wi-Fi off for about ten seconds:** the watchdog caught the stall, and the second reconnect streamed, about
  33 s from drop to picture.
- **The PS4,** paired on the engine and connected moments later: streaming in about 3 s, no `/sess/init` 403.

Not yet run: every input, and the ARM64 machine. Two figures don't compare across engines. The overlay's "end to
end" reads 1 ms on the engine because the native session stamps a frame when it completes, and managed on its
first packet; and the engine's RTT is its smoothed SACK estimate. The console's target bitrate is absent, as
expected.

### Seams 1 and 2 meet the consoles, and a PS5 pairs as v2 through the engine (2026-12-16)

The first hardware run of Phase 4, on the x64 machine, one PS5 and one PS4. Each step ran on managed and then
under `RIPCORD_ENGINE=rust`, with the pairing trace on.

- **Seam 1 (discovery and LAN wake) matched managed everywhere.** `ProtocolLab discover`, four runs
  alternating engines, found both consoles with identical results. In the app: the console list, the status
  dots, Find, and connecting to an awake console all behaved the same. The LAN wake took 14.3 s on the PS5 and
  14.2 s on the PS4 under the engine, against 14.5 s and 14.6 s managed. The PS4's registration key is above
  `0x7fffffff`, so its wake was also the signed-credential case. A powered-off console got no wake and the same
  failure, about 65 s, on both.
- **Seam 2 (PIN pairing) passed too.** Through `ProtocolLab register --engine native`: the PS5 as v1 and as
  v2, and the PS4, each with an 8-byte registration key, a 16-byte companion and key type 2, like managed's;
  a wrong PIN got the console's `403`; an address with no console failed in seconds. In the app, both consoles
  paired through the engine, and the managed session streamed over that pairing and woke the console with it.
  A wrong PIN reads the same sentence on both engines.
- **A PS5 answered the engine's `RP-Hmac` with `RP-SupportGcm`.** So `NativeConsoleRegistrar.PairPs5AsV2ByDefault`
  is now true, as the managed registrar always asked, and the Mac's `Pairing.swift` asks for v2 too. It changes
  what the pairing records, not how anything streams yet: the dotnet client's session opens v2 only behind
  `RIPCORD_V2_HANDSHAKE`, the Mac doesn't read the flag, and a PS5 paired as v2 streamed as v1 the same day.
  None of the v2 control plane has streamed.
- **Not run:** the ARM64 Surface for either seam, and the address-change step. Seam 1 stays open on the roadmap
  until the Surface has run it.
- **Seen along the way, not from the seams:** a console on its way into rest mode still answers discovery as
  awake, so a connect in that window skips the wake and times out once before the retry wakes it. A PS5 with
  nobody signed in fails at the stream handshake after about two minutes of retries. A connect made seconds
  after a pairing was refused once (`403`, `80108bff`), and the retry streamed. A powered-off console's failure
  says it is on your network and blames the firewall. The console list moved the last-used console to the
  bottom; that one is fixed on its own branch.
- **Also on this machine:** build folders copied from the old machine kept a stale engine and the leftovers of
  a self-contained build, which made `Ripcord.exe` ask for .NET to be installed. A copied repo needs
  `cargo clean` and fresh `bin`/`obj` folders before its first build.

### The console list stops reshuffling itself (2026-12-16)

Spotted during the seam 1 hardware run: the console list reordered itself between connects, on either engine.
Every connect stamps `LastConnectedUtc` through `IPairedConsoleStore.Upsert`, and both stores upserted by
removing the record and appending the new one, so the console just used moved to the bottom of the list, and
the page lists in stored order. A rename or an address change did the same. `Upsert` now replaces a record
where it stands, and still collapses stale duplicates into the first one's place; a new console still goes at
the end. Tests cover both stores. Letting people arrange the list themselves is on the roadmap.

### Seam 2, PIN pairing on the engine, built ahead of its turn (2026-12-01)

Built on its own branch before seam 1 met hardware, so it's ready the night seam 1 passes, and held until
then. Tested on loopback only.

- **`NativeConsoleRegistrar`** implements `IConsoleRegistrar` on `ripcord_regist_pin`. It does in .NET what the
  Mac does in Swift: it normalises the account id through the engine, finds this PC's address toward the
  console, and runs the blocking call on its own thread. The record comes back serialized the way the managed
  registrar's does, so the store, the wake and every session read it unchanged. Its failures use the managed
  registrar's words where the cause is the same, so `FailureCopy` gives the person the same sentence.
- **ABI 8.** `ripcord_regist_pin` takes `v2`, and `RipcordPairingRecord` carries `supports_gcm`. Without the
  flag, a record from the engine couldn't say it was a v2 pairing, and the first session reads exactly that.
  The Mac passes `false`, as before. A new test-support console, `ripcord_loopback_regist_console_*`, answers
  `/sess/rgst` on loopback as v1 or v2, or refuses, and reports whether `RP-Hmac` verified.
- **The one behaviour that differs.** The managed registrar asks every PS5 to pair as v2. The engine asks only
  when `NativeConsoleRegistrar.PairPs5AsV2ByDefault` says so, and it's false until a console answers the
  engine's `RP-Hmac` with `RP-SupportGcm`. A PS5 paired through the engine is a v1 pairing until then, and
  streams as v1, which is what the dotnet client streams today.
- **`ProtocolLab register --engine native`**, with `v1` or `v2` to choose, runs the app's own registrar against
  a console.

### ProtocolLab picks its engine, and the shell's route to the protocol is held (2026-12-01)

Two of the jobs Phase 4 lists before its later seams. Neither needs a console.

- **`--engine managed|native`** on the .NET lab, its counterpart of `RIPCORD_ENGINE`. Native runs what the app
  runs under `RIPCORD_ENGINE=rust`. For now that's `discover` through the engine's codec, and `replay` through
  the engine's passthrough demuxer, hosted with `[UnmanagedCallersOnly]` callbacks as a session will be. Every
  other command refuses native rather than quietly running managed, and so does a machine where the engine
  won't load. The lab now builds the engine and carries `ripcord_engine.dll`, as the app does.
- **`replay synth` had been failing on its own.** Its packets predated the A/V format the demuxers read: the
  video units had no size extension, a frame claimed 12 units and sent 3, and audio had neither the Opus codec
  byte nor its 2-byte prefix. Managed found no audio and exited 2; the engine found nothing at all. Rebuilt to
  the format, both engines reassemble the same two video frames (the first an IDR keyframe) and one audio frame.
- **`ShellSeamTests`.** The engine plan asked for `SessionPage`'s stray `Ripcord.Protocol.Halyard*` imports to be
  settled before seam 3. They had gone on 2026-09-30, so the test keeps them gone: no file in `Ripcord.App`
  names a protocol, cloud or engine namespace, and the App project references none of those projects.

### The release zip would have crashed on launch (2026-12-01)

Good thing we checked before tagging anything! A Release build ran fine, but `dotnet publish` after that build
gave an app that died two seconds in: `Cannot locate resource from
'ms-appx:///Microsoft.UI.Xaml/Themes/themeresources.xaml'`. A publish from a clean tree worked. CI's release job
does exactly the bad thing, build then publish, so `v1.0-rc1` would have shipped two zips that crash on every
machine, and the job would have passed: it only checks that files exist.

The cause: publishing turns on the self-contained switches, and a self-contained WinUI app needs WinUI's own
resources merged into `Ripcord.pri`. The build's framework-only `Ripcord.pri` (157 KB) didn't list those
switches as inputs, so publish reused it instead of making the merged one (2.3 MB). Publishing now gets its own
intermediate folder, and the release job fails if the published `Ripcord.pri` lacks WinUI's resources. Checked
on x64 by launching the published app (it stays up) and on ARM64 by its `Ripcord.pri`. The ARM64 zip still needs
its start-up check on the Surface.

### The engine's ABI made safe for .NET, and the first seam behind RIPCORD_ENGINE (2026-11-30)

The roadmap's gates for the first Phase 4 seam, then the seam. Built and tested on Windows x64 (both
architectures built), not yet on hardware.

- **Re-entrancy.** A host callback that called back into its own handle made a second `&mut` to the
  handle's state. Each handle's state now sits in a `RefCell` behind shared references: a re-entrant call
  returns the new `RIPCORD_STATUS_BUSY` and does nothing, and a free from inside a callback is deferred until
  the outermost call on that handle returns. The tests need no sockets, so the nightly Miri run covers them.
  Writing them found a small bug of its own: a session that ended inside `connect` (a client made only to
  register) never delivered its ENDED stage.
- **A refused random draw** used to panic, poisoning the handle with no DISCONNECT. The host's source is now
  fallible: the session ends with `RIPCORD_CLIENT_END_RANDOM_REFUSED`, nothing keyed from the refusal goes out,
  and the goodbye still does when the stream is up. Every draw of a scripted LAN session was refused in turn
  to check it.
- **`overflow-checks = true`** in the release profile, which the plan already claimed. The .NET harness
  measured 0.73–0.79 µs a packet before and 0.73–0.76 µs after.
- **`SIO_UDP_CONNRESET`** is off on every UDP socket the engine opens on Windows, through a `UdpSetup` hook in
  `ripcord-net` and one `WSAIoctl` in `ripcord-ffi` (the crate allowed `unsafe`); the .NET
  `UdpChannelResetTests` has a Rust twin, with a control showing the receive fails without it.
- **`Ripcord.Protocol.Halyard.Native`**: the bindings, the CNG backend moved out of the harness, a layout
  check at load, and seam 1 (`IConsoleScanner`, `IConsoleReachabilityProbe`, `IConsoleWakeCoordinator`). The
  engine's discovery calls leave sockets to the host, so the seam is a codec (`IHalyardDiscoveryCodec`) under
  the existing socket code: the two engines differ only in the bytes. `RIPCORD_ENGINE=rust` picks it, once,
  in `HalyardAppServices.Create`; the default is managed.
- **A name collision, caught before it shipped:** cargo's `ripcord.dll` and the app's own `Ripcord.dll` are
  the same file on Windows. The first build overwrote the app's assembly with the engine. Every .NET host
  now ships the engine as `ripcord_engine.dll`, and a `DllImport` resolver maps the bindings to it.
- **Tests:** 26 in the new suite, against a scripted discovery console on loopback the engine now exports for
  tests, with parity tests running the managed and native scanners, probes and wakers against the same
  consoles. The managed codec already wrote the wake credential signed, which the engine's notes still
  listed as a difference; the parity test pins it.
- **Not run:** anything on a console. A Release build made here, `dotnet publish` included, stopped at start-up
  with `themeresources.xaml` not found, and so did one of `main` made the same way; Debug builds start on
  either engine.

### The tree by language, the constants with the engine, and the engine writes the vectors (2026-11-30)

Three things landed the same day as the decision above.

**The tree is arranged by language.** `clients/windows/` holds the dotnet client (its `src`, `tests` and
`tools`), `clients/apple/` the Apple clients, and `ports/` the C core beside the ports that use it. `engine/`
and `tools/` didn't move. The local checks caught most of the broken paths; CI caught the rest, all in code
that only builds on a Mac or a console toolchain (the Xcode project's credential copy, a Swift test that climbs
to the credential from its own file, the 3DS Makefile). Lesson learned: a path built from pieces doesn't show
up in a search for the path.

**The interop constants live with the engine.** The bundle is `engine/data/halyard-v1-constants.json` now,
and `Client-Type` is in it, as `clientType`. The engine reads it there, and the dotnet client generates its
constant from it at build time, so neither keeps a literal. The C core keeps one copy for compile-time string
pasting, and a test holds it to the bundle. An inert build still compiles `Client-Type` in, as before.

**The engine generates the known-answer vectors.** `protocol-lab vectors`, the first command of the new
`engine/ripcord-protocol-lab`, writes the same eight files `ProtocolLab vectors` did. Every computed line matched
the .NET generator's on the first run. CI now generates them with the engine everywhere, and the engine job
also runs the .NET generator and fails on any byte of difference. That diff is the .NET cross-check, which
saved writing a second set of readers. (Bonus: the engine writes LF, so the C suite in WSL stops tripping on
CRLF blank lines.)

### The Rust engine becomes the reference, and 1.0 waits for it (2026-11-30)

Coming back to the project after a couple of weeks away, the honest picture was this: three implementations of
the protocol (.NET, C and Rust), a dotnet client about to ship 1.0 on the one I'm planning to retire, and a Rust
engine that has already streamed on hardware and passes every vector. So I flipped it. The Rust engine is now
the reference implementation, and the dotnet client moves onto it before 1.0 instead of after.

What that changes, in [`engine-plan.md`](engine-plan.md):

- **Derivations still keep two implementations.** The engine is the reference and the .NET code is the second
  one. The vectors move to `ripcord-kat` as a generator; until that lands, `ProtocolLab vectors` keeps making them.
- **The v2 control plane gets finished in Rust.** It only exists in .NET today, opt-in, and hasn't streamed. Its
  .NET derivations stay as the cross-check; its sequencing is frozen there.
- **Phase 4 comes first.** The hardware checks already done for 1.0 on the managed engine will need running
  again on the Rust one. That's the price, and I'm paying it on purpose.

A parity read of the three engines found that nothing else the dotnet client uses is missing from the Rust
engine except the Windows UDP reset handling and the CNG key-agreement backend outside the test harness. Both
were already on the roadmap. The roadmap's new "On hold" section has the order.

### CI green again, `ps3-v1.1` built, and three READMEs split (2026-11-17)

The first CI run on the recreated repository failed four jobs. Three shared one cause: an unescaped quote in
`libripcord/tools/gen_constants.py`, from an edit on 2026-11-16 that never met CI, stopped the generator
parsing, and the C core's host suite, the engine's differential runner and the PS3 package all run it. The
fourth was the engine: a `for` over an `Option` that clippy rejects, and a `build.rs` that wasn't
rustfmt-clean. Fixing those uncovered a fifth failure the first had hidden: two new advisories against
`crypto-bigint` and `ctutils`, which sit under the P-256 and P-521 key agreement. Both lockfiles moved to the
patched releases.

With CI green, the tag `ps3-v1.1` built the PS3 package into a draft release. It stays a draft until it has
run on a console: the shared core's frame layout and recovery and its input cadence changed after `ps3-v1.0`,
and none of that has met a PS3.

The PS3, 3DS and engine READMEs had each grown into a dated record with the current state buried in it. Each
is now a short README (what it is, where it stands, how to build it) beside a `BRINGUP.md` that holds the
dated sections unchanged. Where an old README contradicted itself about the current state, the new one
follows the later dated statement. The root README and the roadmap were tightened on 2026-11-18; the roadmap's
finished checklist lines are folded into one paragraph.

### The repository was recreated (2026-11-17)

The GitHub repository was deleted on 2026-11-16 and created again, and the history was rewritten on the way. Commit
hashes differ from anything cloned between 2026-09-28 and now, and the pull request numbers in older merge
subjects belong to the old repository.

What the rewrite did: it removed one more identifier that had survived in a test comment; it dropped every
version of the evidence manifest, which now lives beside the evidence, and of the coding agent's instructions
file, which is local to each machine now, so older commit messages that cite either point at nothing; and it
replaced some field labels and wording in older files and commit messages with what `main` says now. Authors
and dates are unchanged.

Only `main` came across. The `ps3-v1.0` tag and its release did not, so the PS3 package will be cut again from
`main` under a new tag. The Vita branch did not either; that port stays out of the tree until it is brought
up to the current core.

### The GMAC window changes one unit later than we thought (2026-11-16)

The rotating GMAC key's window was `keyPos / 45000` for v1 and `(keyPos - 1) / 45000` for v2, and the code
carried an enum to pick between them. The two only disagree when a key position is an exact multiple of
45000, so only a packet sitting right on a boundary can tell them apart. I went looking for those packets in
every capture we have keys for, and they all say the same thing: v1 and v2, console to client and client to
console, a packet on a boundary verifies in the window below and fails in the window above.

So there's one rule, and v1 had it wrong. The cost was small, one packet at each boundary a key position
happened to land on exactly (78 in a long v1 session), which FEC mostly hid on the way in. It's also why
nothing ever looked broken. The enum is gone, `HalyardPacketCrypto.WindowOf` is the rule, and the C core and
the Rust engine match it. A new test runs real boundary packets from both planes and both directions, and it
fails on the old rule.

The C change hasn't been compiled yet, since this machine has no C toolchain, and none of it has met the
console beyond the captures.

### Correction: v2 doesn't stream yet (2026-11-16)

The entry below says v2 streams on hardware. Nothing shows that it did. The `clientVersion 20` change can't
reach the wire: the negotiator sends whatever version the console acks, and we only offer up to 17. So the
console picks 17 no matter what `BuildSessionRequest` asks for, and field 7 never goes out either. The session
that ran that day was almost certainly plain v1. The v2 path writes its log as soon as the control handshake is
accepted, and that log hadn't been touched since October.

The half that came from the vendor client's own sessions still holds. The console signs its stream pubkey
with `HMAC(handshakeKey, pubkey)` over the handshakeKey the client sent, so the model is fine. What's different
is the request: the vendor offers up to 20, the console picks 20, and the request carries a field we never set.
That's the next thing to try, and it's back on the roadmap until a capture of our own client says otherwise.

From here on, "works on hardware" comes with the name of the capture that shows it.

### v2 streams on hardware, and the "wrong signature" was the SESSION_REQUEST's version byte (2026-11-13)

*Corrected 2026-11-16, in the entry above: the hardware result described here did not happen.*

The commit that wrote off the random-handshakeKey model said hardware disproved it: on a session that
reached SESSION_REPLY, the console's stream pubkey signature did not match `HMAC(launchSpecHandshakeKey,
pubkey)` under any key we could derive from the control plane. Following that read sent me down a long
trail — nine captures on a patched vendor client, a headless Ghidra pass on the 8.5 DLL, a search for a
Z-bound HMAC key that turned out not to exist. The model was fine the whole time.

The thing that was wrong is three bytes long. `BuildSessionRequest` had been shipping `clientVersion = 17`
unconditionally, which is the v1 value; v2 is 20. The console was reading the request as something
v1-shaped, taking the launchSpec plaintext at a counter or structure offset that doesn't match what v2
emitted, and signing its stream pubkey with whatever default handshakeKey it fell back to. Exactly the
"HMAC uses a key we never sent" symptom, and exactly why no derivation search on our side could ever
find a match.

The fix is a one-line branch on `_streamCrypto`'s type in `BuildSessionRequest`: v2 instance → 20, else 17.
With it, the v2 bring-up reaches SESSION_REPLY, the stream pubkey verifies, both direction keys install,
and A/V streams. One retry on connect, same as a lossy v1 bring-up. v1 is untouched.

Also added `V2LaunchSpecVendorDiffTests` to pin the links of the handshakeKey → wire → console chain that
could silently reproduce the same symptom: field set, standard base64 encoding, OFB round-trip through
`CryptStreaminfo`, determinism across calls. The main-case field in the launchSpec is `handshakeKey`
itself, and that one was never the bug — but the tests are cheap and they are the shape of guard the
next time this fails.

### One home per claim (2026-10-22)

The provenance story was written in five places–the README, `NOTICE`, the protocol README, `CLAUDE.md` and a
`.proto` header–and no two of them quite agreed. That's how the `.proto` header came to claim every name in it was
mine while the README next to it said two-thirds weren't. The fix is a rule, not a rewrite: each claim lives in
one place and everything else points there.

- `NOTICE` is the home for how the protocol was worked out and for the two generic values that ship (the
  interop constants and the application's OAuth credential). It ships with every build, so it was already the
  copy that mattered.
- `docs/protocol-research-log.md` stays the per-reference record, and the `[X]` tags stay where they sit.
- `docs/protocol/README.md` keeps the naming rules and what the specification reproduces.
- The README's provenance section is now two paragraphs and a pointer. Users get the front door; anyone
  evaluating the project gets `NOTICE`.

`NOTICE`'s third-party section got the same treatment: it now holds the inventory, the two licence elections and
what ships in the PS3 package, and the reasoning behind each decision moved to the port's own licensing notes.
The file is 229 lines, down from 313, which is a length one person can actually read.

### A number with no story behind it (2026-10-22)

The stream demuxer capped a frame at 512 units, a number with no derivation behind it. It isn't a protocol value–the console never checks it–but a number I can't trace is a number I don't keep.

So I derived one. Two bounds were already sitting in our own notes. The header's total-units field is 11 bits, so the
wire could say 2048. More usefully, the console's own FEC builder (§6.2, read off our own binary) forms every
coefficient as the GF(2⁸) inverse of `(m + j) XOR i`, and that lookup is only an inverse below 256–so a frame the
console can actually code has at most 256 units, source and parity together. Then I counted: a header scan over
sixteen of our captures, about 29,000 complete frames, v1 and v2, clean LAN and lossy. The biggest frame anyone ever
sent us was 130 units. Parity tops out at 45, which is a new observation in its own right.

The cap is 256 now, in the dotnet client, the C core and the engine alike, and the comments say why. The C core's
fixed slot buffer gets a megabyte back in the bargain. (The console ports haven't been re-run against hardware with
it; nothing they have ever received comes near the old cap, let alone the new one.)

Three smaller records were straightened out at the same time:

- The three bits at the top of the byte after the video size extension now have their own entry in the spec,
  with what our captures show of them. What the field means is still marked unconfirmed.
- There is now `tools/evidence-manifest.py`, which hashes every file in the captures folder into a manifest kept
  beside the evidence.
- The `.proto` header claimed every name in the file was mine. The protocol README, which is accurate, says
  about two-thirds of the message names are the vendor's plain-English ones, kept on purpose. The header now
  says what the README says, and `CLAUDE.md` no longer calls Takion and Senkusha the "one" exception.

### The v2 handshakeKey, chased the long way round, turns out to be v1's (2026-10-22)

Five v2 hardware captures and a headless-Ghidra dig to answer one question — where the v2 stream `handshakeKey`
`X` comes from — and the answer is: it was v1's all along. Worth recording the wrong turn, because the wrong
turn was most of the work.

The lead was `customData1`. On a v2 connect the client mints three ephemerals (`data1`/`data2`/`data3`,
from OpenSSL's random generator), sends them in the `remotePlay` command (with `supportCmd`/`protocolVer`, which v1 pairing
omits), the console joins as `PROSPERO` and returns `customData1`, and the client decrypts it. That decrypt
**is** the v1 account-seed-delivery, byte-exact over three sessions: `seed = AES-128-CFB(key=data1,
IV=HMAC-SHA256(selectorOne, data2‖be64(0)))` — literally `HalyardAccountSeedDelivery.RecoverSeed`. Confirmed by
hooking the vendor's own cipher (`FUN_1f5a70`): its output equals ours. So `customData1 → seed` is solved and
already in our code.

The mistake was assuming that seed **was** `X` (or derived into it). It is not — the recovered seed never
matched the handshakeKey the client fed its handshake-key setter (`FUN_11a160`), and no construction over {seed, data1/2/3, the
bundled tables, the control keys} reproduced `X` (thousands of candidates, three clean KATs, raw-SHA and
AES-NI paths included). Capture after capture, `X` appeared in no cipher output, no HMAC, no GCM/EVP message,
and on no wire — only at that setter. Decompiling the vendor's launchSpec builder (`FUN_9ee50`) finally
showed why: `X` is **16 client-random bytes** — a no-input RNG callback (falling back to OpenSSL's random generator) → base64 → the
launchSpec `handshakeKey` field → sent to the console. The unchanged v1 mechanism. It isn't derived from
anything, which is exactly why nothing derived it; the console "holds" it only because the client sent it.

So the earlier "X is a per-session shared secret on no wire" framing (the one that launched the `customData1`
hunt) was wrong twice over: `customData1` carries the registration seed, and `X` is just the client's random
handshakeKey. The corrections: deleted the mistaken `IHalyardV2HandshakeKeySeal` seam/stub (and its KAT
fixture and tests); fixed `HalyardStreamingSession.BuildLaunchSpecJson`, which had been **dropping** the
handshakeKey for v2 — it now carries the random key exactly like v1; and corrected the remarks in
`HalyardV2SessionCrypto` and the cloud session model. Kept the genuinely-confirmed pieces: the v2
`SendRemotePlayCommandV2Async` (data3/supportCmd/protocolVer, captured order) and `customData1` on the session
model (it is the seed readback). Suite 1049 passed / 6 skipped.

The full forensic trail — five captures, the Ghidra RVA map, every ruled-out derivation — is in the
captures-folder notes.

### The showcase: Ripcord's own screens, finished (2026-10-09)

The audit fixed what was broken. This was the design work it left behind: making Ripcord a good Windows 11 app
and a good couch app at once, for a visit that's usually a few seconds long. The plan is
[`showcase-plan.md`](showcase-plan.md), and what it decided now lives in [`design.md`](design.md).

- **One page frame.** Every page sits in the same 820 px column with its title in the same place, Home
  included, and the window can't be made smaller than 640 × 480, where the play button used to get cut off.
  Add a console shows one Back, not two.
- **Home grows with the window.** One console is a hero card that scales up to the column, with its text a size
  up the type ramp on a big card. The card no longer prints your console's address, and hovering it actually
  shows now.
- **Welcome says hello.** The logo builds itself, the wedge and then the three dashes, then "ripcord" beside it.
  "Get started" and "Play now" wear the card's wedge, so the two buttons that launch something look like it.
- **The wake wait looks alive.** Waking, connecting and reconnecting are one screen, and the current dash of the
  trail breathes while you wait. A long wake adds one line, once, and never promises a number of seconds: a wake
  over the internet has taken more than forty.
- **Motion that gets out of the way.** Every animation takes its timing from the motion tokens, and with
  Windows' animation effects off nothing moves at all.
- **A controller knows what A does.** The hint bar says "Play" on a card, "Toggle" on a switch, "Type" in a
  field. Moving with a pad plays Windows' own navigation sounds, the way the Xbox shell does, one sound per
  press, and there's a switch for them in Settings.
- **Setup doesn't make you wait or press twice.** Picking a picture mode moves on by itself, and the choices
  stay live while the PC is checked, so a quick press isn't lost.
- **The diagnostics panel moves.** Drag it by its header, resize it from any edge, and it's where you left it
  next stream. "Put back" returns it. My first go at 16:10 raised it out of the thin black bar instead, and it
  covered too much of the game, so that went.

Then I went over every screen in Dark, Light and High Contrast, at 200% scale and 225% text, with animation
effects off, at sizes from 640 × 480 to 3440 wide, beside Windows' own apps, with a pad and no mouse, and over
a stream on a 16:10 and a 32:9 display. That turned up about two dozen things, and most were fixed on the
spot. What's left:

- **The title bar at 200% leaves a gap before the window buttons.** That's WinUI's stock title bar
  ([microsoft-ui-xaml#10344](https://github.com/microsoft/microsoft-ui-xaml/issues/10344)), and it stays until
  a Windows App SDK release fixes it. Working around it now would collide with the window buttons the day it's
  fixed.
- **The discovery row** still says things like the console's system version. That's audit 6, still open.
- **Left as Windows draws them:** in High Contrast, a focused accent button keeps its text backplate, and a
  settings row's heading takes the theme's button colour.
- **A couple of small ones at 225% text** went on the roadmap.

The ones worth knowing about: setup's focus ring didn't show, so a pad was flying blind (it was set in a way that
draws no ring); signing in on Add a console left focus on Back; opening a dialog with a pad played two sounds;
and in full screen, dragging the panel near the top dragged the whole window, because Windows kept a caption
strip there with no title bar to own it.

Release timing, three runs each: the window's up in about half a second, and the first thing to press is ready
at about 1.6 seconds on Welcome and 1.7 on Home. Not timed: a first launch after a reboot, and press to playing.
The failure screen didn't get looked at this round. A Debug build can rehearse a pairing now
(`RIPCORD_REHEARSE_PAIRING=1`, best with a throwaway `RIPCORD_DATA_DIR`), which is how "Paired." got checked
without a console to pair.

### Looking at it: the visual audit, and what it fixed (2026-10-08)

Every review so far read the code. This time we ran the app and looked at it: Dark, Light, High Contrast, 200%
scale, 225% text, a live theme switch, a true first run, a connect with the overlay up, a Wi-Fi drop, a rest from
the console's own power menu, the firewall prompt, a few tries over the internet from a phone hotspot, and a whole
pass with nothing but an Xbox controller in hand. That last one found the two worst bugs, which tells you
something about what code review can't see.

The fixes, on one branch:

- **B on a dialog froze the app.** Back closed the dialog's popup directly, so the dialog never finished, its dim
  layer stayed up, and nothing answered again until a restart. Back closes a dialog the way Esc does now.
- **A controller couldn't pick the console it found.** The results list was itself a focus stop with no focus
  ring, sitting right where its one result was, so Up landed on the list instead of the console. Focus skips
  containers like that now, and the first console to answer takes focus if you haven't moved yet.
- **A controller starts in the page and can reach the whole of it.** Keyboard controls opened with focus in the
  title bar; About's top was unreachable once you'd gone down. Menu opens a card's menu as well as Y, and the
  disconnect prompt lands on Disconnect, not on the rest-mode checkbox.
- **Settings at large text.** Two rows printed their title twice, and one collapsed into a column one word wide.
  The rows stack now when the words stop fitting. Advanced looks like the rest of Settings, and the empty
  Controller test row says "No controller connected".
- **Light and High Contrast.** Focus was lighting the hover tint, which turned the focused card grey in Light
  (hover is a wash, focus is a ring, as design.md has said all along). Every mark was drawn twice in Light and
  wore an outline. The title-bar buttons, the hint bar, About's banner and the step trail now follow the theme,
  including a switch while the app is open.
- **The end and failure screens.** A rest from the power menu read "Server shutting down" and offered to wake
  the console you'd just put to sleep. It says what probably happened now, and leads with going back. Reconnect
  lines lost their raw socket errors, an internet failure no longer suggests checking you're on the same
  network, and a console's outright refusal isn't retried twice first.
- **Smaller things.** A reconnect keeps your window mode; a quick click on the on-screen PS button reaches the
  console; the overlay doesn't print your Windows user name; old session traces are pruned to the newest 20;
  setup lists the console-side settings as steps; the console card grows with Windows' text size.
- **Screen readers.** The audit's sweep found less missing than the earlier review said (headings and spoken
  status were already in), and named the rest.
- **`RIPCORD_DATA_DIR`.** Point it at a folder and Ripcord keeps everything there. The first-run check before it
  meant renaming my own data folder out of the way and back. Never again!

The next day I went through all of it with a pad, in Light, and over a stream, and that round turned up four
more:

- **Up and Down skipped rows.** WinUI picks the best-aligned control, not the nearest, so on About Down from
  "Protocol spec" jumped past "Copy details", and in Settings Up from Configure went straight to the gear. Up and
  Down go one row at a time now, and stay in the page while it has a row to go to.
- **B on the disconnect prompt did nothing.** During a stream, B meant "leave", and the stream was already asking.
  A dialog closes first now.
- **The connect screen was white in Light.** The video surface starts out transparent, so until the first frame
  you saw the window behind it, which is white in Light and black in Dark (that's why nobody noticed). It starts
  black now. While I was in there, the connect animation stopped stretching the whole card across the window.
- **Reconnect text over a frozen game.** It sits on a translucent panel now, the Fluent material for text over
  video, at one fixed width. A first connect, over black, doesn't get one.

All of it passed on the second look.

Not fixed here, and on purpose: the screens with personality (Welcome, the wake wait), a hero card that scales
with the window, and one layout for every page. That's design work, and it gets its own branch. Internet play
from the hotspot also failed three times for reasons we haven't pinned down yet (and not the firewall, which we
ruled out). That gets its own session too.

### The review's lifecycle fixes, and the pull-request audit (2026-10-06)

From the same review, the things that go wrong over a session's life rather than on a screen. None has met a
console or a GPU fault yet; the Wi-Fi blip and the two-console move are on the 1.0 pass.

- **A retry starts clean.** Try again and the SDR fallback built a whole new video pipeline over the old one,
  device, decoder, swap chain, audio stream and worker, and a second stats timer beside the first. Everything
  one attempt makes is released before the next.
- **Shutdown after a driver reset can't take the app down.** It waited on a removed device and threw, out of the
  pipeline's dispose and then out of a destructor. It runs once now, and never throws.
- **The diagnostics panel no longer reaches into the decoder** from the UI thread while the decode worker might
  be resetting it; the worker publishes what the panel shows.
- **The console store keeps every pairing.** Its writes were unserialised (the reachability monitor writes
  several at once), an unreadable file read as empty and was saved over, and two consoles matched if they had
  ever shared an address, so a DHCP swap deleted one. Writes are serialised, an update refuses an unreadable
  file, and consoles match by their own id.
- **The account route hears only the console.** Its public port took a datagram from anyone, so an injected
  close ended the session.
- **A failed send skips a heartbeat** instead of ending the heartbeat, congestion and retransmit loops for the
  session, which after a Wi-Fi roam left the console to hang up.
- **How a session ended is a value,** not English text matched by the controller.

**The pull-request audit.** GitHub keeps every pull request's commits reachable whatever the branches' history
says, about 1,600 more than the local history. Fetched into a scratch clone and scanned with the leak guard
against the full denylist, all 2,537 commits came back clean. A planted value was caught, so a clean result
meant something.

### Failures in plain words, and the review's UX day (2026-10-06)

A fresh review of the whole project (eight reviewers, 2026-10-05) ranked the user experience first. What came
of it, all checked against the code first, none of it yet seen on a screen:

- **Failures say what happened.** A wrong pairing code read "Registration was rejected by the console (HTTP
  403, RP-Application-Reason …)". Pairing and connect failures now lead with a plain sentence and one thing to
  do; the raw text stays beneath, small and selectable, for a bug report.
- **A first connect stays a connect.** One that failed showed "Reconnecting… attempt n of 6" and could run for
  minutes, with a wake before each try. It now says "Connecting", tries twice more, and ends on its own cause.
  Two bugs sat under it: the markers meant to stop retrying a refusal never matched the session's own words
  ("rejected (HTTP 403"), and a console that ended the session mid-handshake was retried, woken first.
- **The program is `Ripcord.exe`,** not `Ripcord.App.exe` among a few hundred files.
- **Light theme** no longer puts the stream layer's text dark on black.
- **Screen readers** hear connect progress, failures, pairing results and health alerts, and pages have
  headings. The on-screen PS, Create, Options and touchpad buttons answer Enter, Space and Narrator's Invoke.
- **Xbox pads without GameInput** are named on the consoles page, closable for good.
- **What Ripcord talks to** is stated the same everywhere: the console, PlayStation Network if you sign in, and
  two public STUN servers for internet play. PRIVACY.md now says sign-in sends Sony an ID made from Windows'
  MachineGuid.
- **Copy:** "Getting ready…" for "Checking credentials…", a PS5's rest-mode path when a wake fails, no "DPAPI",
  the stick setting named for what it does, the firewall named where a search finds nothing.

Checked and not changed: closing the window mid-stream already rests the console when that setting is on.

### A first-run setup, and the keyboard when there's no controller (2026-10-06)

The defaults stay H.264 without HDR, because every PC decodes H.264, but a setting nobody knows about is one
nobody turns on. So a first start now asks, once:

- **The picture.** HEVC with HDR, recommended and preselected wherever the PC can decode HEVC, or H.264. Each
  says what it means on this display, and the choice is saved as soon as it's made. A PC without HEVC is told
  why and where to get it.
- **A console**, through the add-console page as before, whose last button reads "Continue setup" and starts no
  stream. Above it, what to switch on at the console first.
- **A controller**: press a button and it names the pad, says how to leave a stream in that pad's buttons, and
  says when Xbox pads need GameInput.

Every step can be skipped. An install that already had a console sees only the picture question, once. Starting
from a shortcut or the jump list skips it for that run. Settings > Advanced > Run setup again brings it back.
Back on a pad, Escape or the title bar walks the steps before it leaves the page.

**The keyboard reads keys whenever no controller is attached at connect.** It was off by default, so a player
without a pad pressed keys at a stream and nothing happened, with the reason only on the diagnostics panel. The
setting now means "with a controller too"; without one, nothing else could drive the console.

### The defaults go back to H.264, and the tone-map's measurement checked (2026-10-05)

- **The defaults are 1080p60 at 20 Mbps, H.264 and no HDR,** reversing the HEVC and HDR defaults recorded below:
  every PC can decode H.264, and HEVC with HDR is a choice in Settings. A first-run setup that offers it is planned
  for 1.0, so nobody has to find the setting to get the better picture.
- **The tone-map's peak is smoothed over time, not frames,** so it behaves the same at 30 fps as at 60: it rises in
  about 0.3 s and falls over about 3 s. Content above 500 nits now gets the 1,000-nit curve (it was 600), with
  the blend from 400. Taking the 99th-percentile tile instead of the brightest was tried and reverted: it read a
  Forza scene's sky at about 318 nits, low enough to clip its highlights.
- **A sunny Forza scene read about 330 nits, and that's right.** It looked wrong next to the 1,000 its night
  streets reach, so a dump of the same scene was measured offline, independently of the renderer: its brightest
  tile is 330–450 nits by luma, as the panel said. The curve then runs from the scene's own peak, and well under
  0.1% of its pixels have any colour past it. The panel's VIDEO section gained a **peak** row while Ripcord
  tone-maps, with the curve's peak and the frame's measured one.
- **Specks in white text on red** (the Forza logo, at 40 Mbps) are in the console's video: the decoded brightness
  is clean, and the same specks appear in an offline decode, at either source peak. It's the colour, which the
  stream carries at half resolution.
- **The HEVC fallback's note was never seen.** It rode on the connect's last stage, which the session's own first
  "Connecting" replaced. It's carried into the session's status now, and a check that failed or ran out of time
  says it couldn't check, rather than that the PC can't decode HEVC.
- **The decoder's name was read and rewritten across threads.** A mid-stream codec rebuild replaced it on the decode
  worker while the panel copied it on the UI thread. It's now swapped whole as an immutable string.
- **Smaller:** Settings' resolution note named 720p60 as the default; the privacy page now lists the desktop
  shortcut and the jump list, the two things Ripcord leaves outside its folder; the bug template says where the
  crash log and F8's file are; and a few provenance tags were made honest (the report's bitrate unit is inferred,
  not seen; the SDR peak is chosen, not measured).

### A console that rests itself stays resting, and four smaller fixes (2026-10-05)

From another review of the week's changes, each checked against the code first.

- **A console rested from its own menu was woken straight back up.** After any session that lasted, the controller
  reconnected whatever ended it, and since 2026-10-02 every reconnect wakes the console first, over the account if
  it has gone off the network. When the console ends the stream itself (its goodbye, or its control connection
  closing cleanly), the stream now ends with "The console ended the stream" and the reason, and nothing retries.
  A failed control connection is a network fault and still reconnects.
- **The login passcode showed as it was typed.** It's a password box now, masked, with the usual reveal button,
  confirmed on hardware along with resting the console from its power menu, which left it asleep.
- **`InputScopeStack.Top` could throw on an input thread.** It checked the list's length and then indexed it,
  so a pop on the UI thread in between threw on a thread-pool timer, which ends the process. The top is now
  published as one field after every push and pop.
- **The release job** stamps the tag's version into the app (Settings > About showed the default version whatever the tag),
  marks a suffixed tag such as `v1.0-rc1` as a pre-release so it can't become "Latest" over `ps3-v1.0`, and
  attaches `SHA256SUMS.txt`.
- **Smart App Control** is in the README and the release notes now: on a PC where it's on, it blocks an unsigned
  app outright, so Ripcord won't start there until it's signed.

### The first ARM64 run of the release build (2026-10-05)

The self-contained ARM64 zip, built from `main` as the release job builds it, on the Surface at 200%: it started,
paired and streamed, zero-copy on the ARM64 laptop's integrated GPU throughout, about 59 fps and 17–19 ms from decode to screen, with
the HDR scenes tone-mapped as on the desktop (orange marigolds, the SDR game's white fully white). Settings laid
out cleanly at 200%. Two dips in frame rate came with no loss, which reads as the console sending fewer frames
for a moment. Both pads worked, and the one `GameInputRedist.msi` installed on ARM64 and was detected by the app,
which settles the last open question about the zip on ARM64.

### What the console sends under each HDR setting (2026-10-05)

Measured from dumps of the stream with the console on "On When Supported", to decide what Ripcord should ask for.
Asked for HDR, the console sends HDR10 for everything: HDR games as HDR, and an SDR game wrapped inside, its white
at about 255 nits, the format holding as the content changes mid-session. Asked for SDR, an HDR game's stream
clips as it did under "Always On" (6–23% pinned at white). So asking for HDR is right for HDR games under either
console setting. The one cost is in SDR games on an SDR display: the tone-map assumes a 1,000-nit source, so their
white lands at 91%. The stream carries no metadata saying how bright it is, so the fix is to measure the picture.

So the renderer now does. A compute pass finds the brightest luma in each of 32×18 tiles, read back a few
frames later without waiting, smoothed to rise in about 0.3 s and fall over about 3 s. Content peaking below
400 nits is tone-mapped from its own peak; content above 600 keeps the 1,000-nit curve that matched the console;
between, a blend. The panel's output row says which peak it's using. The first try measured each pixel's
brightest channel, which read an SDR game's reds at 742–931 nits and missed it entirely; luma reads 294–389.
On hardware: the SDR game at 312 nits with its white text at 250 of 255, the PS5 home screen at 378, and a
Forza night street held at 1,000 by its headlights. Shadows and mid-tones are the same under either curve.

With that, HEVC and Request HDR became the defaults for new installs, so the clipped SDR stream is no longer what
anyone gets by default. A PC with no HEVC decoder falls back to H.264 and SDR at connect, before the decoder is
built, rather than only when Settings is opened.

### Ripcord's own HDR tone-map, and a colour bug it uncovered (2026-10-03)

The answer to the clipped SDR stream: ask for HDR even on an SDR display, and convert it here. The present
shader now applies ITU-R BT.2390's roll-off to an HDR10 stream for an SDR display, after PQ to linear and
BT.2020 to BT.709, scaling the colour by its brightest channel so a highlight compresses without changing hue.
A C# copy of the maths (`Ripcord.Core.Video.HdrToneMap`) is what the tests check; a test holds the shader's
constants to it. On the Intel GPU, against the console's own SDR picture of the same scene: 0.1% of the
picture at white rather than 4–18%, and the same median brightness.

- **It found a colour bug that was already there.** The first run turned orange marigolds red. An FFmpeg decode
  of a dump of the same stream, run through the same maths offline, showed orange, and applying the gamut step
  twice offline reproduced the red exactly. The renderer set the video processor's output colour space twice,
  the modern call and then an older one that reset the primaries to BT.709; the older call now runs only where
  the modern one isn't available. HDR displays were most likely getting the same mislabelled colours.
- **A guard for GPUs that can't draw it.** A 10-bit stream needs the zero-copy path. If it's missing or fails,
  the pipeline says so once and the session reconnects asking for SDR, saying why; if SDR fails too, it stops
  and names the GPU and codec settings rather than looping.
- **Also learned:** with the console's HDR off, the game renders SDR itself and the stream keeps its highlights
  (at most 1.5% pinned, against 10–12% with HDR on). Deep Colour and RGB Range are HDMI settings and showed no
  sign of reaching the stream.

The same day on the NVIDIA GPU, which drives none of this laptop's displays: the same picture as the Intel
(median 106 against 105, the same bloom colour), tracking the console's own screenshot of a scene within a few
levels from shadows to highlights, and a tone-mapped picture with Windows HDR on, where HDR through that GPU
used to present black. The Surface and a mid-session drag are still to check; ROADMAP has them.

### Bright scenes clip in SDR, and it's the console (2026-10-02)

Bright skies and sand looked blown out in SDR next to the same scene on the TV. Ripcord was the obvious suspect,
since it assumes limited range and BT.709 without reading what the stream declares. Measured, it wasn't: against
the console's own screenshot, 18% of Ripcord's picture sat at white against 0.16%. Then a dump of the stream
(`RIPCORD_DUMP_VIDEO=1`, a new developer switch) showed it declares exactly what Ripcord assumes, and that the
console's encoder had already pinned 10–12% of bright frames at the top of the range. The vendor client shows the
same flat sky. The console makes the SDR stream from an HDR game and clips doing it; an HDR stream keeps the detail.
Nothing to fix in the renderer. The research log has the numbers.

### Two quality settings that did nothing, found out and said so (2026-10-02)

Checking whether "Tell the console about your connection" could lose its "(experimental)" label turned up two
settings whose descriptions promised more than the code did.

- **The console doesn't act on `CONNECTION_QUALITY`'s target bitrate.** The session trace now records the bitrate
  Ripcord asks for beside the bitrate that arrives, and how many reports went out, which is what made this
  answerable. Under 5% added loss, asking for 2 Mbps changed nothing against a run with reports off. Then on a
  clean link, with one fixed target for the whole session, asking for 5 Mbps as kbps and as bps each brought the
  17–25 Mbps the console sends with no report at all. The switch is out of Settings, and a stored "on" is
  ignored, so an install that had turned it on stops sending. The research log has the runs.
- **"Adapt quality automatically" only ever changed the diagnostics panel.** The controller's recommendation was
  shown, and sent if the switch above was on, but nothing else used it, and the panel said a reconnect would
  apply it when a reconnect starts from the configured settings. It's "Show quality recommendations" now, the
  panel calls the figure a recommendation, and the bitrate setting says it's the console that lowers the rate.
  Making a reconnect start from the recommendation is on the roadmap.

Also seen: for about 30 seconds after a session ends, the console refuses a new one with HTTP 403 and
`80108b10`, and the retries get through once it lets go.

**Later the same day, the reason.** A capture of the vendor client, with its stream keys, showed the message
runs the other way: the console sends `CONNECTION_QUALITY` about once a second, its target in bits per second,
and the client sends none. Ripcord now reads the console's reports and shows its target beside the cap in the
diagnostics panel ("console aims for 14.6 Mbps"), and the trace records it. The vendor client's one regular
message back is `CORRUPT_FRAME`, about once a second; that capture ran in a VM that corrupted frames by itself,
so what it does under real loss is still open. With the console's own target on screen, the
recommendation was a guess shown beside the answer, so the setting and the panel's adaptive line are hidden
for 1.0, to return when a reconnect starts from the recommendation.

### The person-driven pass, first part: the passcode, the pad, and a reconnect that never asked (2026-10-02)

The first part of ROADMAP's person-driven pass, run by hand on the dev machine with a DualSense and an Xbox pad.
It passed what it set out to check and found these on the way, all fixed and confirmed by hand the same day.

- **Leaving the passcode prompt open crashed the app.** The connect deadline closed the dialog from a timer
  thread, which WinUI refuses. Once that was fixed, the same wait failed the connect and retried it silently, so
  the deadline now stops while the prompt is up and a caller's cancellation reports as itself.
- **Cancelling the prompt left "Connecting to your console" up.** The failure was published, and then painted
  over twice a second by the connect gate's last stage. The gate now steps aside once the controller has the
  screen. A cancelled or rejected passcode also no longer retries, which used to bring the prompt straight back.
- **The pad types the passcode,** with the console's own passcode buttons, and the prompt shows the console's
  table of which button is which digit. The mapping was read off the console itself.
- **Button names follow the pad in use** rather than the one that connected last, in the hint bar, the
  passcode table and the full-screen exit hint. A DualSense reaches the app through GameInput as well as raw
  HID, so a press both report counts as the DualSense.
- **A pad did nothing on "Couldn't connect".** Focus was being seeded into the console list under the stream
  layer, which is hidden while a connect is up, so every press was spent and none reached Try again. Circle
  now leaves the connect, too.
- **A reconnect never asked whether the console was resting.** The power check ran once, before the first
  attempt. A console going into rest as the connect began answered as awake, dropped the first attempt and
  refused the next five. Every retry now asks first.
- **Smaller:** a card pressed and dragged off stayed shrunk, and the touch-controls bar showed before there
  was a stream for it to press. Settings names the exit gesture on both pads.

Each fix that can be tested off a console has a test that fails against the code before it. The pad, focus
and layout fixes were confirmed by hand.

### The second review, finished: the CRT, the last sign-in gaps, and what the docs claimed (2026-10-01)

The rest of that second review, worked through.

- **The release zip would have needed the Visual C++ redistributable.** Both native DLLs linked the VC++
  runtime dynamically, and nothing in a self-contained .NET or Windows App SDK publish supplies it, so on a
  truly clean machine video and input would have failed to load. Release builds now use the hybrid CRT: the
  VC++ runtime linked in, the Universal CRT taken from Windows, which has it in every 10 and 11 install.
  `dumpbin` agrees for x64 and ARM64.
- **Three more ways to lose a sign-in.** A sign-out during an in-flight restore was undone when the restore
  saved afterwards. A token reply that wasn't JSON threw past every fallback. A sign-in whose account lookup
  failed left the token provider seeded. A sign-in generation now decides what may still commit, the
  unparseable reply is an ordinary failure, and a failed sign-in clears everything.
- **A control message could be lost to a failed acknowledgement.** Takion acknowledged a completed message
  before handing it on, so if the acknowledgement send threw, the message was gone, and the console's resend
  was treated as old. It hands the message on first now.
- **What the docs claimed.** "Interface facts" went, with nothing left to argue it stood for. The remaining
  legal-conclusion phrases went too, along with stale pointers, two dead commit hashes and the GPU model names
  in old entries. The README's first ten minutes now covers SmartScreen, GameInput's installer and what
  "25H2 or later" does and doesn't mean for a zip. And ROADMAP's short version no longer reads as one check
  away: the person-driven pass is the first item.

Each code fix has a test that fails against the code before it. One full-suite run in the middle showed a
single failure and four extra skips that the next five runs didn't repeat; it isn't explained.

### The privacy page, made true: STUN, and no plaintext fallback (2026-10-01)

The review caught `PRIVACY.md` promising two things the code didn't quite back up.

- **STUN is on the list now.** Before an internet session, Ripcord asks a public STUN server (Google's or
  Cloudflare's) what its address looks like from outside the router. I'd remembered that as Sony's server, but
  it isn't: Sony's own STUN wants a credential we never worked out (`ps5-cloud-session-api.md` has the
  details), so the code has always asked public ones. The request carries a random number and nothing else,
  but it's still a connection, and the page said "That is the whole list." Now it's on the list.
- **No more quiet plaintext.** If Windows couldn't provide DPAPI, the credential stores used to fall back to
  saving everything unencrypted, while the page promised encryption. Now they save nothing instead: a sign-in
  lasts until Ripcord closes, pairing stops with an error, and Settings says why. It's a rare case (I've never
  seen DPAPI fail on a normal desktop), so it's tested with a stand-in that refuses, not on a machine where
  DPAPI is really broken.

### A second review of the fixes, and three more bugs (2026-10-01)

Somebody read this afternoon's fixes against the code and found that each had stopped one step short. All of it
checked out.

- **A DualSense pulled mid-press still stayed pressed.** The morning's fix taught GameInput to send a neutral
  frame when its last pad goes, but the DualSense source never did, and the merge still kept every engine's
  last frame forever. Now the merge forgets an engine when its last device disconnects, and the DualSense
  sends a neutral frame too, so neither depends on the other. The merge state moved into `EngineFrames` in
  Core, which can be tested; the composite itself sits in the Windows-only input assembly.
- **One ICMP "port unreachable" still ended a session.** This was the more common killer. Windows reports one
  by failing the socket's *next receive*, and every receive loop here stopped on that exception.
  `UdpChannel` now switches the behaviour off, and skips a reset if a platform reports one anyway. The test
  sends to a closed loopback port, which produces the real thing, and against the old code it fails with
  exactly that exception. The Rust engine has the same gap, for when Windows moves onto it (ROADMAP).
- **Sign-in could still be lost, three ways.**
  - Settings restored on every visit, outside the guard against two restores at once, so two could spend one
    token and the loser's rejection wiped the winner's sign-in. `RestoreAsync` is the one entry point now.
  - A network drop after the token rotated threw past the fallback. The new token is stored straight after the
    refresh now, before anything else can fail.
  - "400 or 401 means rejected" was too broad. A 401 from a token endpoint is the *app's* credential, not the
    user's token. Only 400 `invalid_grant` clears now, which is what OAuth says a dead token gets; that PSN
    answers that way is `[X]`.

Every new test fails against the code before it, and passes after.

### Release zips for x64 and ARM64, and the last of the display checks (2026-10-01)

ARM64 is in 1.0 now, so a release ships two zips. And with that, there's finally a way to make one.

- **A `v*` tag builds the release.** The CI app job, which already built both platforms, now publishes each
  self-contained and zips it on a tag: the app inside a `Ripcord` folder, with the licences, the privacy page
  and `GameInputRedist.msi`. A `windows-release` job attaches both zips to a draft release, notes included,
  once everything else has passed. Nothing has been tagged yet, so the job itself is unrun; the same publish
  and the checks it makes ran here for both platforms, and the ARM64 binaries really are ARM64.
- **GameInput's redistributable ships.** Its own README says to, and on a machine without it every Xbox pad was
  invisible, with nothing saying why. Settings > About now has an "Xbox controllers" row that says so, and
  how to fix it. One version setting in `Directory.Build.props` feeds both the package reference and the
  installer the zip carries.
- **A detour worth noting.** The first local publish failed in ReadyToRun, "file in use by another
  process". The culprit was my own earlier run, cut short, whose build processes were still holding the file.
  The publish itself was fine.
- **200% display scale, finally.** The console card holds at 200%, with 100% and 150% text, at every
  density. One surprise: maximising the window *lost* a column. A smaller window showed four regular cards,
  a maximised one three roomy ones, because the 1400 px page cap fitted only three. It's 1500 now, which fits
  four. The About and Settings pages look right at 200% too.

### The review's two worst bugs: one bad packet, and a sign-in that didn't stick (2026-10-01)

Both came from the 2026-09-30 review, and both were exactly as it said.

**One bad packet could end a session.** `TakionDataChunk.TryParse` accepts a DATA chunk with an 8-byte value,
which is enough for a continuation fragment. The reassembler then sliced it as a *first* fragment, from byte 9,
and threw. Nothing caught it, so it ended the receive loop, and that one loop carries the whole session's
control and video.

- A first fragment too short for a payload is dropped, and `FirstPayload` can't throw any more.
- `HandlePacketAsync` drops anything that doesn't carry our verification tag. The console echoes our tag in
  every packet after the handshake: the spec says so, our own capture in `TakionDataChunkTests` shows it, and
  the C core and the engine already check it.
- `HandlePacketAsync` never throws for a bad packet, so all three loops that feed it survive one.
  `DroppedPacketCount` counts what it drops.

The C core and the engine parse first and continuation fragments separately, each with its own bound, so they
never had the slice bug. Verifying the GMAC on inbound control is still to do (ROADMAP).

**A sign-in didn't survive a token refresh, or an outage.** The refresh token rotates: every refresh spends the
old one. Three paths left a spent one in the store, so the next launch was signed out:

- A refresh the token provider made on its own, when the access token expired, lived only in memory. It now
  goes to the store through `OnRefreshed`.
- A restore whose account lookup failed kept the cached identity, which is right, but also kept the spent
  token. It stores the new one now.
- Any cloud error at restore, a 503 included, cleared the stored account. Now only a 400 or 401 from the token
  endpoint does. Which of the two a spent token actually gets is `[X]`.

Writing the tests found the second one: the review named the other two. The outage and refresh tests fail
against the old code, and so does the regression test for the 12-byte chunk, with the review's exact
`ArgumentOutOfRangeException`. The Mac's Swift cloud tier has the same three sign-in bugs and is in ROADMAP;
I can't build Swift on this machine.

### The roomy console card, at last (2026-10-01)

The roomy density only appears on a page 1920 effective pixels wide with two or more consoles, and until now no
screen here was wide enough. The docked ultrawide is. Same method as on 2026-09-30: three synthetic consoles
(documentation-range addresses, empty credentials) in a temporary `consoles.json`, with the real one backed up
and put back byte for byte afterwards. One had a nickname long enough to need three lines, one had never been
played, and one was a PS4.

| | 100% text | 150% text |
|---|---|---|
| Long name | two lines, ellipsis, "Played" and status intact | two lines, ellipsis, both intact |
| Never played | no empty caption line | no empty caption line |
| PS4 | same as the others | one line, clear of the "···" button |

So the two-line name holds at every density. A 200% display is the last check, on the ARM64 Surface.

One thing I noticed, not a fault: the page is capped at 1400 px so a row reads as a group, which fits three
roomy cards and not four. With three or more consoles on a wide screen, the "Add a console" tile starts a
second row.

### Arrow keys, a covered link, and tooltips that wouldn't leave (2026-10-01)

Three small things from an evening of just using the app.

- **The arrow keys got stuck where the pad used to.** They never went through `FocusPilot`: the window turns
  on WinUI's own arrow-key navigation, which gives up on "Add another console" once focus has come from the
  title bar, and only the pad had the straight-line fallback. A plain arrow nothing else uses now takes the
  pad's path, so the two can't disagree. Text boxes, sliders, the console grid and Alt+Left keep their keys.
- **"Add another console" sat under the hint bar.** The bar is drawn over the page on purpose, so the page
  doesn't reflow, and nothing lifted the consoles page out of its way. The chrome pages now lift by the bar's
  height while it shows, like the stream's bottom band. The page bottom moves when the bar comes and goes;
  whether that bothers anyone is a question for a pad in hand.
- **"Alt+Left" and "F3" tooltips everywhere.** WinUI tooltips an element's first keyboard shortcut by default,
  and ours hang on the window's root and the stream page, so the tooltip covered every pixel. Both hide it now.

Checked with the keyboard and mouse, then with both pads on Windows App SDK 2.5.1: the pad and the arrow keys
reach the same controls on the consoles page and in Settings, the link sits clear of the bar, and the touch
panel no longer lands on it. The page moving with the bar turned out not to bother anyone, so it stays.

### Windows App SDK 2.5.1, and a WinUI licence we can ship under (2026-10-01)

The packaging review turned up a surprise: `Microsoft.WindowsAppSDK.WinUI` 2.2.1, the WinUI that Windows App SDK
2.2.0 pulls in, carried "Engineering Preview" licence terms, which don't allow distributing it at all. Every other
Windows App SDK package had the ordinary terms.

- **The fix was an upgrade.** Windows App SDK 2.5.1 pulls in WinUI 2.3.9, and its licence is the ordinary one,
  with a distributable-code section that covers files placed beside the app, self-contained deployments
  included. That's exactly how the release zip ships.
- **`THIRD-PARTY-NOTICES.txt` is regenerated** from the new packages. The preview terms are gone from it, and
  one package is new: `Microsoft.WindowsAppSDK.Search`.
- **Nothing in the 2.3–2.5 release notes** touches what the hardware pass worked around (the full-screen
  pixel row, directional focus after the title bar), so `ContentBridge` and `FocusPilot`'s fallback stay.
- **Checked:** the whole solution builds for x64 with no new warnings, and both test suites pass. The app on
  2.5.1 still needs its run on hardware.

### The hardware pass: two pads, two GPUs, and one white line (2026-10-01)

Two pads, an HDR display beside an SDR one, and a laptop with two GPUs: an Intel iGPU that drives every
display (the dock's included) and an NVIDIA dGPU that drives none. Here's what that turned up. Everything
below was checked on hardware unless it says otherwise.

**Controllers**

- **The app crashed at start-up with both pads on.** A lock taken on the UI thread waited in a way that pumps
  messages, and XAML failed fast with `E_UNEXPECTED`. The shared observables now use `SpinGate`, which
  never pumps.
- **Pads didn't reach the stream at all,** and hadn't since the 2026-08-06 refactor: `SessionPage` handed
  `MergedInputSource` no pad source. It does now.
- **The Xbox pad went silent beside a DualSense.** GameInput now reads each pad on its own (`GamepadSet`), and
  both drive one stream.
- **A button stayed held after a battery pull.** A pad GameInput no longer calls connected is skipped, and the
  last pad leaving sends a neutral frame.
- **Pad navigation couldn't reach "Add another console"** once focus had come from the title bar. WinUI's own
  search came back empty with the link enabled and right underneath; why is `[X]`. `FocusPilot` now falls
  back to the nearest control in a straight line.

**Closing the window**

- **Two crashes on close,** both caught by WER dumps. The focus watchdog read a released window (an access
  violation), and work queued before the close threw once the window was gone, which the dispatcher turns
  into a fail-fast. The watchdog stops first now, and everything the window queues goes through `Post`,
  which drops work after the close.

**In the stream**

- **Escape didn't leave full screen** while a tooltip was up: the reserved-key check counted it as a popup.
  Tooltips don't count any more.
- **A white line along the top in full screen,** light theme only. The window's content host sat one pixel
  down, and the strip above it was the window's own white background. The DWM border colour and the title-bar
  setting both looked likely, and neither moved it. `ContentBridge` pins the host to the top edge in full
  screen.
- **The touch panel overlapped the hint bar.** The bottom band lifts by the bar's height now. Not yet seen on
  hardware.

**HDR across two GPUs**

- **The fix from 2026-09-30 holds on the two-monitor desk:** Settings and the renderer answer for the
  window's own display, and a drag between displays switches the back buffer between 8-bit and 10-bit.
- **NVIDIA chosen: an all-white HDR stream.** Decode ran on one GPU and rendering on the other, so frames came
  back through a CPU readback that can't carry 10-bit. Decode runs on the render GPU now.
- **NVIDIA chosen: HDR presented black,** on a display only the Intel GPU scans out. SDR made it through the
  copy between GPUs; why HDR doesn't is `[X]`. A display on another GPU is treated as SDR.
- **The driver's tone-mapping depends on the vendor.** Paused-frame A:B captures of an HDR stream tone-mapped
  to SDR: washed out on Intel, crushed on NVIDIA, and neither matched the console's own SDR. So the connect
  asks the console for HDR only when the window's display can show it from the rendering GPU, and for SDR
  otherwise. Start on the SDR display with HDR on, and it now looks exactly like an SDR session. Tone-mapping
  only happens after a mid-session drag.
- **Auto picks the GPU that drives the window's display,** not just any display. That's the one that matters
  on a laptop with a monitor on the dGPU's port. Not checked: every port on this laptop goes through the iGPU.

One test needed a nudge, too. `ShellNeverSeedsFocusBehindAModal` failed after the close fix, because its
regex didn't allow a closed-window check in the guard. The rule still held, and the test allows it now.

What's left of the pass is in ROADMAP: the roomy card, a 200% display, and a look at the touch panel.

### The app's protocol references, and an ARM64 cross-build (2026-09-30)

Two checks that had been waiting for a Windows build.

- **`Ripcord.App.csproj` no longer references the protocol projects directly.** Nothing in the app has named
  `Ripcord.Protocol.Halyard` or `.Common` since 2026-09-26, and the references were kept until a Windows build
  could confirm it. Without them the solution builds for x64, the app launches, and both assemblies are still
  in the app's dependency manifest and output, through `Ripcord.Presentation.Halyard`.
- **The whole solution cross-builds for ARM64 from an x64 machine**, native interop included, with the C++
  ARM64 build tools installed. Reading each binary's PE header: the ARM64 app carries ARM64 builds of
  `Ripcord.Media.Interop.dll` and `Ripcord.Input.Interop.dll`, and the x64 app carries x64 ones, so
  `$(RipcordNativePlatform)` resolves as it should on a cross-build. Built, not run: this machine is x64.

### The console card's two-line name, at 100% and 150% text (2026-09-30)

One of 1.0's three known defects, found on 2026-08-05. The card was rebuilt on 2026-09-20 and the defect was
never checked against the new one, so the first step was to look. Checked in the running app on an x64
desktop at 100% display scale, with synthetic consoles (documentation-range addresses, empty credentials)
written to a fresh `consoles.json` and removed afterwards, and a nickname long enough to need three lines.

- **At 100% text it was already fixed.** Grid and hero both show two lines, an ellipsis and the status line.
- **At 150% the hero still failed.** The status line was cut in half. The grid survived by about two pixels.
- **WinUI does apply Windows' text size.** The design review asked this on 2026-09-21. Cards stay the same
  height while their text grows, and large text grows less than small text, so the grid name grew well
  under 50%.

**The fix** is in `ConsolesPage.xaml`. The name and its vendor trail now share the card's one `*` row,
top-aligned, so the last-played and status rows are measured first and the name trims to the lines that are
left. The caption row also collapses on a console never played. It had held an empty line, and at 150% that
line was the difference between a one-line name and a two-line one. After the fix:

| | 100% text | 150% text |
|---|---|---|
| Grid | unchanged: two lines and the status line | two lines and the status line |
| Hero | unchanged: two lines and the status line | one line, ellipsis, status line intact |

The full name is still in the tooltip and the Details menu. Not checked: the roomy density, which needs a
viewport of 1920 or more, and a 200% display. Display scale enlarges the card with its text, so 200% should
look like 100%, but that is reasoning, not observation.

### The Rust engine measured on Windows x64, and key agreement on CNG (2026-09-30)

The first engine run on a Windows machine, an x64 desktop on Windows 11, with stable Rust 1.98.1 and
.NET 10.0.12. The three commands in `engine/README.md`, and the kat runner:

- **The vectors.** `ProtocolLab vectors` wrote all eight files. `ripcord-kat` passes every line of each:
  735 checks, `stream-crypto.kat` 65 of 65.
- **The tests.** `cargo test --workspace --release`, without `ripcord-diff` as CI's Windows legs run it:
  136 passed, none failed.
- **The .NET harness.** Every check passed: the layout of 19 structs, the differential against
  `HalyardPacketCrypto`, demux through native callbacks, and a LAN session through the ABI to 15 frames.
- **Key agreement on CNG.** `PlatformEcdh` passes `session-crypto.kat` through the engine, 34 checks, as
  RustCrypto does. The one call that could have differed, importing a private scalar with no public point,
  behaves on CNG as it does on Apple's implementation.
- **The per-packet cost**, on the harness's worst case (1,426-byte packets, a new rotation window every
  packet): **Rust through P/Invoke 0.92 µs, managed `HalyardPacketCrypto` 14.29 µs.** On the M4 Max the same
  pair was 0.67–0.71 µs and 16.1–17.3 µs. One run on one machine, so the figure is a measurement, not a
  range.

That closes Phase 1's Windows x64 measurement and the CNG backend's check on its own platform. ARM64 is still
owed, and needs an ARM64 machine.

### The labs print placeholders, and a rule for records (2026-09-28)

The leak guard stops a real value at commit time. This removes the usual way one gets there: a hardware run
written up from what the harness printed.

- **Redacted at the source.** `ripcord-lab` and `ProtocolLab` put everything they print through an
  `IdentifierRedactor` (`Ripcord.Diagnostics`, and its Swift port in RipcordKit):
  - by shape: real addresses, dotted or padded; 19-digit account ids; and hex of twelve or more digits, which
    covers MACs, host ids, device ids and keys;
  - by value: every console name the lab meets in discovery, the cloud console list or its pairing store, and,
    on the owner's machine, the leak guard's denylisted names and words.
- **What stays readable.** Loopback, documentation and synthetic-LAN addresses, version numbers, plain counts
  and timestamps print as they are. ProtocolLab installs the redactor over the console's own writers, so the
  protocol libraries' log lines are covered with no call site changed.
- **How to see raw values.** `--show-identifiers` prints them, for your own terminal. The sign-in URLs are
  raw either way, since they are for opening.
- **Checked.** On the lab's real pairing store, `ripcord-lab consoles` prints `PS5  <console-ip>
  <hostname>  id <redacted>`. Both redactors have tests whose identifying inputs are assembled at runtime.
- **The rule, written down.** `CLAUDE.md` now says that hardware records carry placeholders from the moment
  they are written, and never output from `--show-identifiers`.

### The fuzzer's first find in CI, and a timing test made honest (2026-09-28)

The first CI run on the new repository failed two jobs, and neither failure was flaky.

- **A heap overread in the C core.** The coverage-guided run of `fuzz_account` found it in 60 seconds.
  `halyard_regist_split_response` read the status with `atoi`, which skips leading whitespace. So a status
  line ending in a space walked through the blank line, into the body and past the end of a buffer with no
  terminator. The status is now parsed by hand, bounded by the head. `registration_test` has the crash's
  shape in an exactly-sized heap buffer, and under the sanitizers the old code fails it at the same line.
  The Rust engine's parser is safe Rust and was not affected; `ripcord-diff` agrees with the fix.
- **An exact count from wall-clock timers.** `WanRendezvousTests/timing` expected exactly three offers
  from 100 ms waits inside a 250 ms deadline. A loaded runner's timers overran (the test took 1.17 s), and
  the deadline came after fewer rounds. Each round waits at least one interval, so three is a ceiling. The
  test now asserts what holds under any scheduling: one to three offers, a readback per three rounds, and
  an end no earlier than the deadline.

### A CI review: stale comments, two unverified downloads, and a test for the leak guard (2026-09-28)

Both workflows read end to end, for what each job still proves.

- **Stale.** The engine job still called itself Phase 1's stream plane. Two runner labels were "not
  verified", though both had run green. libripcord's macOS leg was justified by the Mac linking the C core,
  which ended on 2026-09-26. All four comments say what is true now.
- **Two unverified downloads.** cargo-deny came through a third-party action pinned only by its tag, in a
  file that says it takes first-party actions only. It now installs from crates.io at a pinned version,
  like every engine dependency, and passes (advisories, bans, licences, sources). The PS3 job's 180 MB
  toolchain was fetched with no checksum while its libraries were hash-verified. It now checks the SHA-256
  GitHub records for that release asset.
- **The leak guard in CI.** CI has no captures folder, so the hooks do nothing there, and a broken checker would
  have gone unnoticed. `tools/leak-guard/test_check.py` runs the real checker against a synthetic captures folder:
  every spelling, messages, a push, exceptions, and the no-captures-folder case. Three deliberately broken
  checkers (one finding nothing, one losing the padded form, one printing the value) each fail it.

### A leak guard at commit and push time, and private addresses held to the public rule (2026-09-28)

`PublishedTreeSweepTests` recognises secrets by shape, which is why it can run in CI, and so it can never know
which values are real. Two changes close that from both ends.

- **The shape rule, tightened.** Private addresses had passed the sweep by stated policy, "published as
  captured". They are now held to the same rule as public ones: a test or an example takes one from a
  synthetic LAN (`10.0.0.0/24`, `172.31.0.0/24`, `192.168.1.0/24`) or carries an allowlist entry that says
  why not. The sweep also reads the padded `%3d` Host form and bracketed byte arrays, decimal or hex, which
  the dotted pattern could not see. Contract rows pin each.
- **The value rule, new.** `tools/leak-guard` builds a denylist from the captures folder's own files (73
  addresses, the console names, SSIDs, MACs, the account id in each encoding, and 33,643 hex values) and
  keeps it there. Git hooks refuse a commit or a push that carries any of them, in every spelling. The
  denylist is built in 3.4 s, a full-history check takes 11 s, and a commit's check is instant.
- **Checked both ways.** Every denylisted value, written in each spelling the guard claims (4,563
  cases), was caught, and no synthetic or documentation value was. A canary value was refused at commit,
  in a message and at push. The whole history of every branch and tag passes.

### A provenance audit of the branch, and an engine without the constants (2026-09-27)

Before any of `feat/libripcord` is pushed, this branch was read end to end against `CLAUDE.md`'s independence
rules. No other implementation was opened for it: the question was whether our own work kept our own rules.

- **What held.** No third-party implementation is named or echoed, and no vendor symbol name appears; the
  protobuf names are the renamed ones. Neither the OAuth credential nor Client-Type is copied into Swift or
  the engine. Every 19-digit number, long hex string, MAC address and GUID in the captures folder's text files was
  searched for in the committed tree (33,626 values). The only matches were published test patterns,
  Client-Type in its known homes, the bundle itself, and the Takion handshake packets that
  `CaptureProvenanceTests` already allows with a reason.
- **What was overstated.** About twenty claims read as settled when they rest on one run or two. They are now
  marked `[X]` or corrected (the commit lists them). The research log gained its missing rows, for the
  2026-09-25 hardware findings, the unanswered SRC3, and RFC 9382.
- **An engine without the constants.** `NOTICE` said the constants are "read at runtime, not compiled into
  program logic". That was true of the dotnet client only: the engine and the C core generate tables from
  the one file at build time. The engine gained an `interop-constants` feature, on by default. Without it
  the tables are absent and a connect stops before the console. `ripcord_interop_constants_bundled()`
  reports which build this is, and the Mac selects it with `RIPCORD_BUNDLE_INTEROP_CONSTANTS = NO`. The
  release library was searched for the tables' bytes both ways: present by default, absent without the
  feature. `NOTICE`, `README.md` and `CLAUDE.md` now describe all three carriers.
- **Three smaller gaps, closed the same day.** `NOTICE` and `CLAUDE.md` now name the Mac's OAuth opt-out
  (`RIPCORD_BUNDLE_OAUTH_CLIENT = NO`) and say the Mac keeps the refresh token in the Keychain.
  `LiveRegistrationVectorTests` wrote Client-Type as a literal, a copy outside the two-home inventory, and
  now reads `ClientTypeHex`. The C ports' missing inert build stays in the roadmap.

### Scaffolding for iPhone, iPad and Apple TV (2026-09-27)

The Mac's Swift layer carried over almost untouched.

- **What carried over.** RipcordKit built for iOS and tvOS, device and simulator, with one change: the sign-in
  window, which is AppKit's, is now macOS-only. GameController, VideoToolbox, CryptoKit, the Keychain and the
  sockets all compiled as they were.
- **The engine.** The engine built on stable Rust for all four iOS and tvOS targets. The Xcode phase now builds
  it for whichever SDK is being built, clearing Xcode's `SDKROOT` so cargo's host build scripts still link
  against the Mac, and an SDK-conditional setting links it.
- **The app.** `RipcordMobile`, one target for all three, has the core loop: the paired consoles, pairing by
  code, and a stream with picture, sound, a controller, the passcode prompt, and waking a resting console. It
  builds in Debug and Release everywhere, CI builds it, and the engine is confirmed linked into the device
  binaries. The audio output and video hand-off moved into `RipcordAppLogic` so both apps share them.
- **Signing and the icon.** Device builds are unsigned, because iOS and tvOS refuse an ad hoc signature. The
  Icon Composer bundle compiled for iPhone and iPad once it declared iOS. Apple TV needs a different kind of
  icon.
- **The plan.** `docs/ios-plan.md` states the plan and what is `[X]`: the multicast entitlement for broadcast
  discovery, background and Picture in Picture, Apple TV's pairing route without WebKit, and, most of all,
  distribution, where the App Store is effectively the only route and the Mac's guideline analysis decides.
- **The watch.** It is designed as a remote for a streaming iPhone, not a client: PS, Options and Create over
  WatchConnectivity, a wake, and a state glance. It gets a target when its first feature is built.
- **Not run.** Nothing has run on a device.

### Four fixes that needed no console (2026-09-27)

- **A first-keyframe latch in the dotnet client.** A lost first keyframe left it on a black picture for good:
  nothing decoded, so the decoder's backlog trigger never fired, and the console kept talking, so the watchdog
  stayed quiet. `SessionController` now asks for a keyframe from a second after the connect, every second,
  until one arrives. It reads the demuxer's `IsKeyFrame`, as the C core and the engine arm their latch. A
  keyframe that arrived but did not decode is still invisible to it, and stays open.
- **`AsyncObservable` signals every end but a dispose.** A producer's own cancellation used to end the sequence
  silently, and a producer that returned after a dispose still sent `OnCompleted`. Both are fixed, with four
  tests. The 2026-08-05 quiet discovery family was not this: the LAN search catches its own window. Its cause
  stays unproven.
- **The cloud client trims.** Its anonymous request types became named records in a source-generated context,
  and trim analysis went from eleven sites to none. Golden tests, written against the unchanged client first,
  show every request body is byte for byte what it was.
- **The lab's size was dead-code stripping, left off.** The Mac project never set it, and Xcode's default here is
  off, so every object the linker pulled from the engine archive stayed whole. With it on, `ripcord-lab` went
  from 2.86 to 1.72 MB stripped and the app's executable from 3.71 to 2.64 MB. RipcordKit's own Swift is now
  the largest part of the lab.

### Smaller work: imports, size, a fuzz target, input differentials, the code scanner (2026-09-26)

- **`SessionPage`'s three protocol imports were stale.** No type or extension method from any of them is
  used, so they are gone. The app's two direct project references to the protocol stay, until a Windows
  build shows they can go.
- **The engine is 9% smaller.** A linker map of the shipping dylib (719 KB stripped) showed a 64 KB table of
  every GF(2^8) product in the FEC code, a tenth of the library. Its rows are now built on the stack, at 653
  KB, and a worst-case recovery takes 174 µs where it took 155. `panic = "abort"` would save as much, but
  breaks the plan's rule that a panic ends a session, never the host. The rest is in `engine/README.md`.
- **The crypto and derivations layer has its fuzz target**, `derive`: arbitrary peer points on both curves,
  registration contexts of any length, and round-trip assertions. 716,176 runs in a minute, clean.
- **Controller input has differential runs against the C core.** STATE matches byte for byte. HISTORY differs
  by design in its repeat window. The runs found one divergence nobody had recorded: the order of a poll's
  simultaneous events. It is harmless as far as anyone knows, and `[X]` in the README.
- **The pairing code can be scanned off the TV.** A camera sheet in the code form prefers a Continuity Camera
  iPhone and reads frames with Vision. `PairingCodeReader` takes exactly eight digits, grouped any way, never
  cut from a longer number, and believes a code only when two frames agree. It has four tests, and has not
  been pointed at a console.

### The Mac app's logic, tested (2026-09-26)

Steps 6 and 7 had shipped their logic untested. The parts that need no window now live in
`src/Ripcord.Mac/RipcordAppLogic/`, compiled into the app and into a host-less `RipcordAppTests` target, so no
test launches the app, here or in CI. The RipcordKit scheme runs the target, so CI's existing test step
includes it. Twenty tests cover:

- the health verdict's thresholds and order, and rung 1's two-in, three-out hysteresis;
- the rates taken from the engine's cumulative counters;
- grid navigation and the adaptive column count;
- the pad's directions, edges and repeat, under an injected clock;
- settings saved by an older build, and key bindings and names;
- the three connect stages;
- the network watch's two-silent-rounds rule, and a record following its console to a new address.

The Mac suite is 181 tests.

### The engine comparisons' findings, fixed in .NET and the C core (2026-09-26)

The side-by-side reads done for the Rust engine had listed ten faults in the .NET reference and two in the C
core. Eleven were real and are fixed. The twelfth, the senkusha `encryptedKey`, was reversed on capture
evidence, so the C core and the engine changed instead (below). Each fix has a test, and each .NET test was run
against the old code and seen to fail.

- **Security.**
  - **The RP-Nonce.** A missing or malformed RP-Nonce, or a pairing without its companion, used to skip the
    control key and carry on. The launchSpec, handshakeKey and all, would then have gone out in the clear.
    The session now stops at /sess/init, and the launchSpec builder refuses to send unencrypted.
  - **SESSION_REPLY.** It is checked before its signature: the required fields, `versionAccepted`, the
    ECDH material, and a 32-byte signature. The old null checks never fired, because an unset proto2 bytes
    field reads as empty.
- **Sessions that end.**
  - **Hang-ups.** A Takion DISCONNECT, or the control connection closing or faulting, now closes the session
    with its reason. `IStreamingSession.EndReason` carries that reason into the reconnect's status line.
  - **The rendezvous control channel.** It no longer carries the 30 s stage deadline once running, so its
    keep-alive no longer dies quietly after half a minute of silence.
- **Rest only on a person's stop.** Teardown between reconnect attempts used to rest the console. While
  fixing that, a second fault turned up: a rest choice made after connecting was lost on the first
  reconnect.
- **Smaller fixes.**
  - **Takion SACK:** it now clears acknowledged chunks across a TSN wrap.
  - **The wake credential:** it is rendered signed, per the spec, and a bad key no longer throws out of
    the wake.
  - **Console candidates:** there is now one choice for the transport and the ACCEPT, where there used to
    be three rules.
  - **Token refresh:** one refresh runs at a time, and sign-out clears the tokens.
  - **The signaling parser:** it now returns null on wrong-kind JSON instead of throwing.
- **The C core.**
  - **Account ids:** an id past `UINT64_MAX` is sent as text instead of wrapping into another account's id.
  - **ECDH diagnostics:** these can now be written into a struct the caller owns, instead of process-wide
    statics.
- **The senkusha `encryptedKey`, reversed on evidence.** The finding said .NET's keyless senkusha request
  was wrong to send an empty key where the C core sent four zero bytes. Our own PS4 captures say the
  opposite:
  - The vendor sends the field present and empty (`22 00`) in every keyless senkusha request in cap53 and
    cap54, so the C core and the Rust engine changed instead.
  - The same captures show the vendor's stream request is empty too, where all three implementations send
    four zero bytes. That works on hardware and stays open in ROADMAP.
  - The research log records the re-read, and corrects a 2026-08-03 row that had attributed the empty field
    to the SESSION_REPLY.
- **Two test fixes found on the way.**
  - The published-tree sweep failed on file types the Mac app had added: entitlements, a plist and a String
    Catalog. That would have turned CI red.
  - The Client-Type check scanned the fuzz workspace's gitignored build output.
- **The Mac's candidate gap, closed the same day.** Its Swift had the same gap: the ACCEPT could name an
  unparseable candidate while the transport fell back to the known host. It failed safely rather than
  throwing, but it was two decisions. `ConsoleCandidates` in RipcordKit now makes one, with the fallback
  applied to both, as the dotnet client's `HalyardConsoleCandidates` does. A RipcordKit test that had pinned
  the old behaviour was rewritten.
- **What it left open:** the stream request's `encryptedKey` (ROADMAP).

### The Mac app, steps 4–9 (2026-09-26)

The Mac got its app in one sitting, from a first picture to a release line. It is all written and building
clean, with the RipcordKit suite green (161 tests), and **none of it has met a console**: the hardware pass
is batched, and ROADMAP lists what it has to check.

- **Step 4, a first picture.** A library window and one stream window per session: the display layer, an
  audio player node with a short queue, the pad, and the passcode prompt. Latency is measured in the only
  way the layer allows. Each enqueue is timestamped, and a display link watches for the displayed buffer
  to change. That is the Mac's counterpart of the dotnet client's demux-to-present figure, not the same
  measurement.
- **Step 5, design first.** `src/Ripcord.Mac/DESIGN.md` settles the plan's hypotheses the way
  `docs/design.md` settled the dotnet client's, and keeps its principle: borrow the OS, and spend identity on the
  tile, the launch and the pairing celebration.
  - **The icon** is an Icon Composer bundle generated from the brand SVGs. Apple's grid was **checked by
    compiling it with `actool` and looking at the render**, not recalled. The brand README had asked for
    exactly that.
  - **Two recalled details were taken out before they landed:** the idea that Screen Sharing uses ⌃⌥ as
    a release convention, and a system game-mode plist key. Neither could be traced.
- **Step 6, library, pairing and Settings.**
  - **Tile states.** Tiles say *Ready*, *Resting* or *Not found* from a search every five seconds, and go
    to Not found only after two silent rounds.
  - **DHCP moves.** A record follows its console to a new DHCP address, matched by the console's id.
  - **Pairing** is a sheet. Sign-in leads and the code route is one press away. Account pairing moved
    into RipcordKit (`AccountPairing`), so the app and the lab run one copy of it.
  - **One input hub.** The app runs a single `InputHub` and routes its pad to whichever surface was last
    made key. GameController allows one handler per device, so a second hub silently took the pad from
    the first.
- **Step 7, the stream experience.** QuickTime's model:
  - the window grows out of its tile;
  - the mark's dashes fill at the engine's three stages;
  - a glass capsule leaves on its own;
  - the inspector (⌘I) is the dotnet client's HUD ladder, with its thresholds;
  - clicking the picture captures the keyboard, ⌃⌥ releases it, and ⌘ shortcuts never reach the console;
  - Picture in Picture floats the display layer;
  - recording writes the bitstream in passthrough.

  Recording, PiP and HDR are `[X]`.
- **Step 8, present across the Mac.**
  - **What was built:** a menu bar extra (off by default), App Intents with App Shortcuts, and a widget
    extension with a Consoles widget and a Connect control.
  - **The widget needs a signed build.** It reads a snapshot through an app group, and claiming one needs
    a provisioning profile: the first build with the group failed on exactly that. So
    `RIPCORD_APP_GROUP` gates it, and the ad hoc build's widget shows the way into the app.
- **Step 9, ship.**
  - **Accessibility:** VoiceOver hears each connect stage once, and the capsule does not hide itself while
    VoiceOver is on.
  - **Strings:** one String Catalog for both targets, with `sync-strings.sh` for command-line builds.
  - **Releases:** a `macos-v*` tag line that signs, notarizes and drafts a release.
  - **A notarization blocker was fixed before it could land:** the Release build was carrying
    `get-task-allow`, which notarization refuses.

### The Mac links a shipping engine (2026-09-26)

The Mac's build phase now builds the engine twice: a shipping library without `test-support`, which the lab
links and an app target will, and the test library, which only RipcordKitTests links. The shipping dylib
exports 33 functions and none of the 17 test ones, and CI's Mac job checks that on every run.

### The Rust engine: key agreement for Windows (2026-09-26)

The Windows engine host will be .NET, so its CNG backend is C#: `PlatformEcdh` is .NET's `ECDiffieHellman`,
which is CNG on Windows, behind the engine's backend table. The .NET harness runs `session-crypto.kat`
through the engine with it and checks the result against RustCrypto's. It passes on macOS, on Apple's
implementation underneath. CI's Windows legs run the same check on CNG itself, which is the check the
plan asks for before a backend is used on its platform.

### The Rust engine: fuzz targets, Miri, and the first finding (2026-09-26)

`engine/fuzz` holds nine cargo-fuzz targets. Eight mirror `libripcord/tests/fuzz`: stream, control,
Takion, the 9303 association, discovery, STUN and candidates, /sess, and the account inputs. The ninth,
`connect`, drives the whole connect machine with arbitrary host events, which the C core could never be
fuzzed with.

- **The first run found a bug within a minute.** The SRCH reply parser sliced its first line as a string at
  byte 8, and a multi-byte character straddling that byte panicked. Any datagram on the discovery port
  could trigger it. It is fixed, with the fuzzer's input kept as a regression test.
- **Miri over `ripcord-ffi`'s unit tests is clean** on RustCrypto's portable backends. On the hardware
  backends it stops inside `sha2`'s intrinsics, which is not the engine's code.
- **`engine-nightly.yml`** runs both daily, with the fuzz corpus kept between runs.

### The Rust engine: senkusha's probes, CORRUPT_FRAME and rate control (2026-09-26)

Four behaviours the .NET session had and the C core never did, ported from `HalyardSenkusha.cs`,
`HalyardTakionStream.cs`, `AdaptiveBandwidthController.cs` and `ConnectionQualityReporter.cs`:

- **Senkusha's echo and MTU probes.** Ten timed pings, then the MTU confirmed downstream and upstream, all
  inside senkusha's 8 s box. The launch spec and PROBE_REPORT now declare a measured RTT and a confirmed
  MTU wherever the console answers.
- **CORRUPT_FRAME** for every range of frames the demuxer loses.
- **The adaptive ladder and CONNECTION_QUALITY.** The report is opt-in, as in .NET, because its bitrate unit
  is unconfirmed.
- **The control channel's echo probe**, as an opt-in diagnostic.

The scripted console answers all of them, so the tests cover the probes' order and outcomes on both
routes. Those tests found a bug: the first ping raced ahead of the echo-on command it depended on. The ABI
is now at version 5, and the Mac's `ConsoleSession` exposes the switches and the ladder's figures.

### The Rust engine's first session on hardware (2026-09-26)

`ripcord-lab connect` on the Rust engine, against PS5-<redacted> on the LAN, with its user locked behind a
passcode.

- **Every stage completed on the first try:** the arm probe, /sess/init and /sess/ctrl, the sign-in gate
  (the passcode accepted with verdict 0x00, then SESSION_ID), senkusha, Takion, key agreement on CryptoKit,
  and STREAM_INFO.
- **The stream:** 1920x1080 HEVC at 60 frames a second for 20 s, with 0 of 5,172 packets lost. The first
  keyframe arrived 7.3 s after the start, including the passcode round trip. The capture decodes cleanly
  in ffmpeg (820 frames, the PS5 home screen), and the disconnect ended the session as asked.
- **One finding:** the console never answered the arm probe, so 2.2 s of the connect was its reply window.
  A probe sent by hand got no answer either. All three engines wait for that reply, so this is not new to
  Rust; it is on the roadmap.

### The Mac on the Rust engine: Phase 3's relink, and pairings kept by the host (2026-09-26)

RipcordKit now reaches the protocol only through the Rust engine's `ripcord.h`, and the Mac project no longer
compiles `libripcord/`. This came ahead of Phase 2's formal exit, at the project owner's direction. The
parity checklist on hardware is still open, and none of the engine's sequencing has met a console.

- **What moved:**
  - `ConsoleSession` drives `ripcord_client_*` on its session thread, and pump waits on the engine's own
    sockets.
  - The rendezvous link and transports use the client's prepare, begin and register. Account pairing is a
    rendezvous client that only ever registers.
  - Discovery, wake, PIN pairing, the account-id normaliser, the seed and pad input all use the engine's
    exports.
  - The C-side CryptoKit backend, `EcdhKat`, the `Libripcord` target and the C test console are gone.
  - The tests that used the C console run against the engine's loopback 9303 console, which now answers
    the account route's /sess/rgst.
- **The ABI went to version 4** for what the Mac needed:
  - a bind address for the rendezvous legs;
  - the negotiated curve in the result;
  - the pad button bits;
  - the wake source port;
  - clients made only to register, which have no key or console address yet.
- **Pairings are the host's.** `PairedConsole` is plain Swift. The lab keeps pairings in an owner-only
  `pairings.json` (`PairingFileStore`), and the app will use the Keychain (`KeychainPairingStore`). The C
  core's `pairing.txt` is imported once by a Swift reader and renamed `pairing.txt.imported`. The lab's
  real pairing imported with its key, companion and device id intact.
- **CI's Mac job** installs Rust, and no longer builds or runs the C ECDH tool. CryptoKit is checked
  against the vectors through the engine instead.

### The Rust engine: discovery, wake, the account id and registration in the ABI (2026-09-26)

The rest of what the Mac takes from the C core, apart from the pairing file:

- **Discovery and wake**: the SRCH probe and reply, and the wake payload, as pure exports.
- **The account-id normaliser**: ported from C, which alone has one. It is checked against C on 20,000
  generated inputs.
- **The account route's key material and seed recovery.**
- **PIN registration over TCP 9295**, in `ripcord-net`, with C's arm probe and read-until-close.
- **Account registration on a rendezvous client's control leg.**

The scripted LAN console now answers /sess/rgst with the console's real half of the derivation, so the
PIN route runs end to end on loopback, including a wrong PIN and a refusal. A CSPRNG that refuses a draw
fails the registration rather than supplying zeroes.

### The Rust engine: the client ABI, from Rust, .NET and Swift (2026-09-26)

`ripcord_client_*` exports the connect sequence with `halyard_client.h`'s contract: one host thread,
callbacks on that thread, borrowed buffers, and the pad, passcode, media answer and commands pulled. The
differences (an opaque handle, the host's CSPRNG and key agreement, a pump that waits on its own sockets,
and the pairing record's fields flattened into the config) are listed in `engine/README.md`. The ABI is
at version 3.

- **A loopback console for every host.** The scripted LAN console moved into `ripcord-net` behind a
  feature and is exported under `test-support`, so each host's suite runs a real session on 127.0.0.1.
- **Rust, .NET and Swift each run one**: a passcode, video, stats, input and the goodbye. The .NET
  harness does it through `[UnmanagedCallersOnly]` callbacks as Phase 4 will. The Swift test does it on
  CryptoKit's key agreement, so the Mac's backend has now carried a whole session and not only the
  vectors.

### The Rust engine: the connect sequence and ripcord-net (2026-09-26)

The last layer of Phase 2's protocol work, from the C client and the .NET session side by side. The
comparison listed about forty differences, each decided in `engine/README.md`.

- **`connect::Session`**: the whole sequence as a sans-IO machine, both routes. On the LAN: the arm
  probe, /sess over TCP, the sign-in gate, senkusha, Takion, key agreement, STREAM_INFO and the running
  session (input, heartbeats, congestion feedback, the IDR latch, stats, the goodbye). On rendezvous:
  prepare, begin and the exchange, /sess over the 9303 association, the A/V leg's STUN, media
  negotiation, prelude and SESSION_ID wait, senkusha and the stream on that socket, PROBE_REPORT and
  STREAM_READY.
- **What it takes from .NET**: a 20 s (LAN) or 60 s (rendezvous) control-plane deadline and a 35 s box
  around the stream bring-up, peer filtering on every socket, the declared MTU from the interface, and
  a rounded RTT.
- **What it takes from C**: SESSION_ID before Takion on the LAN, the sign-in policy, ending the session
  when the console hangs up, enforced GMAC verification, the IDR latch, and rest only when asked.
- **Controller input** is ported too, following the .NET writer, which sends every event of a poll where
  the C core's could drop the fifth.
- **`ripcord-net`**, the driver: `std::net` sockets on the caller's thread, the C client's threading
  contract, and `socket2` for the receive buffer.
- **Tested end to end without a console.** A scripted LAN console computes its side of every derivation
  from what the client sent. The LAN and rendezvous sequences run against scripted consoles, and a
  loopback test runs the LAN sequence over real sockets to video and the goodbye. The C client could only
  have its timing policy tested, because it owned its sockets.
- **Three more .NET findings, on the roadmap.** The session never ends when the console hangs up; rest
  applies to every teardown, reconnects included; and the keyless senkusha request sends an empty key.

### The Rust engine: STUN, the 9303 association and the rendezvous control plane (2026-09-26)

The internet route's UDP layers, by the same method. The 9303 association matches rule for rule in .NET
and C, so the side-by-side read's differences were all in what surrounds it, each decided in
`engine/README.md`.

- **STUN**: the RFC 5389 codec and a sans-IO gatherer (attempts, timeouts and transaction-id matching per
  server, and the two-server mapping check), with the candidates we offer and the choice among the
  console's.
- **The 9303 association and its channel**: the prelude, connections, data, acks and close, then the
  quiet-window resends and stage deadlines around them. `dgram-transport.kat` passes 177 of 177.
- **The rendezvous control plane**: one request on a fresh connection (how /sess/rgst travels on this
  route), and /sess/init, the reopened connection, /sess/ctrl and the binary channel over the association.
  Also the PROBE_REPORT plaintext the A/V leg sends before STREAM_READY.
- **Differential runs against the C core** for STUN parsing, the candidate choice and generated operation
  sequences on both associations. No C bugs this time.
- **Two more .NET findings, on the roadmap.** The rendezvous keep-alive stops answering heartbeats after
  30 s of silence, and the transport and the ACCEPT can name different console candidates.

### The Rust engine: discovery, wake and the /sess control plane (2026-09-26)

The next layers of Phase 2, by the same method as Takion. A side-by-side read of .NET and C listed 26
differences, each decided in `engine/README.md`.

- **Discovery and wake**: the SRCH probe and reply parser, the wake datagram and its credential, and the
  arm probe that opens the console's TCP listener.
- **/sess**: registration on both routes with the pairing record, /sess/init and /sess/ctrl with the
  encrypted fields, the launch spec, and the binary control channel as a sans-IO session. The session
  answers heartbeats, reports the sign-in gate, the verdict, SESSION_ID and STREAM_READY, and keeps both
  directions' counters.
- **Every vector line now runs, and none is deferred.** `rendezvous-control.kat` compares both /sess
  requests byte for byte with the .NET session's. `account-pairing.kat` includes the whole account
  exchange, and `control-proto.kat` the launch specs.
- **`Client-Type` has no third home.** `ripcord-proto/build.rs` reads it from the .NET reference at build
  time. `CLAUDE.md`'s inventory says so, and a new `BundledInteropConstantsTests` case checks the build
  script's source and that no file under `engine/` carries the value.
- **Two more C bugs, fixed.** The pairing-record parser treated a hex-decode failure as success, and the
  registration response never read a reason sent as the last header. Both fixes come with regression
  checks in `registration_test.c`.
- **Two more .NET findings, on the roadmap.** The wake credential is written unsigned where a PS4 capture
  shows it signed. A bad RP-Nonce lets the session carry on unauthenticated, with the launch spec in
  plaintext.

### The Rust engine: Takion, the scripted console, and CryptoKit (2026-09-26)

Three pieces of Phase 2, and a change of method on the way. The owner confirmed that the C core is a
port of the .NET reference, so the Rust engine reads both. Before Takion was written, a side-by-side read
of the .NET Takion code against its C port listed 27 behavioural differences, and each was decided on
purpose (`engine/README.md` has the table). .NET wins by default; C wins where it is strictly safer or
.NET is wrong.

- **Takion** is in `ripcord-proto` as framing, the control protobuf codec, the sealer, the session
  negotiator and a sans-IO connection. The connection takes datagrams and the time and returns datagrams
  and messages, so the handshake, retransmission and reassembly are tested against a scripted peer with no
  sockets. That includes a full sealed session with key agreement. `control-proto.kat` passes 60 of 60,
  and every captured packet rebuilds byte for byte.
- **The scripted console** is `fake_dgram_console.h` ported behaviour for behaviour, on top of a port of
  the 9303 wire codec. It runs beside the C fixture in `ripcord-diff` over 200 generated sessions, and
  `ripcord-ffi` exports it under `test-support` for host suites.
- **CryptoKit backs the engine's key agreement on the Mac** through a new `RipcordEcdhBackend` table in the
  C ABI, now at version 2. `EngineKeyAgreementTests` runs `session-crypto.kat` through the engine on
  CryptoKit and gets results identical to RustCrypto's.
- **The differential runs found two C bugs,** both fixed. The C scripted console read past a short
  HELLO_ECHO chunk. The C protocol-version parser accepted a field-0 tag, which every other C parser and
  Google.Protobuf reject. The C host suite is unchanged by the fixes.
- **The comparison found two faults in the .NET reference,** now on the roadmap. The SACK handler stops
  at a TSN wrap and resends one chunk forever. The negotiator does not check `versionAccepted`.

### The Rust engine, Phase 2's first layer: crypto, the Halyard derivations, and the C core as a second opinion (2026-09-26)

`ripcord-proto` now holds the control plane (the KDF for both families, context keys, field IVs, and the
CFB and OFB field ciphers), PIN and account registration, the account seed and its strict base64, and key
agreement behind an `Ecdh` trait with a RustCrypto backend. `build.rs` generates the interop constants
from the one committed bundle, with `gen_constants.py`'s checks, so the engine keeps no copy of them.

- **Every vector file passes.** Control 172, registration 97, account pairing 81, session 34, and the
  stream plane's 65. The 8 `accountrgst` lines are deferred, and every run lists them, because they
  build the `/sess/rgst` body. That is the layer where the engine first holds `Client-Type`, and it has
  to name that copy in `CLAUDE.md` and `BundledInteropConstantsTests` in the same change.
- **A mutation check,** so a green first run is not taken on trust. Changing one KDF constant fails 54
  control lines; changing the account-wrap bias fails 16.
- **`ripcord-diff` runs the C core beside the Rust engine.** It builds `libripcord` with the `cc` crate
  and constants from its own `gen_constants.py`, behind a small shim that keeps every C struct on the C
  side. Packet crypto, FEC, the control plane, registration and seed decoding agree on thousands of
  generated cases each. The demuxer agrees event for event and counter for counter on 300 hostile
  streams, and coverage assertions confirm the streams reach every path: 7,300 frames, 3,000 loss
  reports and 4,900 authentication failures across the two seams.
- **Its first failure was the harness, and it was worth having.** Parallel test threads decoded FEC in
  C at the same time, and the decoder's `static` matrices, which its source says are single-threaded
  only, corrupted each other. The harness now serialises every call into C. The Rust decoder's scratch
  belongs to its caller.
- **Two policy notes.** `ripcord-diff` uses `unsafe`, which the plan reserves for `ripcord-ffi`. It is
  test tooling, never linked into a host, and the README says so. cargo-deny now allows BSD-3-Clause,
  for `subtle`, the constant-time helpers under RustCrypto's curves.

### The Rust engine's Phase 1 spike: the stream plane, and the gate on the Mac (2026-09-25)

`engine/` is a Cargo workspace. `ripcord-proto` holds the stream plane, ported from `libripcord/stream/`:
header, key schedule, packet crypto, FEC and demuxer, with no `unsafe`. `ripcord-ffi` is the C ABI,
`ripcord-kat` runs the vector files, and `hosts/dotnet/` is a .NET harness. Measured on the M4 Max:

- **`stream-crypto.kat`: 65 of 65.** The file is the one the C core's `stream_crypto_test.c` reads,
  unchanged. Unlike the C runners, `ripcord-kat` fails on a line kind it does not know rather than
  skipping it.
- **Per packet, 0.53–0.57 µs against the C core's 7.71–8.11 µs,** from one Swift harness.
  `PacketCryptoBenchmark` now takes an engine, and `ripcord-lab bench` runs both. The workload is
  unchanged, and every packet in it is in a new GMAC rotation window, which is the worst case. From .NET,
  the engine takes 0.67–0.71 µs through P/Invoke and the managed `HalyardPacketCrypto` takes 16–17 µs.
  Hardware AES and PMULL account for most of the difference. Structure accounts for the rest: CTR
  borrows a key schedule expanded once, and the GMAC cache is keyed by window, so the key is not derived
  on every packet.
- **Both hosts link through generated bindings.** cbindgen writes `ripcord.h`, which the Mac reads in
  place through a `CRipcordEngine` module map. csbindgen writes `NativeMethods.g.cs`, which the harness
  drives with `[UnmanagedCallersOnly]` callbacks and a `GCHandle`, as Phase 4 will. The harness also
  runs a differential against `HalyardPacketCrypto`: 80 key positions × 4 checks, across window
  boundaries and the 32-bit edge.
- **One header problem, fixed in the source.** cbindgen writes a `repr(i32)` enum as an `enum` tag plus
  a same-named `int32_t` typedef before C23, and Swift imported those as two types. The ABI's enums are
  `repr(C)` now, which is `int`-sized on every target and which csbindgen maps to `uint`.
- **Open:** the Windows x64 and ARM64 figures, and why the lab grows 1.2 MB stripped when the engine
  dylib is 386 KB. Both are in the roadmap. A CI job now runs the engine on Linux, macOS and both
  Windows architectures.

The C core's fixed caps are kept exactly: 512 slots per frame, a 4,096-byte stride, FEC groups of 64 and
a 2,048-byte packet limit. This keeps differential runs comparable. The Rust decoder's scratch belongs
to its caller, where the C core's is `static`, so decoding is reentrant.

### One engine for the first-class clients, in Rust (2026-09-25)

The question started as whether two protocol backends, .NET for Windows and C for everything else, were
worth keeping. The answer, recorded in full in [`engine-plan.md`](engine-plan.md):

- **One engine, not one per platform.** Native apps are native in everything a person sees or feels; the
  wire protocol is not experienced, and every extra implementation multiplies the hardware verification
  that 1.0 already names as its bottleneck.
- **Rust, not C, for that engine,** once it sits in front of the network on every first-class platform.
  The console ports were first weighed as a blocker (no PS3 target), then a tier 3 `powerpc64-sony-ps3`
  target turned up, and finally the owner ruled that retro consoles do not shape the architecture:
  `libripcord` stays as their core.
- **What keeps a second implementation:** derivations keep the .NET reference and its vectors; sequencing
  lives in the Rust engine only. The vectors cannot be frozen as files, because they are derived from
  the bundled constants.
- **Key agreement** uses the OS where it has one (CryptoKit, CNG) and RustCrypto elsewhere. Linux and
  Android will share a `ripcord-cloud` crate. Kotlin's bindings and the Linux toolkit are left to those
  platforms' own plans.

Phase 0 brought the documents into line: `CLAUDE.md`, `architecture.md`, `docs/README.md`,
`macos-plan.md`, `libripcord/README.md` and `ROADMAP.md` now describe `libripcord` as the Mac's core until
the Rust engine reaches parity and the ports' core after, and `CLAUDE.md`'s same-project porting rule
names the C core and the Rust engine explicitly.

### `libripcord`: the rendezvous route's C side, and a byte-pipe seam in the control session (2026-09-25)

Internet play's UDP half, tied together in `halyard_client`, ported from `HalyardStreamingSession`,
`HalyardAccountConsoleSession` and `HalyardDatagramSessionControlChannel`. None of it has met a console.

- **The seam.** `halyard_control_session.c` now reaches its transport through `halyard_control_pipe`
  (open, send_all, non-blocking recv, close). The TCP pipe is the file's four old socket calls moved behind
  the pointer. A loopback console checks the bytes whole, and an A/B build of the previous file against the
  same console sent the same 626 bytes, byte for byte. The datagram pipe (`halyard_dgram_session.c`) runs
  each request on a fresh chunk connection and the persistent frames over the last one.
- **Byte for byte with .NET.** `ProtocolLab vectors` now writes `rendezvous-control.kat`, the `/sess/init`
  and `/sess/ctrl` requests `HalyardStreamingSession` itself sends with `ConnectionPath = Rendezvous`, for
  PS5 and PS4. The datagram pipe reproduces both exactly: the padded Host, `Rp-Version` on init, and
  `RP-ConPath: 3`.
- **The route.** `halyard_client_rendezvous_prepare` and `_begin` sit at the points where the signaling
  interleaves, and a `poll_media` pull callback covers the media negotiation. `connect()` then runs the A/V
  leg: STUN on its socket, the 88-byte prelude, up to 8 s for SESSION_ID, senkusha and then the stream's
  Takion on that same socket, PROBE_REPORT at the next field counter, and up to 10 s for STREAM_READY.
  Takion there reads only the console's endpoint (`takion_channel_connect_filtered`, off for the LAN).
  `rendezvous_test` watches that order against a loopback fake console.
- **Account pairing's transport** is `halyard_dgram_regist_exchange`. The duplicate HTTP-completeness check
  is gone: `halyard_dgram_http_complete`, the exact port of .NET's, is the one kept.
- **`regist_flow_test` no longer broadcasts.** The ARM probe is stubbed at link time, and the host suite now
  stays on loopback.

### Internet play from rest: SESSION_ID waits for the A/V leg (2026-09-25)

Three more internet connects from rest, the Mac on a phone hotspot and PS5-<redacted> in rest mode, settled what
the first failure only suggested.

- **Run 1:** no login prompt in the rendezvous route's 1 s window, and the console then never offered a
  media connection. That looked like a late prompt, so a late prompt is now answered wherever it lands in
  the media wait. That change is still unproven, since no late prompt has been logged since.
- **Run 2:** the prompt came on time and the passcode was accepted, then **30 s** passed with no
  SESSION_ID. So the longer post-passcode wait committed earlier was not the answer: a woken console does
  not send it at that point at all.
- **Run 3, the change:** after an accepted passcode, the rendezvous route no longer fails for want of
  SESSION_ID and goes on to the A/V leg, as an unlocked console's connect already does. **It streamed.**
  SESSION_ID arrived during the A/V leg, 8.5 s after the passcode. Streaming began at 46.13 s, with 0
  packets lost of 4,710, 80 control messages verified, and 888 frames of 1080p HEVC.

So on this route, a console woken from rest sent SESSION_ID after the A/V prelude even when a passcode was
needed. That is one run, so the rule is `[X]`. An awake console sent it 1 s after the passcode. .NET's
`EnsureSignedInAsync` fails the session at exactly that point ("accepted the passcode but didn't start a
session"). **The dotnet client very likely cannot connect over the internet to a console woken from rest.**
That is in the roadmap to confirm on the dotnet client.

### Internet play from the Mac, and a console slow to wake (2026-09-25)

**The Mac plays over the internet.** With the Mac on a phone hotspot and PS5-<redacted> at home, `connect --route
account` streamed 1080p60 HEVC peer to peer, through both NATs, with no relay. Both legs mapped
consistently, and streaming began at 22.85 s. 2 packets were lost of 5,749, 105 control messages verified
and none failed, and the capture's 1,189 frames all decode.

**The first attempt failed, and it was the wake, not the protocol.** The console was in rest. The account's
connect command woke it, it joined the session, the association and registration went through, `/sess`
opened, and the passcode was accepted. Then no SESSION_ID came within the 8 s the post-passcode wait
shared with each sign-in attempt, and the session ended as `signInNoSession`. The next attempt, against the
now-awake console, received SESSION_ID 1 s after the passcode. So the post-passcode wait now has its own
30 s budget (`CLIENT_SESSION_AFTER_LOGIN_MS`). It ends the moment SESSION_ID arrives, so it costs only a
failure's time. The session controller would have retried `signInNoSession` anyway, but a 45-second
failure before a retry is not a first run anyone should see. **The fix is not yet proven from rest.**

### The Mac's cloud tier and rendezvous route meet PSN and the console (2026-09-25)

The pieces that until now had only met fakes and loopback, run against PSN and PS5-<redacted>. The owner did the
one step a terminal cannot, pasting the sign-in redirect back into `ripcord-lab signin`. Everything after
it ran unattended.

- **Sign-in and the account.** The token went into the login Keychain and restored on the next run. The
  console list returned PS5-<redacted> with remote play on and wake allowed.
- **`connect --route internet`: the WAN rendezvous, up to the console's candidates.** STUN found a
  consistent NAT mapping, the good case for peer to peer. The cloud session was created, the wake command
  sent, and the console's OFFER came back with a public (STATIC) and a LAN (LOCAL) candidate on 9303. The
  first OFFER was refused with a 404, most likely because the console had not yet joined the session; the
  one-second re-offer ported from .NET is what carried it.
- **`connect --route account`: a full stream through the account route.** It ran the push channel, the
  session, the connect command, the console joining, and the seed from customData1. The 9303 association
  was opened between our OFFER and our ACCEPT, and `/sess/rgst` went over it. `/sess/init` and `/sess/ctrl`
  returned 200 over the datagram transport, and the passcode was accepted. Then came the A/V leg's
  negotiation and prelude, senkusha, PROBE_REPORT and Takion. The capture holds 895 frames of 1080p HEVC,
  about 15 s at 60 fps.
- **`account-pair`: no-PIN pairing.** It registered and left the session. The resulting record was
  **byte-identical** to the PIN-paired one, and it streams on the plain LAN route. That is consistent with
  the console issuing the same registration key to the same client whichever route pairs it. That reading
  is observed, not confirmed `[X]`.

**One transient finding.** The first LAN connect right after the account-route session failed at TCP 9295,
with a non-blocking connect still in progress at its deadline. A few seconds later the port accepted and the
same connect streamed. So for a short window after a rendezvous session ends, the console appears not to
accept LAN control connections: one occurrence, `[X]`. The session controller treats that failure as
retryable, so the app rides through it. `ripcord-lab`, which does not retry, does not.

Still owed: internet play from another network (the Mac on a phone hotspot), a controller steering the
console, and LAN wake from rest.

### The passcode gate, live, and a refactor cleared by A/B (2026-09-25)

After the rendezvous work reshaped the control session, a LAN regression run met something new: the console
said its user was locked and asked for a passcode. The morning's run had not been asked, because the console
had just been in use. To be sure the refactor was not the cause, the lab was rebuilt from the commit before
it and run against the console in the same state. It got the identical answer, so the console had changed,
not the code.

That made it the first live test of `halyard_client`'s sign-in gate. A wrong passcode was refused (verdict
0x01), and the gate asked again rather than guessing. The owner then supplied the right passcode, and the
console accepted it (verdict 0x00). SESSION_ID followed at 2.56 s and streaming at 4.98 s, in 1080p HEVC at
60 fps, with 47 control messages verified and none failed. Two packets were lost in the opening keyframe
burst, out of 1,243, and the stream recovered without an IDR. The passcode itself is recorded nowhere.

### The Mac streams: first pairing and first picture through `libripcord` (2026-09-25)

The engine spike's question is answered: a Mac, through the C core and nothing else, pairs with a PS5 and
streams from it. PS5-<redacted>, on the LAN at home, and the first time any of the new pieces met a console.

**Pairing** ran `halyard_regist_run` from `ripcord-lab pair` on the first attempt. That is the core's PIN
flow, driven by a host other than a console port for the first time. The record is in the core's own file
format, owner-only, under Application Support.

**The first session**, `ripcord-lab connect`, went through `halyard_client`, the connect sequence
committed a day earlier and never yet run:

    0.01s  control open        4.46s  takion up         4.73s  streaming
    2.28s  signed in           4.50s  stream keys
    4.35s  senkusha up         4.57s  stream ready

It then held a steady 60 video frames and 100 audio packets a second for 16 s, with **0 packets lost of
2,404**. 91 control messages were verified and none failed, and the goodbye was clean. `ffprobe` read all
976 frames of the capture. The frame at 600 is the console's own Remote Play settings screen, where it had
been left after pairing.

**The console grants resolution by bitrate, not by request** `[X]`, from the two runs below. Asked for
1920x1080 at the core's 10 Mb/s default, it streamed 1280x720. Asked again at 25 Mb/s, it streamed 1920x1080
HEVC, and all 471 frames decode. The Mac now defaults to 25 Mb/s. The dotnet client also defaults to 10,000
kb/s, so a user who picks 1080p there may be getting 720p. That is recorded in the roadmap to check rather
than asserted.

**Getting there needed three fixes along the way**, each in its own commit:

- **Unicast discovery.** This network filters broadcast, so the console only answers probes addressed to
  it directly.
- **Repeated probes.** A resting console answers its first probe in about 2 s, so a single short probe
  missed it.
- **The session's handlers.** The lab's first draft of `connect` set them after the session had copied
  them.

The account id came from the lab notebook, read locally and never printed.

### The Mac client's foundation, and STUN in the core (2026-09-24)

Step 2 of [`macos-plan.md`](macos-plan.md) started on two tracks at once.

**STUN is in `libripcord`**: `net/rc_stun.{h,c}` (messages) and `net/rc_stun_client.c` (the socket), ported
from `src/Ripcord.Core.Net/Stun/`. It is two translation units for a reason the fuzz build forced. An
object links whole, and a parser sharing a file with a CSPRNG caller would pull in entropy the host
deliberately does not provide. The host tests reuse the .NET side's own vectors byte for byte, RFC 5769's
among them, so both implementations answer to one set. Where C differs from .NET, the header says so and
why: receive errors run out the window instead of ending the attempt, a send failure is a status rather
than an exception, and there is no DNS. That makes 3,868 host assertions in all, clean under ASan and
UBSan, plus a fifth fuzz harness.

**The Mac tree builds the core from where it lives.** `src/Ripcord.Mac/Ripcord.xcodeproj` compiles
`libripcord/` through Xcode's synchronized folders. The choice of an Xcode project over a Swift package was
measured, not assumed:

- SwiftPM refuses a target outside the package root.
- A symlink gets past that, but trips the sweep and breaks on Windows.
- SwiftPM will not compile a plugin-generated C file ("C source file generation not enabled"), and the
  interop constants must be generated from the one committed bundle, never copied.

**The first attempt at generating the constants built cleanly and did not work.** Xcode ran the Run Script
phase and left the output uncompiled, and every `halyard_v1_*` symbol was undefined in the archive. Only
`nm` showed it. A file reference rooted at `DERIVED_FILE_DIR` in the Sources phase fixed it.

**Key agreement is CryptoKit's.** Rather than build Mbed TLS for the Mac, the core gained
`RC_ECDH_EXTERNAL_BACKEND`. It compiles only the backend-neutral half of `rc_ecdh.c`, plus two hooks so an
external backend reports into the same diagnostics. `CryptoKitECDH.swift` supplies the five entry points
under their C names. The proof is the core's own `ecdh_test.c`, unmodified, linked against CryptoKit: **44
passed, 0 failed** against the .NET vectors, the same count as Mbed TLS. Rebuilding a pair from a known
private scalar, which those vectors need, is possible in CryptoKit and not in Security.framework's C API.
That is why the backend is Swift. Writing it also showed that the no-backend stub had never defined
`rc_ecdh_check_peer_point` at all.

**The sweep learned two file types.** It refused 20 unclassified Mac files, as designed. Once they were
classified, it flagged the project file's 24-digit hex object IDs as possible unredacted values. Those IDs
are now tolerated only by syntax, following the XAML-identifier precedent: exactly 24 uppercase hex digits,
only in `.pbxproj` and `.xcscheme` files, and only for the long-hex rule. Four contract rows pin both
halves.

**`ripcord-lab discover` has only heard silence.** The .NET ProtocolLab's discovery, which is
hardware-verified, heard nothing either, on both the limited and the subnet broadcast. So no console was
reachable from the Mac's network at the time. That is not a result about the code, and the spike's
hardware steps wait on it.

### The C core leaves `ports/`, and CI runs it for the first time (2026-09-24)

The macOS client chose `libripcord` as its protocol core, so the core moved from `ports/common` to the top
level. The reasoning, including why the .NET stack was first favoured and then set aside, is in
[`macos-plan.md`](macos-plan.md). A first-class client depending on a folder called "ports" misdescribes
both of them. Nothing about the core's contents or rules changed in the move.

**The move nearly weakened a guard, again.** `PublishedTreeSweepTests.IsProductCode` decides which files get
the strict hex and base64 rules, by path prefix. `ports/` was a prefix and a new top-level directory was
not, so the move would have reclassified the core as test code. That is the same silent demotion the test's
own comment records from the first extraction. `libripcord/` is now named explicitly, and the comment says a
new top-level code directory must be added with it.

**Moving the core showed that nothing in CI had ever run the core's own suite.** The PS3 job cross-compiles
it and runs some suites on a console. But the host suite, `make compile` and the ECDH cases ran only when
someone typed `make`. Running them found three problems that were not caused by the move:

- `tools/build-mbedtls.sh` is committed without its execute bit, and the host Makefile executed it
  directly. The default `ECDH_BACKEND=local` therefore failed on every fresh clone, which contradicts the
  README's "any machine with a C compiler and nothing else installed". The Makefile now runs it through
  `sh`, as the PS3 Makefile and CI already did.
- `make compile` had rotted in two ways. `rc_ecdh.c` defined a static helper that only the Mbed TLS branch
  calls, which is an unused function under `-Werror` when compiling with no backend. And three files
  included `rc_tcp.h`, `rc_log.h`, `rc_base64.h` and `rc_hex.h` bare, which resolved only where a port's
  Makefile added `-I` for those directories. They now use the core's relative-include convention.

**Now guarded.** A `libripcord` CI job runs on Linux and macOS. It generates the vectors, runs the host
suite, compiles every file, runs the suite again under AddressSanitizer and UndefinedBehaviorSanitizer, and
runs four new fuzz harnesses (discovery, Takion, control, stream). Locally, on macOS: 3,766 assertions pass
plain and sanitized, `make compile` is clean, and every harness is clean for 20,000 deterministic inputs
under the sanitizers. **The coverage-guided run has not happened yet.** Apple's clang ships no libFuzzer,
so the first real fuzzing will be CI's Linux leg, and it may find something.

Verified otherwise: both .NET suites green (790 and 452), the PS3 port's host tests green, and every
`$(CORE)/…` path in the 3DS and PS3 Makefiles resolves (41 and 67). The console cross-builds were not run
locally, because neither toolchain is installed on this machine. CI's PS3 package job covers the PS3
build. **Nothing covers the 3DS build.**

### The wordmark, and a tile that is layers rather than a drawing (2026-09-24)

The last one-way door in the design direction. It was chosen from an options page comparing the three
shortlisted faces on both grounds, with Segoe UI Variable as a control. **Outfit SemiBold, lowercase,
horizontal lockup.** The page itself stays uncommitted in `brand/explorations/`, as working material. What it
decided is in `brand/README.md`.

**The word is outlines, and the font is not in the tree.** `brand/outline-wordmark.py` fetches Outfit
from a pinned google/fonts commit into the gitignored `brand/third-party/`, checks its SHA-256 and writes
the lockups as plain paths. That keeps `NOTICE`'s "nothing below is vendored" literally true: the font is
listed there beside the ports' dependencies on the same terms. It also means the generator's headless
Edge, and any port without a font engine, draws the word with no font at all. The lockup's spacing is
defined by the type rather than in pixels: the mark runs from the baseline to the cap height, and the gap
from the wedge's tip to the *r* is one x-height. The mark came out about 10% larger relative to the word
than on the options page, because the page had centred it on the line box and floated it off the
baseline.

**The black tile was questioned, and kept dark on the numbers.** The green dash is 2.4:1 on white, under
the 3:1 a non-text graphic needs, so a light plate fails the mark. The discomfort was real, though, and
measuring found the cause. The old tile was 1.07:1 against a dark taskbar, so it was invisible there,
and it only showed on a light taskbar, as a flat black square. The fix is a lift to `#303743 → #1B1F26`,
as far as the dashes allow (blue 3.1:1, red 3.2:1 at the light end), plus a top highlight and hairline.

**The edge is not in the drawing, because two of the next three platforms own their icon's edge.**
Android masks adaptive icons to a shape of the launcher's choosing, which leaves a drawn border as
slivers. macOS 26 draws its own rounded square and glass. So `ripcord-tile.svg` and
`ripcord-tile-small.svg` are gone. `generate-assets.ps1` now composes each tile from a shapeless ground
(`ripcord-ground.svg`) and a mark, and adds the shape and edge only for Windows. It turned out the
README's old ø58 rule is Android's safe zone to within a unit, so the mark's placement carries over
unchanged.

Three smaller things came out of it:

- **The wide tile and splash had been rendering the plated tile** while the generator's comment said
  they did not. Both are the lockup now. The splash pins its `BackgroundColor` to the ground's dark end,
  so the white word never lands on a theme-chosen colour.
- **The card did not follow the tile**, and the reason is recorded rather than smoothed over. The wedge
  facet is "the card lifted", and at the new values it would vanish. The question is open in
  `ROADMAP.md`.
- **The "unplated" taskbar assets are plated.** A theme-aware plateless variant was offered and not
  taken. `brand/README.md` records it under "Not done yet".

### Remote play works through the app, and eight reports came back with it (2026-09-24)

Pairing over the account route, connecting from a different network, waking a console from rest over the
internet, and disconnecting cleanly — all through the app's own UI, which none of it had ever been.
`README.md` carried "internet play through the app's own UI" under *what does not work yet* until today.

**One bug had three faces, and finding it took five traced runs.** A stored refresh token is a signed-in
user whose session has not been loaded, and `IsSignedIn` asks the second question while reading like the
first. Only the settings page ever called `RestoreAsync`, so a launch that went straight to a console had
no account in memory. That refused an account-route connect outright, made `ListConsolesAsync` return an
empty list — which is why a console away from home read `Offline` when `Away` existed and described it
exactly — and made a cloud wake throw at a signed-in user. The gateway restores on demand now, lazily,
because a LAN connect never touches the account tier and should not pay a round trip for it.

**What the five runs cost, and what they bought.** Each layer narrated itself to a surface that shows one
line at a time, and each had to be found separately: the app passed `null` for the pairing log; the trace
clock ran from app start, so the first line of a pairing read `44690 ms` and looked like a 44-second stall
that was really somebody walking to the Pair button; the connect flow's stages went to the screen and
nowhere else; and the account route's first log sat *after* its preconditions, so a refusal was
indistinguishable from never being entered. The tracing now reaches from the connect flow down into the
route, and that is the part that outlasts this bug.

**Then eight observations from the first sessions that worked**, which is what a person in the chair
produces and automation does not:

- The connect overlay stayed over the running stream. `Streaming` dismisses it; the control channel goes
  on narrating afterwards, and each line raised it again.
- A console away from home wore a green dot. The comment defending it argued that nothing is wrong (true)
  and that it is ready to play (not knowable — `Away` means the account lists it, not that it is awake).
- Rung 3 was a one-way door. `HideDiagnosticsDetail` had existed with no caller since it was written.
- The summary strip spanned the window regardless of the picture it was measuring.
- The connect message moved while being read, pushed by four things below it on a bottom-anchored panel.
- The "checking" ring read as a faint sparkle: stock `ProgressRing`, at 10px, below the 16 its template
  needs before its dots stop landing on fractions of a pixel.
- A retry replaced its own reason with "Reconnecting to your console…" under a heading saying the same
  thing, so the informative line was the one that flickered.
- And the one that was a real hole rather than a rough edge: nothing bounded a single connect *attempt*.
  The retry budget bounds how many there are and says nothing about one that never returns.

**That last fix was wrong once before it was right, and explaining it is what caught it.** The first
version stopped waiting (`Task.WaitAsync`) rather than cancelling, which leaves the attempt running — and
an account-route attempt that is still running is still joined to its cloud session, the half-open state
that makes a console refuse every later connection. A backstop built that way trades a stuck window for a
stranded console. Cancelling was awkward because the session keeps the token it was opened with for its
whole lifetime, so a token cancelling itself two minutes in would tear down a working stream: hence armed
for the attempt, disarmed on success, disposed with the session. The test that matters asserts a live
session's token survives past the deadline, and fails if the disarm is removed.

The verbose connect narration that made the last three days tractable now follows the diagnostics setting
that already existed — stages for everybody, the protocol's own words at Full — rather than earning a
second switch meaning the same thing.

### The console was signed out, and five runs went looking elsewhere (2026-09-23 to 09-24)

Account pairing has now completed through the app's own UI — the first time it has, rather than through
`ProtocolLab`. Getting there took five failed attempts and three wrong conclusions, and the wrong
conclusions are the useful part of the record.

**What it was.** The console was signed out of PlayStation Network. The account's PSN security options had
been changed, which signs devices out, and the console had been sitting in rest mode signed out ever since.
Signing in on the console fixed it immediately: from rest mode, no restart, first attempt. The trigger
matters less than the class — whatever signs a console out produces this.

**Why it took five runs.** Nothing visible said so. The console answered LAN `SRCH` under its own name, so
discovery listed it normally. The account's console list still reported `enabledFeatures: [remotePlay]` and
`wakeupEnabledPowerModes: [networkStandby, mainOnStandby]`. Every `commands` POST was accepted with a
`commandId` inside 150 ms. The command is delivered to a console's own PSN session, and a console that has
none receives nothing — the 202 means queued, not read. The console-list response has no presence field at
all, so a client cannot detect this and can only name it.

**The three wrong answers, in order.**

The first was mine twice over. The app was passing `null` for the pairing layer's `Log` sink, so a failure
reported only the last thing it had been waiting for — `customData1` — which is where the code happened to
give up, not where the fault was. Worse, the timeout message asserted the console had not published a seed
when a seed that arrived and failed to decrypt was silently ignored on the same path. Both fixed: the
frames are counted, the failures are ordered by how far upstream they are, and `RIPCORD_TRACE_PAIRING=1`
now writes the rendezvous to `state/pairing-trace.log`.

The trace then produced a false lead of its own. Its clock ran from app start, because the sink is built
with the service graph, so the first line of a pairing read `44690 ms` — which looks exactly like a push
channel taking 44 seconds to connect and was in fact the user walking to the Pair button. Lines now carry
wall clock and the gap since the previous line, a gap being the only number that means anything in a
sequence made entirely of waits.

The second wrong answer was the name match. The duid is resolved against the console's *display name*, so a
differently-named account record would produce a command the cloud accepts and nothing receives. Plausible,
and wrong: the trace now prints the account's consoles with their flags and marks the one being commanded.

The third was a marked `[X]`. With every client-side hypothesis dead I marked the spec's "this command
wakes a sleeping console" as unconfirmed, on the grounds that every capture behind that section was taken
against an awake console. The owner then suggested reading the captures folder, which is where the RE log
records that same command waking that same console repeatedly on 2026-09-04 — so the claim was `[V]` and my
mark was wrong. The log also documents the half-open-session trap, which I then blamed instead, and that
was wrong twice: it was not this, and it was an artefact of the account route being mid-build. A failed
attempt used to leave the console holding a session nobody was in; completed sessions clear that state
themselves now. Reading a resolved entry as a standing cause is its own kind of mistake, and the fix was
not to put it in front of users.

**The lesson that generalises.** Every one of those hypotheses was about something the client sends. The
signal that would have pointed the right way was an asymmetry between two things the client only observes:
reachable on the LAN, unreachable through the account. That combination is about the console's session with
PSN and cannot be about the command. It is written into the spec next to the wake, because it is the cheap
discriminator nobody had named.

A side finding, ruled out on the way: `POST {userProfileBase}/userProfile/v1/users/{onlineId}/remoteConsole/
wakeUp` is a real dedicated wake endpoint, reached after a `baseUrls/userProfile` lookup, and it is
**PS4-only** — the format string in our own copy of the vendor control library hard-codes `platform=PS4`,
and none of the fifteen PS5 flow captures contains the call. Recorded so it is not mistaken for a missing
PS5 step.

### Sign-in leads pairing, and a focus bug that took three tries (2026-09-22 to 09-23)

Discovery now leads the pairing flow, closing the item the previous session left open. The flow starts at
`Find`, the family is derived from the console that answered, and the family question survives only on the
two paths that genuinely cannot answer it — a typed address, and a scan that found nothing.

**The design document was wrong about which route is lazier, and the wording had been repeating it.**
`docs/design.md` had the code route leading when nobody is signed in, on the grounds that it "needs nothing
the player does not already have". That is false. The code route needs the player at the console, through its
menus, reading an eight-digit code, *and* holding the numeric PSN account id — which almost nobody knows, and
which the app's own caption sent them to a third-party lookup tool to find. Signing in needs a password they
already have.

So sign-in leads and the code form waits to be asked for. The link to it sits alongside, unexplained and
unweighted, because somebody who would rather not connect an account is making a trade they are entitled to
make. The local route stays a first-class path; it stopped being the *default* one.

Two smaller things fell out of testing that by hand. The invitation was telling the same story twice in two
voices — an `InfoBar` above the step and the account-id caption below it — and the `InfoBar` promised "you
won't need the code" directly above a box asking for a code, which is the exact contradiction `design.md`
records the step as having opened with once before. And accepting the invitation opened Settings scrolled to
the top with the resolution dropdown focused, the account card being near the bottom; `IShellNavigator` now
carries a `SettingsDestination`, and the page answers `IInitialFocusTarget` rather than trying to move focus
in `Loaded`, which is too early — the shell seeds focus at Low priority *after* that.

**Then the sign-in box would not hold focus, and finding out why took three commits and a log.**

Clicking into the PSN password field deselected it instantly. A `WebView2` is a native child HWND: when its
HTML content has focus, Win32 focus is inside that window and XAML focus is *nowhere*, so
`FocusManager.GetFocusedElement` returns null. `FocusPilot.NeedsFocusSeed` reads null as "nothing has focus",
and the shell put focus back into the dialog — on every click.

The first fix guarded `SeedFocusIfNothingHasIt`. Still dropped focus: `FocusWatchdog` asked
`NeedsFocusSeed` itself and called `FocusFirstContentElement` directly, so it never saw that guard. The second
fix moved the check to `FocusFirstContentElement`, where all six seeding paths converge — window activation,
navigation, chrome scope activation, region cycling, a pad direction with nothing focused, and the watchdog.
**Guarding callers one at a time is how one gets missed, and focusing the page behind a modal is wrong on all
six paths regardless of what the modal contains.** `ModalHostTests` now asserts the guard is the first
statement in that method and that `NeedsFocusSeed` is asked exactly once; both halves were checked by
breaking them.

The third commit is the one worth keeping. Two fixes had been aimed by reasoning about the symptom, and a
symptom seen by hand does not say whose call stack it came from — so `RIPCORD_TRACE_FOCUS=1` now writes every
focus move, with the frames that caused it, to `state/focus-trace.log`. A move our code made lists Ripcord
frames; a move the platform made reads `PLATFORM ONLY`. It logs element type and `x:Name` only, never `Text`
and never a web view source, because the surface it exists for is a password box.

It found its own bug first: every frame in the process sits under `Program.Main`, so the blame column counted
that and reported platform-dispatched mouse clicks as ours. The entry point and bootstrap no longer count.

The trace then settled it. A complete sign-in — email, password, submit, PSN's redirect chain — ran ninety
seconds with XAML focus resting on the `WebView2` the whole time and not one focus event in between. The only
move logged was the dialog tearing down at the end, `PLATFORM ONLY`, which is correct. The account tier has
now been driven end to end through the app's own UI by a person, rather than through `ProtocolLab`.

The tracer stays. This repo has found focus bugs by hand five or six times now, and the cost of leaving an
env-gated trace in the tree is one unused class.

### The second design review, built (2026-09-20 to 09-22)

A second review of `feat/app-design-direction` landed as a written handoff, and most of it is now in the
tree. The reasoning lives in `docs/history/design-review-2026-09-21.md`; what follows is what changed and the three
things the work found that nobody was looking for.

**The console card stopped being two cards.** The one-console hero had its own markup and its own
`RenderHero()`, and the two copies drifted three ways in a single release: the hero could not show the
"checking" spinner, its overflow button sat under the touch minimum, and changes made to the grid card were
routinely not made to it. Every fact `RenderHero()` set by hand was already on `ConsoleCardState` — the hero
needed code-behind only because it was not inside an items control. It is now a hero-sized cell in the same
`GridView`, which deleted ~115 lines and made divergence unrepresentable rather than discouraged. A test
counts `PlayWedge` declarations in the page, because a second copy of the card has to draw one.

**The wedge stopped being inert.** It was the loudest element in the app and answered nothing — no hover, no
press, no pressed state anywhere on the primary action of the product. Hover, press and focus are now three
different kinds of mark: a wash, a brighter bleed, and the system focus ring, all suppressed in high
contrast where the shape already carries the meaning.

**Ripcord can be launched at a console.** `--play "Living room PS5"` and `--play-last`, parsed in
`Ripcord.Core` with thirteen tests, plus a desktop-shortcut writer and a jump list guarded on package
identity. The fastest path to a game was launch, home, press A; the audience for this launches from Steam,
from a handheld launcher, from a pinned icon, and none of those could say which console until the executable
took an argument saying so.

**Three faults found in passing, and the first one is the instructive one.**

The touch shelf bound `RowDefinition.Height` to an `x:Double` token where the property is a `GridLength`.
XAML does not convert — it throws when the page *loads*, which for a stream page means when somebody starts
a stream. It built clean, no test could reach it, and the first thing ever to open a session page was the
launch argument added three commits later. That is the second token type-mismatch on this branch invisible
to the build; the first was `FocusVisualPrimaryThickness`. **A token bound to a property of a different type
is a page that opens to nothing, and nothing catches it but opening the page.**

The pairing celebration's primary action read `"Save & connect"` from a literal in code-behind, past the
string catalogue, on a step where the record is already on disk. And focus landed on the name box, which
opens a soft keyboard on a handheld — so the celebration arrived with half the screen covered, for a field
nobody has to fill in.

**What was not done at the time.** The review asked for discovery to lead the pairing flow, with the family
question demoted to the manual and not-found paths. That was left open here because it is a state-machine
change to `AddConsoleFlow` — the initial step, a heading that names a family it would not yet know, deriving
the family from the picked console, the no-results fallback — with twenty-seven tests calling
`SelectFamilyAsync` directly and forty-seven reaching it through helpers. It got its own sitting and landed
the next day; see the section above.

### A lost probe no longer subtracts a capability (2026-09-19)

Reported from the ARM64 test machine: the console list said the console could not be reached, though it was
powered on for the whole session. Closing the app and picking the console *while the status still read
"detecting"* connected first time.

That workaround named the mechanism exactly, and both halves of it were wrong.

**One datagram was the defect.** `HalyardReachabilityProbe` sent a single SRCH and waited one second. UDP does
not retransmit, the console was across a VLAN boundary on a 2.4 GHz link, and 802.11's own retry can outlast
the window — so one lost packet, entirely unremarkable on that path, became a verdict. The probe's comment
argued the short wait well ("a console that has not answered in a second is not going to look any more online
in three") and it is true of a console that is *off*; it is not true of a packet that was dropped. The fix is
therefore retries, not a longer wait: three chances at a second each rather than one chance at three.
`ConsoleReachabilityMonitor` owns the retry, not the probe, because the seam is deliberately dumb and
judgement belongs where it can be tested without opening a socket. Only silence is retried — an answer of
either kind is ground truth and is taken immediately, so a console that is there still costs one datagram.

**And silence was taking the Play button away.** `ConsoleCardState.CanConnect` was false for `Offline`, which
the front end wired to `IsEnabled`. But *silence is the only route to `Offline`* — there is no reply that
means "I am switched off" — so the state was never knowledge, and a state that is never knowledge must not
remove an ability. The user was let through only because the wrong verdict had not arrived yet, which is an
accident, not a design.

The property is now `IsReachable` and is presentation-only: it dims the action so the card admits it could not
reach the console, and nothing more. Pressing it produces a connect attempt that can explain what went wrong,
which is strictly more useful than a control that does nothing. The old name was load-bearing in the lie —
anything called `CanConnect` invites exactly the binding it got.

**The general rule this is an instance of, worth stating once:** a probe's failure to answer is evidence about
the probe as much as about the thing probed. It may change what a surface *says*; it should not change what a
surface *permits*. The existing relocate and account-fallback ladder was already built on that principle — it
exists precisely so that silence gets interrogated rather than believed — and this closes the one rung that
still treated a non-answer as a fact.

### The receive-queue threshold was never the problem (2026-09-19)

Four ARM64 sessions, ~2100 live samples, and the answer to "is 16 right on this hardware" turned out to be
that the question was wrong. `ReceiveQueueBusyDepth` is no longer a discriminator; `PresentedShareBusyRatio`
is.

**What it was for.** Loss is the most impactful thing the health assessor can report, and the same loss
figure means two opposite things: the network is dropping packets, or this device cannot keep up and is
shedding. The advice diverges completely — move closer to the router, versus lower the resolution — so
something has to split them. Receive-queue depth was that something, on the reasoning that a queue backing
up means our own processing is behind.

**What the measurements said.** Run A put the client on a 2.4 GHz VLAN; run B pointed decode at the
Microsoft Basic Render Driver, which took the readback path at 8 ms RTT. Across both:

- **Every** sample carrying loss ≥ 2% read a receive queue of exactly 0 — including the device-starved
  samples presenting 0 fps out of 61 decoded. The verdict shown was "Losing packets on the network", on a
  flawless link.
- **Every** excursion above 16 in the lossy run sat on a sample with exactly 0.00 loss.
- The reading is an instantaneous depth sampled at 2 Hz against frame-sized arrival bursts: 0 → 34 → 0
  inside two seconds, 17 excursions of which 15 were a single sample, peaking at 266 during a stall whose
  neighbouring samples both read 0.

So it was not mistuned. No threshold survives a signal that spikes to 266 and returns to 0 between samples,
which is why raising 16 would have bought nothing.

**The obvious alternative was tested and failed.** Requiring the decode queue to agree would have suppressed
every false reading — and would also have made the branch unfireable: the decode queue never reached 16 in
either run (max 10 and 9) while the receive queue reached 266. Run B was taken specifically to answer that
question, and the answer is no. Worth recording as a case where the cheap fix was checked rather than
adopted.

**What replaced it.** Ask whether we are presenting what we decode. If the network is the bottleneck the
frames never arrive, so decode and present fall together and the ratio stays near 1; if the device is, they
arrive and decode fine and never reach the screen. The six loss-carrying samples sat at 0.00–0.11 against a
session median of 0.87–0.93. The threshold is 0.5 because that is the middle of the gap, not because it fit.

**Two further faults the traces exposed, both found by the data disagreeing with itself.**

The health column was lagged one row: the trace sample read `_diagnostics.HealthLevel` before the `Mutate`
that recomposed it, so every row carried the verdict belonging to the sample half a second earlier. Nothing
on screen was ever wrong — the panel always showed the fresh value — but every correlation drawn between the
health column and any other column in its own row was silently off by one. Found by noticing a row that
logged 11.48% loss and read `Info`, which that row's own numbers cannot produce.

And the readback note outranked the frame-rate check, so a stream presenting 4 fps out of 60 decoded was
told "Hardware decode active (with a memory copy). This is fine." 16–17% of past-startup samples in both
device-starved runs took a Healthy/Info verdict while presenting under 45 fps.

**The instrument needed fixing before it could be trusted.** The first traces recorded an empty `adapter:`
line, because the preamble was written at the top of the connect and the adapter is not resolved until the
decode pipeline initialises on the first frame. On a run whose entire subject is which GPU is in use, that
is the one field that mattered.

**What is still owed.** The device-starved half is measured sample-for-sample; the network half is reasoned.
Run A's traces were deleted before the presented/decoded ratio was computed from them, so the claim that the
ratio stays near 1 under pure network loss rests on the mechanism rather than on those files. It does not
change the decision — the old discriminator falls on its own evidence — but the confirmation is outstanding
and the next naturally lossy session closes it.

### Removed — Ripcord's own text scaling (2026-09-19)

`LargeUiScale`, `UiScale` and `AppScale` are gone: the app-level "larger text and controls" switch, the
portable policy that decided what it was worth, and the front end that wrote scaled sizes into the WinUI
resources before the first window existed. With them went `UiScaleTests`, the Accessibility settings section
that held the switch, and the persisted `RipcordSettings.LargeUiScale`.

**This reverses a decision, and the reasoning is the point.** The feature had been argued for twice: the
re-imagining plan called the inert toggle "a broken promise", and the 1.0 scope listed wiring it as in-scope
work. Both were right that a switch which does nothing is worse than no switch. Neither asked whether the
switch should exist.

The position that settles it: **an app should be a good citizen of the desktop environment it runs in.**
Text size is something the user has already told Windows, in one place, for everything they run. A second
control inside Ripcord competes with that answer, asks them to solve the same problem twice, and is the kind
of feature that looks like care and behaves like another setting to get wrong. The one place Ripcord is
deliberately *more* than a good citizen is controller input — because nothing in the desktop environment
does that for it.

**Three things fall out, and all three are simplifications.**

The unverified premise underneath the feature stops mattering. `UiScale.AppliesOsTextScaleItself` was a
constant documenting a disagreement — Microsoft's text-scaling documentation says WinUI honours
`UISettings.TextScaleFactor` with no work from the app; the re-imagining plan asserted the opposite and said
in italics to verify it before building on it. It was never verified, and being wrong meant a user at 150%
rendering at 225%. Nothing multiplies anything now, so there is no premise left to be wrong about.

The console card's fixed `ItemsWrapGrid.ItemHeight` stops blocking the card redesign. It was recorded as
incompatible with the planned scaling, but the incompatibility was ours: the cell only had to grow because
the app was growing the text inside it. The note stays in the roadmap, struck through, because the reasoning
still applies if the *platform* grows that text on its own.

And one of the four priced items from the design review is closed by deletion rather than by work — which
is the cheapest way an open question ever closes.

**What Ripcord still owes the environment:** theme, accent, high contrast, transparency, reduced motion, and
whatever the platform does with text scale. Those are all read and acted on already (`AppEffects`,
`AppMotion`). Removing a competing control is not the same as ignoring the ones that remain, and it would be
a regression to read it that way.

**Worth knowing for anyone re-reading the removed code:** `AppScale` carried a genuine platform finding that
is not written down anywhere else. WinUI's stock text styles resolve their size through `StaticResource`, not
`ThemeResource`, and `XamlControlsResources` *defines* those keys itself — so a reference inside it resolves
locally and never escalates to `Application.Resources`. Overriding `BodyTextBlockFontSize` at app level
therefore changes nothing at all, which is exactly the mechanism the re-imagining plan proposed. Control-
internal text is the opposite case: `ControlContentThemeFontSize` is a `ThemeResource` and does honour an
app-level override. Anyone who tries to scale WinUI text in future will meet both halves of that, and the
file that recorded them is in the history of this branch.

> **↻ RESUME HERE (2026-09-05 — VIDEO OVER THE INTERNET. The account route works off-network.)**
>
> Client on a phone hotspot, console on a different network, both behind NAT, no port forwarding, direct
> peer to peer:
>
> _Public IP addresses throughout this file are redacted to RFC 5737 documentation ranges
> (192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24). Private RFC 1918 addresses are as captured._
>
> ```
> our reflexive address is 198.51.100.55:3513   (control leg, local port 65004)
> reaching the console at 203.0.113.180:9303      (its STATIC candidate)
> media reflexive address is 198.51.100.55:3518 (A/V leg, local port 61613)
> media prelude established with 203.0.113.180:9297
> VIDEO CONFIRMED: 591 frames (60 fps steady), 944 KiB; audio 1003 frames
> ```
>
> Indistinguishable from the same-LAN numbers. This is the feature's actual premise finally met — "web/cloud
> play" means reaching the console from anywhere, and it now does.
>
> **What was missing.** A peer behind NAT cannot be reached at its own address, and we offered only our local
> one — so a distant console had nowhere to send. Our Init left every five seconds and nothing came back;
> neither side could open the path, not because either refused but because neither had been told where the
> other was. Found by capturing an off-network attempt (seven Inits out, zero packets in) and then finding
> the vendor's own answer in our `app-startup-checking-nat` capture: **classic STUN**, three Binding Requests
> from a fixed local port to two servers on 3478/3479 — the RFC 3489 NAT-classification pattern — with the
> reflexive address in `XOR-MAPPED-ADDRESS`.
>
> **Two things worth remembering about the fix.** The port matters more than the address: a NAT maps per
> source port, so a discovered mapping is only good for the port it was asked about, and that same port must
> then carry the traffic. And **both legs need it separately** — the control association and the A/V
> connection are different connections on different ports, and doing only the first left the control plane
> working off-network while the media prelude went unanswered.
>
> **Open (2026-09-06) — a typed address can never be followed.** `UseTypedAddress` sets no `HostId`, so a
> console paired by hand-typed address has no stable identity and cannot be relocated after a DHCP lease
> change; it is the one pairing that still breaks. The fix is available and small: a unicast SRCH probe to the
> typed address returns the same `host-id` a broadcast would, so a typed address could adopt the console's
> real identity at pairing time and become followable like any other. Needs a seam that probes one address and
> returns a `DiscoveredConsole` — today's reachability probe returns only `bool?`.
>
> **Still open, after a pass through the list (2026-09-05):**
>
> 1. **DONE — the app can now use this route.** `IStreamingSessionSource` chooses local or account by asking
>    the interface table what is reachable, and says which and why before connecting. `SessionController`'s
>    factory is async (a rendezvous is a cloud round trip, not a socket); `AccountRouteSession` makes the
>    session own the association and cloud session so teardown stays an ordinary dispose; and the streaming
>    page no longer builds the PlayStation session factory itself. Route choice is injectable and tested.
>    **Not yet exercised through the app's own UI** — only unit tests and the harness.
>
> 1b. **Superseded note — the app cannot use this route at all.** Everything above is reachable only from
>    `tools/Ripcord.ProtocolLab`; `HalyardAccountConsoleSession` has exactly one caller and it is the harness.
>    `SessionController` takes a **synchronous** `Func<IStreamingSession>`, while the account route is
>    inherently async (a rendezvous that takes 10–40 s) and hands back extra lifetime — the association and
>    the push channel — that must outlive the handshake and be disposed with it. Wiring it up means an async
>    session seam, somewhere in the UI to choose the route, and that lifetime plumbed through. This is now the
>    largest gap between what works and what a user can do.
> 2. **`0x000d`'s slot semantics — narrowed, not solved.** `+0x10` is **rtt**, derived and solid. The probe
>    reports exactly four quantities (`Senkusha Results - rtt:%d` and `… mtu:%d, bw:%d, loss:%f`), so the
>    other three slots are **mtu, bw and loss in an order that is still `[X]`**. Two constraints recorded in
>    the transport doc narrow it further. Settling it needs the event producers traced through the pump or
>    dynamic analysis — **not** a guess validated by watching the stream work, since the console demonstrably
>    does not check.
> 3. **CORRECTION (same day): a relay does exist, and I said it did not.** `docs/protocol/ps5-wan-relay.md`
>    documents one from a 2026-07-10 WAN capture — 134 MB of media through a single address, on the same
>    ports, with the same framing, `Host:` carrying the relay's address. What I actually established is
>    narrower and still true: **no relay *candidate type* appears in the twelve signalling captures**, only
>    `LOCAL`/`STATIC`/`STUN`. Those reconcile if the relay is handed over *as* the console's ordinary
>    candidate — which the relay doc's own finding supports, since it says the relay is a transparent IP-level
>    forwarder and "only the destination IP changes". If so we may already handle it and have simply never
>    been given one. **`[X]` how a relay address is delivered**, and untested either way.
>
>    Also worth recording so it is not re-derived: our own off-network session was **direct, not relayed**.
>    On the LAN our STUN reflexive came back as `203.0.113.180` — the same address the console advertises as
>    its `STATIC` candidate — so that is the home network's public IP and we hole-punched straight to it.
>
> 3b. **NAT classification — DONE. Candidate types — DONE.** Twelve rendezvous
>    captures contain no relay candidate of any kind; the only types that ever appear are `LOCAL`, `STATIC`
>    and `STUN`. The vendor's answer to a hostile NAT is *more candidates*, not a relay — and we were sending
>    two of the three with one mislabelled. Fixed: `STUN` is the NAT-assigned mapping, `STATIC` is the same
>    public address with our own port (a port-preserving guess), `LOCAL` is the local address; both legs offer
>    all three, deduplicated when a port-preserving NAT makes two of them identical. This does not make a
>    symmetric NAT work — nothing here can — but it removes the case where a second address was available and
>    we were not offering it. Original classification note follows. Two STUN servers on different operators, one source port, mappings
>    compared; a per-destination (symmetric) NAT is now detected and said out loud instead of appearing as
>    thirty seconds of silence. Deliberately detection only: it does not change the `natType` we send,
>    because that field's values are `[X]`. **Relay fallback is still not implemented** — a symmetric NAT is
>    now diagnosed rather than survived.
> 4. **The account route's login submit — DONE, and it found a bug in the waiting.** Watched against a
>    locked console on the LAN: prompt, submit, the console answers. The wait for session-ready was six
>    seconds (from a LAN capture where it took ~2.3 s); on this route it is longer, so a **correct** passcode
>    was reported as rejected — and the console unlocked anyway, which is how it was caught. Now 25 s: telling
>    a user their right passcode was wrong is the worst failure here, and a slow re-prompt on a genuinely
>    wrong one is much the cheaper error. Also retired a claim that was an artefact of not being able to
>    decrypt: the login-result byte was "opaque and different every time" only as *ciphertext*. It reads
>    `0x00` on both accepted logins seen, so whether it is a usable status is `[X]` and open.
> 5. **`0x0016`/`0x0017`/`0x0041` — shapes decoded, meanings still `[X]`.** The receive dispatcher is
>    `FUN_102089b0` (found via the frame receiver's caller, not by hunting case labels — that had returned
>    only noise). Each case states the length it demands and drops anything else: `0x0016` is exactly 2 bytes
>    read as one 16-bit value, `0x0017` is a count byte followed by `count` entries of two big-endian
>    `uint16`, `0x0041` is 8 bytes passed up uninterpreted. `0x0017`'s live payload decodes exactly — count 2,
>    pairs (4, 548) and (85, 4660). What they *mean* is still open, and nothing depends on them.
> 6. **Key frames under motion — DONE, and the answer is "nothing is wrong".** Measured against a game's
>    attract screen rather than a static menu: **1501 frames / 25 s, 60 fps steady, 2.8–7.8 Mbps tracking
>    scene complexity, 2 key frames** (session start and t+8 s). Infrequent IDRs are correct — they are
>    expensive — and the telling part is the *absence* of extra ones, since our demuxer requests a key frame
>    on detected loss. None fired, so the stream is clean rather than starved. The lab's `--watch` now
>    reports per-interval bitrate and key frames, which is what made this legible.
>
> **↻ Previous resume block (2026-09-05 — the account route delivers video on-LAN).**
>
> Watched back to back with `--watch`, counting frames off the neutral observables the app's decode
> pipeline consumes:
>
> | Route | Video | Rate | Bytes | Audio |
> |---|---|---|---|---|
> | LAN | 715 frames / 12s | 60 fps steady | 1259 KiB | 1209 frames |
> | **Account** | **897 frames / 15s** | **60 fps steady** | **1650 KiB** | **1514 frames** |
>
> Indistinguishable. A console reached entirely through the PSN rendezvous — no LAN pairing step — streaming
> H.264 and Opus. That is what the whole account-route effort was for.
>
> **What is left on this route** (none of it blocking):
> 1. **`0x000d`'s slot semantics are `[X]`.** Structure solved from our own binary; the console accepted
>    `[10000, 1454, 0, 0]` first time with two slots zero, which is also what a console that ignores the
>    contents would do. Do not promote to a derivation without evidence the values are read.
> 2. **Location independence is untested.** Everything so far is same-LAN. The route requires a reachable
>    console IP and keys credentials by it; the console's `STATIC` candidate is offered and ignored. See
>    the WAN item below — this is now the biggest remaining gap in the feature's *premise*.
> 3. `0x0016`/`0x0017`/`0x0041` payload meanings remain `[X]` (contents, not encoding).
> 4. Only one key frame arrived in 15s — expected for a static screen, but worth re-checking under motion.
>
> **↻ Previous resume block (2026-09-05 — the account route streams).**
>
> A live `accountconnect` now runs the whole thing: rendezvous, registration, `/sess/init`, `/sess/ctrl`,
> the A/V candidate exchange, the 9297 prelude, senkusha over that socket, protocol version 17, the probe
> report, and the console's stream-ready — then the stream loop. LAN re-verified unaffected.
>
> **The last bug was ours, in the chunk layer, and it was invisible from above.** `Send()` never advanced
> `_sequence`, so every chunk on a connection carried the sequence the console handed us in its accept. The
> console took the first payload on each connection and discarded every one after it as a duplicate —
> exactly as its own acknowledgements had been saying: they kept asking for the next sequence while we kept
> resending the previous. Request/response never noticed, because `rgst`, `init` and `ctrl` each open a
> fresh connection and send exactly one payload on it. What vanished was the persistent control channel that
> follows: the login passcode, every heartbeat reply, every attempt to answer the console.
>
> **How it was found, because the method is the point.** Three plausible theories (wrong counter, wrong key,
> route-specific crypto) all fitted the evidence and all were wrong. The question that broke it open was
> *"is our encryption wrong, or is the console not reading us at all?"* — answerable because `0x0910` is the
> one client frame with a guaranteed reply. The console echoed it on LAN and ignored it on the rendezvous
> route, which localised the fault to the transport rather than the cipher; the capture then showed every one
> of our data chunks carrying the same sequence number. **Two symptoms that looked route-specific were one
> bug, and neither was crypto:** the login submit LAN accepted and this route ignored, and the keyless
> `SESSION_REPLY` — the console will not arm its stream service until the client reports its probe results,
> and that report was among the dropped frames.
>
> **Still open, and now the interesting part:**
> 1. **`0x000d`'s slot semantics are `[X]`.** Structure solved from our own binary (four `uint32` BE, slot
>    order `+4,+8,+0xc,+0x10`, `+0x10` a millisecond time). The console accepted `[10000, 1454, 0, 0]` first
>    time with two slots zero — which is also what a console that ignores the contents would do. Do not
>    promote to a derivation without evidence the values are read.
> 2. **Watch actual video over this route.** "Stream loop running" is the handshake, not pixels.
> 3. `0x0016`/`0x0017`/`0x0041` payload meanings remain `[X]` (contents, not encoding — see the transport doc).
>
> **↻ Previous resume block (2026-09-04 — the A/V leg connects; one control frame is what's left).**
>
> A live `accountconnect` now negotiates the A/V connection, preludes it, probes it with senkusha,
> negotiates a protocol version on it and gets the console to answer **every** one. The Takion handshake
> completes on 9297. What it does not get is a session: the `SESSION_REPLY` comes back carrying no ECDH
> material at all, which surfaces as `server ecdhSignature verification failed`.
>
> **Four things were wrong and are fixed.** In the order they were found:
> 1. `SendOfferAsync` hard-coded `sid=1`. Harmless while a session offered only its control connection;
>    once the A/V leg was added both claimed stream 1 and the console's second connection collided with its
>    first. **The console takes our id for a leg from the OFFER, not the ACCEPT** — setting it in the ACCEPT
>    (which we already did) changed nothing. This was the one that got the console to answer Takion at all.
> 2. `RP-ConPath` was the constant `1`. The captured client sends **3** on this route, and the console runs a
>    different bring-up for each.
> 3. The senkusha probe opened a bare socket to :9297, which on this route answers nobody who has not
>    preluded there. It now runs as a first Takion association **on the negotiated A/V socket**, exactly as
>    the captured client does, and the console echoes every probe.
> 4. The stream association never sent a version request at all, so **no version was ever agreed** on it (the
>    console sent no ack, because nothing asked it to) and the `SESSION_REPLY` came back with no key. We now
>    offer `9,10,11,13,14,15,16,17` and are answered **17**. Note this was *not* the fix either — the reply is
>    still keyless — but the omission was real and the exchange now matches the capture exactly.
>
> **The remaining gap, and it is well defined.** After the probe the captured client sends control frame
> **`0x000d` (16 bytes, encrypted)**; the console answers `0x0010` (8 bytes) and then sends **`0x0034`**
> ("stream ready"), and only then does the client open the stream association. We send no `0x000d`, and
> `0x0034` never arrives — confirmed by waiting ten seconds for it. The LAN route needs none of this, which
> is why this never showed up before.
>
> So: **derive `0x000d`'s 16-byte plaintext.** [X] entirely. What is known: it is client→console, always 16
> bytes on both routes, sent 1–2 s after the probe finishes, and its first three bytes are echoed in the
> console's later `0x8910` reply (`<redacted>`/`<redacted>`/`<redacted>` in cap63/64/65). Its position suggests it
> reports what the probe measured. Do not guess it into the code — mark and derive.
>
> **↻ Previous resume block (2026-09-04, the account route's control plane completes).**
>
> A live `accountconnect` now runs the whole control plane over 9303 -- **`/sess/rgst`, `/sess/init`,
> `/sess/ctrl`, and the persistent control frames** -- and reaches the Takion stream handshake. The console
> shows its "remote play started" and disconnect notifications, which it never did before, and consecutive
> runs no longer strand it.
>
> **What `80108b13` was.** The console publishes a registration seed (`customData1`) on *every*
> account-route session, connects included, and both captures show `rgst`, `init` and `ctrl` over a single
> association. **Registration is part of each session on this route, not a one-time pairing** -- an
> association that has never registered is one `/sess/init` will not serve. `ConnectAsync` now registers over
> the very association the session then runs on.
>
> **Current failure, and it is the expected next milestone:**
> `Takion handshake: no INIT_ACK from the console`. The A/V leg is still pointed at the LAN default
> (console:9296). On this route it belongs on the **second negotiated connection to console port 9297** --
> the one the captures show being negotiated with its own `sid` right after the control one. Building that is
> the next task: run a second candidate exchange, open a second association to 9297, and hand it to the
> Takion stream instead of the UDP socket.
>
> **Two red herrings, recorded so they are not re-chased:** the `Host` padding / `Rp-Version` spelling made no
> difference (the console accepts either), and a duplicate `Content-Length` -- briefly introduced while
> chasing this -- did cause a 403 of its own. Deleting the cloud session is not permitted (PSN answers 405).
>
> **Live-testing note:** the "console never joined / Remote Play in use with no banner" state that cost many
> runs was a *half-open session* -- our attempt failed after the console joined, leaving it in a session
> nobody was in. It needed a reboot. Now that sessions complete, it clears itself.
>
> **↻ Previous resume block (2026-09-04, `80108b13` is route-specific).**
>
> Run back to back on a healthy console with the same stored pairing record:
> **LAN `/sess/init` accepted -- and the whole handshake then succeeded (`handshake accepted, stream loop
> running`)** -- while the **account route's `/sess/init` returned 403 / 80108b13**. So the refusal is
> route-specific, and the 9303 transport is not at fault: the connection opens, the request is delivered, the
> console reads it and rejects its content.
>
> Also worth noting: that is the **first full LAN session handshake using a pairing record obtained purely
> over the account route.** Previous runs stopped at the console's sign-in gate; an unlocked console does not
> raise it.
>
> **Landed but UNTESTED live:** the last two differences from the captured vendor `/sess/init` are gone --
> `Host` octets right-aligned in three columns, and `Rp-Version` (not `RP-Version`) on init only. The console
> stopped joining cloud sessions before these could be tried, so **do not treat them as a fix**; re-run
> `accountconnect` and see whether `80108b13` moves.
>
> **If it does not move**, the request is then byte-identical to a captured working one except for the
> registkey and address, and the cause is elsewhere -- most likely something about the cloud session's state
> that `/sess/init` validates on this route. `RP-ConPath: 3` (we send `1`) is still the untried candidate, but
> it lives on `/sess/ctrl`, which no run has reached on this route.
>
> **Two console-state traps that cost several runs:**
> 1. **A successful LAN `connect` blocks the account route afterwards** -- the harness leaves the stream loop
>    running and exits without a clean disconnect, so the console holds a Remote Play session and then refuses
>    to join a cloud one. Worth making `connect` end its session cleanly before the next live pass.
> 2. **Cloud wake is unreliable on this console** -- `cloudwake` accepted and `canWake=True`, yet it stayed
>    asleep across six polls and neither `accountpair` nor `accountconnect` could wake it, having done so
>    repeatedly earlier the same day. Rest-mode settings are unchanged and supported. Suspect power state
>    before protocol whenever a console will not join.
>
> **↻ Previous resume block (2026-09-04, a SESSION opens over 9303).**
>
> `accountconnect <ip> <duid>` runs it end to end. The chunk connection opens over 9303, `/sess/init` is
> delivered on it, and the console answers with HTTP. **The session transport is done.** The refusal code is
> now surfaced (it used to be discarded): `403 / RP-Application-Reason 80108b13`.
>
> **Start here, on a freshly power-cycled console, in this order:**
> 1. one LAN `connect <console-ip>` -- expect `/sess/init` accepted (it was, earlier, with this same record);
> 2. one `accountconnect <console-ip> <duid>`.
>
> If LAN passes and the account route still returns `80108b13`, the refusal is route-specific. **That A/B
> could not be completed today**: by the end the console was refusing TCP 9295 too while still reporting
> `awake=True`, so "the account route is refused" and "this console is refusing everything" are not yet
> distinguishable. The vendor client has no handler for `80108b13`, so the binary cannot name it either.
>
> **If it is route-specific**, the header diff against the captured vendor request is the place to look. The
> two candidates left, both recorded in the captures-folder log: the space-padded `Host` (`%3d` octets), and
> **`RP-ConPath: 3`** on `/sess/ctrl` where the LAN path sends `1` -- that reads as a direct-vs-rendezvous
> discriminator and is worth trying as soon as a run reaches `/sess/ctrl`. `Content-Length: 0` was missing and
> is now sent.
>
> **Live-testing note:** the console stopped joining cloud sessions after ~a dozen attempts in quick
> succession, and later refused TCP 9295 while reporting `awake=True`; it recovered on its own after a few
> minutes. Space the runs out, and suspect console state before protocol when refusal behaviour changes
> suddenly.
>
> **↻ Previous resume block (2026-09-04, the 9303 session transport WORKS live).**
>
> `accountconnect <ip> <duid>` runs the whole thing against hardware. Live result: the rendezvous completes,
> the prelude establishes, **the chunk connection opens over 9303, `/sess/init` is delivered on it, and the
> console answers with HTTP.** The transport is done. It answers **403**, which is now a request-content
> question rather than a transport one.
>
> **Next, and it is cheap:** re-run `accountconnect` and read the `RP-Application-Reason` -- the session path
> now surfaces it (it used to discard it, which cost a session of chasing the wrong cause on the registration
> path). The captured vendor `/sess/init` over 9303 is:
>
> ```
> GET /sie/ps5/rp/sess/init HTTP/1.1
> Host: 203.  0.113. 45:9303        <- space-padded octets, %3d style, and port 9303 (a documentation
>                                      address here; the capture had the console's public one)
> User-Agent: remoteplay Windows
> Connection: close
> Content-Length: 0                 <- we may omit this on a GET
> RP-Registkey: <hex>
> Rp-Version: 1.0                   <- note the lowercase 'p'
> ```
>
> Our header set already matches except possibly `Content-Length: 0` and the `Host` formatting; the LAN path
> is accepted with an unpadded Host, so padding is probably not it. Diff ours against this once the reason
> code is in hand.
>
> **Two lifetime bugs were found by running it**, neither of which unit tests would have caught, and both are
> fixed: the rendezvous used to leave the cloud session as soon as the association opened (right for pairing,
> fatal for a connect -- the console tears the association down with the session), and it unsubscribed its
> signaling handlers on the way out, so after a connect handed off nothing acknowledged the console and it
> TERMINATE-d. Both now live as long as the session.
>
> **Live-testing note:** the console stopped joining sessions after a dozen or so attempts in quick
> succession, while still reporting `awake=True`. It needs a rest (or a power cycle) rather than more
> hammering; that is not a protocol failure.
>
> **↻ Previous resume block (2026-09-04, the account route can now CONNECT).**
>
> `HalyardAccountPairing.ConnectAsync` runs the same rendezvous as pairing and hands back the **live
> association** instead of a pairing record. `PairAsync`'s body became a shared `RunAsync`; the two differ in
> three parameters (what builds the association, what to do once it is open, whether the seed is required).
> A connect does not wait for the seed -- it still sends `data1`/`data2` in the command, as the vendor's
> client does on both routes, but it holds a pairing record already.
>
> `HalyardDatagramSessionControlChannel` implements `IHalyardControlChannel` over that association, and
> `HalyardSessionFactory.Create` takes a control channel, so the session runs unchanged above it.
>
> **Verified after the refactor:** account pairing still completes end to end against hardware. That is the
> check that matters for a change to this flow -- the unit tests passing was necessary but not sufficient.
>
> **What remains for an account-route session:**
> 1. A composition that calls `ConnectAsync`, wraps the returned channel in
>    `HalyardDatagramSessionControlChannel`, and passes it to `HalyardSessionFactory.Create` along with the
>    stored pairing record. Roughly what `HalyardAccountConsolePairing` does for pairing, on the connect side.
> 2. A harness command (`accountconnect <ip> <duid>`) to drive it, so it can be run against hardware.
> 3. Then the live run -- and note `/sess/init` needs the console's `RP-Registkey`, which the credential store
>    already has after `accountpair`.
>
> After that, the second negotiated connection (console port 9297) is the A/V path.
>
> **↻ Previous resume block (2026-09-04, the 9303 SESSION transport is built).**
>
> `HalyardDatagramSessionControlChannel` implements `IHalyardControlChannel` over the 9303 association, so
> `/sess/init`, `/sess/ctrl` and the persistent control frames can all ride the account route.
> `HalyardSessionFactory.Create` now takes a control channel, so a session can be built over it. Unit-tested
> against a scripted console that closes each connection the way a real one does.
>
> **Two connection-lifecycle bugs came out of building it**, both of which would have bitten on the wire:
> opening a connection refused unless the association was `Established`, but the peer's teardown of the
> *previous* connection is usually still in flight -- so the next request went down a closing connection and
> read that teardown as its answer; and the wait for a connection to open tested for "no longer Established",
> which a stale teardown satisfies. Opening a connection now says nothing about the previous one, and the wait
> is for `Connected`.
>
> **What remains is composition, not protocol.** Nothing yet builds an account-route *connect* (as opposed to
> *pair*): that needs the cloud rendezvous run to the point where the association is established -- session,
> command, OFFER/ACCEPT, prelude, exactly as `HalyardAccountPairing` already does -- and then the established
> `HalyardDatagramControlChannel` handed to the session factory instead of being used for one registration
> exchange. The pieces all exist; what is missing is the flow that puts them together, plus a harness command
> to drive it.
>
> After that, the second negotiated connection (console port 9297) is the A/V path.
>
> **↻ Previous resume block (2026-09-04, ACCOUNT PAIRING WORKS, AND ITS RECORD IS CONFIRMED GOOD).**
>
> Account pairing completes, and the record it produces was then verified against the console over the LAN
> session path: `/sess/init` accepted the `RP-Registkey` and `/sess/ctrl` accepted the `RP-Auth` MAC derived
> from the record's companion. The run stops at the console's own sign-in gate (a locked user), which
> `connect --passcode=` supplies. That is the end-to-end proof the account route yields a genuine pairing,
> not just a 200 from `/sess/rgst`.
>
> The harness needed three fixes before that could even be measured, all now landed: `accountpair` persists
> the record through the app's own credential store, `connect` builds the session through
> `HalyardSessionFactory.CreateDefault` (real crypto + the same store) instead of a null store and the
> passthrough stub, and `connect` takes a login passcode.
>
> Live-testing note: the console drops back to rest soon after the pairing session ends, and a cold TCP 9295
> connect is then refused -- which looks exactly like a rejected pairing but is not. `cloudwake` plus a
> discovery poll brings it back.
>
> **Next:** `/sess/init` and `/sess/ctrl` over the **9303** transport, so the account route can run a session
> without needing LAN TCP 9295 at all. The seam is `IHalyardControlChannel` (ConnectAsync / SendRequestAsync /
> Send+ReadCtrlMessage), and the captured client opens two further chunk connections on the same association
> for exactly these two requests, then keeps the ctrl one for the persistent binary frames. After that, the
> second negotiated connection to console port 9297 is the A/V path.
>
> **↻ Previous resume block (2026-09-04, ACCOUNT PAIRING WORKS END TO END).**
>
> `accountpair` against PS5-<redacted> completes: seed delivered over the cloud, 9303 control transport, chunk
> handshake, `POST /sess/rgst`, a 276-byte response, a valid 34-byte pairing record stored as the console's
> credential. **The account ("web"/no-PIN) route is done.**
>
> The last blocker was sixteen bytes, found by static analysis of the client's request builder. It branches on
> whether the transport key slot is already populated -- the PIN route leaves it empty and derives a key from
> the passcode; the account route supplies `seed XOR registrationTable[selector]` up front. The two branches
> use the same selectors, the same context offsets and the same two tables, but **not the same transform**:
>
> ```
> PIN     : wrapped[i] = (material[i] ^ table[i]) - 0x2d + i
> account : wrapped[i] = ((material[i] - i) + 0x2b) ^ table[i]
> ```
>
> We used the PIN form on both, so the console recovered a material we never used, derived a different field
> IV, and read garbage where `Client-Type: ` sits -- refusing an otherwise byte-perfect request with
> `403 / 80108b09`. `WrapAccountMaterial`/`UnwrapAccountMaterial` now sit alongside the PIN pair, with a test
> asserting the two disagree so they cannot be quietly unified later.
>
> Also confirmed along the way: our four bundled field context keys are exactly the four the client selects
> between at runtime, and the registration and material-wrap tables lifted from the binary are byte-identical
> to the bundled ones.
>
> **Next:** the account route now yields a pairing record, so the natural follow-on is the session it unlocks
> -- `/sess/init` and `/sess/ctrl` over the same 9303 transport (the captured client opens two further chunk
> connections for exactly that), and then the second negotiated connection to console port 9297, which is the
> A/V path.
>
> **↻ Previous resume block (2026-09-04, transport solved; the 403 is SIXTEEN BYTES).**
>
> The account route's registration payload is almost entirely right. **Confirmed against three captured
> sessions, end to end from the cloud-delivered seed:** the transport key `key' = seed XOR
> registrationTable[context[0x18d] & 0x1f]` is correct, and so is the seed delivery — the captured request
> field decrypts to exactly `Client-Type: <ClientTypeHex>` from offset 16 onward. Previously this was only
> asserted; `LiveAccountKeyPathVectorTests` now pins it, along with `RecoverMaterial` against the PIN vectors
> that carry the material explicitly (never tested before).
>
> **The whole remaining bug is the field IV.** Exactly bytes 0..15 fail and nothing after them, which in
> AES-128-CFB128 means the key is right and the IV is wrong. The IV the sender used is now known *exactly*
> for three sessions, solved from `C0 = P0 XOR E_K(IV)` with `P0` known; the values are in
> `docs/protocol/captures/account_key_path_vectors.json` as `solvedFieldIv`. So we encrypt our first block
> under an IV the console does not expect, it reads garbage where `Client-Type: ` should be, and refuses with
> `403 / 80108b09`.
>
> **Do not redo the blind search.** Several hundred thousand candidates were checked against all three
> sessions and ruled out: HMAC-SHA256/1/512 under all four bundled context keys over {wrapped material, seed,
> data1, data2, derived key, raw table entry, concatenations} with counters to 4095 (100,000 for the
> material); every 16-byte window of the 480-byte context; the IV stored verbatim in the context; and all 32
> wrap-table entries under every bias/index-sign/half-order variant. The full list is in the captures-folder log.
> **Next step is static analysis of the client's account-request builder, with those three IVs as
> known-answer targets.**
>
> Also fixed: `nopin_registration_vectors.json`'s ps5 vector was misaligned by 10 bytes (it began at a 9303
> chunk prefix — cap63 splits the rgst request into a headers chunk and a body chunk). Re-extracted
> chunk-aligned. The tests over it still pass and were never invalidated, but one was vacuous.
>
> **↻ Previous resume block (2026-09-04, THE ACCOUNT ROUTE'S TRANSPORT IS SOLVED).**
>
> A live run against `PS5-<redacted>` now completes the entire 9303 exchange: prelude, hello, **the console's
> cookie**, echo, accept, `POST /sie/ps5/rp/sess/rgst` delivered over 9303, and a real HTTP response back.
> The console's `TERMINATE` is gone. This is the first time the console has ever answered us at the chunk
> layer.
>
> **Registration is still refused: HTTP 403, `RP-Application-Reason 80108b09`.** That is now a
> *registration-payload* problem behind a working transport, not a transport problem. The HTTP request is
> structurally identical to the vendor's — same headers in the same order, same 587-byte body length — so what
> is wrong is inside the encrypted body, i.e. the seed/key derivation. `80108b09` is not a generic refusal:
> `nopin_response_decomp.c` gives it a dedicated branch that re-attempts with a specific parameter, where
> `80108b03`-`08` all collapse to one error. The old wrong-transport code was `80108bff`. **Next thread: the
> registration payload crypto.**
>
> **The three bugs that were in the way**, all found by diffing against `ps-rendezvous/*.flows` (mitmproxy
> dumps that DO contain the client's own outbound signaling — an earlier resume block wrongly said no such
> capture existed):
> 1. We never acked the console's ACCEPT. Five vendor captures ack every inbound message; we acked only the
>    OFFER, so the console waited and gave up.
> 2. We could not parse the console's ACCEPT at all — it carries the vendor's malformed `"localPeerAddr":,`
>    and `JsonDocument` threw, so the frame was silently discarded. We *emit* that malformation ourselves.
> 3. The hello echo returned the whole cookie body instead of the body minus its 8-byte header, making a
>    64-byte echo where the vendor sends 56.
>
> **Searching lesson worth keeping:** the `.flows` bodies are JSON nested inside a JSON string, so every quote
> is backslash-escaped and a literal grep for `"action":"OFFER"` finds nothing. When a search comes back
> empty, doubt the search before the corpus.
>
> **↻ Previous resume block (2026-09-04, after the vendor-session diff).** The 2026-09-03 block below still stands
> except where noted here. The account route reaches the chunk handshake and stops: the console completes the
> 9303 prelude and then **ignores every chunk we send, having sent none of its own in any run**.
>
> **The big unlock: the captures folder already contains a complete successful account pairing** —
> `no_pin_push_frames.txt` (the push WebSocket) plus
> `app-startup-connect-and-pair-online-first-time-no-pin.pcapng`, against the same `PS5-<redacted>`. Its 9303 flow is
> the exact exchange we cannot get: hello → cookie in 3 ms → echo → accept → `POST /sess/rgst` → `200 OK` →
> close, then two more chunk connections for `init` and `ctrl`. Diff against it rather than guessing.
>
> **Confirmed and fixed (each was wrong in shipped code):**
> - **The chunk header is a 2-bit word count plus an 11-bit length**, not a marker plus 14 bits. The count
>   includes the header word, so the `0x244F` pair is what a count of 3 *means*; counts of 2 and 1 are legal
>   shapes we would have misparsed by two bytes. Also caps a chunk at 2047 bytes. Read from the vendor
>   library's own receive loop; live vectors still pass.
> - **The prelude echo's tail is the reflected peer endpoint** — `peerIPv4 XOR tagPair`, then
>   `peerPort XOR (tagPair >> 16)`, then two zero bytes. STUN's `XOR-MAPPED-ADDRESS` with the tag pair for a
>   magic cookie. Was carried as `[X]` and sent as zeroes. Confirmed on all six bytes against every echo in
>   every capture, both directions, and it decodes the console's echo to us live.
> - **`reqWord` is a counter, not a LAN/WAN discriminator.** Surveyed across every 9303 capture:
>   `0x00, 0x03, 0x17, 0x19, 0x1c, 0x1e, 0x145, 0x146`, rising within each series. **`0x40` — the value we
>   send — appears in no capture at all.**
>
> **Corrections to the block below:** its item 1 says an ACCEPT's candidate puts the console's address in
> `addr`/`port` and ours in `mappedAddr`/`mappedPort`. That reading is right, but note *why*: the sender always
> puts the **peer's** endpoint in `addr`/`port` and its **own** in `mappedAddr`/`mappedPort`. Also, PSN does
> **not** echo our own POSTs back over the push channel, so every signaling frame we receive is the console's —
> a dump of it contains no client-sent signaling to compare against.
>
> **Five hypotheses falsified live, so don't re-try them:** a word-count-1 hello; the Init before our OFFER;
> the Init after all signaling; the Init in the vendor's measured position (between our OFFER and ACCEPT);
> echoing the console's `skey`.
>
> **What is actually left.** The tag pair says who owns an association: a console that *accepts* an Init
> answers with the sender's own pair, halves exchanged. The vendor's console does that in 148 ms. Ours has
> invented its own pair in every run and every ordering — including when our Init arrived 51 ms after its own.
> Identity, address reflection, framing and the candidate exchange are all now confirmed to match, so the
> difference is in something the vendor's client *sends* that we have never observed. **The next step is a
> Fiddler/MITM capture of a real no-PIN pairing's outbound signaling** — the three POSTs whose TLS streams are
> visible but whose bodies are not. None of the five `.saz` archives in the captures folder predates the account
> route, so none contains it. Guessing at individual fields has now cost five live runs and produced two real
> fixes but no unblock.
>
> **↻ Previous resume block (2026-09-03, after the live pairing runs and the 9303 derivation).**
> - **The account route's cloud half is confirmed live** (reproduced twice against `PS5-<redacted>`): the console
>   joins our session ~0.75 s after the command, delivers the seed as `customData1`, our decrypt is correct,
>   and it then OFFERs its candidates. The `/sess/rgst` POST is then refused **HTTP 403 /
>   `RP-Application-Reason 80108bff`** because we send it over the PIN route's TCP 9295.
> - **The 9303 account-route control transport is now DERIVED and its codecs BUILT.** Derived from our own
>   `cap64` with a purpose-written pcapng reader, written up in `ps5-session-transport.md` ("The account-route
>   control transport"), and implemented: `HalyardControlChunkCodec` (the chunk layer),
>   `HalyardControlPrelude` (the 88-byte INIT/COOKIE prelude) and `HalyardDatagramControlChannel` (prelude →
>   handshake → request → response). 36 new tests, of which 6 are live vectors replaying the console's own
>   captured datagrams.
> - **The transport is INTEGRATED and the account route now gets as far as the chunk handshake** (four live
>   runs, 2026-09-03). Working live, in order: session → command → console joins → seed delivered and decrypted
>   → **full ICE negotiation** → **9303 prelude completes**. The console's final signaling message went from
>   `TERMINATE` to **`ACCEPT`** once the negotiation and prelude were right, which is the console saying it is
>   satisfied.
> - **Three protocol corrections came out of those runs, each from the wire:**
>   1. **The negotiation is a real offer/accept, not two independent advertisements.** This file previously
>      recorded "the exchange is symmetric; no ANSWER". `cap107` shows every message acked by a `RESULT`
>      carrying the *sender's* `reqId`, and the client answering the console's OFFER with an `ACCEPT` naming
>      the console's `sid` as `peerSid`. Stopping after our own OFFER left the console waiting and it never
>      opened its side. Also: an ACCEPT's candidate describes the **selected pair** — the console's address in
>      `addr`/`port` and ours in `mappedAddr`/`mappedPort`, the reverse of an OFFER's.
>   2. **A `sessionMessage` may only be sent to a member**, so our OFFER 404s until the console has joined.
>      It now goes out after the console's OFFER, which is what tells us it has.
>   3. **Either side may open the 9303 prelude, and on a LAN the console does.** `cap64` is a WAN pair where
>      the client initiates to punch out; on a shared LAN the console initiates as soon as signaling hands it
>      our candidate. The answering side must return the initiator's tag pair with its halves **exchanged** and
>      a zero request word (we sent a fresh pair and `0x19`), and **both sides send a CookieEcho** — answering
>      with only an Init leaves the peer re-sending its own forever, observed fourteen times over.
> - **THE BLOCKER, now pinned down precisely: the initiator role is unreachable, and the console never opens a
>   chunk connection to a responder.** The side that opens the association is the side that may open
>   connections on it. All four same-LAN vendor captures (`cap91`–`cap94`) plus the WAN ones show **the client
>   initiating every time**; the responder case is unrecorded anywhere in the captures folder.
>   - **Why we cannot take that role — measured, not reasoned.** Sending our `Init` *before* our OFFER was
>     tried live: the console ignored it and opened its own association, which its tag proves (it used its own
>     `096f0001`, not the swap of our `00014d0f`). So the console requires our OFFER before it will accept a
>     prelude from us — `SenderId` is checked, not merely claimed. And our OFFER is precisely what makes it
>     initiate, within ~200 ms. The loop is closed: OFFER first and it TERMINATEs; OFFER late and it wins the
>     race; `Init` before the OFFER and it is ignored.
>   - **The responder chunk path is already implemented** — the association answers a peer `Hello` with a
>     cookie and a `HelloEcho` with an accept. It never fires because the console sends no `Hello`; once the
>     prelude is up it simply keepalives every 10 s and waits.
>   - **What would actually resolve it**, in order of value: (a) a capture of the vendor client in the
>     *responder* role, which would say what a responder is supposed to do — we hold none, and it may not be
>     forceable; (b) understanding what makes the console open a chunk connection at all, which the current
>     captures do not isolate because in all of them the client asked first; (c) matching the vendor's whole
>     signaling shape so the console responds rather than initiates — blocked because our OFFER 404s until the
>     console joins and it offers immediately on joining.
>   - **Falsified along the way, so nobody re-runs them:** offering when the console joins (console sent no
>     9303 traffic at all and TERMINATE-d — the vendor can offer first because it *initiates the signaling
>     exchange*; on this route the console does); and `Init`-before-OFFER (ignored, per the tag evidence above).
> - **Prelude semantics corrected from the wire this session:**
>   - The token field is **a microsecond timestamp** (a console's rose ~500,190 between probes 0.5s apart), so
>     the exchange is a periodic RTT probe, not a one-shot handshake. **Every probe must be echoed** — echoing
>     once and going quiet gets you dropped after ~10s. Ripcord echoed once; a test asserted that as correct.
>   - An echo mirrors the peer's `(requestWord, token)` **as a pair**.
>   - `requestWord` is **not constant**: `0x19` from a WAN client, `0x40` from a same-LAN one, `0x00` from a
>     console. Still **[X]**.
>   - The tag pair tells you who opened: the answering side carries the halves exchanged, for the whole
>     association.
> - **A hello is retried.** The captured client's first goes unanswered; its second, ~1.1s later, is the one
>   the console replies to.
> - **Also unblocked, because this machine is a Windows box with VS 18** (full solution builds clean for x64):
>   the `GameInput` starvation bug (needs a two-pad hardware test) and the hardware pass over Stage C.
> - **⚠ SYNC WHEN SWITCHING MACHINES:** the whole `docs/` tree **and this `ROADMAP.md` are gitignored**. Copy
>   them out-of-band, including the captures folder's two new fixtures: the `SeedVectors` entry in
>   `registration_crypto_vectors.json` and the whole of `account_transport_vectors.json`.

Verified on `main`: **853 passed / 6 skipped** (2026-09-03, x64, with the captures folder) — **599/6** from
`Ripcord.Protocol.Halyard.Tests` and **254** from `Ripcord.Presentation.Tests`. The previous figures were
**852/6** (earlier the same day, before the live account-pairing arc's seed vector) and **835/6**
(2026-09-02, before the account-pairing UX wiring). (`feat/account-and-wan` was fast-forward-merged to `main`
on 2026-08-31, +76 commits, plus the account-route arc below.) The earlier **826/5** figure was
`feat/account-and-wan` at 2026-08-17, before the no-PIN solve's tests. There
are two suites, and the second needs neither hardware nor the captures folder, so a clean checkout sees its
full count. The previous figure, 653 on `feat/app-reimagining` (2026-08-06), predates the account/WAN work and
its ~170 new tests. The one before that, 448 on `main` (2026-08-05), predates both Stage A and the suite split.
The FEC/GMAC verification work and the ARM64/PMULL work were briefly split across two branches; both
are merged to `main` as of 2026-08-02 and the branches are deleted, so there is one number again. Two earlier
figures here were each correct when written and then outgrown by later commits — 424 (2026-08-02, outgrown by four
later commits that day) and 447 (2026-08-04, outgrown by the PS4 registration-bundle round-trip test). This is the sort of number that is stale the moment it is written, so treat a mismatch as
suite growth until a *failure* says otherwise.

Skips are host- and build-dependent, which is why the number moves without meaning anything. Five are the
hardware-dispatch cases of `GfMulHardwareTests`, which run whichever multiply paths the running machine can
actually execute — an x64 box skips the ARM cases instead of the x86 ones. The sixth is
`HalyardRegistrationCipherResolverTests.UnavailableCipher_CarriesNoContextKey`, which asserts what resolution
returns when it *fails*, so it correctly skips on any build that bundles the interop constants (i.e. the
default) and runs under `-p:BundleInteropConstants=false`.

Two further reasons the numbers move, both expected: the `Live*VectorTests` skip unless the gitignored
captures-folder fixtures are present, so **a clean checkout without `docs/protocol/captures/` sees more skips and
fewer passes** — that is the design (no secrets committed, CI green), not a regression. Counts above are from
a machine that *has* the captures folder.

> 🎯 **PS4 is closed as of 2026-08-05.** The previous top priority — a live PS4 **pairing-from-scratch** run
> — **succeeded from the Ripcord UI against a real PS4** (`PS4-<redacted>`), which was the one thing the byte-level
> verification could not establish: that the console *accepts* a request Ripcord originates, rather than that
> we reproduce a captured one. The PS4 registration crypto was solved, implemented into the seam, and
> byte-verified against four live captures earlier the same day (see Phase 2 below); this run confirms
> origination end-to-end. **No PS4 item is now open.**
>
> **The app re-imagining is landed** (branch `feat/app-reimagining`, plan in
> [`history/app-reimagining-plan.md`](history/app-reimagining-plan.md), gitignored like the rest of `docs/` so it
> travels by directory copy). All three stages are code-complete: **A** the app layer extracted out of the
> WinUI project into `Ripcord.Presentation` · **B** design system + information architecture · **C** input
> independence. What it still owes is **hands-on time, not code** — Stage C's six input commits and Stage A's
> steps 8–10 have never been driven by a human, and two Stage B items (high contrast, OS text scale at 150%)
> are at-the-machine checks by their nature. Those sections below are the list.
>
> **The account/WAN tier is committed** as of 2026-08-17, on branch `feat/account-and-wan` (four commits over
> `3ds`). PSN sign-in, the account's console list, cloud-assisted wake, STUN, the push channel, signaling and
> the rendezvous orchestrator — with the OAuth decision closed and the credential bundled under its own
> `NOTICE` section. Every cloud step is confirmed live; the flow still cannot complete, for the reason below.
>
> **Account-based (no-PIN) device registration — SOLVED & BUILT (2026-08-31).** This was the top priority and
> the single blocker on two fronts (SSO pairing and WAN play). The reverse engineering is done: the seed is not
> derived, the console *delivers* it — the client sends ephemeral `data1`/`data2` in the cloud `commands` call,
> the console field-encrypts the registration seed with them and returns it as `customData1` (double-base64) on
> the push channel, and the client decrypts it (our own field cipher + bundled `contextKey`) → `key' = seed XOR
> registrationTable[selector]`. Verified byte-exact against the vendor client; built and tested end to end on
> `main` (`HalyardAccountSeedDelivery` → `HalyardAccountPairing`). See Track B item 2 sub-item 1 for the full
> writeup. **Only the presentation/UX wiring remains** (exposing account pairing as an app action) — a focused,
> deliberate step, not reverse engineering. The falsified `data1/2`/device-id hypotheses were right as far as
> they went; the missing layer was `customData1`.
>
> **Behind that, in rough order of cheapness:** Track A's narrow question (do the senkusha probes *succeed*,
> or fall back silently?), which is half a diagnostics read; the `GameInput` starvation bug (an Xbox pad is
> dead while a DualSense is attached — a real defect in a path the project tests with daily); a hardware pass
> over Stage C; remaining Track D latency work; and the reverse rest-mode command.
>
> For context on what is *not* open: the 2026-08-03 LAN **wake** + console **login-passcode** arc is derived,
> implemented, and **verified live end-to-end** (an asleep, signed-out paired console now streams on Ripcord
> alone).
>
> **The protocol/crypto track is effectively closed.** FEC is fully settled (matrix `[C]`, coded length
> `[C][W]`, field `[V]`), and both the control *and* congestion GMAC AAD rules are `[V]` and pinned by tests.
> A 2026-08-02 audit found the previous top priority ("first live run of the senkusha probes") was stale —
> that bring-up runs on every connect and always has.

## Ports, and the streaming-quality work

## The PS3 port — the shell, and what the hardware said about it

> **This file had no PS3 entry at all before 2026-09-17**, while the port grew a platform bring-up, a
> decoder, discovery, pairing, an account reader and a home screen. That is the same lesson the 3DS
> section opens with, repeated: a body of work with its own README in its own directory quietly stops
> being tracked here. The port's own history lives in `ports/ripcord-ps3/README.md`, `SETUP.md` and
> `DECODE.md`; what follows is **only** the shell work of 2026-09-17, written down because it produced
> numbers that decide the next architecture.

`ports/ripcord-ps3/SHELL-DESIGN.md` plans a replacement for the grey list the port launched with: a row
of console cards over the XMB's undulating background, one description line, everything else behind
`START`. Stage 1 is in. This entry is about the four things that were wrong with it on a television and
the one measurement that had been lying.

**The corners were a chamfer, and the distance function was not the problem.** b360 replaced nine-sample
supersampling with an exact rounded-rectangle SDF, and the corners still read as "a line, then a separate
corner, then another line". The formula was right; the four-line integer square root under it had never
been checked against the thing it claims to compute. It seeded its search at `1<<15`, which is not a
power of four, so it answered roughly `sqrt(2v)` — and, that seed also being the largest value it can
start from, saturated at 510 for anything above 65535. A 22-pixel corner feeds it six-figure values. It
was drawing an arc of the wrong radius joined to the straight edges at a step. Fixed, and checked on the
host against exact geometry: 0.0156 px, which is the quantum. Sub-pixel resolution went to sixty-fourths
at the same time, and the selected card's four stacked glow rectangles became one continuous falloff.

**Text was centred on the line box rather than on the letters.** A line reserves room for accents and
descenders; a label of capitals uses neither, so every label hung high by exactly that space. Four layout
sites had four separately-guessed constants. `rc_sysfont` now measures cap height off `'H'` and
`rc_overlay_text_y` is the one place the arithmetic lives. Behind the same symptom: `rc_sysfont_set_size`
chose the nearer of the first **two** built sizes by midpoint, so the third — a display size added for the
wordmark and console names — had been unreachable since it was introduced, paid for in arena and never
shown.

**A tap of `START` was withheld and then never sent.** The diagnostics chord withholds Options or Create
for 250 ms in case its partner arrives. Its comment said a lone press then "travels normally, a fifth of
a second late", which is true of a press held and false of a tap: the button came back up before the
window expired and the press was discarded. The comment described an intention the code did not
implement, which is why it read as correct for four builds — and the same bug on the console is a
screenshot that does not happen.

### The measurement that was wrong, and what it hid

The shell reported a frame rate as frames divided by the time it was open. It is not one: the shell
blocks for 1.5 s inside a discovery broadcast and for as long as somebody takes in the pairing prompts,
none of which draws. Two runs reported **15 fps and 10 fps with identical component costs**, the
difference being how long the person holding the controller spent in a sub-screen. Worse, the component
costs were sampled from the last frame, and the last frame before quitting is drawn on a different
screen — so "drawing: 19 ms" was a reading of the options list, and the card row it was attributed to
costs three times that.

Measuring the interval between successive draws, discarding gaps over a fifth of a second, and summing
the components rather than sampling them (b367, 1080p):

```
99,472 us a frame (worst 104,369) = 10 fps
of which draw 99,376: background 13,904, drawing 67,272, to video memory 10,875, flip wait 7,300
Cell 62.7 C on the way in, 64.7 C on the way out
```

**Drawing is 68% of the frame.** Every decision taken before this had been aimed at the background.

### What was tried on the background, and what it ruled out

Rendering the wave at 480x270 and blowing it up 4x took it from 29,388 us to 13,904. The ratio being
exactly four is what makes the expansion cheap: the only weights are 0, ¼, ½ and ¾, and all three
non-zero ones are reachable by halving twice, so one packed average is the whole of the arithmetic.
Checked on the host against the same generator at full size — mean channel error 0.41/255, worst 5, and
*smoother* between adjacent pixels than the full-resolution original, because interpolation softens the
palette's own quantisation.

**`dcbz` was tried and did not help**, and the negative result is the useful part. The background and the
copy to video memory costing nearly the same for the same 8 MB looked like both paying to fetch cache
lines they were about to overwrite in full. One `dcbz` per 128 bytes measured 13,774 us against 12,612 —
very slightly worse, which is the instruction's own cost with nothing saved behind it. So the line fetch
is not what this is paying for, and the ceiling is not one a store pattern can be arranged around. That
is why the next move for the background is the SPEs rather than another pass over the PPE code.

### How it ended: 10 fps to 30, and what each step was actually worth

The design document named Route A and Route B - whether text can float on the wave - and said to measure
before committing. The measurement said neither was the question. Six changes were tried on the drawing
and the four aimed at memory or arithmetic were worth far less than they looked:

| | frame | what changed |
|---|---|---|
| b367 | 99,472 us | the honest baseline, once the frame rate stopped being frames ÷ time-open |
| b371 | 66,570 | rounded rectangles drawn a span at a time, not a pixel at a time |
| b375 | 49,928 | a table for constant-alpha runs; the glow stops painting its own interior |
| b381 | 50,054 | the interface cached as a layer and composited per row |
| b386 | 33,454 | **the RSX reads the bitmap in main memory; the 8 MB copy stops existing** |

Two ideas were tried and taken back out: `dcbz` on the background's write path, and splitting each row
into two runs so a header row would not composite the empty middle of the screen. Both measured nothing.

**The two that worked were both about where memory is, not what is done to it.** Every blended pixel read
the surface before writing it; the background, which only writes, costs about 21 cycles a pixel against
the blend's 140. So the interface is drawn once into a layer and composited, and the surface is never
read. And the copy into video memory - 10,884 us, 29 percent of the budget - existed only because
nothing had asked the RSX to look at main memory. `gcmMapMainMemory` gives it a window on the buffer
where it stands: 10,884 us to 2.

**Four attempts to make the per-pixel blend cheaper moved it from 217 cycles to about 140 and no
further** - dcbz, dcbt, removing the arithmetic, removing the multiplies. That is the finding worth
carrying off this work: on this core, for this kind of loop, the arithmetic was never what was being
waited for, and no arrangement of it was going to be.

### The two visual faults, and the verification gap they exposed

Both were found by somebody looking at a television, not by any test here.

The first was a bounded clear of the cached layer - correct by induction, provided every write really is
inside the bounds its drawer reports. Clearing in full fixed it, for about 7 ms on a rebuild, which is
not in the frame budget.

The second was the same premise failing outright: `rounded_glow` never reported its ink at all, so the
composite clipped the glow to whatever else happened to be on each row. What reached the screen was a
glow with square corners, present on the side facing the other card and absent on the outside, visible
along the bottom only where the word "standby" widened the row. Every detail of that follows from one
missing line, and five readings of the drawing code did not find it; a description of the *shape on the
screen* did.

**Nothing in this project's tests could have caught either.** They compare one implementation against
another, and both would have drawn the glow correctly - the fault was in the bookkeeping beside the
drawing. There is now an invariant check: every pixel with a non-zero alpha in the layer must lie inside
the bounds its drawer reported, verified on the first couple of rebuilds and reported by row and column.

One correction belongs in the record. Two builds were spent fixing a cache-coherency fault inferred from
that smearing, which was never a cache fault - and its being *persistent and repeatable* should have
ruled one out at once rather than two builds later. The `sync` and the `dcbf` are kept on the narrower
ground that the RSX now reads a buffer the PPE writes through its cache and nobody here has established
whether that read path snoops; they cost 482 us a frame, and their comments say exactly that.

### The effects, and a menu that keeps itself honest

`SHELL-DESIGN.md`'s stage 2 and part of stage 5 went in once the frame had headroom, and all three are
cheap for the same reason: the interface is a cached layer, so anything that MOVES has to live outside
it — which turns out to be the arrangement that makes them nearly free. The glow is rasterised once into
a coverage mask and multiplied by one scalar per frame; the pips are recorded during the rebuild and
drawn last, 250 pixels; the motes are 26 points of light born in the ribbon band with a depth that makes
far ones small, bright and slow and near ones large, dim and quick.

The pip is a deliberate reversal of the plan. It asked for the STANDBY pip to breathe — "a console you
must wake looks asleep" — and on a screen that is backwards: amber already says "not ready" by being
amber, and animating it makes the thing you *cannot* use the liveliest thing on the card.

**The motes took three goes and every correction came from looking at a television**: drawn small so the
expansion would blur them for free (an eight-pixel smear that reads as motion blur); moving at a sixth
of a pixel a second, which is shimmer rather than drift, under a comment claiming "about a minute" that
was wrong by a factor of ten; and all rising from the floor, which reads as carbonation in a glass.

And the console cards now re-ask every five seconds instead of once at launch, driving a new
non-blocking form of `rc_discover` a frame at a time. It rebuilds only when something a viewer could see
has changed — a rebuild throws away the cached layer and restarts the selected card's glow, so a row
that flinched every few seconds because two datagrams said what the last two said would be a worse fault
than the one it fixes.

### And an XMB quit took the console down

Choosing Quit from the PS menu rebooted the console with three beeps, every time. Not a crash in the
teardown - the teardown never ran. lv2 raises `SYSUTIL_EXIT_GAME` through whatever callback the program
registered and force-terminates it when nobody leaves; this program registered nothing, so every quit
took the second path with the RSX holding a context and an SPU thread group running that is deliberately
never destroyed. The shell answered it from b373 and the streaming path from b409 - three loops there are
long enough to be asked to quit inside, and on that path `sysUtilCheckCallback` had never been called at
all, so the request was not merely ignored, it was never delivered.

**And the PS menu itself was slow for the same reason**, which nothing had connected to anything. The
system overlay is driven from that same callback, so a program that never pumps it starves the whole
system utility layer and not only its own exit event. It had been read as an old console under load. It
was this, and it had been true of every streaming build this port has ever produced.

### CI builds the package — 2026-09-18

`.github/workflows/ci.yml` gained a `PS3 package` job: ubuntu runner, the pinned `nightly-2026-07-26`
ps3dev archive, the three cross-built dependencies, `make all pkg`, and the `.pkg`/`.gnpdrm.pkg`/`.self`
uploaded as a build artifact stamped with the run number. Until now the only machine that had ever built
this port was the author's.

**Three things it does that are not "run make".** The build number comes from `github.run_number` rather
than the gitignored `.buildno`, because a runner starts at zero and every package CI ever produced would
otherwise call itself b1 — which is the exact ambiguity the build id exists to remove. The job then
re-runs `tools/ship.sh`'s check, that the compiled build id and the version in `PARAM.SFO` agree, because
an artifact download is an upload by another name and `make pkg` leaves the previous package in place when
it fails. And it asserts the third-party notices are actually inside the staged package, which the licences
require of a binary distribution and which was a prerequisite in the Makefile with nothing reading it.

**It ran, and the whole file went green the same day.** `ROADMAP.md` had carried "CI has never executed
— until it runs once, it is a file, not a check" since the workflow was written. First execution was this
PR: seven jobs, all green, including the two App architectures and both portable-core hosts. The PS3 job
cost 68s cold — 180 MB toolchain download plus all three cross-builds — and 37-40s warm, with both caches
hitting and both build steps skipped.

**The DCO gate's first live run caught a real violation, not a self-test.** It failed on a commit that had
reached a branch without a sign-off, which is exactly the class of thing it was written for after
`feat/ps3-port` reached 260 unsigned commits out of 308. A guard's first genuine catch is worth recording
because it is the only evidence that it guards anything.

**And the first real build answered the notices commit's open question — badly.** That commit shipped
unverified, saying the toolchain-sourced licence paths for FreeType, zlib and PSL1GHT were best-effort and
"the first thing to check on a real build". They are all wrong, and not because the guesses were poor: the
ps3dev prebuilt archive carries **no licence file for anything**. `find` over 577 MB turns up exactly one,
belonging to a PolarSSL this port does not link. So all three loops fall through silently, which is what
they were written to do.

What that costs, precisely. FreeType is fine — the mandatory FTL section-1 disclaimer is fixed text emitted
whether or not `FTL.TXT` is found, which is the design decision that commit made on purpose and it is the
one that held. zlib is fine; it asks nothing of a binary distribution. **PSL1GHT is the open one** — it is
linked into every build and no notice for it ships, so if its licence asks for reproduction the package does
not satisfy it. Fixing it means sourcing the text from somewhere other than the toolchain, pinned the way
the fetched dependencies are, and that is a decision rather than a patch. `[X]` until someone makes it.

**A second, smaller thing the output shows.** The Mbed TLS section is headed `Apache-2.0` and then
reproduces upstream's `LICENSE` verbatim — which is the dual Apache-2.0 **OR** GPL-2.0-or-later file, so
roughly 250 lines of GPLv2 appear under a heading that says Apache. Reproducing upstream verbatim is the
right instinct; the heading is what quietly asserts an election. The FreeType section one screen below says
"Ripcord elects the FreeType License, not the GPLv2 alternative" in so many words, which is the standard
this project already set for exactly this case. Mbed TLS should say it the same way.

**`make pkg` alone does not build the `.self`.** The pkg rule stops at `build/ripcord-ps3.ready.elf` and
never reaches the `$(APP).self` rule, so on a clean checkout — where `*.self` is gitignored and therefore
absent — the artifact upload would have failed looking for a file no step had made. Found by building a
`git archive` of HEAD in an empty directory rather than by reading the Makefile, which is the only way that
class of mistake shows up: on the author's machine the file was simply already there, four weeks old.

## The 3DS port — a second client, and the spec's first real audit

**Added to this file 2026-08-17, having been missing from it entirely** while ~70 commits of work landed.
That is itself the lesson: this file is the source of truth only while someone writes in it, and a body of
work with its own README in its own directory is exactly the kind that quietly stops being tracked here.

`ports/ripcord-3ds` is a from-scratch C client for modded **New 3DS** hardware. It was on an unmerged `3ds`
branch when this entry was written and is on `main` now; the ~18.7k lines it had then are, after the core
was extracted, ~6.4k of its own plus the ~12.2k of `ports/common` it shares with the other ports. It is not part of `Ripcord.slnx` and never will be — sharing a
repository buys shared specs, constants and test vectors, not a build system with a cross-compiler for a
different CPU and OS. It keeps **no copy** of the interop constants: `tools/gen_constants.py` reads the one
committed JSON at build time and generates a C translation unit into the gitignored `build/`, so one bounded
exception does not quietly become two.

**Why it exists is the part that matters.** A spec is only as good as its ability to produce a working
implementation, and until this it had produced exactly one — by the people who wrote it, in the language they
wrote it alongside. A second client in a different language, on a different OS, on a CPU with a different
word order, is the cheapest honest way to find out which parts of that document are load-bearing and which
only *look* complete because the author already knew the answer. **Every place the port had to guess is a
defect in the spec**, and that is the output worth having.

**What it does today.** The full session against real hardware: discovery, `/sess/init` → `/sess/ctrl`, the
binary control channel, senkusha's echo *and* both MTU legs (RTT 2 ms from 10/10 echoes; MTU 1454 confirmed
both directions — so the launch spec declares measured figures instead of `rtt: 0` and an assumption), the
Takion handshake on UDP 9296, the `SESSION_REQUEST`/`SESSION_REPLY` ECDH exchange, per-direction AES keys and
IVs, GMAC-sealed control traffic, H.264 decoded through the MVD block onto the top screen at a requested
960x540, Opus audio to NDSP, and controller input back up the stream socket.

**What it found, and fed back.** See the 2026-08-12 research-log row for the full list; the load-bearing ones:

- **Four control-channel message types neither implementation models** — `0x0005` (1 byte), `0x0017` (9),
  `0x0016` (2), `0x0003` (4, arriving after a REST_MODE ack). Meanings `[X]`. That the framing skipped all
  four cleanly is itself a `[V]` check on the 8-byte header against live traffic.
- **A defect in *our* code, not the spec.** Takion **continuation** fragments carry the channel id at value
  offset 4, exactly as first fragments do — only the reserved region shrinks. `ps5-session-transport.md`'s
  silence on this had been recorded in the port as "meaning unconfirmed", and zero-filling those bytes put
  every fragment after the first on channel 0 and got silence.
- **Three facts promoted to `[V]`** by a successful key negotiation: the streaminfo/launchSpec OFB counter is
  0 (never pinned by any captured vector on either side), omitting `adaptiveStreamMode:"resize"` is harmless,
  and the A/V Takion port is 9296 (senkusha 9297) for this firmware.

**Open on the port:** on-device PIN pairing (backlogged deliberately — it streams from an imported pairing
record today), and picture quality is now bounded by the screen rather than the pipeline. Its own README's
"still missing: audio, input, senkusha's RTT/MTU legs" line was **stale as of 2026-08-17** — all three have
landed since it was written.

## The portable core, and the Vita port — started 2026-08-17

> **Partly in this repository, as of 2026-09-18.** This note used to say none of it was, and that was true
> when written: `main` carried `ripcord-3ds` in its pre-extraction layout and no `ports/common` at all.
> Merging the PS3 port brought the extracted core with it, so **`ports/common/` now resolves on `main`** —
> the protocol core, the platform seam and its implementations, the mbedtls cross-build script — and
> `ports/ripcord-3ds` is the thin post-extraction tree these entries describe moving to rather than the one
> they describe moving away from.
>
> **What is still not here is the Vita port itself** and its hardware checklist, which remain on the
> unpublished `feat/vita-port` branch; `ports/ripcord-vita` has no tracked files in this repository. The
> reasoning below is kept because it is worth having, and this note stays rather than being deleted because
> a reader who remembers the old claim should be able to see it was retired on purpose. Cross-platform work
> beyond the ports is deliberately parked until the Windows client is feature complete.

**`ports/common` now holds the protocol core**, on branch `feat/vita-port`. The 3DS port was written as
a single-platform tree; auditing it for a second target found that **71 of its 88 source files reference
no operating system at all**. The whole coupling was three libctru calls (`osGetTime`, `svcSleepThread`,
`svcGetSystemTick`) in three files, plus sockets — so the extraction was mostly `git mv`, and the 3,243
host assertions came through it unchanged.

`ports/common/platform/rc_platform.h` is the seam: a monotonic millisecond clock, a sleep, a
high-resolution tick, a CSPRNG. The recorded rule is that **nothing enters it that only one platform
needs** — a seam earns its place by having two real implementations, which is why decode/audio/present
are absent from it despite being the largest platform surface any port has. Three implementations exist
(libctru, vitasdk, and a host one for the tests); the host one is there because a header with one caller
and one implementation is indirection, not a seam.

**Pulling the core out paid for itself before any Vita code was written.** The host suite stopped at the
socket boundary, leaving `rc_tcp.c`, `halyard_control_session.c`, `takion_reliable_channel.c` and parts
of `util/` compiled by the cross-compiler and by nothing else. A new `make -C ports/common/tests compile`
target builds all 36 portable files on the host and immediately found two latent defects: **`inet_aton`
is a BSD extension rather than C99** (libctru declares it unconditionally, so the 3DS build never
noticed; vitasdk's documented helper is `sceNetInetPton`), and `clock_gettime` needs an explicit
`_POSIX_C_SOURCE` under strict `-std=c99`.

**The 3DS cross-build is verified against the refactor** (2026-08-17, devkitARM 16.1.0): all seven
`.3dsx` targets build from a clean tree, `crosscheck` passes, and the host suite is unchanged at 3,243.
The extraction did break one thing the path-resolution check could not see — every 3DS-side file
addressed core headers as a sibling or an uncle, and a quoted relative include resolves against the
including file before it consults the search path, so `-I` alone could not fix it. 46 includes across
12 files now address one core include root subdirectory-first. Fixed later on the same branch.

**The Vita port builds** (2026-08-17): the portable core compiled for Cortex-A9 first try under
`-Werror -Wconversion`, the platform seam and a Phase 1 crypto smoke test link, and `make` produces a
`.vpk` through vitasdk's elf→velf→eboot→vpk chain. Phase 0 is closed — sockets need no seam (vitasdk
ships POSIX names that link against `-lSceNet_stub`), the CSPRNG is `sceKernelGetRandomNumber`, and the
ECDH backend is cross-built rather than packaged.

**The ECDH backend was the last Phase 0 blocker and is now solved by building it.** vitasdk packages no
mbedtls, so `ports/common/tools/build-mbedtls.sh` cross-builds only its ECP/MPI layer — five translation
units, ~23 KB of ARM text, no TLS or X.509 — from a pinned, SHA-256-verified 2.28.8 release, matching
devkitPro's `3ds-mbedtls` so one `rc_ecdh.c` serves both ports. Nothing third-party is vendored.
**It also closed the last skipping host test**: `ecdh_test` needed `libmbedtls-dev` and skipped without
it, so the suite is now **3,287 assertions with nothing skipped** on a machine with only a C compiler.

**Paused 2026-08-17 pending hardware, with the resumption list written while it was fresh.**
`ports/ripcord-vita/HARDWARE-CHECKLIST.md` is the ordered list of what building-without-a-device leaves
unanswered: what to run, what failure looks like, and the environment both SDKs need but do not export.
The 3DS port's hardest bugs were never algorithm bugs — they were idioms correct on the reference
platform and invalid on the target, which no vector catches and only a device finds. Three are already
queued for the Vita: whether the loader honours `sceUserMainThreadStackSize` (default 4 KiB, against a
call chain that needed 128 KB on 3DS), whether `sceKernelGetRandomNumber` short-fills past 64 bytes
(P-521 keys are 66, and the ECDH round-trip test cannot catch it — both sides would be equally weak and
still agree), and whether `bind()` to port 0 is accepted (it is not on 3DS, and that cost a hardware run).

**`ports/ripcord-vita` is built, not run.** The seam implementation there has never been compiled
and says so in its own header comment; every hardware claim in its README carries `[C]` or `[X]`.

**Its reason for existing is deliberately not the 3DS port's.** That one is a completeness test for
`docs/protocol/`, and a port that reuses its code re-tests the seam rather than the spec — claiming
otherwise would be dishonest. The Vita is simply **the first target where the hardware is not the
limiting factor**: 960×544 native against a stream already requested at 960×540, hardware H.264 through
a conventional decoder API rather than the MVD block's war diary, two real analog sticks plus a rear
touchpad, and 256 MB where the 3DS had a 32 KB main stack that crashed twice.

**Open on the Vita port, in the order they block things:**
- **Sockets.** vitasdk's documented surface is `sceNet*`-prefixed; whether it also ships POSIX-named
  wrappers is `[X]`. If not, ~12 call names in the core need mapping and the seam grows a socket
  section. Nothing else starts until this is settled.
- **`rc_random_bytes`.** Likely `sceKernelGetRandomNumber` `[X]`. Deliberately unimplemented rather than
  stubbed — a port that builds and quietly generates predictable key material is worse than one that
  does not build.
- **The main-thread stack.** `sceUserMainThreadStackSize`, default reported as 4 KiB `[X]`. The 3DS
  needed 128 KB and crashed twice getting there, the second time from cumulative call depth down the
  audio loss-concealment chain. That chain exists here too; pre-empt it.
- **Binding port 0.** Rejected by the 3DS SOC service and it cost a hardware run. `sceNetBind`'s
  behaviour is `[X]` with no documentation found either way.
- **Bluetooth controller input.** Testing the full input path (analog L2/R2, L3/R3 — none of which a
  handheld Vita has natively) needs a taiHEN kernel plugin, not vitasdk. Whether such a plugin surfaces
  the full button set through `sceCtrl`'s extended reads is `[X]`, and it decides whether input can be
  tested completely on this hardware at all.

**Worth doing early, and it cuts the port roughly in half:** split the portable orchestration out of the
3DS's `connect/main.c`. It is 2,074 lines and most of it — `service_control`, `wait_for_session_ready`,
`check_sign_in_gate`, `await_control_message`, `seal_control_packet`, the stream callbacks — is flow
logic with no 3DS in it.

**Independence note specific to this port:** a third-party Remote Play client exists for this hardware and
is off-limits — source, constants, wire-format notes, all of it. `CLAUDE.md`'s same-project exemption
covers *Ripcord's* ports reading `src/`, not another project's. The temptation is sharper here than on
the 3DS precisely because a same-platform implementation exists to compare against.

## Streaming quality and resilience — landed, live-test status mixed

This was tracked here as an in-flight branch (`feat/streaming-quality-and-resilience`). **That branch no
longer exists: the work is committed on `main`.** The live-test status below was **substantially wrong and
was corrected on 2026-08-02**: the senkusha probes, the stall watchdog and link metrics all run on every
connect, so none of them is unexercised. What remains genuinely unknown is narrower — whether the probes
*succeed* or silently fall back to their estimates (Track A).

*Live-tested already:*
- **Composite controller input** (`Ripcord.Input/CompositeControllerSource.cs`) — runs DualSense-HID and
  GameInput simultaneously and merges frames (buttons OR-ed, axes take the value furthest from centre)
  instead of picking one engine at page load. Fixes mid-session pad swaps and Xbox-pad-while-DualSense-
  attached. This also closes the old "mixed-fleet hotplug" gap. Confirmed on the Ally X: swapping pads
  mid-session now works. (No automated test distinguishes this from the "never run" items below — this rests
  on hands-on testing, same as the touch-flyout line beneath it.)
- **Touch flyout + scrollable diagnostics** — on-screen PS/Create/touchpad buttons for pads that lack them,
  and the diagnostics panel scrolls on a small screen. Both confirmed on the Ally X.

*Runs on every connect — the "never run against a console" heading here was wrong (corrected 2026-08-02):*
- **Senkusha echo + MTU probes** (`SenkushaEchoProbe.cs`; `HalyardSenkusha.cs`) — see Track C, which is where
  the detail lives now. The receive loop routes base types 0x02/0x03 instead of discarding them.
- **Link metrics** (`Ripcord.Core.Net/Udp/LinkMetrics.cs`) — real measured MTU/RTT replacing the hardcoded
  `rtt: 0` / `mtu: 1454` in the launchSpec. Keeps 1454 as a ceiling on purpose: it's the value a real client
  is known to send, and console behaviour above it is untested. Note the probe result now feeds this, so a bad
  probe would show up as a bad launchSpec — worth watching on the first live run.
- **Stall watchdog** — uses console-activity timestamps to tell "video stalled because the scene is static"
  from "session is dead," fixing a false-reconnect bug.

**Next action:** not a live test of these — they already run. See Track A for the narrower question that
is actually open (do the probes succeed, or fall back silently?).

## Completed backlog items

### Phase 2 — PS4 support, closed 2026-08-05

The record of how PS4 support got closed. It lives here rather than in the roadmap because that is what
this file is for; the roadmap keeps a pointer and nothing else.

- **Phase 2 — PS4 support. CLOSED 2026-08-05** — the entry below is kept in full because it is the record of
  how it got there, and its opening clause ("not started") was outgrown by the work described further down it.
  The split is
  `.Common`/`.Takion`/`Halyard` (there is no `.Ps5` project), and groundwork already exists —
  `HalyardConsolePlatform.Ps4`, the `/sie/ps4/rp/sess/rgst` endpoint with `RP-Version 10.0`, SRC2/RES2
  discovery, and a PS4 option in the pairing dialog. **cap53 (2026-08-03) wire-confirms all of that
  groundwork `[W]`** against a real PS4 — endpoint path, `RP-Version 10.0`, `SRC2`/`RES2` arming probe — and
  adds the discovery/wake deltas the code did not yet carry: **discovery/wake on UDP 987** (not 9302) with
  **`device-discovery-protocol-version:00020020`** (not `00030010`). PS4's WAKEUP field set and
  `user-credential` derivation are identical to PS5's. **Two PS4 unknowns remain before the existing stack
  can be claimed to drive PS4:** (a) that 987 actually *wakes* a PS4 — cap53's wake got no reply, network-wake
  was disabled; and (b) ~~PS4 session crypto~~ — **DERIVED and validated `[V]` (2026-08-03).** PS4 session control-field
  crypto is the KDF dispatcher's **(mode 0, keytype 2) → `FUN_1fdd80`** variant (PS5 is mode 1 → `FUN_1fe340`),
  reversed from our own DLL and confirmed byte-for-byte against all three cap53 sessions' `RP-Auth` +
  `RP-OSType` → `Win11.0\0`. Same field-IV/CFB machinery and role convention; only the KDF arithmetic/tables
  and the context key (`B_eq_0`, which falls out of mode 0) differ. So the crypto seam is no longer a PS4
  blocker. Everything above it (discovery, wake format, `SRC2`/`RES2`, `/sie/ps4/…`, `RP-Version 10.0`, Takion
  handshake shape) is wire-confirmed. The **A/V stream key schedule needs NO PS4 variant**: cap53's Takion `SESSION_REPLY` parses as the identical
  PS5-v17 protobuf (`clientVersion 17`, 133-byte P-521 `ecdhPublicKey`, 32-byte `ecdhSignature`), so PS4 uses
  the modern P-521 handshake our `HalyardStreamKeySchedule` already implements — *not* a P-256 "older protocol"
  (early note corrected). `DeriveDirection` (SP800-108) takes no family/mode input; only the curve is
  version-dependent and `clientVersion 17` → P-521 via the existing `CurveForVersion`. So for the *streaming*
  path the only PS4-specific algorithm is the control KDF (`FUN_1fdd80`, `[V]`); stream handshake and key
  schedule are the PS5 machinery unchanged. **Registration, however, is NOT the PS5 machinery** — see the
  registration status below.
  The **stream key schedule is now `[V]`** too: `DeriveDirection` = `generateKeyIV`/`FUN_1012d9e0` in the clean
  v1 the vendor control DLL, disassembled and shown byte-identical to ours, **unconditional, with exactly two
  call sites (dir 2/3) and no family dispatcher** — so PS4 runs the same function validated against PS5 hardware.
  handshakeKey + ecdhSignature are `[V]` on PS4 too (cap54/cap57). And the **987 wake is now `[V]`** —
  cap54–cap57 show a resting PS4 (`620 Server Standby`) waking to `200 Ok` after a `WAKEUP` on 987 (cap53's
  no-reply was just network-wake disabled). **The PS4 streaming path is `[V]`/`[W]` — discovery, wake,
  control-field crypto, stream handshake + key schedule — and streaming from an imported pairing record works
  end-to-end** (H.264; PS4 is H.264-only, coerced). **Registration-from-scratch is now SOLVED, IMPLEMENTED,
  and byte-verified `[V]` (2026-08-05, cap61–cap64).** The registration *field cipher* was already `[V]`
  (AES-128-CFB, IV = `HMAC-SHA256(B_eq_0, material‖be64(ctr))[:16]` — context key `B_eq_0`, not PS5's
  `B_eq_1`). The transport-key derivation is **NOT a bespoke primitive** — the 2026-08-04 "bespoke
  a vendor net-auth symbol / `FUN_101f5700` / the vendor registration tag / 63-byte-secret, needs emulation" conclusion was
  analysing a **stubbed dead branch** (path A, `or eax,-1; ret 8`, verified byte-identical in the live
  process). PS4 registration is the **same table mechanism as PS5** (`FUN_101fcda0`, a mirror of PS5's
  `FUN_101fd830`): `K = table[context[397]&0x1f]` (transposed column, stride 0x20) with `be32(PIN)` folded
  into `K[12..16]`; the IV material is wrapped into the context at offsets `0x191`/`0xc7` (same as PS5) via
  `w[i]=((t[i]^m[i])+0x29+i)&0xff`. **Only four constants differ from PS5:** key table (`DAT_102f873c`), wrap
  table (`DAT_102f936d`), wrap bias (`+0x29` vs `-0x2d`), and context key (`B_eq_0` vs `B_eq_1`). All four
  cap61–cap64 pairings reproduce key **and** material exactly. Reversed by a live Frida hook on our own client
  + static analysis of our own DLL. **All PS4 work is now
  landed:** (i) control-KDF; (ii) streaming path (imported record); (iii)
  **registration KDF + material wrap implemented into the seam** — PS4 tables added to
  `halyard-v1-constants.json`, `HalyardRegistrationKdf`/`Secrets`/`Cipher` + `HalyardInteropConstants` +
  `AppRegistrationCipher` family-keyed by console platform, `NOTICE`/`CLAUDE.md` amended, and a bundle
  round-trip test added (the C# seam reproduces cap64 byte-for-byte, verified locally against the captures-folder
  vector). **(iv) The live pairing-from-scratch run is DONE and succeeded `[V]` (2026-08-05)** — a PS4
  (`PS4-<redacted>`, discovered on 987) paired from scratch from the Ripcord UI, which confirms the piece byte-level
  verification cannot: that the console *accepts* a request Ripcord originates, not merely that we reproduce a
  captured one. **PS4 has no open items.** See the `2026-08-05` research-log rows and the
  captures-folder `pathB_groundtruth.md` / `ps4_regist_full_solution.json`, and
  `docs/protocol/ps5-local-discovery.md` PS4-family section.

### SOLVED — Settings page killed the app: a native probe on the UI thread (2026-08-06)
**Pre-existing, and it predates the Stage A work.** Opening Settings terminated the process every time on this
ARM64 host: no managed exception, nothing in `crash.log`, window simply gone. WER records a stowed exception,
`0xc000027b` with `E_UNEXPECTED` (`0x8000ffff`), faulting module `Microsoft.UI.Xaml.dll`.
**Cause.** `VideoCapabilities.IsCodecDecodeAvailable` — `MFStartup` + `MFTEnumEx` — cannot be called from the
WinUI UI thread. `SettingsPage` called it inline from `Page_Loaded`. `AboutPage` has always run the identical
query through `await Task.Run(...)` and has always worked. Two call sites, one hazard, and only one of them
knew about it.
**Found by running the app** and driving it through UI Automation, then bisecting:
- reproduces on the **pre-Stage-A-step-10** `SettingsPage` → not a regression from the extraction;
- reproduces with the **pre-H.264-fix** native build → the codec detector is not implicated;
- reproduces without the Stage B style split → not the resource dictionaries.
What the extraction *did* change is that the crash became findable: the probe is a seam now, so it could be
given a type that carries the constraint.
**Fix.** `IVideoCapabilitiesProbe` returns `Task` for all three queries, and `NativeVideoCapabilitiesProbe`
wraps each in `Task.Run`. Asynchrony here is not about throughput — it is what makes "must not run on the UI
thread" a property of the interface rather than folklore. `LoadAsync` applies stored settings synchronously
first so the page renders real values immediately, then awaits the probes; the GPU picker gets the same
treatment, since enumerating adapters builds a D3D12 device per adapter.
**The lesson worth keeping.** The `try`/`catch` around that call was never protecting anything — a stowed
exception is not catchable — so it read as safety while the failure it was written for took the process down
regardless. A guard that cannot catch what it names is worse than no guard, because it stops the next person
looking.

### SOLVED — PS5 "audio but no video" was an H.264 slice misread as an HEVC parameter set (2026-08-06)
**Root cause found and fixed** (`VideoRenderer.cpp`, `DetectAnnexBCodec`). The console was never at fault: it
sent exactly the H.264 that was requested, and the client put it through an HEVC decoder.
The detector tested the HEVC NAL type first and accepted it on the type alone:
```
hevcType = (b0 >> 1) & 0x3F;
if (hevcType == 32 || 33 || 34) -> HEVC       // VPS_NUT, SPS_NUT, PPS_NUT
```
An HEVC NAL header is **two** bytes; an H.264 one is a single byte of `forbidden_zero(1) | nal_ref_idc(2) |
nal_unit_type(5)`. An ordinary H.264 slice with `nal_ref_idc = 2` is `0x41` (non-IDR) or `0x45` (IDR), and
`(0x41 >> 1) & 0x3F` is **32 — VPS_NUT exactly**. Every H.264 stream is full of those bytes, so the test never
distinguished the codecs at all; it merely ran before the H.264 test. Whichever access unit arrived first
therefore decided the session: opening on a slice rather than a parameter set "succeeded" with the wrong
answer, latched `m_codecDetected`, rebuilt the decoder as HEVC, and fed it H.264 for the rest of the session.
**The capture that settled it** (2026-08-06, an ARM64 laptop's integrated GPU) — the opportunistic F8 report this entry
previously asked for, and it split the hypotheses on the first try:
```
codec              H264   hdr=False
decoder            HEVCVideoExtension (DXVA) — stream is HEVC, overriding the H.264 request
decoder diagnostic samples=0 hr=0x00000000 out=NV12 coded=1280x720 geom=0 nal=41,00 head=00000001 tries=1
frames             0 decoded, 0 presented
audio frames       1547 decoded, 0 skipped
bitrate            2462 kbps
```
Every field is consistent and none of it needed guessing: video **is** arriving (bitrate, audio alive), the
decoder produced no samples with **no error** (`hr=0x00000000` — an HEVC decoder fed H.264 simply never emits),
geometry was never learned (`geom=0`), and `tries=1` shows the wrong verdict landed on the very first submit.
`nal=41,00` names the exact byte that caused it — and `00` is itself proof, since HEVC forbids
`nuh_temporal_id_plus1 = 0`.
**The fix.** Only a *parameter set* may decide the codec, and an HEVC one must satisfy the rest of its header:
`nuh_layer_id == 0` and `nuh_temporal_id_plus1 == 1` (parameter sets are base layer, TemporalId 0), plus the
forbidden-zero bit. `0x41,0x00` decodes as layer_id 32 and temporal_id_plus1 0 — two independent violations,
now two independent rejections. A slice can no longer decide anything, because its header carries nothing that
separates the codecs; an access unit without parameter sets is unclassifiable and the caller retries, which it
already did and had simply never needed to.
**Correcting this entry's own earlier review.** The 2026-08-05 renderer read recorded that "`DetectAnnexBCodec`
retries on every submit until a parameter set gives a verdict (not once)". The first half was right and the
parenthesis was the point — but "until a **parameter set** gives a verdict" is not what the code did. It
retried until *any* verdict, and a slice always produced one. That misreading is what let this section rule out
the actual cause and spend its effort on the stream instead. Worth keeping visible: the loop was read
correctly and the predicate inside it was not.
**Also disproven for this instance:** the leading hypothesis was a lost initial IDR with no recovery path. It
is not needed to explain any of the above, and `tries=1` rules it out directly — the fault was decided before
loss could matter. The underlying gap it identified is real and stays open on its own merits, below.
**Confirmed live (2026-08-06):** a PS5 H.264 session came up successfully on the fixed build.
One caveat worth keeping rather than dropping: the original fault was *intermittent* — it once worked on a
retry with no code change — so a single success cannot by itself distinguish "fixed" from "got lucky". The
strong evidence remains the root cause being read out of the code and matching every field of the capture. The
detail that would settle it conclusively is cheap: take an F8 report during a **working** H.264 session and
check the decoder row now names an H.264 decoder with **no** "overriding the H.264 request" suffix. If it
still says HEVC, the stream really is HEVC and something else is going on.

### Stage B — progress, and what is owed (2026-08-06)
**Landed.**
- **Design system split** into `Ripcord.Tokens/Text/Surfaces/Motion.xaml` behind the existing entry point. A
  4px spacing scale (`x:Double` + `Thickness` pairs), five icon-size tokens, radius semantics, motion durations
  and easings aliased onto WinUI's own.
- **Eleven of thirteen page-local styles merged** into the shared set. Six were exact duplicates; five were
  *not* duplicates but a collision — `RowLabelStyle`/`RowValueStyle` meant different things in AboutPage and
  SessionPage. Now `RipcordDetail*` (body, read-and-copy) and `RipcordInstrument*` (caption, scanned).
- **`AppEffects`** reads transparency and high contrast, which nothing read before. Vendor wash → 0 and family
  marks → system brush in high contrast; Mica suppressed when transparency is off, and dropped for the
  duration of a stream (opaque video over it; power win on a handheld).
- **One call site for the native capability queries**, enforced by `NativeCapabilityAccessTests`.
**Owed, in the order it should be picked up.**
- [x] **The no-page-local-styles test — landed.** `PageStyleTests` fails the build if a page declares a keyed
      `Style`. Two moved out to make it pass: About's section header (its 16px lead-in now sits at the two call
      sites, where a margin is visible rather than baked into a style) and `StepDashStyle`, which the test
      caught and which turned out to be a genuine shared primitive. Exemption is item templates and an items
      control's container style, one key listed.
- [x] **`SettingsControls` measured and adopted.** A trimmed Release publish produces the **identical 37 ILLink
      warnings** with and without the package, and the same published size to a tenth of a megabyte — it is
      trim-neutral. SettingsPage is now 203 lines of `SettingsCard` rows rather than 438 of hand-rolled
      grid-in-border, and HDR is a `SettingsExpander` because the readiness checklist is why anyone opens it.
  - **This also answers "whether WinUI 3 itself trims cleanly", which was open.** It does not, but it fails in
    a contained way: all 37 warnings are IL2075/IL2081 from CsWinRT's ABI layer (generic fallback initialisers
    for `IReadOnlyDictionary`, `IVectorView`, `IAsyncOperation` and friends). **None are from app code.** The
    remaining blockers to `PublishTrimmed=true` are unchanged — `Ripcord.Cloud.Halyard`'s 6 × IL2026 and one
    IL2075 in `Ripcord.Core`.
- [x] **IA: `NavigationView` retired.** Two-layer window: a chrome `Frame` plus the stage. Settings and About
      are title-bar commands that *navigate*, so back reaches them — under the pane there was no back at all.
      Initial focus now lands on a console (`IInitialFocusTarget`, seeded at low priority because a frame's
      `Loaded` fires before its content page has populated), which was the actual argument for removing the
      pane. Also deleted one of two "Add console" affordances.
- [x] **HomePage adapts to console count — landed.** Three layouts: empty state at zero, a hero at exactly one
      (the console is the page, a full-width accent Play button holds focus, "Add another console" is a quiet
      link), the card grid at two or more. Breakpoints in effective pixels are in, and page content is capped
      at 1400 and centred.
  - **Action labels took the player's verb at the same time**, because a hero saying "Play" beside a grid
    saying "Wake & connect" is incoherent: `Play` / `Wake & play`, and `Can't reach it` for offline.
    "Connect" stays in diagnostics, where it is the name of a mechanism rather than an invitation.
  - **Deviation from the plan, deliberate:** it calls for a separate `WelcomePage` at zero consoles. The
    existing empty state already renders that content in place, so a page plus navigation buys identical
    pixels. Worth building when first-run account setup lands and Welcome has something of its own to do.

### Fixed — the "slider focus trap" was a tooltip (2026-08-06)
- [x] **Root cause: `FocusPilot.DirectionalRoot` treated every open `Popup` as the focus search root.** A
      tooltip is a popup, and so is the dimmed smoke layer behind a `ContentDialog`. Neither holds anything
      focusable. Whenever one was the topmost popup, `FindNextElement` searched inside it, found no candidate,
      and directional navigation silently did nothing.
  - **It presented as four unrelated bugs**, which is why it took a hardware pass to see: "the pad stops
    responding sometimes", "focus dies after closing the Y menu", "Back removes the dimming but leaves the
    dialog", and "Up/Down will not leave the bitrate slider". The slider was simply where a user sits still
    long enough for a tooltip to appear.
  - **Two fixes were written against the wrong cause and neither worked** — `IsFocusEngagementEnabled="False"`
    and a tab-order fallback. In hindsight that was the evidence: a correct fix for the stated cause failing
    twice meant the cause was wrong. The engagement setter is kept on its own merits (the state really is
    unreachable in a desktop app) but is documented as never having been observed to help.
  - **Fixed** by requiring a popup to hold something focusable before it counts — the property
    actually being relied on, rather than a type check that would need a list of popup types kept current.
  - **The residual was a second, unrelated cause, and it is now measured rather than theorised.** With the
    popup bug fixed, focus left the sliders but SKIPPED a row. A geometry probe gave the answer outright:
    `BitrateSlider` occupies x 776-996 (its value readout sits to its right and pushes it left) while every
    `ToggleSwitch` occupies x 1008-1080. **Twelve pixels apart, zero overlap** — and XY focus's default rule
    only considers candidates that overlap on the perpendicular axis, so a slider and a toggle are invisible
    to each other. The ComboBoxes (x >= 863) do overlap, which is why focus stepped straight to them.
  - **Fixed with `XYFocusUp/DownNavigationStrategy="RectilinearDistance"` on the settings page.** Projection
    was tried first and could not have worked — it projects the focused element's bounds along the direction
    of travel, which still requires perpendicular overlap. RectilinearDistance ranks by distance and needs
    none.
  - **Three wrong guesses preceded one measurement.** Focus engagement, then an ancestor-walk heuristic, then
    Projection. The range-control special case in `FocusPilot.MoveFocus` written for those theories has been
    removed: instrumented against real markup, the primary search always returned a candidate, so it never
    fired once. Lesson recorded because it repeated: when a plausible fix fails twice, the premise is what to
    re-examine, not the implementation.


### Stage C — step 2 landed, step 3 is gated (2026-08-06)
**Standing note for this branch:** every UI change since 2026-08-06 has been verified by launching the app and
driving it through UI Automation, not by building it. That habit exists because building cleanly and passing
182 tests said nothing about a Settings page that crashed on open, and because the accessibility work above
crashed on launch the first time and was caught the same way.
- [x] **Step 1** (search-root fix, activation chain, `FocusState.Keyboard`) — landed earlier.
- [x] **Step 2** — `NavIntentReader` and `InputModeTracker` extracted into `Ripcord.Core.Input`, pure and
      clock-injected like `ExitGestureDetector`. 23 tests. `MainWindow` keeps only the half that needs a
      window (moving focus).
  - `InputModeTracker` **has no consumer yet** — `InputHintBar` (step 9) is the one that reads it. Tested
      groundwork, not live behaviour, and its feed points are deliberately unwired: a tracker that is fed but
      never read would look verified while nothing could show a wrong feed.
  - **Pad navigation is not verified end-to-end.** The extracted logic is unit-tested and the app launches,
      but driving the actual pad needs a physical controller. On the hardware list with everything else.
- [x] **Step 3 — `InputRouter` + `InputScope` landed 2026-08-06.** One reader of the pad for the whole app;
      `MainWindow._navControllerSource` and `SessionPage.IsCapturingInput` both deleted. `InputScopeStack` is
      portable and has 9 tests. The remap is applied once, in the router, and the session's
      `MergedInputSource` now takes an explicitly empty one. The two things this claims to fix are exactly the two that require
        hardware: **a DualSense working in the menus** (it previously worked only in a stream, because the
        chrome read GameInput only), and **the mid-session dialog** — open the disconnect prompt with a
        controller and check the pad reaches its buttons, that the combo that opened it does not stay held
        inside the game, and that "Stay connected" resumes forwarding.
  - Also worth a glance on that pass: menu navigation generally (auto-repeat, deadzone, B-to-go-back), since
    the whole path from frame to focus was rewired.
- [x] **Step 4 landed 2026-08-06** — `FocusPilot` (focus mechanics out of `MainWindow`, ~200 lines), right-stick
      scroll, and North → context menu.
  - Making North work required the cards to genuinely carry a `ContextFlyout`. They never had one: the XAML
    comment claimed the overflow flyout "is also wired as the card's ContextFlyout" and it was not — they
    handled `ContextRequested` and built a menu by hand. WinUI cannot raise `ContextRequested`
    programmatically, so rather than a pad-shaped second path the cards now carry a real flyout and
    right-click, the menu key and North open the same object.

### Stage A — what landed, and what still needs a console (2026-08-06)
All eleven steps of Stage A are in. Two new assemblies and one moved folder:
- **`Ripcord.Presentation`** (`net10.0`) — view-models, flow state machines, and everything deciding what a
  surface *says*. `PresentationPortabilityTests` reflects over its referenced assemblies and fails on anything
  matching `Microsoft.UI*` / `Microsoft.Windows*` / `WinRT*` / `Avalonia*` / `Gtk*`.
- **`Ripcord.Presentation.Halyard`** (`net10.0`) — the PlayStation implementations of its seams, plus
  `HalyardAppServices.Create`: the one place a front end names Halyard.
- **`Ripcord.Core/Consoles/`** — `PairedConsole`, `IPairedConsoleStore` and the credential store moved down
  from the WinUI project. `PairedConsole.ToPairingRecord` is now an extension on the Halyard side, so the
  record is a plain credential holder and the dependency arrow points the right way.
**181 tests**, none of which need a console, a GPU or a window. They cover things that previously could only
be observed by connecting to real hardware and watching: the sampling-interval floor that stops a delayed
timer tick reporting 1610 fps and permanently poisoning a peak that never decays; "resolution pending" vs
"resolution unknown"; that only `IsHdrOutput` lights the HDR pill; that switching off HEVC clears the HDR
request rather than leaving it set-but-disabled to reappear later.
**Six seams**, all following the same rule — a device gets an interface, plain data gets a parameter:
`IConsoleScanner`, `IConsoleRegistrar`, `IConsoleReachabilityProbe`, `IConsoleWakeCoordinator`,
`IVideoPipelineStats`, `IVideoCapabilitiesProbe`, plus `IShellNavigator` for window-level operations.
Two flags deleted rather than moved: `SettingsPage._loading` (fourteen handlers checked it) and the
`AddConsolePage` scan-generation guard that was being evaluated at the wrong time.
- [x] **Live pass done (2026-08-06).** All three verified against real hardware:
  - **Step 8** — an existing pairing still loads and streams, so moving credential-store construction into the
    composition root did not disturb the credential path.
  - **Step 9** — the diagnostics overlay reads correctly through a live session.
  - **Step 10** — settings save and reopen correctly, so the rewritten save path and the code-attached
    handlers behave as the unit tests claimed.

### Fixed en route — a reachable crash in the add-console flow (2026-08-05)
Worth recording because of *how* it was found rather than what it was. `AddConsolePage.StartScan`'s `finally`
disposed its `CancellationTokenSource` but left `_scanCts` referencing it, so once a scan had run to completion
the next `CancelScan()` called `Cancel()` on a disposed source — which throws `ObjectDisposedException`. The path
was ordinary, not exotic: let the 4-second scan finish, then click a discovered console, and
`OnDiscoveredConsoleClick` → `GoToLinkStep` → `CancelScan` faulted out of a synchronous click handler. It
survived because the *other* ordering — clicking while the scan is still running — cancels a live source and is
fine, and because nothing could exercise the flow without a console on the LAN.
Fixed in `AddConsoleFlow` (release ownership before disposing) and caught by a unit test the moment the state
machine became testable, which is the argument for Stage A in one bug.

### Console-card layout — fixed cell height is a standing constraint (noted 2026-08-05)
The clipped "Played 31 min ago" line is fixed (the container's 12px gutter margin was being subtracted from
`ItemsWrapGrid.ItemHeight`, so the card was 164 tall while its rows were sized for 176), and the slack now
lives in an empty row so a shortfall closes up whitespace instead of chopping text. Two limits remain, both
for Stage B's card redesign rather than a patch:

### Track A — Live-test the streaming-quality work
> **Plan written 2026-08-02:** `captures/console_session_plan.md` (captures folder) batches every remaining
> hardware-gated item across this track and Tracks B/C into one trip, in a fixed order — Phase 1 needs the
> console *asleep*, a state you get once per session, so the ordering is load-bearing rather than advisory.
- [x] ~~Senkusha RTT + MTU probes~~ — implemented and byte-verified against two captures (Track C).

### Track B — Phase 1 production-path gaps
The stack connects and streams; these are the bits that still lean on dev-machine scaffolding.
*(Already done, previously listed here: session factory (`HalyardSessionFactory`), DPAPI-backed credential
store (`PairedConsoleStore`, `dpapi:` prefix), pairing UX (`PairConsoleDialog` → live registration), first
live end-to-end connect.)*
- [x] ~~**Production secrets path — the one real shippability blocker.**~~ — **RESOLVED 2026-07-30.** The
      generic protocol constants (~2 KB: both KDF tables, the four field context keys, the registration key
      table, the material wrap table, the selector offset) are now bundled with the build as an embedded JSON
      resource, read by `HalyardInteropConstants` as **step 4** of the existing resolution chain. A plain clone
      can pair and stream.
  - **Precedence is unchanged for developers:** env override → platform config dir → dev-tree fixture →
    bundle. Local material still wins, so you cannot silently end up testing against the bundle. Every loader
    reports which path won via its `source` string, and that surfaces in the diagnostics overlay — read it
    rather than assuming.
  - **Only generic values ship.** Nothing per-console or per-account: no registration key, pairing record,
    session key, device id, or account id. `BundledInteropConstantsTests.Bundle_CarriesNoLiveVectorMaterial`
    enforces this by scanning the embedded JSON for those field names, so a future regeneration that sweeps in
    the vector half fails the build rather than shipping.
  - **An inert build is one flag, not a refactor:** `-p:BundleInteropConstants=false` omits the resource;
    `IsBundled` goes false, both accessors return null, and the session degrades to the passthrough stub with a
    clean message. Verified by effect rather than absolute count, since totals drift with suite growth and host: the flag turns exactly the **4 `BundledInteropConstantsTests` inert** and the suite stays green (measured 2026-08-02 on `main`: 424/5 default → 420/9 with the flag; the earlier "413 pass / 4 skip" was a correct snapshot of a smaller suite, not an error). Keep this working — it is the whole reason the
    constants are data behind a provider rather than inlined literals.
  - Note the flip side of shipping them: they are now in git history permanently, so the decision is not
    reversible in the "make them disappear" sense. Forward reversibility (produce a clean build) is what the
    flag buys.
  - The first-run **extractor** idea is therefore dropped rather than deferred — it existed to avoid shipping
    these values. If the Linux/Steam Deck direction ever needs a per-user extraction path instead, the seam is
    still there and the bundle is just one more provider behind it.
- [x] ~~**Console wake.**~~ — **LAN wake SETTLED, IMPLEMENTED, AND VERIFIED END-TO-END 2026-08-03 [V].** A real console in rest mode woke from our own client and reached the connect flow (the stream then blocks on the separate sign-in gap below, not on wake). The two fixes that made it work — broadcast SRCH probe, source port 9303 — were found by diffing our packets against cap49; that the console accepted the wake also confirms the credential derived from the stored registkey is correct. It is a purely local
      exchange; the cloud is not involved. Proven by `cap49`, captured with the console's internet blocked at
      the router, which is what makes the "no cloud" claim evidence rather than assertion.
  - **The protocol** (all UDP 9302): `SRCH` → `620 Server Standby` → a plaintext `WAKEUP * HTTP/1.1`
    datagram → console wakes → `SRCH` → `200 Ok`. The one per-console value, `user-credential`, is the
    registration key as a base-16 integer in decimal — derivable from the `HalyardPairingRecord` we already
    persist, so no new pairing state. `HalyardWakeClient` implements it; `WakeClientTests` pins the payload
    to the captured bytes.
  - **This corrects the entry's own three-part claim from 2026-08-02, all of which turned out wrong.** LAN
    wake was said not to exist in the tree (it does now, and it was always in the protocol); it was said to
    ride the advertised `host-request-port` (it goes to 9302, so the 987-vs-997 question is moot); and the
    whole item was filed behind the OAuth/cloud decision (it needs neither). The lesson is the recurring one
    this file keeps re-learning: a "does not exist / needs X first" note is only as good as the capture
    behind it, and here there was none.
  - **`620` came good.** The standby status code, removed on 2026-08-02 as untraceable, is in `cap49`
    verbatim. Right all along, now sourced — `HalyardSearchClient` records the round trip.
  - **Still open — the wiring, and the reverse.** (a) The connect path should offer to wake a `620`/standby
    console and then poll `SRCH` until `200` before proceeding; `IsAwake` is detected today but surfaced only
    in `PairConsoleDialog`, not acted on at connect. (b) The **awake → rest mode** command is not yet
    captured — in `cap49` it went over the encrypted Takion channel after the plaintext TCP control channel
    closed. That is the remaining piece, and it needs a capture with that session's stream keys, not a
    desk-derivable one.

- [x] ~~**Console user sign-in passcode.**~~ — **DERIVED, IMPLEMENTED, AND VERIFIED LIVE 2026-08-03.** A locked console now prompts for the passcode and signs in; wrong-passcode retry (cap51) and the per-attempt counter both confirmed working against real hardware.
      Distinct from the pairing PIN: this is the PS5 *user account* login passcode (4 digits), demanded when a
      session starts against a signed-out / locked user profile. The vendor client prompts for it; we have no
      flow, so an awake-but-locked console pairs and wakes but never streams.
  - **Mechanism located [V] from cap50 (2026-08-03); only the PIN encoding is still [X].** The sign-in is a
    **binary control-channel exchange** on the TCP 9295 connection that stays open after `/sess/ctrl`, not
    HTTP and not Takion. For a locked user the console pushes a **`0x0004` sign-in prompt**; the vendor
    replies with a **`0x8004`** frame carrying the encrypted PIN (4-byte payload); the console then sends a
    **`0x0033` session-ready** frame and only *then* accepts the Takion `INIT`. Frame format is
    `[u32 payload_len][u16 type][u16 flags][payload]`.
  - **Ripcord's two defects, confirmed on the wire.** (a) It has **no handler for `0x0004`** — it answers the
    `0x00fe` heartbeats and nothing else, so it never submits a PIN. (b) It fires the Takion `INIT` ~0.08 s
    after `/sess/ctrl`, *before* the sign-in handshake; the vendor waited ~6.5 s. The console sends Ripcord
    the identical prompt and Ripcord ignores it, so it never unlocks and every `INIT` is dropped.
  - **To build it:** handle the `0x0004` prompt (surface a PIN entry in the app), submit `0x8004` with the
    encoded PIN, and gate the Takion bring-up on the `0x0033` session-ready rather than firing immediately.
  - **PIN encoding DERIVED [V] 2026-08-03.** the `0x8004` payload decrypts to the four ASCII digits that were typed, so the
    transform is the **same §2.1 control-field cipher as RP-Auth**: plaintext = the 4 ASCII digits,
    ciphertext = `AES-128-CFB(control_key, field_iv)`, context key = selectorOne, **counter = 5**. The counter
    is not new state — it is the existing per-connection field counter continuing past the five `/sess/ctrl`
    fields (RP-Auth=0 … RP-StreamingType=4) onto the same kept-open TCP connection. So the crypto is entirely
    reuse of the working control-field path; only the framing (`0x8004`) and the trigger (`0x0004`) are new.
  - **Nothing left to capture — this is now purely an implementation task**, spanning three layers: the
    binary control-channel codec (parse `0x0004`, emit `0x8004`, recognise `0x0033`), a PIN-entry UI in the
    app, and gating the Takion bring-up on `0x0033` instead of firing immediately.
  - **Superseded, recorded honestly:** an earlier pass this day concluded "the passcode is not in cap50." That
    was wrong — it examined HTTP and Takion but not the binary control channel, which carries it. Lesson:
    enumerate every transport channel before declaring a negative.
- [x] ~~**The OAuth decision — split into three, because it was never one decision.**~~ — **THE DECISION IS
      CLOSED (2026-08-07);** see the status blocks inside. Items (2) WAN play and (3) cloud wake are tracked by
      their own notes below — (3) is done, (2) is blocked on the push channel and STUN rather than on policy,
      and (1) account-SSO pairing remains genuinely unbuilt. Kept open-form below because the sub-items still
      carry live status. It originally sat unresolved as
      a single "decide scope" item, which is probably why it never got decided: LAN-only play needs none of
      it, so the item reads as skippable, while three quite different capabilities hide behind it. They are
      independently choosable:
  1. **Account-SSO ("online") pairing** — pair without walking to the console for a PIN. This is a *pure
     PSN-cloud flow* (tier 1), confirmed in `ps5-network-architecture.md` across a reconnect and a
     brand-new device's first connection. We implement only the PIN "Link Device" path today; that same
     doc calls the split "the real remaining gap, not 'first-time pairing' in general."

     > **✅ SOLVED & BUILT (2026-08-31). Remaining: the presentation/UX wiring only.** The blocker below —
     > "the transport key derives from an input we did not capture" — is resolved: **the seed is not derived,
     > the console DELIVERS it.** The client sends ephemeral `data1`/`data2` (field-cipher key/material) in the
     > cloud `commands` call; the console field-encrypts the registration seed with them and returns it as
     > `customData1` (double-base64) on the push channel; the client decrypts it (`HalyardControlFieldCrypto` +
     > bundled `contextKey`) → seed → `key' = seed XOR registrationTable[selector]`. Verified byte-exact against
     > the vendor client's own `session+0x10` on multiple fresh pairings; see the captures-folder
     > `nopin_response_key_callchain.md` (UPDATE 27–38) for the full trail and `ps5-cloud-session-api.md` /
     > `ps5-session-establishment.md` for the spec. This retro-corrects the falsifications below: they were
     > right that `data1/2` don't *directly* key the response — the missing layer was `customData1`.
     >
     > **Built on `main`** (all tested without hardware): `HalyardAccountSeedDelivery`
     > (the seed crypto), the cipher's account path (`BuildAccountRequest`), `AccountSeed` threaded through the
     > registration client, the push channel surfacing `customData1`, and `HalyardAccountPairing` — the coordinator
     > that runs the whole flow (session → command → `customData1` → seed → register → pairing record) with an
     > end-to-end round-trip test.
     >
     > **✅ PRESENTATION/UX WIRING LANDED 2026-09-03. Remaining: a live run.** Account pairing is now an app
     > action, from the graph to the button:
     > - **`IAccountConsolePairing`** (`Ripcord.Presentation/Pairing/`) — the portable seam, deliberately
     >   *alongside* `IConsoleRegistrar` rather than folded into it: the code route is a purely local exchange
     >   that has to keep working in a build with no account credential, and one interface would have given it a
     >   cloud dependency it does not have. `CheckAvailability` answers about the **build**, not the current user
     >   (whether someone is signed in and whether the account lists this console both change while a flow is
     >   open, and the flow already knows them), so it can be asked once, synchronously, before the affordance is
     >   offered. `UnavailableAccountPairing` is the null object, mirroring `UnavailableAccountSession`.
     > - **`HalyardAccountConsolePairing`** (`Ripcord.Presentation.Halyard/Pairing/`) — resolves the crypto,
     >   gathers the token + push-server + socket, and hands `HalyardAccountPairing` a fresh `HalyardPushChannel`
     >   per attempt (the socket is single-use; pairing is a thing users retry). Cloud refusals come back as a
     >   result with a reason, not an exception.
     > - **The context key travels with the cipher.** `IHalyardRegistrationCipherResolver.Resolve` now returns a
     >   `HalyardRegistrationCipherResolution(Cipher, Source, ContextKey)` instead of an `out string`. The account
     >   route needs the field context key to decrypt the delivered seed, and resolving it through a second path
     >   would let a developer's fixture serve the registration while the bundle served the seed decrypt — which
     >   surfaces only as a seed that decrypts to noise, deep inside a pairing. Pinned by
     >   `ContextKey_ComesFromWhicheverSourceWon`.
     > - **One gateway, built lazily, feeds both account seams.** `HalyardAppServices` used to build the gateway
     >   inside `BuildAccountSession`; it now memoises `TryBuildGateway` so signing in and account pairing share
     >   one, and a caller substituting both still pays for neither (`HalyardClientDeviceId` throws on a host that
     >   cannot supply a device id, and a build that will never sign in must not fail to start over it).
     > - **`AddConsoleFlow` has two routes over one runner.** `PairAsync` (code) and `PairWithAccountAsync`
     >   (account) share `RunPairingAsync` — supersede, own the timeout, check on return that this attempt is
     >   still current — because every part of that dance was a bug once and a second copy is a second place to
     >   regress. New state: `AccountPairingOffered`, `CanPairWithAccount`, `AccountPairingNote`, `PairingHint`,
     >   and an `AccountPairingTimeout` (75 s: WebSocket upgrade → session → command → the console generating and
     >   publishing the seed → the same registration POST).
     > - **The WinUI link step** shows the note above the console instructions and puts "Pair with my account" in
     >   the footer's secondary slot — offered, not urged, and one accent button per step. Focus seeds the account
     >   button instead of the code box when that route is the usable one.
     > - **`ProtocolLab accountpair <ip> <duid> [ps4|ps5]`** drives it through the very object the app composes,
     >   not a harness-local rebuild of the same wiring, so a live run verifies the shipping path.
     >
     > **FIRST LIVE RUNS 2026-09-03 — the cloud half works; the registration transport does not.** Driven with
     > `ProtocolLab accountpair <console-ip> <duid>` against `PS5-<redacted>`, signed in as a real account. Reproduced
     > twice, identically:
     >
     > ```
     > · push channel connected
     > « rps:members:created      [REMOTE_PLAY]   ← us
     > · session created
     > · connect command sent (data1/data2)
     > « rps:members:created      [PROSPERO]      ← THE CONSOLE JOINS (~0.75 s)
     > « rps:customData1:updated  [PROSPERO]      ← the encrypted seed arrives
     > · registration seed recovered from customData1
     > « sessionMessage [PROSPERO] action=OFFER reqId=3 error=0   ← it offers candidates
     > · registration failed: HTTP 403, RP-Application-Reason 80108bff
     > ```
     >
     > So **everything the 2026-08-31 solve claimed is now confirmed live**, not merely against the vendor's
     > captured values: the command reaches the console, the console joins, generates the seed, field-encrypts
     > it with our `data1`/`data2`, and we recover it.
     >
     > **The blocker is the transport, and it is the one piece never built.** `80108bff` is the same refusal a
     > PIN POST gets when it skips the SRC3 probe. The account route's control plane is on **9303 over reliable UDP**; we POST over **TCP
     > 9295**. There is no 9303 control transport in the tree. See the RESUME block.
     >
     > **A verification gap found and closed — the seed tests proved nothing.** Every seed-delivery test was a
     > round trip through our own code (`SealSeed` → `RecoverSeed`), sharing the key, material, counter *and*
     > context key — so it would have passed with any of the four wrong, and the "verified byte-exact" claim
     > rested entirely on ad-hoc captures-folder analysis with nothing in the suite holding it. The cap107 tuple in
     > `nopin_response_key_callchain.md` is a complete ground truth, so it is now a fixture (`SeedVectors` in
     > `registration_crypto_vectors.json`) and a `SkippableFact`
     > (`LiveRegistrationVectorTests.AccountSeedDelivery_ReproducesTheConsolesDeliveredSeed`): our `RecoverSeed`
     > reproduces the vendor's own seed byte-exactly from the console's captured `customData1`. It also pins a
     > detail worth knowing — **the ciphertext is 17 bytes for a 16-byte seed** in all 16 captured values, so
     > "take the first 16" is tested rather than assumed.
     >
     > **Fixed en route, each from capture evidence:**
     > - **The coordinator never left its cloud session.** The vendor's last push frame is a `members:deleted`
     >   for itself; we created a session per attempt and walked away. `HalyardAccountPairing` now leaves on
     >   every path, before the push channel goes down, and the frame log confirms it.
     > - **`accountId` was a JSON string; every capture shows a bare number.** The command's `initialParams` is
     >   now composed to match the captures exactly.
     > - **`User-Agent: RpNetHttpUtilImpl`** was missing; the vendor sends it on every cloud REST call.
     > - **`RP-Application-Reason` was discarded**, so every refusal read alike. `TrySplitResponse` now reports
     >   it — that is what turned a bare "403" into "403, 80108bff".
     >
     > **Falsified, so nobody re-runs them:**
     > - *"Leaked sessions are blocking it"* — no. PSN had already expired the sessions from earlier attempts
     >   (readback: `(gone)`). The leave fix is correct hygiene, not the cause.
     > - *"The `commands` field set is wrong / needs `data3`, `supportCmd`, `protocolVer`"* — no. cap96, cap97
     >   and cap107 all show exactly the six fields we send. The earlier trim was right, and `data3` does not
     >   appear in this call at all.
     >
     > **[X] Open, behavioural — a console paired seconds after waking refuses.** The two runs that paired
     > immediately after a cloud wake got `action=TERMINATE, error=0` and **no join**; the two that let it
     > settle ~45 s both joined and delivered the seed. Four data points: a strong correlation, not proof. If it
     > holds, the app's account-pairing path needs a readiness wait rather than firing as soon as `SRCH` says
     > awake — and note `TERMINATE` carried `reqId=4`, i.e. the console's counter was mid-conversation, which
     > is unexplained.
     >
     > **[X] Dead code found — `HalyardCloudClient.GetSessionsAsync` can never work.** A bare
     > `GET /remotePlaySessions` is a 400: the readback requires `X-PSN-SESSION-MANAGER-SESSION-IDS`, so there
     > is no enumeration endpoint and a session whose id is lost cannot be found or left. `ProtocolLab sessions`
     > is therefore id-based. Either give `GetSessionsAsync` the header and ids, or delete it.
     >
     > **Fixed en route — the cloud console list was cancelled by the user's own click.** The account list lookup
     > rode the *scan's* cancellation token, and picking a console cancels the scan, so a cloud that had not
     > answered by the moment the user clicked never answered at all. Invisible while the id only bought a remote
     > wake (it was filed as optional enrichment); not invisible now, because whether the account knows this
     > console is what decides whether the route is offered. The lookup now owns its own `_cloudCts`, superseded
     > by the next lookup and cancelled only by the flow's disposal, and its result is applied **through**
     > `Mutate` so a list landing while the user is on the link step recomposes the state instead of sitting in a
     > field nobody re-reads. Both halves are pinned
     > (`AccountPairing_CloudListArrivingAfterTheUserHasMovedOn_StillEnablesIt`).
     >
     > **What is left is a live run**, and it is the genuine unknown: the seed delivery was verified byte-exact
     > against the *vendor* client's own value, never by Ripcord completing a pair. Nothing below this banner
     > still blocks — it is preserved as the historical trail of how the key source was run down.
     - **Scoped 2026-08-07 from cap4; see spec §2.0.1 for the derivation.** It is a smaller job than it
       looked, and blocked on one specific unknown rather than on breadth:
       - **Body layout needs no work at all.** The account-route request body is 587 bytes — the *same*
         480-byte context plus the *same* 107-byte `Client-Type`/`Np-AccountId` field our PIN-route builder
         already produces. Verified by recomputation, not assumed from the spec's prose.
       - **Transport is derivable and mostly derived**: HTTP/1.1 over a reliable-UDP framing on 9303
         (2-byte big-endian header, top two bits set, low 14 bits = chunk length; two 16-bit connection tags;
         chunks concatenate within a datagram; 5-packet INIT/COOKIE prelude). Note the whole control plane
         moves to 9303 on this route — `init` and `ctrl` too, not just `rgst` — so this is a second transport
         behind the existing seam, not a one-off for pairing.
       - **THE blocker: the response key schedule [X].** Three hypotheses now falsified, each with a test:
         - *"passcode 0 / any pinless table entry"* — no. IV-free CFB block oracle over all 32 entries, both
           families, zero hits (`NoPinRegistrationVectorTests`, from cap63).
         - *"`RP-Hmac` authorises it"* — no. The older client (cap63) omits the header entirely and still
           pairs; it was a newer-client addition in cap4.
         - *"the cloud `commands` `data1/2` key it"* — **no, falsified 2026-08-07 from cap64/cap65**, the
           correlation capture that was finally taken (Fiddler saz + raw pcapng together, so both halves are
           readable for one event — it turned out to be practical after all). 24 derivations of `data1/2`
           (direct, reversed, table-fold, SHA-256, HMAC-SHA256) fail to decrypt the PS5 response to the
           captured registkey (`NoPinKeyCorrelationTests`, oracle self-validated on a known PIN key); and the
           PS4 (cap65) paired over the same 9303 route with **no `commands` call at all**, so it never had
           `data1/2` in the first place. The "data1/2/3" values are now falsified in *both* roles they were
           ever proposed for (session crypto, and now registration auth).
       - **Where it goes next.** Because the PS4 had no cloud trigger, the key source must be common to both
         families' flows — so look **in-band** (the 9303 INIT `06` packets carry two ~20-byte high-entropy
         blobs in every account-route handshake) or at **account/session material** (OAuth token,
         session-manager rendezvous), not the commands payload. Correlate those against the transport key; and
         on the binary side, finish the request-encrypt `Key1` localisation the RE log already started.
       - **Companion sweep run 2026-08-07 — NEGATIVE (`NoPinCompanionKeySweepTests`).** The natural remaining
         hypothesis, `K = f(companion, …)`, was swept broadly: the companion (and a second companion value) as
         key or message, combined with the context, recovered material, registkey, account id, and the selected
         table entry, through HMAC-SHA1/256, SHA-256, AES-ECB, AES-CMAC, direct/reversed, table-XOR and
         passcode-style fold. No candidate decrypts cap64's response (oracle self-validated on a known key, so
         the negative is real). **So all three input candidates we hold — table entries, cloud `data1/2`, and
         the companion — are ruled out.** The no-PIN transport key derives from an input we did not capture. The
         verification half is fully built (oracle + fixture + sweep harness); what is missing is the *input*.
         Getting it needs a fresh fully-instrumented first-time no-PIN pairing capture (TLS on every cloud call
         *and* 9303 packets, correlated) or binary RE of the client's key derivation — not more function-search
         over what we have. The
         transport and request codec are done — only the key schedule blocks a working no-PIN pair.
  2. **Remote/WAN play** — tiers 1+2. Worth knowing before scoping: the WAN relay is a *real transparent
     media relay*, not just signaling — when the LAN path is unavailable the client re-addresses its
     ordinary tier-3 protocol at the relay, same ports, same framing (`ps5-wan-relay.md`). So this is
     closer to reachable than "implement a whole new transport" suggests.
     - **Push channel DECODED 2026-08-07 (cap66/cap67); one transport blocker left, and it is buildable, not
       RE.** The reachable half was already runnable via `ProtocolLab signaling <duid>` (session → command →
       OFFER). The inbound half is now solved:
       - **The console's candidates arrive over the push WebSocket** — captured by forcing the vendor client
         through mitmproxy with Proxifier (the push connection bypasses the system proxy and the client
         ignores `SSLKEYLOGFILE`, so both easier routes were dead), and excluding the cert-pinned
         `auth.np.ac.playstation.net` with `--ignore-hosts`. Parsed by `HalyardSignalingMessage.TryParse`,
         validated against the real frames by `LiveSignalingVectorTests`. The exchange is symmetric (each side
         OFFERs its own candidates; no ANSWER); the console offers `STATIC`/`LOCAL` (PS5) or
         `STUN`/`STATIC`/`LOCAL` (PS4) on port 9303, with populated `skey`/`localHashedId`.
       - ~~**Remaining transport blocker: a STUN client**~~ **BUILT 2026-08-07** — `Ripcord.Core.Net.Stun`
         (`StunMessage`/`StunClient`), validated against the RFC 5769 vector and a loopback fake server.
         Gathers the reflexive endpoint on a caller-supplied socket (the binding is port-specific). Note the
         vendor's own STUN is authenticated (classic STUN + `USERNAME`/`MESSAGE-INTEGRITY`, its relay tier) —
         we use public servers for reflexive gathering instead, which is server-agnostic.
       - ~~**push-WebSocket client**~~ **BUILT 2026-08-07** — `Ripcord.Core.Net.WebSockets`
         (`IWebSocketChannel`/`ClientWebSocketChannel`, generic) + `Ripcord.Cloud.Halyard.HalyardPushChannel`
         (connects `wss://<fqdn>/np/pushNotification`, pumps frames through `HalyardSignalingMessage.TryParse`,
         surfaces the console's OFFER). Plus `GetPushServerAsync` (the serveraddr lookup) and the
         `HalyardPushServerInfo` model. Dispatch loop validated against the **real captured frames** replayed
         through the channel (`HalyardPushChannelTests` / `LiveSignalingVectorTests`). **[X]** the exact upgrade
         auth header is unconfirmed (bearer token is the scope-implied default; captures show the connect but
         not its headers) — first thing to check if the upgrade is rejected live.
       - ~~**Now purely orchestration**~~ **ORCHESTRATOR BUILT 2026-08-07** — `HalyardWanRendezvous`
         (`Ripcord.Cloud.Halyard.Rendezvous`) sequences the whole dance: create session → start push channel →
         wake command → gather STUN on the media socket → OFFER (reflexive + LAN, re-sent on an interval) →
         return the console's candidates once its OFFER arrives over push. Collaborators are behind seams
         (`IHalyardSignalingClient`, `IReflexiveGatherer`) so the sequencing is unit-tested against fakes
         (`HalyardWanRendezvousTests`): listens-before-triggering, re-offer-while-waiting, timeout, teardown,
         cancellation. `HalyardWanConnection` owns the session + push channel and leaves the session on dispose.
         Runnable against hardware via `ProtocolLab wanconnect <duid>`.
       - **Live-run findings (2026-08-07):** two bugs found and fixed against real hardware. (1) We created the
         session before the push WebSocket connected; PSN binds the session's message channel to the live push
         connection at create time, so `sessionMessage` 404'd — fixed by awaiting `HalyardPushChannel.Connected`
         before create. (2) The push upgrade 400'd because it lacked the required `Sec-WebSocket-Protocol:
         np-pushpacket` subprotocol and the `X-PSN-*` header set — captured from a vendor handshake (cap68) and
         now sent verbatim (`HalyardPushHeaders`). Bearer auth on the upgrade is **[C] confirmed**.
       - **Live bring-up completed to the console-join boundary (2026-08-07).** Every cloud step is now
         confirmed working against real hardware: push upgrade (needed `Sec-WebSocket-Protocol: np-pushpacket`
         + the `X-PSN-*` header set, and bearer auth — all from cap68), session create (needs the push
         connected first), the wake command (the console powers on; command trimmed to the vendor's exact 6
         `initialParams` fields), STUN gather, and the OFFER POST. The session-manager readback needs
         `X-PSN-SESSION-MANAGER-SESSION-IDS`.
       - **THE remaining blocker [X] — the console will not JOIN the session our client creates.** Confirmed
         over a 120 s / 77-offer run: the session exists (readback 200) but stays at 1 member (us); the console
         wakes but never becomes a member, so every `sessionMessage` POST 404s (you cannot message a non-member).
         Not a timing issue — it never starts joining. This is an **authorization gate**: the console joins for a
         registered/authorized remote-play client (the official app), and our harness is not one. Prime
         suspects, both tying into the unsolved account-registration work: the command's `data1`/`data2` (we
         send random bytes; they may be the join-authorization token) or a required remote-play device
         registration our client lacks.
       - **Diagnosed 2026-08-07 to the root, via live tests.** The official app connects off-LAN fine from the
         same network, so it is our client, not config. Then two hypotheses were tested and **both falsified**:
         - `data1`/`data2` are **ephemeral nonces** — they differ every connect (cap64 vs session6, same
           console) and are not derivable from the companion/registkey (broad HMAC/SHA sweep, validated across
           two captures). Not the join gate.
         - **Device id is not the gate either.** The official app's `duid` device-id tail is NOT
           MachineGuid-derived (confirmed same-machine: official `<duid>` vs ours `<duid>`), but
           signing in with the official app's exact device id (via a `RIPCORD_DEVICE_ID` override on the
           harness) still produced `console joined: False`.
       - **CONCLUSION: WAN play is blocked on the account-based (no-PIN) device REGISTRATION — the same
         unsolved `[X]` as the cap63/64/65 key-schedule work, now confirmed from the connect side.** The
         console authorizes the join only for a device holding a real remote-play registration (mirrored into
         the account's cloud device registry at pairing); our client has none, and neither the OAuth device id
         nor `data1`/`data2` substitute for it. Everything else in the WAN pipeline is built and proven live
         end-to-end (push upgrade, session create, wake, STUN, OFFER) — the registration is the one remaining
         brick, and it is genuine reverse-engineering, not a code fix.
       - **Harness aids left in place:** `wanconnect <duid> [timeoutSeconds]` with live `· ` diagnostics and
         readback (session present / console joined), and `RIPCORD_DEVICE_ID` to present a chosen device id.
       - **Send-side gap [X]:** `SendOfferAsync` sends `skey` as zeros and omits `localHashedId`; the console
         populates both. Untested whether the console requires non-zero client values. `localHashedId`'s
         derivation is still unknown — do not fabricate it.
       - ~~**Bonus for the no-PIN thread:** consoles also push a `customData1:updated` with a 16-byte value —
         the right shape for the missing registration key material; capture it during a first-time no-PIN pair.~~
         **CAPTURED AND FALSIFIED 2026-08-20** (cap71/cap72, own VM + own PS5, push channel decoded). Two
         corrections and one live lead:
         - **It is 24 bytes, not 16.** The field is 32 *characters* of **base64**; the "16-byte" reading was
           32 characters taken for hex. Worth noting because the survey test was written with a 16-byte filter
           straight from this note and duly reported nothing while the candidate sat in the frame — a filter
           derived from a hypothesis will confirm it by finding nothing.
         - **It is EPHEMERAL, so it is not registration material.** Two consecutive connects to the same
           already-paired console produced **different** `customData1` values (cap71 vs cap72), with all other
           pairing-scoped fields identical. Same falsification as `data1`/`data2`, by the same method, and
           cheap: it needs two ordinary connects, not a fresh device.
         - **`skey` IS pairing-scoped, and is now the live candidate `[X]`.** The 16-byte non-zero `skey` in
           the console's OFFER is **identical across both sessions** (reqId 1/3 then 5/7), **differs between
           two client devices paired to the same PS5** (VM vs. host machine), and differs again for the PS4.
           So it is stable per (client device, console) pair, which is the shape registration material has —
           and the name "session key" has been quietly implying otherwise. Nothing in `docs/protocol/` claims
           it is per-session, but nothing said it was not.
         - **Not yet evidence either way:** `skey` and derivations of it (reversed, SHA-256, MD5, HMAC over the
           context both ways) were run through `NoPinCompanionKeySweepTests`' block oracle against the cap63
           no-PIN response — **0 hits from 36 candidates**. That negative is *uninformative*, and must not be
           recorded as a falsification: cap63 is a different client device (off-network, older vendor client),
           so its registkey belongs to a different pairing than any `skey` we hold.
         - **cap73 (2026-08-20) took that capture, and it REFRAMES THE WHOLE QUESTION.** Two WAN connects from
           the VM with the push channel decoded *and* a pcapng of the console leg (console reached at a public
           address on 9303/9297 — incidentally the first first-party capture of the vendor client's WAN path
           end to end, ~20 MB streamed).
           - **`RP-Registkey` is NOT device-scoped.** The VM presents the *byte-identical* registkey recorded
             in `nopin_correlation_ps5.json` from **cap64 (2026-08-05, a different client device, fifteen days
             earlier)**. So one registkey serves an (account, console) pair across that account's client
             devices `[X]`.
           - **Which makes it a DISTRIBUTION problem, not a derivation problem.** Every previous attempt —
             table entries, `data1`/`data2`, the companion sweep — searched for a function that *computes* the
             registkey on the client. If the same value is simply issued to each newly-authorised device, there
             is no function to find, which is a coherent explanation for why four independent searches all came
             back empty. It also fits the 2026-07-10 finding directly: the client presents a valid registkey on
             its first packet because it was *given* one, not because it derived one.
           - **`skey` is NOT the companion, and this negative IS conclusive** — unlike the cap63 attempt. The
             companion on file belongs to the same registkey the VM uses, so the material is matched, and no
             `skey` we hold (host or VM, direct/reversed/MD5/SHA-256) equals it. `skey` is a *third*
             pairing-scoped value: device-scoped where the registkey is not.
           - **`customData1` falsified twice more** — a distinct value in each of cap73's two attempts, four
             samples now.
           - **The registkey appears NOWHERE in a normal connect's cloud traffic** (searched `cap73.flows` and
             the push frames for the wire form, the ASCII form, upper case, and base64 of both). So delivery
             happens at a distinct earlier event, not on every connect.
           - **Also settled, from the same capture:** cancelling out of the auto-selected console and
             re-selecting it explicitly produces a **structurally identical** exchange to just accepting the
             auto-selection — same frame sequence, same `skey`, only `sessionId`/`customData1` differ. The UI
             path is not a different protocol flow, so it is not worth varying in future captures.
         - **cap74 (2026-08-20) rules out the cheap version of that capture.** A full **sign-out and fresh
           sign-in** to the vendor app on the already-authorised VM does **not** re-deliver the registkey: no
           new endpoint is hit (the endpoint set is identical to cap73's but for the push host's address and a
           `referenceData/ageGroups` call), the registkey appears nowhere in the cloud traffic, and the client
           presents the same one to the console from local storage. `skey` is unchanged again — **five sessions
           across four capture runs, one value.** So delivery is **once per device**, at first authorisation,
           and the VM has already spent its event. Re-authenticating is not the trigger.
         - **FOUND, and the delivery event is now REPEATABLE without spending the snapshot (2026-08-20).** The
           vendor client's registration store is two files, `setting.cache` + `data.bin` (cap74 folder);
           **deleting them makes the app re-register with PSN on next launch/connect.** So the fresh-device
           capture is no longer a one-shot — delete, capture, repeat.
           - `setting.cache`: 67 bytes, a UTF-8-BOM + base64 line decoding to **48 bytes** of high-entropy
             data. 48 = a 16-byte IV/salt + 32-byte key or GCM tag, or three AES blocks. A wrapping key, most
             likely.
           - `data.bin`: 611 bytes, entropy **7.64 bits/byte** (encrypted, not a plist), **not** a DPAPI blob
             (no `01000000d08c9ddf…` magic) — so it is app-encrypted, keyed by `setting.cache` rather than by
             Windows. `611 − 3` is 16-aligned. The registkey is **not** plaintext in either file, which is
             consistent with everything else: the client stores it wrapped.
           - This means the client-side store is itself an encryption seam worth a note, but it is **not on the
             critical path** — the point of the delete is to re-trigger delivery over the wire, where the
             capture reads it, not to decrypt the store.
         - **cap75 (2026-08-20) forced re-acquisition and is INCONCLUSIVE on the mechanism — for two concrete,
           fixable reasons, both recorded so the next run does not repeat them.** Store deleted, client
           relaunched under the Frida hook (`frida_nopin_registkey.js`). It worked as an instrument: both store
           writes were caught with paths + timestamps, and the store genuinely changed (563/611 bytes of
           `data.bin`, plus the `setting.cache` wrapping key), so deletion does force a real re-acquisition.
           But the delivery was not observed, because:
           1. **The run never connected to the console** — no 9303/9297 leg, no `RP-Registkey` on the wire — so
              there is no ground-truth *new* registkey to search for, and the cloud capture was near-empty
              (mitmproxy was not routing this run).
           2. **The hook's live recogniser was pinned to the OLD registkey**, so a fresh registration — a value
              we do not yet hold — would pass through the TLS/recv/crypto surfaces unflagged. Same class of
              mistake as the 16-byte `customData1` filter: a recogniser keyed to a known value cannot see a new
              one. Fixed 2026-08-20 — the hook now (a) flags on value-independent labels (`registkey`/`rp-key`/
              `regist`/`nickname`/`rp-nonce`) and (b) keeps a size-banded LEDGER of every inbound TLS/recv
              buffer, so a fresh key is recoverable OFFLINE by reading the new `RP-Registkey` from the connect's
              pcapng and grepping the ledger for it.
         - **cap76 (2026-08-20) ANSWERED the distribution-vs-derivation question: the registkey is
           DISTRIBUTED.** Attach-mode Frida (app launched normally so Proxifier routed it), device
           deregistered server-side, then a live re-registration + connect. `decrypt@20d390`'s output buffer is
           the **fully decrypted registration response**, an HTTP-style field block in the clear:
           `AP-Bssid` / `AP-Name: PS5` / `PS5-Mac` / `PS5-RegistKey: <registkey-wire>` / `PS5-Nickname` /
           `RP-KeyType: 2` / `RP-Key: <redacted>…` / `RP-SupportCmd: 136000`. So the console/PSN sends the
           registkey **and** the companion down encrypted, and the client decrypts them here — it does not
           compute them.
           - **This retro-explains every failed derivation search.** `RP-Key` (the companion) is *delivered by*
             this response, so `NoPinCompanionKeySweepTests` was feeding a response OUTPUT back in as a key
             INPUT — it could never have worked. The registkey is not a function of anything the client holds
             beforehand; it is issued.
           - **Re-registration is idempotent:** the console returned the byte-identical `<registkey-wire>` registkey, so
             it is stable per (account, console) across registration epochs, not minted per registration.
           - **What is STILL missing, and it is now the only thing: the response cipher KEY.** For Ripcord to
             perform no-PIN registration itself it must decrypt this response for an *arbitrary* console, which
             needs the key `decrypt@20d390` used. cap76 did not capture it — the hook dumped the call's args
             only when they contained the plaintext registkey, which is true only AFTER decryption, so the
             key/IV/ciphertext on entry went unrecorded. (Third run in a row a value-pinned recogniser hid the
             thing we wanted; the pattern is now explicitly the lesson.) The `NoPinResponse_IsNotDecryptable…`
             test already rules out every raw bundled-table entry, so the key is a no-PIN-specific derivation
             we have not reproduced — and it cannot involve the companion (delivered in-band).
         - **cap77 (2026-08-20) re-confirmed distribution and located where the key is NOT.** The decrypt
           entry args were dumped unconditionally this time; `decrypt@20d390` is `(ctx, out, cap=0xc00, ctx2,
           …)` with `out` filling to the plaintext field block on return. **The 16-byte response key is not in
           any of the shallow arg buffers** — `nopin_find_key.py` slid a 16-byte window over all 5,090 dumped
           bytes and tested each as the AES-128-CFB key against the known `responseBody` (IV-free CFB-tail
           oracle, the `NoPinCompanionKeySweepTests` one): **0 hits.** The apparent key-shaped block at `arg4`
           was pointers (`0x77c3673f…`, into code), not material. So the key lives deeper in the crypt-context
           object graph — as the raw key or the first 16 bytes of its AES round-key schedule.
         - **cap78 (2026-08-20) dumped the stack-arg object graph (220 nodes / ~60KB) — still 0 hits, which
           localises the gap to the calling convention.** `nopin_find_key.py` (the one-command brute-force,
           captures folder) confirmed the key/schedule is not anywhere reachable from the *stack* args. The oracle
           itself is not in doubt: it is byte-identical to the C# `TryRecoverRegistkey`, which
           `Oracle_RecoversAKnownRegistkey_FromThePinFixture` pins as correct. `FUN_20d390` is a C++ member, so
           its crypt object — where an AES key lives — is passed in **ECX/EDX** (`__thiscall`/`__fastcall`),
           which the graph roots never included. That is the one surface left, and it is a specific fix, not a
           guess.
         - **cap79 (2026-08-20) failed to PAIR — and the failure was the instrumentation, not the console.**
           Cloud all 2xx, but the console link died at "Linking your PS5", and the registration decrypt never
           produced the registkey block (so no key to find; the finder correctly reported nothing on 515KB).
           With Frida AND mitmproxy off, pairing succeeds. Two mechanisms, now both mitigated:
           1. **Proxifier routing the console's UDP through an HTTP-only proxy.** The console link is UDP
              9303/9296/9297; mitmproxy cannot carry UDP, so a Proxifier rule that catches all of
              the vendor client breaks the link while the cloud (TCP/443) still works. **Fix: the key is caught
              in-process by Frida — the wire capture is not needed for it (cap76 already settled
              distribution). Run the key capture with mitmproxy/Proxifier OFF entirely.**
           2. **The graph dump ran synchronously inside `decrypt@20d390` and got too heavy** (raised to 500
              nodes/depth 5 between cap78 and cap79), stalling the handshake. **Fix: the hook is now minimal —
              only `decrypt@20d390` (parser/http dropped), the heavy graph dump fires only for the first
              `MAX_DECRYPT_DUMPS`=4 calls then goes inert so streaming decrypts run at full speed, and the
              per-network-read `recv`/`DecryptMessage` hooks are disabled.**
         - **cap80 (2026-08-20) is the FAILING run's diagnostic, and it settles the cause: the Frida hook's
           IPC volume, not the proxy and not device/account state.** pcap shows the console **replying**
           bidirectionally on WAN 9303 (~10 frames each way over 4.3s) then the link times out — a stalled
           handshake, not blocked UDP. The Frida log shows why: each `decrypt@20d390` call ran a 500-node graph
           dump = ~9,000 `console.log` lines (1,000 node-dumps across two link attempts), and every
           `console.log` is a synchronous IPC round-trip to the Frida host — so the decrypt blocked for
           *seconds* mid-handshake and the console gave up (`80001fff`). This is why linking succeeds with the
           instrumentation off. **Fix (done): the hook collects the graph SILENTLY (memory reads only, ~1ms),
           and emits it in a SINGLE batched `console.log` only for the one decrypt whose output is the
           registkey; failed and streaming decrypts emit nothing.** The earlier per-line emit — even in the
           "lightened" version — would itself have stalled the handshake; that flaw is now removed.
         - **cap81 (2026-08-20) CONFIRMED the fix: linked AND streamed with Frida attached** (1,675 A/V frames
           to the console on 9297), and the registration decrypt fired and produced the registkey in its
           output. So the stall was the whole pairing problem and it is solved. One bug left the graph empty —
           the collect filter tested `!p.isNull` (a method reference, always false) and dropped every root, so
           it emitted "0 lines". Fixed to `!p.isNull()`; walk trimmed to 300 nodes / depth 4 (cap81 walked
           zero, so this is its first live exercise). Everything is now in place: the connect completes, the
           registration decrypt is caught, and the crypt-object graph (ECX-rooted) will actually be emitted.
         - **cap82 (2026-08-20) RECOVERED THE RESPONSE KEY, LIVE — and the crux that blocked cap75–81 is now
           understood.** With the stall fixed, the connect completed and the registration decrypt emitted its
           ECX-rooted crypt object. The key is at node `0x6db8fac` +0x1c, with a 16-byte IV-candidate at +0x0c
           (`{iv, key}` layout). **The response key is PER-REGISTRATION:** cap82's 195-byte ciphertext shares
           ZERO bytes with cap64's, so every earlier finder run was testing a capture's memory against a
           *different session's* ciphertext and could never match. Against cap82's OWN response ciphertext
           (extracted from the `POST /sie/ps5/rp/sess/rgst` reply on 9303, frame 6551), `nopin_find_key.py`
           found `<redacted: per-pairing key, captures folder>`, and a full **AES-128-CFB** decrypt with it reproduces the
           exact field block — `PS5-RegistKey: <registkey-wire>`, `RP-Key: <redacted>…` (companion), nickname, MAC. Cipher
           and key confirmed. Saved to the captures-folder fixture `nopin_response_key_cap82.json`.
         - **THE LAST STEP: the key DERIVATION — narrowed, and the offline hypotheses are FALSIFIED.** The
           derivation harness recovers cap82's material via the validated
           `RecoverMaterial` = `<redacted>`, then sweeps). It pins the confirmed fact (the
           recovered key CFB-decrypts the response to the registkey) and records the search. **Ruled out
           (2026-08-20):** the key is **not** `HMAC-SHA256(contextKey, material‖be64/le(ctr))[:16]` for any
           bundled context key or counter<64; **not** a single or 32-byte HMAC of material / context /
           registkey / companion in either key/message order; **not** a SHA-256/512 of those; the `{iv,key}`
           32-byte pair is **not** one HMAC output; there is **no RP-Nonce** in the request or response to key
           off; and the response key is **not** the request-field key (it does not decrypt the request field).
           So the derivation is not a one-liner over the material we hold. **Next, and it is a LIVE trace, not
           more offline guessing:** `frida_nopin_kdf.js` hooks the KDF the project already reversed —
           `FUN_101ede80` (dispatch; arg0 = `[variant, flag, nonce(16), companion(16)]`), its mode-1/mode-0
           variants `FUN_101fe340`/`FUN_101fdd80`, the field-encrypt `FUN_101f8cc0` (KEY/material explicit
           args), and `FUN_20d390` (decrypt marker). For each call it logs the `(nonce, companion)` inputs and
           dumps the output region, IPC-light. Run it on one re-registration (proxy off, Wireshark on), then
           `nopin_find_key.py <log> <responseBodyHex> PS5-RegistKey` finds which KDF output is the response
           key — its `(nonce, companion)` sit in the `[KDF ...]` header right beside it. Because
           `HalyardControlKdf.Derive(nonce, companion, versionSelector)` already implements this KDF,
           confirming the derivation is then `Derive(nonce, companion) == <redacted>`.
         - **cap83 (2026-08-20) RULED THE KDF DISPATCH OUT as the response-key source, and offline mining is
           now exhausted.** The KDF dispatch (`FUN_101ede80`) fired ~1.7s AFTER the response decrypt and was
           keyed by our just-registered companion — i.e. it is the STREAMING session KDF, not the registration
           response. The request field key (`<redacted>`, material all-zero) does not decrypt the response either.
           And an exhaustive offline sweep — **41,138 distinct 16-byte windows from cap82's entire crypt-object
           graph**, each tested as HMAC-SHA256 input (both orientations, counters 0–3) under all five bundled
           context keys against both the key and IV — found **nothing**. So the response key is not any HMAC
           over material we hold, under any bundled secret; it cannot be recovered by data-mining.
         - **THE remaining step is now a STATIC read, not another capture.** `frida_nopin_kdf.js` now takes a
           `Thread.backtrace` at the response decrypt and prints the call chain as `<vendor control DLL>+0x…`
           RVAs. One run yields the chain that set up the response key; those RVAs are then read in Ghidra
           (we have the DLL) to identify the key-setup function and its inputs. That function — not another
           sweep — is the derivation.
         - **cap84 (2026-08-20) took the backtrace and mapped the setup chain statically.** Chain at the
           response decrypt: `FUN_20d390` (decrypt) ← `FUN_20f410` (the WRAPPER that builds the crypt object,
           calls decrypt at 0x20f558) ← `FUN_1f6716` ← `FUN_1fc3c9`. Inside the wrapper, the crypt object is
           built by **`FUN_20d8c0`** (call at 0x20f528, immediately before the decrypt), which loads the
           cipher state at `[cryptobj+0x180]`/`+0x1b0` via the EVP-like primitives `FUN_101de970`/`FUN_101de980`.
           The raw key is not a visible 16-byte copy there — it is threaded through those calls' args from the
           wrapper's inputs (the `edi` session-struct fields). Full call-chain + offsets saved to the
           captures-folder note `nopin_response_key_callchain.md`.
         - **Ghidra decompile (2026-08-20, headless 12.1.3) mapped the whole response path and LOCATED the
           key's home.** Decompiles saved to the captures folder (`nopin_response_decomp.c`, plus
           `nopin_response_key_callchain.md`). Findings: `FUN_20f410` is the response PARSER (decrypt →
           strncmp `AP-Bssid:`/`PS5-RegistKey:`/`RP-Key:`/… → scatter into the session struct), confirming the
           full field layout. `FUN_20d390` is receive-and-decrypt; its field-decrypt call
           `FUN_101f8c20(out, in, len, conn+0x190, conn+0x180, conn+0x1a8)` reads the **KEY / material /
           context-key from the connection object at offsets `+0x180`/`+0x190`/`+0x1a8`** (conn =
           `*(sess+0x1c0)+0x16c`). So the response key `<redacted>` lives at `conn+0x180`-ish, set upstream during
           connection setup. (One correction logged: `FUN_101ee740`→`FUN_101fe680` is the Winsock endpoint
           builder, not crypto — a reminder to verify each layer.)
         - **SOLVED to the cipher model (2026-08-21, Ghidra): the no-PIN response cipher IS the field cipher
           Ripcord already implements.** Decompiling the field-decrypt `FUN_101f8c20` and its callees shows
           `FUN_101f8d40` = `HMAC-SHA256(contextKey, material‖be64(counter))[:16]` (byte-identical to
           `HalyardFieldIv.Derive`) and `FUN_10210280` = `AES_set_key(key,128)` + CFB. The connection object
           holds **`conn+0x190` = AES key (field-cipher out1, = cap82's `<redacted>`)**, **`conn+0x180` = material
           (out2)**, **`conn+0x1a8` = counter (u64)**, context key = a bundled constant. So the response is
           `HalyardControlFieldCrypto` verbatim. This finally explains every failed offline sweep: the key is
           out1 (a KDF *output* stored at `conn+0x190`), not a `Derive()` result, and the IV uses out2
           (`conn+0x180`), not the request-context material — we were testing the wrong construction with the
           wrong material.
         - **VALIDATED END TO END (2026-08-21, cap85, Frida + wire).** `frida_fielddecrypt.js` captured the
           live cipher inputs for the registration response: KEY(conn+0x190)=`<redacted>`, material(conn+0x180)=
           `<redacted>`, counter=1. Decrypting cap85's **wire** response (195 B off the 9303 200-OK) with
           `AES-128-CFB(key, HalyardFieldIv.Derive(contextKey, material, counter))` yields the exact field
           block — registkey + companion + nickname + MAC. **So the no-PIN response cipher is
           `HalyardControlFieldCrypto` verbatim, and Ripcord reproduces it with existing code.** (Blocks 1+ =
           the whole payload are contextKey-independent under CFB and decrypt cleanly; only block 0's
           `AP-Bssid:` needs the exact bundled contextKey — cosmetic.)
         - **cap86 (2026-08-21, merged hook `frida_nopin_solve.js`): the STREAMING KDF is validated against
           Ripcord's own code, and the registration-response key is shown to be a DISTINCT, earlier
           derivation.** `HalyardControlKdf.Derive(nonce, companion, 1)` reproduces the streaming
           field-cipher key/material byte-for-byte (throwaway C# check, deleted; no live values committed) —
           so the KDF model and Ripcord's implementation are confirmed. **But the registration RESPONSE key is
           NOT that derivation:** the `FUN_101ede80` KDF calls fire ~1.7s AFTER the response and carry the
           registered companion (they are the streaming session); the response key is set *before* the
           response arrives, so it cannot be companion-derived — the companion is delivered *inside* that
           response (chicken/egg).
         - **The last question, now with a real fork.** The no-PIN response key is derived from pre-response
           material only (request nonce + bundled constants + possibly an account/device credential).
           **(a) clonable** if it is request-nonce + bundled constants (+ the account id we already send);
           **(b) NOT fully clonable** if it is a server-issued / account-bound secret obtained out-of-band.
           Deciding instrument below.
         - **STATIC (2026-08-21, Ghidra) reframed the key: it is a STORED 16-byte SEED, not a KDF output.**
           `FUN_20d0a0(conn, seedPtr)` → `FUN_101ebdb0` simply `memcpy`s a 16-byte seed into the cipher key
           `conn+0x190` (material `conn+0x180` and `conn+0x1b0` are zeroed). The seed is `FUN_20f410`'s
           `param_2` = session field `[edi+0x10]`. So there is no derivation function to reverse — the whole
           question collapses to **where that 16-byte seed comes from**. (One caveat kept: `FUN_20d0a0` sets
           material=0 but the response decrypt used a non-zero material, so material is re-filled between init
           and decrypt; the key — the seed — is the dominant question.) Decompiles in
           `nopin_response_decomp.c`; string-xref found the request-line builder `FUN_101ee360` (not the
           seed generator — that is a hop further up).
         - **THE fork, resolved by one Frida run.** `frida_seed_trace.js` hooks `FUN_20d0a0` (dumps the 16-byte
           seed + a **backtrace of who supplied it**) and `FUN_20d390` (dumps `conn+0x190`/`+0x180` at
           decrypt). **(a) CLONABLE** if the seed == the decrypt key and its provenance is an RNG / a value
           derived from bundled constants + the request (Ripcord can reproduce it); **(b) NOT CLONABLE** if the
           backtrace shows the seed came from a socket read (server-issued). **State: response cipher `[C]`,
           validated live; streaming KDF `[C]`; key shown to be a stored seed; seed origin `[X]` — one capture
           decides (a)/(b).**
         - **RESOLVED 2026-08-21 (cap88) — fork (b): the response key is EXCHANGE-ESTABLISHED, not
           client-derivable; no-PIN registration is CLOSED as not-cleanly-clonable.** A bracket over the same
           conn showed `conn+0x190` (key) and `conn+0x180` (material) are both set during `FUN_20d8c0` — but
           that function only reads conn, serializes and SENDS, and none of its callees take conn. So they are
           written by the RECEIVE side of the round-trip it drives — established from material the console
           contributes mid-exchange. Cross-checked: not `HalyardControlKdf.Derive`/HMAC of any client-side
           shared known (seed, account id ×3, console MAC, registkey, client/console IPs, zeros — 300+ combos);
           no nonce/device-id in the rgst request. So Ripcord cannot compute the response key from bundled
           constants + values it already holds; closing it would mean reversing the receive-side re-key
           handler and the console's on-wire contribution — the same class as the device-registration
           authorization that blocks WAN play. Not strictly proven impossible, but high (b)-risk / diminishing
           returns, so **banked**.
         - **CORRECTION 2026-08-21: (b) was over-stated — this is a KEY EXCHANGE and is very likely
           CLONABLE.** "Established from console-contributed material mid-exchange" is the shape of a key
           exchange (ECDH / client-key-under-shared-secret / key = f(received nonce, shared secret)), all
           reproducible — not a dead end. Reversing it from our own captures + our own DLL is the path, same
           method as the rest of the project. **Independence, re-affirmed: other apps having solved this does NOT
           change our method — we do not read their source/constants/layouts, and training-data recall of them
           is the same laundered-provenance violation; their success only confirms solvability.** Concrete
           next step: page-guard at `FUN_20d8c0` entry to catch the RECEIVE-side re-key writer + backtrace,
           decompile that handler to read the exchange, capture the wire request/response, reproduce in
           `HalyardRegistrationCipher`.
         - **SOLVED IN PRINCIPLE 2026-08-21 (cap89) — CLONABLE; the re-key is the table-KDF family we already
           implement.** Inner-bracketing localized the re-key to `FUN_101de970`(=`FUN_101ebe70`): it reads the
           seed (client-chosen, from `session+0x10`) + zero material, runs `FUN_101ed040`, writes the results
           to `conn+0x190`/`+0x180`, then field-encrypts the request with them — **all inputs local, no network
           data.** `FUN_101ed040` is a KDF dispatcher over the SAME table functions already reversed
           (`FUN_101fcda0`/`FUN_101fd830` = `HalyardRegistrationKdf`; the two-selector two-pass =
           `HalyardControlKdf`). So the response key is a deterministic local derivation of the seed via
           primitives Ripcord already ships → no-PIN registration is clonable, and the earlier "(b) not
           clonable" is retracted. Two known-answer I/O pairs captured (captures-folder note) to validate a
           reproduction. **Remaining (bounded):** decompile `FUN_101ed040` + the selected variant to read the
           tables / selector offsets / seed threading, reproduce, validate against the two pairs, and confirm
           the seed's origin (`session+0x10` — likely a client RNG echoed in the request). Then account-SSO
           ("web") pairing lands in `HalyardRegistrationCipher` alongside PIN.
           **Independence note:** other apps having solved web-pairing is NOT an input — this is derived from our
           own DLL + our own captures; do not consult or recall theirs.
         - **KEY DERIVATION FULLY SOLVED & VERIFIED 2026-08-24 (cap92/93).** The re-key variant is
           `FUN_101fd2a0` (mode1/keytype2), and: **`key' = seed XOR RegistrationTable.row[ ctx[0x18d] & 0x1f ]`**
           — verified in C# against cap92 (selector read from the WIRE request context = 4;
           `seed XOR registrationTable.row[4] == key'`). It is the no-PIN analog of PIN registration (PIN folds
           into `table[sel]`; here the client seed XORs the whole entry), and `registrationTable` + the selector
           are ALREADY in `HalyardRegistrationKdf`. Material transform likewise mapped
           (`((in_mat − i + 0x2b) ^ table2[sel2])`). **The ONE remaining thread: the seed's origin.** The seed
           (`session+0x10`) is not the wrapped material and is not anywhere in the 480-byte request context, so
           it is established in an earlier step (an earlier `/sess` message or the PSN account-SSO exchange).
           Ripcord as the client generates it, so it can compute `key'`; interop needs how it is agreed with
           the console. **Next:** trace the write to `session+0x10` (backtrace) or find it in the earlier wire
           exchange — `frida_seed_origin.js`. **Status: no-PIN response cipher + key derivation `[C]` (verified
           vs wire); seed origin `[X]` (one trace). Clonable; the crypto is done and reuses our KDF.**
         - **cap94 (2026-08-24) — the seed is per-REGISTRATION, i.e. the no-PIN `RP-RegistKey` analog.**
           `frida_seed_origin.js` hooked the CSPRNGs + the seed read: the seed
           (`<redacted>`) is **not** among the RNG outputs (caveat: the RNG log capped at 400 before the seed
           read, after the sign-in TLS burned ~394 draws — so a late draw is unlogged) and is **not** in
           `cap94.pcapng` (raw or byte-reversed). The tell is in the recovered seeds themselves —
           cap87/89/91/92/94 are all different, and **every one of those captures followed the "delete the
           store, then sign in and connect" recipe, i.e. was a FRESH REGISTRATION.** A value that changes
           per-registration (but is hypothesised stable across connects of one registration) is not a session
           nonce — it is the per-registration secret: the account-route registration key, established during
           the account-SSO **pairing** handshake (cloud/TLS, during sign-in), stored, and reused at connect.
           That explains all three facts (secret, absent from the LAN wire, not a fresh local RNG draw).
           **Independence consequence:** the seed is PERSONAL material (per-console/per-account), never a bundle
           candidate — it lives in the credential store beside `RP-RegistKey`; the GENERIC algorithm
           (`key' = seed XOR registrationTable[…]`, cipher, material transform) is the solved, bundle-relevant
           part and already uses our tables. **Decisive test (`frida_seed_stable.js`): connect TWICE without
           deleting the store, compare seeds** — EQUAL ⇒ stored per-registration key (obtain it at account-SSO
           pairing, store it, use at connect; parallel to `RP-RegistKey`); DIFFER ⇒ per-session, delivered in
           the encrypted account-SSO exchange (capture it with mitmproxy TCP-only, which leaves the UDP console
           link intact). Either branch is clonable and points at the account-SSO exchange, not more DLL work.
         - **cap95 + the seed's SOURCE identified 2026-08-24 — `connRequest.skey` (PSN-issued, per-registration).**
           cap95 (connect twice, no store delete) printed only `[SEED #1]`; the second connect reached a stream
           but did **not** re-fire `FUN_20d0a0` — so the seed is read **only at registration**, and a paired
           reconnect runs on stored creds via `HalyardControlKdf`. A hard constraint pins the seed's origin: the
           rgst *request* field is encrypted with `key' = seed XOR table[sel]`, so the console must already hold
           the seed to decrypt the request — it cannot learn it *from* the request → the seed is PSN-cloud-issued.
           Our own cloud flows (cap73/cap76, `web.np.playstation.com` sessionMessage / `connRequest` OFFER) carry
           exactly such a value: **`connRequest.skey`** — the client's opening request sends `skey` all-zeros and
           the console's OFFER returns a 16-byte per-registration secret (cap73 `<redacted>`, cap76 `<redacted>`).
           `skey` was flagged as the pairing candidate months ago but only ever tested *directly* as the decrypt
           key (0 hits); it was **never tested as the seed**, because the `key' = seed XOR registrationTable[sel]`
           formula did not exist yet. No single capture yet holds both `skey` (cloud) and `seed` (Frida) for one
           registration, so the confirmation is **cap96**: one fresh registration with PSN-scoped mitmproxy
           (console left Direct, so UDP never hits the proxy → no `8801330d`) + the Frida seed hook, then test
           `seed == skey` / `seed == skey XOR const` / `key' == skey XOR registrationTable[sel]`. Any hit closes
           no-PIN registration; the account route becomes: run the sessionMessage exchange, take `skey`, derive
           `key'`, decrypt the response, store `RP-RegistKey` + companion. Plan: `cap96-seed-vs-skey-plan.md`.
         - **cap96 (2026-08-24) — key formula RE-VERIFIED on fresh data via a full live-request decrypt; seed ≠
           skey; seed is a jointly-derived account secret.** cap96 captured both legs of one fresh registration
           (seed `<redacted>` via Frida; `connRequest.skey` `<redacted>` via PSN-scoped mitmproxy). Findings:
           **(1)** `seed ≠ skey`, and `skey` is identical for the control (9303) and senkusha (9297)
           `connRequest`s — i.e. it is the *streaming-session* key present on every connect, not the
           registration seed. **(2)** Using only our own bundle + the seed, the live `/sess/rgst` **request**
           (frame 6555) decrypts offline: `sel = ctx[0x18d]&0x1f = 11`, `key' = seed XOR
           registrationTable.row[11]`, and AES-128-CFB(`key'`) cleanly decrypts the 107-byte field (CFB blocks
           1..n are IV-independent, so they validate `key'` outright) — **re-confirming `key' = seed XOR
           registrationTable[sel]` on a second independent capture.** The field carries a 30-byte value +
           `Np-AccountId` (the account id, little-endian, base64). **(3)** Because the request decrypts with
           `key'`, the console must also derive `key'` → it must hold the seed → the seed is a value *both*
           sides compute, not one side's private RNG. **(4)** The seed is transmitted nowhere observable: not
           in the LAN pcap, not in the decrypted request field, not in the decrypted PSN cloud flows
           (`cap96.flows`), not `skey`, not a hash/HMAC of skey+account+device, not any xor/wrap/unwrap of the
           480-byte context. **Conclusion:** the seed is a per-registration account-authorization secret jointly
           derived from PSN's account-SSO authorization (out-of-band of the session-manager flows), on the same
           shelf as `RP-RegistKey`. **Definitive next step (autonomous, no capture): static-trace the *writer* of
           `session+0x10` in our own DLL (Ghidra)** — `FUN_20d0a0` only *reads* it; naming its writer settles
           the origin instead of guessing. no-PIN registration is clonable modulo obtaining/deriving that seed.
         - **Ghidra trace DONE 2026-08-24 — the seed is an APP-LAYER input via `CSharpInterface`, not
           DLL-derived.** Static call chain in our own control DLL: `FUN_101f61f0` (session thread)
           dequeues a **command** message → type 2 → `FUN_101f6c00` → `FUN_1020f410(conn, seedPtr=*(msg+0x10),
           …)` → `FUN_1020d0a0` copies the 16-byte seed and runs `FUN_101de940(seed, conn+0x190 key,
           conn+0x180 material, conn+0x1b0)` (the seed→key/material expansion), then sends (`FUN_1020d8c0`) and
           decrypts the response (`FUN_1020d390`). The type-1/2/5 messages are **commands the app enqueues**
           (read from an internal queue with a 1000 ms timeout), not network packets; the DLL exports a
           **`CSharpInterface`** consumed by the vendor app's managed layer. So the seed is **supplied by the C#
           app as a registration-command input — generated/derived nowhere in the native DLL**, which rules out
           every DLL-internal derivation. Where the app gets it is a **capture gap**: cap96's allow-list was
           `web.np.playstation.com` + `np.communication.playstation.net` only, **excluding the account-SSO/OAuth
           hosts** (`auth.np.ac.playstation.net`, `account.sonyentertainmentnetwork.com`) — so the exchange that
           hands the seed to the app was never proxied, which is exactly why the seed is absent from every
           captured artifact. **Net:** no-PIN crypto is fully solved and twice-verified; the seed is a
           per-registration account-SSO secret from an as-yet-uncaptured PSN auth host. To name it: cap97 with
           the auth/account hosts added to the allow-list (console still Direct), then find the seed in those
           flows — or RE the vendor's own managed assemblies (our-own-client, independence-OK). Native-DLL trace complete.
         - **Managed RE DONE 2026-08-24 (the vendor client via ilspycmd) — the app passes only the OAuth ACCESS
           TOKEN; the seed is native-side.** Decompiled the vendor's own obfuscated managed app (renamed
           symbols, encrypted strings, dynamic dispatch). It reaches the vendor control DLL by `LoadLibraryEx` +
           `GetProcAddress` on the ordinals, bound as named delegates in `RemotePlayCtlMethods`. The
           registration/connect entry signatures are decisive: `startpin(LPWStr pinCode)` (PIN),
           **`startinet(LPWStr AccessToken)`** (WAN/account — passes the OAuth access token),
           `starthome()` (LAN — **no args**), `constart(LPWStr ip)` (connect), `removeregkey()` (deregister);
           callers pass `AccessToken.ToString()` / the PIN / nothing respectively. **So the managed app never
           supplies or fetches a 16-byte seed — for the account path it hands the native DLL only the OAuth
           access token.** The seed is produced entirely inside the native DLL, which imports `CryptGenRandom`
           (advapi32) feeding an OpenSSL-style RAND pool (`FUN_102103e0`/`FUN_10164fb9`/`FUN_10105e88`) — a path
           my earlier Frida RNG hooks (BCryptGenRandom/ProcessPrng) never covered, explaining the earlier
           non-match. The one managed KDF (`OAuth2Base` `Rfc2898DeriveBytes`) is local data-protection (AES key
           from MachineGuid+UserName to encrypt stored creds), not the seed. **Conclusion:** the no-PIN seed is
           a client-side per-registration secret produced natively (RNG), consistent with its absence from
           every captured artifact; the console gets its copy via the access-token-authenticated account-SSO
           registration with PSN (native HTTPS to the auth host cap96 excluded). **Remaining tiebreaker (both
           clonable):** is the seed *generated* client-side or *fetched* from the auth host? Distinguish with one
           capture — widen the allow-list to `auth.np.ac.playstation.net` + `account.sonyentertainmentnetwork.com`
           (console still Direct) and check whether the seed appears there; absent ⇒ client-generated (Ripcord
           makes 16 random bytes). **Account route for Ripcord:** OAuth access token → account-SSO registration;
           per-registration 16-byte seed (generate or read); `key' = seed XOR registrationTable[sel]`; `/sess/rgst`;
           store RegistKey+companion. All crypto ours, twice-verified.
         - **✅ SOLVED end-to-end 2026-08-31 (cap105–cap107) — the seed is DELIVERED by the console, not derived.**
           A runtime memory dump caught the seed being produced by the field cipher (`FUN_101f8c20` =
           `HalyardControlFieldCrypto`), and the signaling pinned the wire source exactly. **The client generates
           two ephemeral 16-byte values `data1` (key) and `data2` (material), sends them in the
           cloudAssistedNavigation command; the console generates the seed, field-encrypts it with
           `(data1, data2, counter=0)`, and returns it as `customData1` (double-base64) on the push channel.** The
           client decrypts it to the seed. Verified byte-exact against `session+0x10` (cap107):
           `seed = HalyardControlFieldCrypto.Decrypt(key=data1, material=data2, ctr=0, ct=customData1)`, then
           `key' = seed XOR registrationTable[ctx[0x18d]&0x1f]` (already twice-verified). **Every primitive is ours**
           (field cipher + bundled `contextKey`) — no exotic RE. This is why every derivation hunt failed and the
           seed was in no plaintext channel: it rode the wire as `customData1` ciphertext. Retro-corrects the
           2026-08-20 notes that dismissed `data1`/`data2`/`customData1` as ephemeral non-material — they were the
           ephemeral key/material and the encrypted seed. **Ripcord account route (fully specified):** generate
           `data1`/`data2` → send in the cloud command → read `customData1` from the push channel → field-decrypt →
           seed → `key'` → decrypt the `/sess/rgst` response → store `RP-Registkey` + companion. **no-PIN / account
           ("web") registration is SOLVED**, and WAN play unblocks. (Historical dead-ends — RNG, ECDH, npticket,
           local KDFs — recorded in `nopin_response_key_callchain.md` UPDATE 27–38.)
         - **Solid, banked results:** response cipher = field cipher AES-128-CFB
           (validated live vs the wire); streaming KDF = `HalyardControlKdf` (reproduced by Ripcord); full
           decrypt call-chain + object layout (`conn+0x180` material / `+0x190` key / `+0x1a8` counter) mapped;
           The derivation harness pins the recovered cipher. Resume point (if ever): page-guard at
           `FUN_20d8c0` entry to catch the receive-side writer + backtrace.
         - Superseded note (kept for the record): earlier entries treated "find the key in the dump" as the
           goal and kept widening the graph. The dump was fine from cap78 on; the error was the *reference
           ciphertext* (per-console assumption vs the per-registration reality), which is why the fixed-hook
           cap82 succeeded only once tested against its own wire response.
         - **THE capture that now matters: none — the remaining work is offline derivation.** (Prior text kept
           below for the hook/procedure details.) The registration decrypt fires early (during linking), so the first-4-calls gate still catches
           it while leaving the stream path untouched. `dumpGraph` roots at ECX/EDX first, so the crypt object
           holding the key (or its 176-byte schedule) is captured. Then
           `python3 nopin_find_key.py ps-rendezvous/cap80/cap_frida.txt`: a hit prints the key + offset, which
           with the known ciphertext + plaintext fully specifies the account-route response cipher and
           `HalyardRegistrationCipher` gains its no-PIN variant. Fallback if the ECX graph is still empty:
           hook the vendor's AES primitive directly, which necessarily sees the round keys.
         - Instrument: `HalyardPushMaterialSurvey` plus a push-material fixture,
           `docs/protocol/captures/no_pin_push_frames.txt`.
  3. **Cloud wake** — ~~`HalyardCloudClient.SendConnectCommandAsync`. Currently the **only** wake mechanism
     that exists anywhere in the tree, implemented but unreachable.~~ **REACHED 2026-08-07** — this line said
     "still gated on (a)" when written; **(a) closed later the same day** (see the status block below), so
     cloud wake is now live and shipping in the app. `HalyardSessionCoordinator.WakeAsync` creates the session and sends
     the command without going on to negotiate, which is the half that works: the command travels through
     PSN's own server-side fan-out, so it does **not** depend on the push channel. Wired into the app as
     `CloudFallbackWakeCoordinator`, a decorator that tries the local wake first and falls back only when the
     local broadcast could not reach the console at all. The result is reported as a new
     `ConsoleWakeOutcome.AskedRemotely` rather than `Woken`, because acceptance genuinely does not tell us the
     console came up. Targeting needs the console's `duid`, now stored as `PairedConsole.CloudDeviceId` and
     learned at pairing time by matching the account's console list against the local scan by name (an
     ambiguous match stores nothing rather than guessing — a wrong id would wake someone else's console).
  - **Precisely what is missing, since "resolve the OAuth decision" invites two wrong readings.** The
    *mechanics* are written — `HalyardAuthClient` (authorize URL, code exchange, refresh) and
    `HalyardTokenProvider` (auto-refresh). What blocks a live token is (a) **no client credential**:
    `HalyardClientConfig` requires one and the project has *deliberately* declined to embed the official
    app's ("independence + it isn't ours to embed"), which is the actual unresolved policy decision; (b)
    `ExchangeCodeAsync` has **no caller anywhere** — only the refresh leg is exercised, and only from an
    out-of-band `RIPCORD_REFRESH_TOKEN`; (c) no sign-in UI or token store in the app. So it is genuinely
    blocked on a decision, not merely unwired — a 2026-08-02 review that claimed otherwise was wrong.
  - Note (3), cloud wake, was previously framed as the fallback if no LAN wake existed. LAN wake does exist
    (settled 2026-08-03), so cloud wake is now only about waking a console you are *not* on the same LAN as —
    a WAN-play concern, not a prerequisite for local play.

  > **Status update 2026-08-07 — (b) and (c) are DONE; (a) is unchanged and is now the only blocker.**
  >
  > Built this pass: `IAccountTokenStore`/`AccountTokenStore` (refresh token DPAPI-encrypted at rest, its own
  > `account.json` so sign-out cannot disturb pairings); `HalyardAccountGateway`, which is the caller
  > `ExchangeCodeAsync` never had, plus restore-from-stored-token and sign-out; the portable `IAccountSession`
  > seam with `UnavailableAccountSession` as the no-credential null object; `AccountViewModel`; a WebView2
  > `AccountSignInDialog` and an Account section on the settings page; and `signin`/`cloud`/`cloudwake`/
  > `signaling` in ProtocolLab. **Item 1 above (account-SSO pairing) is not addressed** — this delivers the
  > account *identity*, not the no-PIN pairing route.
  >
  > **Two capture-derived facts settled while doing it:**
  > - The authorize call must carry `device_type=PC_APP` and a `duid`; ours previously sent neither. The
  >   `duid` is 48 hex = an 8-byte constant prefix (`0000000700410080`, meaning **[X]**) + the 16-byte machine
  >   id `IDeviceIdentity` already supplies. See `HalyardClientDeviceId`.
  > - The token endpoint takes `Authorization: Basic` with a **non-empty 16-char secret** against a 36-char
  >   UUID client id. It is *not* an empty-secret public client, so there is no PKCE route that would let us
  >   sidestep (a). That possibility is now closed rather than untested.
  >
  > **(a) is now DECIDED — 2026-08-07, by the project owner.** The vendor client's `client_id`/`client_secret` are bundled as data in
  > `src/Ripcord.Cloud.Halyard/Data/halyard-oauth-client.json`. **This closes the whole item**; all three
  > capabilities above are now gated only on their own remaining work rather than on a decision.
  >
  > The value came from **our own capture**. The remaining consideration is positioning rather than
  > secrecy: Ripcord authenticates as the vendor's application because PSN offers no third-party client
  > registration, and `NOTICE` now says exactly that in its own section.
  >
  > **The two exceptions are kept separate on purpose.** `CLAUDE.md` now lists this as bounded exception 2,
  > argued on different grounds from the v1 constants: those are interface facts the console computes against,
  > this is an access credential a client provably does not need to speak the protocol. Do not merge the
  > arguments, and do not cite this exception as precedent for a third.
  >
  > Mechanics: `-p:BundleOAuthClient=false` omits it; `RIPCORD_CLIENT_ID`/`RIPCORD_CLIENT_SECRET` and a
  > `client.json` both override it; `tools/extract-oauth-client.py` repopulates it from the capture on a
  > machine that has the captures folder. A checkout without the captures folder keeps an inert placeholder and behaves
  > exactly as the pre-decision build did. `HalyardAccountAuthTests` guards the bundle against being
  > half-populated and against carrying any user-scoped material.
  - Deliberately **not** on this list: PS Plus cloud streaming (a hosted instance rather than your own
    console). No capture, doc, or note in this project touches it, and there is no basis for assuming it
    shares this wire protocol — the session manager targets a console by `duid` from the account's device
    list. Out of scope, and recorded here only so its absence is a decision rather than an oversight.
- [x] ~~**Handheld deployability.**~~ — **CLOSED 2026-08-02.** It read "mostly fixed, one gap left", but the
      one gap named was the secrets path, which is `[x]` RESOLVED four items above; nothing else in the item
      names an unfixed defect. Retained below for the CRT note and the status-string lesson, both still
      worth having. Getting Ripcord onto the ROG Ally X (no dev
      tools) surfaced a chain of four separate failures, all since fixed: missing
      constants, the trimming issue, a `Page_Loaded` path with no try/catch (native GameInput construction
      threw before any status was shown, so the UI just said "Starting…"), and a **static XAML default** of
      `Text="Connecting…"` that made a dead session look like a hanging one. Lesson worth keeping: on a
      machine with no debugger, any status string that can be *wrong by default* costs hours. Also: **Debug**
      native DLLs need the non-redistributable VS debug CRT — ship Release for handhelds.

- [x] ~~**ARM64 build support.**~~ — **DONE 2026-07-31.** The whole stack now builds and runs natively on
      ARM64 Windows; the dev machine moved to an ARM64 laptop. Debug and Release verified for both ARM64 and x64
      (either host cross-builds the other), managed suite green natively (411 passed / 6 skipped), and the
      D3D12 interop was verified activating on **an ARM64 laptop's integrated GPU**: hardware H.264 decode supported at 1080p,
      synchronous decoder MFTs present for both H.264 and HEVC. What was actually wrong:
  - Both `.vcxproj` files declared only `Debug|x64` / `Release|x64`, and the solution offered no ARM64
    platform; `Ripcord.App` was additionally pinned to x64 by the `.slnx` mapping regardless of the solution
    platform.
  - The architecture was **hard-coded as the literal string `x64`** in six paths across
    `Ripcord.App`/`Media`/`Input`. It now resolves via `$(RipcordNativePlatform)` from the new root
    `Directory.Build.props` (`$(Platform)` → RID → host arch, overridable with
    `-p:RipcordNativePlatform=`). Do not reintroduce a literal architecture in a path.
  - Those paths were also built on `$(SolutionDir)`, which is undefined outside a solution build — so the
    documented `dotnet build src/Ripcord.App/...` workflow was silently broken on **every** architecture, not
    just ARM64. `$(RipcordRepoRoot)` replaces it, and the vcxproj `ProjectReference`s are now skipped under
    the dotnet CLI (it cannot execute C++ build tasks at all) with a readable error if the native DLLs are
    genuinely absent.
  - `<RuntimeIdentifiers>win-x64;win-arm64</RuntimeIdentifiers>` on `Ripcord.App`, so switching platform no
    longer fails with NETSDK1047 until a manual restore.
  - Was left open by this work: the bit-serial GHASH fallback on ARM64 (Track D) — correctness fine,
    throughput not. **Closed 2026-08-01**, and it was exactly the predicted problem: the first end-to-end
    stream on this hardware collapsed to 74.7% reported loss with the A/V queue pegged at capacity. NEON
    PMULL took per-packet A/V crypto from ~200 µs to ~12-15 µs, and the same hardware now streams
    **1080p60 at 0.4% loss**; see Track D.


#### Open — the Takion protocol version: we now negotiate 17, and almost nothing downstream knows it (2026-09-04)
The stream association used to send no version request at all, so **no version was ever agreed on it** and
the console fell back to its own default. It now offers `9,10,11,13,14,15,16,17` and is answered **17** —
the same list and the same answer as all five captures we hold, across both console families and both
routes. Senkusha keeps offering only `[9]`, which is also what the captures show: its `SESSION_REQUEST` is
keyless, so it needs no key agreement.
The version is load-bearing, not a label: **13–17 select P-521 and anything below selects P-256**
(`HalyardStreamKeySchedule.CurveForVersion`), so it decides the shape of the key on the wire. Corroborated
independently — the captured v17 `SESSION_REPLY` carries a 133-byte key field (`0x04 || X(66) || Y(66)`,
P-521 uncompressed) where P-256 would be 65; the signature stays 32 bytes either way.
**The follow-up is everything downstream of that.** Reaching 17 is done; *exploiting* it is not, and the
rest of the stack was derived while no version was being negotiated at all:
- **What 17 actually changes past the curve is `[X]`.** The launchSpec template, packet layout, codec and
  HDR declarations were all settled against captures without knowing which version was in force. If v17
  unlocks capabilities we do not declare, we are currently asking for a v9-era session over a v17 handshake
  and would not know.
- **10, 11 and 13–16 have never been seen chosen.** The negotiator speaks whatever the console picks rather
  than assuming it got its maximum — deliberately — but a console that answered 14 would take a code path
  no capture and no test has ever exercised. `CurveForVersion` is the only place that branches on it today,
  which is itself suspicious for a range that wide.
- **Why 12 is skipped is `[X]`.** The gap is real and reproduces in every capture; nothing explains it.
- The only end-to-end confirmation that v17 works is a LAN `connect` reaching `handshake accepted`. That is
  the handshake, not the stream — video over a negotiated v17 session has not been watched.

#### Settled on hardware — reference, don't re-litigate
Cheap to re-derive wrongly, so written down:
- The console **honours** `videoCodec` (H.264/HEVC) — both codecs tested on hardware — **and
  `dynamicRange`**, and **ignores** `yuvCoefficient`. The `dynamicRange` half is `[V]` as of **2026-08-02**,
  and the story is worth keeping: it had been sitting in this "don't re-litigate" section as settled on **no
  evidence at all** — only `"SDR"` had ever been seen on the wire and `"HDR"` was an inference from the field
  existing with a value. It was demoted to `[X]` that morning, then measured the same day: requesting
  `dynamicRange: "HDR"` makes the console send **HEVC Main10 / P010 signalling PQ transfer and BT.2020
  primaries**, read off the decoder output type rather than assumed. Right answer, but it was right by luck
  for weeks — an unevidenced claim under a heading that tells readers not to check is the most expensive
  kind. The rest of this bullet stands:
  `yuvCoefficient` — it signalled BT.709 in the stream regardless of what we asked for. Read the matrix from
  `MF_MT_YUV_MATRIX` on the decoder output; don't try to dictate it. (Two wrong conclusions were published
  here before the hardware settled it.)
- **`network.bwKbpsSent` is the resolution lever.** The console picks resolution from the ladder at launch
  based on it: at a 5 Mbps cap it chose 960×540, at 30–40 Mbps it chose 1920×1080.
- **HEVC does not buy resolution at a constrained cap** — 5 Mbps gave 960×540 on *both* codecs. HEVC's value
  is HDR and quality-per-bit, not a bigger picture.
- **No 1440p.** The vendor's resolution ladder is 640 / 960 / 1280 / 1920 (scores 1–4), so 1440 isn't an
  option the protocol offers; asking for it is not a thing we can do.
- **`CONNECTION_QUALITY` carries no resolution field.** The HUD must never claim a resolution change was
  "sent to the console" — resolution is fixed at launch.
**Senkusha echo + MTU probes — DONE, don't redo.** Implemented from our own capture analysis and verified
byte-identical against two captures. Recorded because the details are easy to get subtly wrong:
  - `mtuReq` denotes the **whole IP datagram**, not the payload: 28 bytes of IPv4+UDP header. Confirmed twice
    at two different sizes (1454→1426 payload, 1254→1226), which is why it's stated and not assumed.
  - The RTT ping is 548 bytes of payload — 556 as a UDP datagram, **576 as an IP datagram, which is the classic IPv4 minimum-MTU-safe size** (RFC 791's minimum reassembly buffer; it denotes the whole IP datagram, so the label belongs to 576, not the 556 an earlier revision attached it to).
  - **The two probe packets are padded differently, and this matters.** The RTT ping's tail is all zero; the
    MTU probe is filled with **`0x47` from offset 27**. Identical in both captures. Our first implementation
    zero-filled both — caught only by dumping the full tail of `cap47`. The asymmetry looks deliberate: a
    zero-filled payload is trivially compressible, so a link doing compression could carry it in fewer bytes
    than requested, and an MTU test measured that way passes at a size the path cannot actually deliver. If a
    future probe needs a new size, pad it the same way.
  - The echoed timestamp field can only be the client's *own* send time (the console returns the packet
    unchanged), so it is not a checksum and we are free to write our own value. RTT is still measured with a
    monotonic stopwatch rather than by reading the field back, because the wall clock can step.
**Congestion + control GMAC offsets — DONE, don't redo.** Derived from `cap47` and worth recording because
the method generalises: you don't need key material to locate a GMAC and a key position in an unknown packet.
A **GMAC** field is high-entropy — near-1:1 distinct values across the sample. A **key position** advances in
whole cipher blocks, so **every value is a multiple of 16**. At n>400 the two can't be confused. That settled
control tag@5/key_pos@9 (2528 packets) and congestion tag@7/key_pos@11 (474 packets), plus the ~200 ms
congestion cadence (min 201 ms / median 216 / p90 219). Zeros in the tag column mark the unauthenticated
handshake packets, which is a useful cross-check that you have the right column.

#### Correctness risks — need verification
Both need a console or a capture to settle, hence here rather than in Track D.

#### Provisional values — adopted but not confirmed against the console
Each of these is currently *assumed* rather than derived from our own evidence. They are tagged `[X]` in the
spec, which means provisional, not settled. Same priority tier as the correctness risks above.
- [x] ~~**FEC per-unit stride padding (round up to a multiple of 0x10).**~~ — **RESOLVED 2026-08-01, and it was
      not a bug.** The question was malformed: it treated one name for two different values.
  - **`_unitStride` (the 16-rounding) is not a protocol value and never was.** The console lays units out at
    `base + coded_len * unit_index` — its stride *is* the coded length, no other alignment anywhere. Ours is
    purely local slot spacing, and any value >= the coded length is equally correct: all coding reads and
    writes `[slot, slot + _unitPaddedSize)`, the buffer is zero-cleared per frame, and the tail is never read.
    So 16 and 4 are both correct here and the "discrepancy" was between a wire fact and a layout choice.
  - **`_unitPaddedSize` (the coded length) is the wire-bearing value, and the real alignment is 4** — `[C][W]`.
    `FUN_101035e0` rejects any fragment length with `(len & 3) != 0`, and on the wire in `cap47` (5,961 frames)
    parity length is constant within every frame, never exceeded by any source unit, with
    `parity_len − max(source_len)` only ever 0..3. So: **coded length = longest source unit rounded up to a
    multiple of 4.** We already compute exactly this, from either arrival order.
  - So the earlier analysis suggesting **4** was right, about the value it was actually describing. Neither
    number was wrong; they were answers to different questions filed under one heading.
  - Method note: parity units carry no size-extension, so a parity unit's payload length **is** the coded
    length — readable straight off the wire with no keys. That is why this was settleable from `cap47` when
    the matrix form was not.
  - Fixed in passing: `HalyardStreamHeader.TypeFec = 0x12` was dead and actively dangerous — `Type` is masked
    to the low nibble, so `Type == TypeFec` is unconditionally false. `0x12` is video (low nibble 2) with the
    extended-header bit set. Replaced with `IsParityUnit` (`UnitIndex >= SourceUnits`), which is what actually
    identifies a parity unit.
- [x] ~~**FEC generator matrix form (Cauchy, not Vandermonde).**~~ — **SETTLED 2026-08-01 [C].** Cauchy, and
      with the exact indexing we already had. `FUN_101035e0` builds each element as
      `table[((m + j) XOR i) | 0x100]`; that table is the field inverse (it is what the Gauss-Jordan pivot in
      `FUN_1015f2a0` divides by, whereas GF multiply uses a separate 64 KB two-byte-indexed table), so
      `matrix[i][j] = inverse(i XOR (m + j))` — what `CauchyReedSolomon.BuildCodingMatrix` computes. Vandermonde
      is ruled out: a power sequence needs index products through the multiply table, and the construction never
      touches it. Spec §6.2 `[X]`→`[C]`.
  - Method note, because it is reusable: this was settled by **static analysis of our own copy of the vendor
    binary**, not by a capture. The capture route is *blocked and should not be re-attempted* — verified
    first-hand this session: `cap3` is the only session with correlated stream keys and it never reached
    streaming (794 packets, all control, zero A/V), while `cap47` has 3,327 FEC packets and no keys dated
    anywhere near it. FEC is over plaintext, and AES-CTR keystream does not cancel out of the parity equation,
    so ciphertext-only units cannot settle the matrix either.
  - **What this did *not* settle at the time:** the GF primitive polynomial (below), since a correct matrix
    over the wrong field still reconstructs garbage — the pair only becomes safe together. That half closed
    the next day; see the entry below.
- [x] ~~**FEC GF primitive polynomial `0x11d`.**~~ — **SETTLED 2026-08-02 [V].** Confirmed by dynamic capture
      of the vendor client's own runtime field table. The dumped 0x200-byte block's **upper half** — the
      `table[value | 0x100]` inverse table the matrix construction indexes — reproduces the 0x11d inverse
      table on all 255 defined entries, with `a · inv[a] = 1` throughout; the other 15 primitive degree-8
      polynomials match at most one entry each, so there is no ambiguity to resolve. `GaloisField256` already
      assumed 0x11d, so nothing changed behaviourally — but it was an `[X]` propping up the whole FEC path,
      and it is now `[V]`. **FEC is fully settled: matrix form `[C]`, coded length `[C][W]`, field `[V]`.**
  - Method note: the breakpoint that worked was **not** the one previously planned. The old recipe targeted
    the Gauss-Jordan solve `FUN_1015f2a0`, which only runs on real erasure recovery and so was hard to hit.
    The matrix *builder* `FUN_101035e0` runs whenever a frame carries a parity unit — i.e. every frame — so an
    ordinary lossless local stream was enough, no induced loss required. Breaking on the inverse-table load
    inside it (`0x101036db`) puts the table base in a register with nothing left to dereference.
  - **Correction — the earlier "static search is exhausted, don't retry it" note was wrong, and the reason is
    worth internalising.** The polynomial *was* statically findable the whole time: the builder
    `FUN_1015eed0` carries it as a literal immediate at `0x1015ef5d`. The earlier sweep missed it because it
    searched for `0x11d`/`0x11b`/`0x187`/`0x163`/`0x12b` — the **full 9-bit polynomials** — whereas GF table
    builders conventionally fold the high bit into the shift and XOR only the **low byte**: `x <<= 1;
    if (x & 0x100) x ^= 0x1d`. Searching for `0x1d` as an `xor r32, imm8` finds exactly one site in the whole
    `.text`, and it is the right one. **Generalise: when scanning for a magic constant, scan for every form
    the arithmetic could store it in, not just the canonical one** — a negative result over one encoding is
    not a negative result.
  - This also **settles the "is it dynamic?" question**, which the dump alone could not: `FUN_1015eed0` is a
    `thiscall` with no arguments, no global reads, and a build-once guard, so the field is a fixed
    compile-time constant — not negotiated, not per-session, not per-console. Our hardcoded `0x11d` is
    therefore correct by construction rather than by luck.
  - **Corrected structural reading:** the table at field-object `+0x8` is not a "0x200 inverse table" — it is
    a 64 KB **divide** table `div[a<<8|b]`, alongside the 64 KB **multiply** table at `+0xc`, `log` at `+0`
    and a triplicated `exp` at `+4` whose pointer is biased `+0xFF` so division's negative indices work. The
    `table[value | 0x100]` the matrix builder uses is just row `a = 1`, i.e. `1 / value`. The 0x200-byte dump
    is `div[0]` and `div[1]`, and reproduces byte-for-byte from that layout. Spec §6.2 has the table.
  - The `0xff` the console stores for divide-by-zero is a sentinel where we throw; unreachable either way
    (`i < m ≤ m + j`, so `i XOR (m + j)` is never zero). `FecTests` pins the row (head and tail) so a future
    change of field fails loudly.
- [x] ~~**Senkusha probe sequence ordering**~~ — **SETTLED 2026-08-02 [W].** Verified rather than assumed:
      **handshake → RTT echo ×10 → MTU-in → MTU-out**, observed identically in two independent captures of
      our own. `session8` frames 142–154 (control), 155–175 (ten 548 B type-3 pings, each echoed), 180
      (type-2 1426 B downstream, console-originated), 187–188 (type-3 1226 B upstream); `cap47` frames
      955–977, 982, 990–991 with the same sizes on a different date and client port. Spec §6.4 has the table.
  - The **echo is a byte-for-byte reflection** — 10/10 payload-identical in `session8` — so RTT is all the
    exchange measures and a client need not parse the body.
  - **`cap47` justifies the "majority of 10" rule empirically**: its first ping went unanswered ~200 ms, was
    retried, and 11 were sent for 10 echoes. A probe demanding all ten would have failed a healthy session.
  - Worth keeping straight: **MTU-in is type `0x02` and console-originated; MTU-out is type `0x03`** reusing
    the echo mechanism. The legs are asymmetric in both base type and origin.
  - Scope: this is the order our sessions *do* follow, not proof it is mandatory. Treating probe failure as
    non-fatal remains our design choice, not a protocol requirement.
- [x] ~~**The control GMAC AAD rule.**~~ — **SETTLED 2026-08-02 [V].** Control zeroes the 4-byte key_pos field
      *in addition to* the tag; our `zeroKeyPos: true` was right. Recomputed offline over `cap3` with that
      session's dumped keys: **727/727 authenticated type-0 packets** (364 c2s + 363 s2c) reproduce the
      on-wire tag when tag+key_pos are zeroed. Zeroing the tag alone matches only the 2 packets whose
      `key_pos` is 0 — where the two rules are byte-identical and prove nothing. A wrong AAD cannot match a
      32-bit tag 727 times. Script: `captures/gmac_aad_rule.py`.
  - **Now an executable regression test, not just prose:** `LiveStreamPacketVectorTests` pins the rule
    against real captured packets (fixture `captures/stream_packet_vectors.json`, generated by
    `make_stream_packet_vectors.py`, gitignored — it holds real keys and packet bytes; the tests skip when it
    is absent). It asserts **both** directions: that tag+key_pos reproduces the wire tags, *and* that the
    tag-only A/V rule does **not**. The negative assertion is the one that pins the rule rather than merely
    "some AAD works" — the generator excludes `key_pos == 0` packets, where the two rules are byte-identical
    and discriminate nothing. Together with `LiveStreamKeyVectorTests` (the key schedule) the chain from ECDH
    shared secret to an authenticated packet is now covered end-to-end by tests.
  - **Why this was doable at a desk after all**, having been filed as needing hardware: `cap3` was written off
    during the input work *because* it carries no feedback traffic — every packet is base type 0. That is
    exactly what makes it right for a control-plane question. **When a capture is dismissed, the reason it was
    dismissed is scoped to that question, not to the capture.**
  - **Follow-up, same day: the RE-session-log "confirmed negative" on these key dumps is now RETRACTED — it was
    simply wrong.** `sendcrypt.bin`/`recvcrypt.bin` *do* reproduce through the KDF. Correct pairing:
    **`secret66.bin` (66-byte P-521 X, used whole) + `hkstruct.bin`**, reproducing both directions' key and
    IV byte-for-byte. Two independent faults caused the false negative, either fatal alone: (1)
    `stream_crypto_reimpl.py`'s `derive_channel()` carried a **stale SP800-108 length field** (`\x00\x01`
    instead of `\x01\x00`) — the C# was fixed 2026-07-22 but the Python reference never was, so the tool used
    to *test* the dumps disagreed with the implementation already known to be right; (2) the handshakeKey
    tried was `hkey.bin` = a struct header from a bad read, not
    `hkstruct.bin`. Both now fixed, and `validate_stream_keys.py` sweeps every (secret × non-zero
    handshakeKey) pairing on mismatch so it cannot recur.
  - **`cap3` is now the best-validated session we hold**: a complete verified chain from the ECDH X through
    the KDF to per-direction keys that then authenticate 727 real control packets. Useful as a regression
    fixture for the whole stream-crypto stack.
  - **Scope this correctly — the pairing was not a new discovery.** `LiveStreamKeyVectorTests.
    DeriveDirection_ReproducesDumpedConsoleKeys` has been loading `secret66.bin` + `hkstruct.bin` and
    passing all along. So the C# side already had it right and was verifying it on every run; what was
    wrong was the **Python reference and the RE-session-log entry**, which disagreed with a test that was green
    the whole time. The damage was real anyway — the prose is what people read when deciding whether a
    capture is usable, and it said cap3 was a dead end.
  - **Lesson worth carrying beyond this item:** a negative result from a reimplementation tests the
    reimplementation as much as the data. Before recording "the data is bad", re-confirm the tool still
    reproduces a known-good vector — and never conclude a pairing is absent from having tried only the
    *named* files. Corollary, and the sharper one here: **when a prose note and a passing test disagree,
    the test is the one telling the truth** — cross-check findings against the suite before writing them down.
  - Bonus, all confirmed in passing by the same run: the GMAC key fold (`sha256(k‖iv)` XOR-folded), the GMAC
    nonce (`baseIv + key_pos>>4`, little-endian), control tag@5 / key_pos@9, the Crypt-object layout
    (key@+0x30, IV@+0x40), and the direction mapping (send = client→server). This is the first end-to-end
    validation of control-plane packet crypto against real traffic with real keys.
- [x] ~~**The congestion GMAC AAD rule.**~~ — **SETTLED 2026-08-02 [V].** Same rule as control: zero the tag
      *and* the key_pos. Measured over `cap48`, **300/300** congestion packets reproduce with tag+key_pos
      zeroed and the tag-only A/V rule matches none. So control and congestion share a rule and **feedback is
      the odd one out**. Pinned by `LiveStreamPacketVectorTests.CongestionGmac_...`.
  - **This was never actually blocked**, and the false blocker cost a planned phase of a console trip. The
    entry said it needed "a capture that reaches streaming with correlated keys" — `cap48` had been exactly
    that for days, with its keys dumped in the same run and already validated (its recv key decrypts that
    capture's video to a real HEVC IDR). The claim descended from a capture inventory written *before* cap48
    existed and never revisited. **Check the captures folder against a capture-blocked claim before believing it.**


### Track D — Quality / latency leftovers
- [x] ~~**True HDR output.**~~ — **BUILT AND VERIFIED ON HARDWARE 2026-08-02.** End to end: the console
      honours `dynamicRange: "HDR"` and sends HEVC Main10 signalling PQ BT.2020; the renderer reads that from
      the decoder output type; `IDXGIOutput6` detection finds the panel; the swap chain is `R10G10B10A2` with
      `SetColorSpace1(G2084_P2020)`; and the video processor outputs PQ instead of tone-mapping. Confirmed on
      a Surface HDR panel — `10-bit P010 · PQ BT.2020 · HDR10 output (777 nits)`, with the previous
      `tone-mapped to SDR` gone and the washed-out look with it.
  - **The format choice was measured, not recalled.** A standalone DXGI probe showed that of the three
      candidate back-buffer formats only `R10G10B10A2` supports PQ on a **composition** swap chain —
      `R16G16B16A16_FLOAT` offers scRGB only, which would have forced a PQ→linear conversion for no gain.
      HDR10 also needs no transfer conversion (the source is already PQ) and is half FP16's bandwidth.
  - **No overlay work was needed**, contrary to the expectation that PQ would make the HUD blinding: the
      native renderer draws only video and the HUD is XAML composited over the `SwapChainPanel`.
  - **The stream carries no HDR static metadata, and that is correct** — established 2026-08-02 by asking
      twice, since either answer alone is ambiguous: the decoder's output media type carries no ST 2086 /
      MaxCLL attributes, *and* a direct scan of the HEVC SEI NAL units in the decrypted bitstream finds none
      either. So it is the console's encoder, not a Media Foundation decoder dropping it. Measured with PS5
      HDR set to Always On running an HDR title, which rules out the content simply being SDR. This is
      unremarkable: static metadata describes a *mastering display*, which real-time rendered content does
      not have. **PQ + BT.2020 signalling is the whole of the HDR delivery here**, PQ being absolute so a
      panel can map it without metadata. Consequences worth not re-deriving: there is no MaxCLL to drive any
      future tone-mapping decision, and we deliberately do **not** call `SetHDRMetaData` — inventing values
      would be worse than letting the display use its own defaults.
  - **Remaining, all minor:** capability is probed once at device creation, so toggling Windows' "Use HDR"
      or dragging to another monitor mid-session is not noticed (`MaxLuminance` also drifts with power state
      — 686 vs 777 nits across two runs, so a re-probe would want to refresh it too). The Ally X is still not
      a valid test target: it reports HDR *video playback* only, not apps/games.
- [x] ~~**Source-generated JSON contexts** (task #33)~~ — **DONE 2026-08-02 for the LAN path.** Converted the
      interop-constants bundle, control secrets fixture, pairing credential store, settings store, paired
      console list and registration fixture. `Ripcord.Cloud.Halyard` is deliberately left (see Track B).
  - **The rationale in this entry was understated, and the correction is the interesting part.** It read as a
    size/latency item and "removes reflection from the launchSpec path" — which a 2026-08-02 audit first
    flagged as *false*, on the grounds that `BuildLaunchSpecJson` is hand-built string concatenation with no
    serializer in it. A refutation pass then showed the original entry was right and the audit wrong: the
    launchSpec *path* reaches reflection twice, and the second one matters — `CryptStreaminfo` needs
    `HalyardControlSecrets`, which is deserialized. Under trimming those return null, `IsControlEstablished`
    goes false, and **the launchSpec goes on the wire unencrypted**. This was never a size item.
  - **Cost a real bug on the way, worth not re-learning.** For a record whose properties are all `init`, the
    source generator assigns *every* property in the contract via an object-initialiser, so a property absent
    from the JSON is written as `default(T)` rather than keeping its initialiser value — reflection keeps it.
    A settings file from an older build would therefore have silently reset every setting it did not mention,
    on upgrade. Measured: `init` → 0, `set` → 60, positional record with defaults → 60, `init` +
    `[JsonConstructor]` → 0. `RipcordSettings` now uses `set` and
    `SettingsStoreTests.PartiallyUnknownFile_KeepsWhatItCanAndDefaultsTheRest` pins it.
- [x] ~~**ARM64 has no carry-less GHASH path**~~ — **DONE 2026-08-01.** `GfMulCarrylessArm` implements the
      multiply with NEON PMULL/PMULL2 (`Arm.Aes.PolynomialMultiplyWideningLower/Upper`), dispatched from
      `GfMul` after the x86 check. Found by running the app on ARM64 for the first time: the stream collapsed
      to 74.7% reported packet loss with the A/V receive queue pegged at its 512 capacity, and the console was
      asked to step down to 540p30 @ 2 Mbps — all of it self-inflicted, on an idle 4.7 ms LAN.
  - Measured on the ARM64 dev box, A/V per-packet crypto (verify + CTR-decrypt, 1426 B packet):
    **~200 µs → ~12-15 µs (13-17x)**, i.e. a single-core ceiling of ~57 Mbps → 750-1000 Mbps (the spread is
    run-to-run variance; treat the order of magnitude as the result). GHASH was **87%** of
    the per-packet cost (~1.90 µs per multiply × ~91 blocks). At the observed 25.9 Mbps the headroom went
    from 2.2x to 28.5x — and 2.2x on a microbenchmark is under 1x in the real loop, which is what the pegged
    queue was telling us.
  - The x64 PCLMULQDQ path is deliberately left byte-for-byte untouched: the two are near-duplicates rather
    than one generic body, because this host cannot execute the x64 tests and that path is the shipping one.
    See the note above `GfMulCarrylessArm`.
  - `GfMulHardwareTests` is now a theory over `HardwarePath` (`X86Pclmulqdq` / `ArmPmull`), each case skipping
    on hosts that lack it, so neither architecture can report green for a path it never ran. ARM64 suite:
    417 passed / 5 skipped (the 5 skips are the x86 multiply cases).
  - **Verified live against the console on the same hardware**, and it clears the pre-fix baseline rather than
    merely matching it: **1920x1080p60**, 23.2 Mbps, handshake 2.1 ms, RTT 6.5 ms, **loss 0.4%**, 18 ms
    demux→present, decode queue 0, receive queue 0-18, zero-copy HEVC on the ARM64 laptop's GPU. Per-packet crypto
    is now ~2.7% of one core at that bitrate (was ~45%), and the loss figure is finally measuring the network
    instead of measuring us. The pre-fix run could not hold 720p.
- [x] ~~Frame pacing~~ — deprioritised. The present-fps peak of 83 that justified it was a shed-then-burst
      symptom of the crypto bottleneck; post-fix it's 61 (peak 62), locked to target on x64. ARM64 at 1080p60
      peaks at 63, i.e. mildly burstier — same signature as the 0-18 receive-queue oscillation above, and it
      points at the allocation churn item, not at pacing. Don't reopen this one on the strength of a 63.


### Track F — UX
- [x] ~~**Console list + onboarding redesign.**~~ — **DONE 2026-08-04.** The two surfaces a user meets first
      were still scaffolding: `ConsolesPage` was a bare `ListView` giving every console the same generic
      glyph and the literal name `"PlayStation 5"` (two PS5s were distinguishable only by IP), and adding one
      was a flat six-field `ContentDialog`. Now a card grid — vendor mark, the console's own name, family +
      address, status, and a primary action that says "Connect" or "Wake & connect" — with the whole card as
      one focus stop and secondary actions in an overflow reachable by right-click, menu key or pad. Adding a
      console is a five-step page: family → find → link → pair → name. Consoles can be renamed, and the store
      grew nickname / reported-name / host-id / system-version / last-played fields (all nullable, so an
      existing `consoles.json` loads untouched). Three bugs fixed on the way: **the LAN scan was PS5-only**
      (it built a `HalyardSearchClient` with no profile, which silently defaults to PS5, so choosing PS4 in
      the dropdown could never find anything), results did not stream (a blind 4 s wait), and `HostId` /
      `SystemVersion` were parsed off the wire and then discarded. Also the app's first shared resource
      dictionary (`src/Ripcord.App/Styles/Ripcord.xaml`) and its first motion, gated on
      `UISettings.AnimationsEnabled`.
- [x] ~~Consider hiding the always-visible exit/diagnostics buttons behind the flyout.~~ — **DONE.** The
      diagnostics, save-diagnostics and exit buttons now live inside the auto-hiding touch bar (collapsed in
      markup, revealed on pointer/touch, hidden again after ~4 s idle); no exit or diagnostics affordance is
      permanently on screen. One deliberate deviation from "unobstructed until touched": the bar is shown once
      on stream entry for discoverability, so it is visible for the first few seconds.
- [x] ~~Keyboard support with configurable mapping~~ — done (task #29), committed. Bindings cover both key map
      and gamepad remap; Escape/F3/F11 are reserved and can't be bound over.
- [x] ~~Diagnostics overlay rewrite~~ — done: sparklines, capability pills (HDR/HEVC/
      zero-copy), headroom bar, scrolls on small screens, F8 export to file for machines with no debugger.
- [x] ~~About page rebuild + a real logo~~ — done. The About page now reports Windows edition/build/UBR, the
      GPU a stream would actually use, hardware-decode and HEVC as pills, and copies the lot to the clipboard
      for bug reports. The WinUI placeholder icons are gone: every shipped asset is generated from
      `brand/*.svg` by `brand/generate-assets.ps1` (headless Edge + a hand-rolled `.ico` writer), including a
      separate pixel-aligned small cut for ≤32 px. See `brand/README.md` for the palette and the trademark
      constraint on the three dash colours.

### Track G — Deferred phases
- [x] ~~Phase 2 — PS4 support~~ — **closed 2026-08-05.** Discovery, wake, control-field crypto, stream
      handshake, key schedule and registration-from-scratch are all `[V]`/`[W]`, and a live pairing run from
      the Ripcord UI succeeded against a real PS4. No PS4 item is open; see the Phase 2 entry above.
