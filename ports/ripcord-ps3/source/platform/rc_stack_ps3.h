/*
 * How much PPU stack this thread has, and how much of it is used, as lv2 reports it
 * (sysThreadGetStackInformation).
 */
#ifndef RC_STACK_PS3_H
#define RC_STACK_PS3_H

#include <stddef.h>

/* Call once, early, from the thread whose stack is in question. */
void rc_stack_probe_init(void);

/* Bytes of stack this thread was given, bytes used at the point of the call, and bytes left. Any may be
 * 0 if lv2 declined to say. */
void rc_stack_probe(unsigned long *out_size, unsigned long *out_used, unsigned long *out_headroom);

#endif /* RC_STACK_PS3_H */
