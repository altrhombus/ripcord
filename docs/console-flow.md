# One console, wherever it is: design note

It extends [`design.md`](design.md)'s **Home** and **Pairing** sections and amends nothing in them yet: each
piece below moves into `design.md` when it is built and has met hardware. Until then this note is the plan,
and [`ROADMAP.md`](../ROADMAP.md) carries its steps.

## What went wrong

On a phone hotspot, away from the consoles, playing a PS5 through the account failed three ways:

1. **The card tried and failed.** It had no link to the account's entry for that console, so it tried the
   console's home address and gave up. The app could have known that before the click.
2. **Removing and re-adding didn't help.** The add page scanned the hotspot, found nothing, and offered no
   other way in.
3. **Settings knew the console and wouldn't use it.** Settings → Account listed it, ready and wakeable, with
   nothing to press.

## The position

**People think in consoles, not pairing routes.** Ripcord knows which consoles are on this network, which are
on the signed-in account, and which of those are added. The flow shows that. Three rules follow:

1. **Never ask what Ripcord can work out.** The console's family, where it is and which way to pair it are all
   knowable. The add page stops asking for the family; the route is chosen, and the other one stays one press
   away, as `design.md` already says.
2. **Never let a connect fail when the outcome is knowable in advance.** A card says before the click whether
   it can reach its console from here, and if it can't, what would fix that.
3. **Fixing a console never means removing it first.** Linking it to the account, or pairing it again, happens
   in place. Its name, settings and play history stay.

## The experience

### 1. Your consoles appear without asking

When the player is signed in, a console on the account that isn't added yet appears in the console list as a
**suggestion**: the ghost tile's look (`design.md`, Home), with the console's name, where it is, and **Add**.
Suggestions are on the main list, not only on the add page.

- **Add pairs it through the account, on the card.** No wizard. Progress shows on the card; when it's done
  the card turns solid with **Play** focused. The celebration (`design.md`, Pairing) plays on the card: its
  wedge, then its trail.
- **Add works from anywhere** (step 4, change 4). It looks for the console on this network first, by the
  name it reports, and pairs there. If it isn't here, it is added from the account's entry at once, unpaired,
  and its first Play pairs and streams.
- **An unpaired console on this network** appears the same way, but its **Add** opens the add page at the link
  step, because it may need a code. Only one the account doesn't list: a listed one is the account's
  suggestion, whose Add pairs it here without a code. "Not now" remembers it by the id it reports.
- **A suggestion can be dismissed** ("Not now"), and stays dismissed for that console until the player
  adds it from the add page. Suggestions sit after the player's own consoles, where the ghost tile sits.
- **With one paired console and a suggestion,** the page is a grid of two, not a hero. The suggestion is the
  same ghost tile at every count; "Not now" on the last one puts the hero back.
- **With nothing paired,** the empty list leads with *Found on your account* and an accent *Add {name}* for each;
  the generic *Add a console* steps back to a plain button beside them.
- **A PS4 is suggested from this network, not the account.** The account's console list is asked for PS5s
  (`platform=PS5`), as the vendor client asks it even for a PS4 (`ps5-cloud-session-api.md`), so a PS4 is never
  on it. One that answers on this network and isn't added is suggested as an unpaired console here.
- **A PS4 found here pairs through the account, without a code.** The account wakes a PS4 by a call that
  names no console (`ps5-cloud-session-api.md`), so the add step leads with the account route for one at a
  known address, and the PS4 is messaged by the id it joins with. It has no id on the account, and its card
  takes the account route from away unless the account reaches a different PS4.

### 2. The add page is one list

- **One list, from the network scan and the account together,** with each console once. Each row says where the
  console is: *"On this network"*, *"On your account, away from here"*, or both. The best route is chosen
  for each, as the link step does.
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

- **An account pairing records the console it paired.**
- **A console paired by code is linked by matching** its reported name against the account's list, only when
  the match is unambiguous (`CloudConsoleMatch`). The match runs **whenever the console list asks the account
  anything**, which is whenever a console is silent, and not only when Settings → Account loads.

With that link, a card away from home says, before any click:

| The console | The card says | The action |
|---|---|---|
| On the account, Remote Play on | *Away* | **Play**, over the internet |
| On the account, linkable but not linked | *Away: link it to play from here* | **Link** (step 4) |
| Not on the account at all | *Only on your home network* | Play stays, quietly; it tries the last address |
| Silent, and this PC is on its network | *Offline* | as today |

"Only on your home network" replaces *Offline* for a console that can't be on this network because this PC is
somewhere else. It isn't a fault, and the tone is neutral.

A **code**-paired PS5, once linked, streamed through the account in one run (H1, below): the account route
uses the pairing's own registration key. A PS4, and whether it holds across runs, is `[X]`. If it can't, the
card says *"Link it to play from here"* and step 4 pairs it again through the account.

### 4. Link in place

A card's **Link** pairs the console again through the account, **keeping the card**: its id, name, settings
and history. Only the credential and the account link change. This works from anywhere, because pairing
through the account never touches the local network.

### 5. Removing is undoable

**Remove** asks no "Are you sure?": undo, not a confirmation. It removes the card and shows *"Removed"* with
**Undo** for long enough to read and reach with a pad. If the console is on the account,
the line adds that it can come back with one press, and it reappears as a suggestion.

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
  *"Sign in on your console to continue"*. The console's signal for this is not yet understood
  (`ROADMAP.md`), so this waits for a capture.

Everything here works with a pad.

## Order of work

1. **Groundwork**, nothing new to look at:
   - the account link made whenever the console list asks the account, and persisted;
   - cards that know they're away, or home-only, before a click;
   - the end-of-stream dialog's offer from the console's real state;
   - the just-paired retry's wording, and the retry only for a refusal before the control session opens.
2. **Suggestions and one-press Add**, on the console list and in Settings, an unpaired console on this
   network among them, with the celebration on the card.
3. **The add page as one list**, and **Undo** on remove. An added row, or a console just added there, focuses
   its card on the list.
4. **Link in place**, then a hardware pass: the hotspot evening again (`ROADMAP.md`).

## Step 4, worked out

Step 4 has two halves: **pairing through the account from another network**, which makes a suggestion's Add
work anywhere, and **Link in place**, which fixes a card without removing it. The second reuses the first.

**Pairing through the account is a rendezvous, the same one as an internet connect:** the cloud session, the
pairing command with its two ephemerals, the console's OFFER, our OFFER and ACCEPT, then the 9303 association,
with `/sess/rgst` on it (`ps5-cloud-session-api.md`, `ps5-session-transport.md`). Nothing in it needs the
console's address except where we aim the association, and the console's OFFER supplies that.

### The changes, in order

1. **Engine: a reflexive address for the registration leg.** `NativeAccountRegistration.Open` takes the
   resolved STUN servers and reports the leg's reflexive address and whether the NAT maps consistently, and
   the pairing OFFER carries it. It asks only when the console isn't on this network, so pairing at home
   sends nothing new.
2. **Pairing without a host.** `AccountPairingRequest.Host` is optional. Without one, our local address is
   the default route's, the OFFER carries the reflexive candidate, and the association is aimed only at what
   the console's OFFER names (`HalyardConsoleCandidates`), as an internet connect's is.
3. **The record from an away pairing.** Its host is the console's **LOCAL** candidate from its own OFFER, the
   address it has at home, so the card can try it there later; the pairing result carries it out
   (`ConsoleLocalAddress`). Its id is the account's id for the console (`NewPairing.FromAccount`), and its
   host id is learned the first time discovery sees exactly one console of its reported name and family.
   A console that offered no LOCAL candidate is stored with an empty host until then `[X]`: whether consoles
   always offer one is unconfirmed.
4. **Add from anywhere.** `AccountConsoleAdder` scans first, because pairing on this network is quicker and
   needs no STUN, and a console found here is paired at Add. The vendor's relay
   (`ps5-network-architecture.md`, `[X]`) is out of scope here.

   **Away, Add pairs nothing.** The console often ignores a connect that comes within about half a minute of
   a session it was in, and a pairing is such a session. Every account-route session registers on its own
   association anyway (`/sess/rgst` before `/sess/init`), so a console not found here is added from the
   account's entry at once, unpaired, and its **first Play pairs and streams in one session**: the session
   registers, connects on the record that returned (the engine adopts it, `Session::adopt_registration`), and
   saves it. An unpaired card with an account link takes the account route even at home. Nothing is sent at
   Add, so nothing fails there; a problem shows at Play, in the connect's words.
5. **Link, the data half.** A card with no account link, because matching by name couldn't settle it (two
   consoles of one name, or a renamed console), has **Link to your account…** in its menu. It lists the
   account's consoles of the same family that no other card holds (`ConsoleLinking`); picking one sets the
   link and refreshes the list. Nothing is paired. An entry another card took meanwhile is refused.
6. **Link, the pairing half: pair again in place.** Not built, and not needed: H1 passed. The same account
   pairing as an away Add, aimed at the card's console. On success the card keeps its id, nickname, settings
   and history, and takes the new credential and the account link (`Upsert` of the same id). This is what a
   card would offer as **Link** when it is *Away* and the account route can't use its code pairing.

### Risks

- **The console may refuse a second registration from the same PC**, or a new one may retire the old
  credential `[X]`. Pairing in place replaces the credential only after the new one is in hand, so a refusal
  leaves the card as it was.
- **80108b26**: a pairing whose first session was v1 is refused the v2 control plane. Pairing again may be
  the repair, or may meet the same refusal `[X]`.
- **Phone hotspots often map per destination.** Not all do; a symmetric one would need the relay.
- **A console at its sign-in screen** fails pairing as it fails a connect.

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

H1, H2 and H4 passed from a hotspot whose NAT mapped consistently, so H3 and change 6 aren't needed; H5
passed once the save kept the host id with the address. What the run changed:

- An unjoined rendezvous fails at once: the seed wait is skipped.
- An account connect says its milestones in plain words at every diagnostics setting (`ConnectProgressCopy`).
- A console that answers without a host id learns it from discovery, by name and family, at the address that
  answered.
- The last address from elsewhere is tried once and fails plainly (`LastAddressSession`).

Shortening the 30 s join wait itself is open: a console woken from rest took 14 s to join, so a shorter wait, or
sending the command again at about 10 s, needs a run of its own `[X]`.

## What needs hardware

- Whether the first connect after a session or a pairing is reliably ignored, and whether sending the connect
  command again, rather than opening a new session, brings the console in `[X]`.
- Pairing through the account from a network whose NAT maps per destination (step 4).
- What a console at its sign-in screen sends, from a capture of the vendor client against one.
