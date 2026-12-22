/*
 * ripcord-ps3 - a stand-in for <sys/sysctl.h>, which this target does not have.
 *
 * openh264's WelsThreadLib.cpp includes it to ask how many logical processors there are. This declares
 * the call and the build supplies one that fails, so openh264's own error path settles on one
 * processor, which is what this port wants. Nothing in openh264 is modified.
 */
#ifndef RC_PS3_SHIM_SYS_SYSCTL_H
#define RC_PS3_SHIM_SYS_SYSCTL_H

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Always fails, by design. See above. */
int sysctlbyname(const char *name, void *oldp, size_t *oldlenp, void *newp, size_t newlen);

#ifdef __cplusplus
}
#endif

#endif /* RC_PS3_SHIM_SYS_SYSCTL_H */
