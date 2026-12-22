/*
 * ripcord-ps3 - pairing with a console, driven from the console itself.
 *
 * Asks three questions on the television and writes the pairing record: the console's address, the PSN
 * account id (pre-filled from the record or from this PS3's own account, rc_account_ps3.h) and the PIN
 * the console shows on its own screen. Every step reports through rc_session_state.
 */
#ifndef RC_PAIR_PS3_H
#define RC_PAIR_PS3_H

#include "halyard_pairing_file.h"

/* The directory the pairing record lives in. The shell writes settings to the same file. */
const char *rc_pair_record_dir(void);

/* Applies this port's defaults to a record that was never loaded. The .c lists each value. */
void rc_pair_apply_port_defaults(halyard_pairing_record *record);

/*
 * Runs the prompts, the registration exchange and the write. Returns 1 when a pairing record was
 * written. The session state carries what happened either way, and is left on the screen. Consoles
 * already paired are kept: this adds one, or replaces the entry at the same address.
 *
 * `host` pre-fills the address prompt; NULL leaves it empty.
 * `name` is the display name from discovery; NULL leaves the address to stand in for it.
 * `console_id` is the id discovery reported, stored so the console can be found after its address
 * changes; NULL when pairing from a typed address.
 * `host_type` is the family, "PS5" or "PS4", as discovery reported it; NULL makes the flow find out for
 * itself. A console sent the wrong family's registration refuses it.
 */
int rc_pair_run(const char *host, const char *name, const char *console_id, const char *host_type);

#endif /* RC_PAIR_PS3_H */
