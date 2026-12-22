/*
 * ripcord-3ds - the main-thread stack size.
 *
 * libctru defines `__stacksize__` as a weak symbol with the value 0x8000 (32 KB). The strong definition
 * here overrides it. Every stage on the main thread shares that stack: receive, GMAC verify, decrypt,
 * demux, MVD feed, render, Opus decode, and the frame scale unless rc_mvd_start_scale_thread moved it.
 *
 * 32 KB is exhausted by call depth alone. The deepest path is audio loss concealment
 * (celt_decode_lost), which runs only when a packet is lost: about 12.4 KB, before a log call on top.
 * 128 KB is four times that measured path. It is headroom, not a licence for big locals:
 * -Wframe-larger-than=8192 in the Makefile still stands, and anything large belongs in .bss or on the
 * heap.
 */

unsigned int __stacksize__ = 128 * 1024;
