# One console, wherever it is — design note

Written 2026-12-16, after a hardware evening, and agreed with the owner the same night. It extends
[`design.md`](design.md)'s **Home** and **Pairing** sections and amends nothing in them yet: each piece below
moves into `design.md` when it is built and has met hardware. Until then this note is the plan, and
[`ROADMAP.md`](../ROADMAP.md) carries its steps.

## What went wrong

On a phone hotspot, away from the consoles, the owner wanted to play the PS5 through the account. Ripcord let
them down three times in a row:

1. **The card tried and failed.** It had no link to the account's entry for that console, so it tried the
   console's home address for twenty seconds and gave up. The app could have known that before the click.
2. **Removing and re-adding didn't help.** The owner removed the console, meaning to add it again through the
   account. The add page scanned the hotspot, found nothing (correctly), and offered no other way in. Pairing
   through the account was reachable only from Settings, and only after a scan had found the console on the
   network.
3. **Settings knew the console and wouldn't use it.** Settings → Account listed it under "Consoles on this
   account", ready and wakeable, with nothing to press.

Each piece behaved as built. **The flow as a whole asked the player to understand how pairing works**: which
consoles are paired by code and which through the account, and that the difference decides where they can play.
A player sees a console in a list. They should never have to know more than that.

## The position

**People think in consoles, not pairing routes.** Ripcord already knows which consoles are on this network,
which are on the signed-in account, and which of those are added. The flow shows that knowledge instead of
asking the player to find it again. Three rules follow:

1. **Never ask what Ripcord can work out.** The console's family, where it is and which way to pair it are all
   knowable. The add page stops asking for the family; the route is chosen, and the other one stays one press
   away, as `design.md` already says.
2. **Never let a connect fail when the outcome is knowable in advance.** A card says before the click whether
   it can reach its console from here, and if it can't, what would fix that.
3. **Fixing a console never means removing it first.** Linking it to the account, or pairing it again, happens
   in place. Its name, settings and play history stay.

The goal, as everywhere in the app, is that it surprises the player by already knowing: they sign in, and their
console is there.

## The experience

### 1. Your consoles appear without asking

When the player is signed in, a console on the account that isn't added yet appears in the console list as a
**suggestion**: the ghost tile's look (`design.md`, Home), with the console's name, where it is, and **Add**.

- **Add pairs it through the account, on the card.** No wizard. Progress shows on the card; when it's done
  the card turns solid with **Play** focused. The celebration (`design.md`, Pairing) plays on the card: its
  wedge, then its trail.
- **Add works from anywhere** (since step 4, change 4). It looks for the console on this network first, by the
  name it reports, and pairs there; if it isn't here, it pairs from away, and the suggestion says that can
  take a minute.
- **An unpaired console on this network** appears the same way, but its **Add** opens the add page at the link
  step, because it may need a code (built 2026-12-17). Only one the account doesn't list: a listed one is the
  account's suggestion, whose Add pairs it here without a code. "Not now" remembers it by the id it reports.
- **A suggestion can be dismissed** ("Not now"), and stays dismissed for that console until the player
  adds it from the add page. Suggestions never outnumber the player's own consoles in prominence: they sit
  after them, where the ghost tile sits today.
- **With one paired console and a suggestion,** the page is a grid of two, not a hero: with something else to
  add, it is a choice again. The suggestion is the same ghost tile at every count (owner's call, 2026-12-16, over
  a quiet line under the hero); "Not now" on the last one puts the hero back.
- **With nothing paired,** the empty list leads with *Found on your account* and an accent *Add {name}* for each;
  the generic *Add a console* steps back to a plain button beside them.
- **A PS4 is suggested from this network, not the account.** The account's console list is asked for PS5s
  (`platform=PS5`), as the vendor client asks it even for a PS4 (`ps5-cloud-session-api.md`), so a PS4 is never
  on it. One that answers on this network and isn't added is suggested as an unpaired console here.
- **A PS4 found here pairs through the account, without a code** (2026-12-17; on hardware the console refuses the registration body, so not yet). The account
  wakes a PS4 by a call that names no console (cap65), so the add step leads with the account route for one at a
  known address, and the PS4 is messaged by the id it joins with. It's stored without an account id, so its card
  stays home-network-only until the connect path learns the same wake.

Decided by the owner, 2026-12-16: suggestions appear on the main list, not only on the add page.

### 2. The add page is one list

Today the page asks for the console family, scans this network, and lists what answered. Instead:

- **One list, from the network scan and the account together,** with each console once. Each row says where the
  console is: *"On this network"*, *"On your account, away from here"*, or both. The best route is chosen
  for each, as the link step does today.
- **The family question goes.** Discovery and the account both report it. Only typing an address by hand still
  needs it, and asks there.
- **Consoles already added** show as added, with a way to the card, never a second pairing by accident.
- **Consoles on the account that didn't answer here** are rows of the same list, *"On your account, away from
  here"*, and add with one press, as a suggestion does. A dismissed suggestion is listed here all the same:
  this is where the player came to add a console.
- **Nothing found, signed out:** the page leads with *"Sign in to see your consoles wherever they are"*. Below
  it: enter an address, and three short checks (Remote Play is on, the console is on, this PC is on the same
  network).
- **Nothing found, signed in, and the account lists nothing either:** say so plainly, with the same checks, and
  a line on enabling Remote Play on the console.

### 3. Cards know how far they can reach

Every card has a link to the account's entry for its console whenever one can be made, however it was paired:

- **An account pairing records the console it paired**, which it already does.
- **A console paired by code is linked by matching** its reported name against the account's list, only when
  the match is unambiguous (`CloudConsoleMatch`). Today that repair runs only when Settings → Account loads. It
  should run **whenever the console list asks the account anything**, which is whenever a console is silent.

With that link, a card away from home says, before any click:

| The console | The card says | The action |
|---|---|---|
| On the account, Remote Play on | *Away* | **Play**, over the internet |
| On the account, linkable but not linked | *Away — link it to play from here* | **Link** (step 4) |
| Not on the account at all | *Only on your home network* | Play stays, quietly; it tries the last address |
| Silent, and this PC is on its network | *Offline* | as today |

"Only on your home network" replaces *Offline* for a console that can't be on this network because this PC is
somewhere else. It isn't a fault, and the tone is neutral.

Whether a **code**-paired console, once linked, can stream through the account is `[X]`: the account route uses
the pairing's own registration key, so we expect it can, but it has never been run. If it can't, the card says
*"Link it to play from here"* and step 4 pairs it again through the account.

### 4. Link in place

A card's **Link** pairs the console again through the account, **keeping the card**: its id, name, settings
and history. Only the credential and the account link change. This works from anywhere, because pairing
through the account never touches the local network.

### 5. Removing is undoable

**Remove** no longer asks "Are you sure?". It removes the card and shows *"Removed — **Undo**"* for long enough
to read and reach with a pad. If the console is on the account, the line adds that it can come back with one
press, and it reappears as a suggestion.

Decided by the owner, 2026-12-16: undo, not a confirmation. A confirmation box doesn't stop the mistake that
started this note; it only asks whether the player meant it, and they did.

### 6. Settings mirrors this

Settings → Account → *Consoles on this account*: each row gets **Add** (the same on-card pairing, then a way to
the card) or **Added**.

### 7. The connect sequence follows the same rules

- **A console that ends the stream** gets the right offer. Ripcord checks its power state as the dialog opens:
  awake → **Connect again**; in rest mode → **Wake & play**; silent → **Try again**, with going back leading.
  The console's own reason (*"Server shutting down"*) stays small: it says the same thing whether the player
  ended the session from the controller or the console went to rest.
- **A console just paired** that refuses the first connect says *"Finishing pairing with your console…"*
  while the retry runs, instead of a sentence about refusals.
- **A console at its sign-in screen** (nobody signed in on it) should say so in seconds:
  *"Sign in on your console to continue"*. Today it takes about seventy seconds to fail. The console's signal
  for this is not yet understood (`ROADMAP.md`), so this waits for a capture.

Everything here works with a pad, as the rest of the app does.

## Order of work

1. **Groundwork**, nothing new to look at:
   - the account link made whenever the console list asks the account, and persisted;
   - cards that know they're away, or home-only, before a click;
   - the end-of-stream dialog's offer from the console's real state;
   - the just-paired retry's wording, and the retry only for a refusal before the control session opens.
2. **Suggestions and one-press Add**, on the console list and in Settings (built 2026-12-16; on this network
   only). Since 2026-12-17 also an unpaired console on this network, and the celebration on the card.
3. **The add page as one list**, and **Undo** on remove (built 2026-12-16). Since 2026-12-17 an added row, or a
   console just added there, focuses its card on the list.
4. **Link in place**, then a hardware pass: the hotspot evening again (`ROADMAP.md`).

## Step 4, worked out (2026-12-16)

Step 4 has two halves: **pairing through the account from another network**, which makes a suggestion's Add
work anywhere, and **Link in place**, which fixes a card without removing it. The first is most of the work, and
the second reuses it.

### What already exists

- **Pairing through the account is a rendezvous, the same one as an internet connect.** The cloud session, the
  pairing command with its two ephemerals, the console's OFFER, our OFFER and ACCEPT, then the 9303 association,
  with `/sess/rgst` on it (`ps5-cloud-session-api.md`, `ps5-session-transport.md`). Nothing in it needs the
  console's address except where we aim the association, and the console's OFFER supplies that.
- **The vendor client pairs from away.** Our `cap64` is its account pairing with the client on a phone hotspot
  and the console on another network, and it is where the 9303 transport was derived from. The client opened
  the association, punching out through its NAT, which is the role we already take.
- **Internet play works peer to peer.** The Mac on a phone hotspot streamed from the console at home through
  both NATs with no relay (journal, 2026-09-25). An internet connect offers our STUN-reflexive address beside
  the local one (`OurCandidates`); the engine gathers it on each of its legs.

### What's missing

1. **The pairing OFFER carries only our local address.** `HalyardAccountConsolePairing` never asks STUN, so a
   console on another network is told an address it can't reach. The engine's registration client
   (`NativeAccountRegistration`) binds its leg but gathers no reflexive address for it, unlike its session legs.
2. **Pairing needs the console's address up front.** `AccountPairingRequest.Host` picks our local address
   (`LocalAddressFor`) and is the association's fallback target. Away, there is no address to give.
3. **Add looks on this network first and stops there.** `AccountConsoleAdder` returns *NotOnThisNetwork* when the
   scan misses.
4. **The stored record assumes a scan.** `NewPairing.Record` takes its id and host from the discovery reply. An
   away pairing has neither: no host id, and no address of the console's own.

### The changes, in order

1. **Engine: a reflexive address for the registration leg** (built 2026-12-16). The engine already asked STUN
   whenever it bound a control leg and was given servers; the pairing wrapper never gave it any. Now
   `NativeAccountRegistration.Open` passes the resolved servers and reports the leg's reflexive address and
   whether the NAT maps consistently, and the pairing OFFER carries it. It asks only when the console isn't on
   this network, so pairing at home sends nothing new. The managed registration keeps its local-only OFFER;
   the dotnet client's account pairing runs on the engine, the default since 2026-12-16.
2. **Pairing without a host** (built 2026-12-16). `AccountPairingRequest.Host` is optional. Without one, our
   local address is the default route's, the OFFER carries the reflexive candidate, and the association is
   aimed only at what the console's OFFER names (`HalyardConsoleCandidates`), as an internet connect's is. On
   the managed engine, which learns no reflexive address, a hostless pairing is refused with a reason.
3. **The record from an away pairing** (built 2026-12-16). Its host is the console's **LOCAL** candidate from its
   own OFFER, the address it has at home, so the card can try it there later; the pairing result carries it
   out (`ConsoleLocalAddress`). Its id is the account's id for the console (`NewPairing.FromAccount`), and its
   host id is learned the first time discovery sees exactly one console of its reported name and family.
   A console that offered no LOCAL candidate is stored with an empty host until then `[X]`: whether consoles
   always offer one is unconfirmed.
4. **Add from anywhere** (built 2026-12-16). `AccountConsoleAdder` still scans first, because pairing on this
   network is quicker and needs no STUN. If the scan misses, it pairs from away, and the suggestion says the
   console isn't here, so this goes through the account and can take a minute. A failure with nothing more
   specific says what to check; one from behind a NAT that maps per destination says this network may not let
   the console reach this PC. It always tries. The vendor's relay (`ps5-wan-relay.md`) is out of scope here.
   **Ready for H2, H4 and H5** on the Rust engine, the default (no variable needed).

   **Changed 2026-12-17: away, Add pairs nothing.** The hardware run showed the console often ignoring a connect
   that comes within about half a minute of a session it was in, and a pairing is such a session, so Play after Add
   lost 30 s or more. Every account-route session registers on its own association anyway (`/sess/rgst` before
   `/sess/init`, as the captured client does), so a console not found here is now added from the account's
   entry at once, unpaired, and its **first Play pairs and streams in one session**: the session registers,
   connects on the record that returned (the engine adopts it, `Session::adopt_registration`), and saves it. An
   unpaired card with an account link takes the account route even at home, and discovery locates it as for
   any card from away. Nothing is sent at Add, so nothing fails there; a problem shows at Play, in the connect's
   words. A console found on this network is still paired at Add.
5. **Link, the data half** (built 2026-12-16). A card with no account link, because matching by name couldn't
   settle it (two consoles of one name, or a renamed console), has **Link to your account…** in its menu. It
   lists the account's consoles of the same family that no other card holds (`ConsoleLinking`); picking one
   sets the link and refreshes the list. Nothing is paired. An entry another card took meanwhile is refused.
6. **Link, the pairing half: pair again in place.** The same account pairing as an away Add, aimed at the
   card's console. On success the card keeps its id, nickname, settings and history, and takes the new
   credential and the account link (`Upsert` of the same id). This is what a card offers as **Link** when it
   is *Away* and the account route can't use its code pairing, which hardware item H1 decides.

Each change has tests the same way steps 1–3 do. Changes 2–4 can be driven end to end with the engine's
loopback console and a scripted signaling channel, with the console's OFFER naming only a non-local candidate.

### Risks

- **The console may refuse a second registration from the same PC**, or a new one may retire the old
  credential `[X]`. Pairing in place replaces the credential only after the new one is in hand, so a refusal
  leaves the card as it was.
- **80108b26** (journal, the hardware evening): a pairing whose first session was v1 is refused the v2
  control plane. Pairing again may be the repair, or may meet the same refusal `[X]`.
- **Phone hotspots often map per destination.** The Mac's run streamed through one, so not all do; a symmetric
  one would need the relay.
- **A console at its sign-in screen** fails pairing as it fails a connect. The hardware runs below start with
  the console signed in.

### The hardware session for step 4

Batched, with the PS5 signed in on its console unless the item says otherwise:

| | Where | What | Expect |
|---|---|---|---|
| H1 | Hotspot | Connect a code-paired PS5 that is linked by name | Streams: Link's pairing half isn't needed for it |
| H2 | Hotspot | Remove the PS5 (Undo stays available), then Add its suggestion | Pairs from away, card focused, Play streams |
| H3 | Hotspot | Link in place on a code-paired PS5 (only if H1 failed) | Same card, now streams |
| H4 | Hotspot | H2 with the PS5 in rest mode | Wakes, pairs, streams |
| H5 | Home | Discovery sees the away-paired PS5 | The card fills in its host id; LAN connect works |
| H6 | Hotspot | The PS4 over the internet, from the earlier list | Records whether it can (no console list for PS4) |

Trace with `RIPCORD_TRACE_PAIRING=1`. The trace records which of our candidates the console chose.

**Run 2026-12-17**, on the Rust engine with no variable set, from a phone hotspot whose NAT mapped consistently:

- **H1 passed.** A PS5 paired by code at home, linked by name, streamed through the account. H3 and change 6 aren't
  needed.
- **H2 and H4 passed, slowly.** Pairing from away took about 9 s, and the console woke from rest for it (joining in
  14 s). The PS5's own sign-in passcode was asked for after the wake, as expected. Each time, the first connect
  afterwards went unjoined: the console ignored the command, we waited 30 s for the join and 30 s more for a seed,
  and the retry joined in under a second. The same happened reconnecting after the hotspot dropped.
- **H5 half passed.** The away record's home address answered at home and the LAN connect streamed, but the card
  never learned its host id: that is learned only when a console goes silent.
- **H6: no.** A PS4 paired by code has no account route, and the app tried its old address three times, 20 s each.
- Also seen: an empty information bar on the add page's code route, and every account-route line written twice
  to the trace.

The fixes, the same day: an unjoined rendezvous fails at once (the seed wait is skipped, so the retry comes 30 s
sooner); an account connect says its milestones in plain words at every diagnostics setting
(`ConnectProgressCopy`); a console that answers without a host id learns it from discovery, by name and family,
at the address that answered; the last address from elsewhere is tried once and fails plainly
(`LastAddressSession`); the empty bar stays closed; and the trace gets each line once. Rechecked from the hotspot
that day: the progress lines show, an unjoined reconnect streams on its retry about 30 s sooner, and the PS4 fails
after one try, plainly. Back home the host id wasn't stored, because the save kept only the address; with that
fixed, the PS5's record has its host id (H5).
Shortening the 30 s join wait itself is open: a console woken from rest took 14 s to join, so a shorter wait, or
sending the command again at about 10 s, needs a run of its own `[X]`.

## What needs hardware

- Whether the first connect after a session or a pairing is reliably ignored, and whether sending the connect
  command again, rather than opening a new session, brings the console in `[X]`.
- Which of the PS4's account-route key steps is wrong (the console refuses the body, 403 `80108b09`), and which
  PS4 answers the wake when an account has two `[X]`.
- Pairing through the account from a network whose NAT maps per destination (step 4). One that maps
  consistently worked (2026-12-17).
- What a console at its sign-in screen sends, from a capture of the vendor client against one.
