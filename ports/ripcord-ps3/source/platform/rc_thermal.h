/*
 * ripcord-ps3 - the Cell and RSX thermal sensors, read through lv2.
 *
 * Syscall 383 takes a device selector and the address of a word. The temperature is 8.8 fixed point in
 * the word's top half. DECODE.md ("Heat and fan noise") records what the readings were used for.
 *
 * A read costs about 14 ms. Never call anything here from the A/V path, at any interval: a session
 * samples before and after the hold.
 *
 * The syscall is not part of the retail application ABI and can fail. Everything here then answers 0.
 */
#ifndef RC_THERMAL_H
#define RC_THERMAL_H

#define RC_THERMAL_CELL 0u
#define RC_THERMAL_RSX  1u

/*
 * One sensor. Returns 1 and fills both outputs on success, 0 on failure (outputs untouched).
 * celsius_x10 is tenths of a degree: 638 is 63.8 C.
 */
int rc_thermal_read(unsigned device, unsigned *celsius_x10, unsigned *raw);

/*
 * The running record. rc_thermal_sample() keeps the first and the most recent reading for each sensor.
 * See the cost note above before adding a call site.
 */
typedef struct {
    int      available;      /* 0 if the syscall never answered - the rest is then meaningless */
    unsigned samples;
    /* All tenths of a degree. */
    unsigned cell_first, cell_last;
    unsigned rsx_first,  rsx_last;
    unsigned cell_raw_last, rsx_raw_last;
} rc_thermal_record;

void rc_thermal_reset(rc_thermal_record *rec);
void rc_thermal_sample(rc_thermal_record *rec);

#endif /* RC_THERMAL_H */
