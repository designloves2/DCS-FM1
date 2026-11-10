/* SPDX-License-Identifier: MPL-2.0 */
/* DCS-FM1 firmware: the FM-1 as a DCS-BIOS panel controller (spec section 4).
 * Built on fm1-base (template contract). No audio, Bluetooth or WiFi; nothing is written to flash
 * (ADR-002/003): the Mapper holds all configuration. */
#pragma once
#include <stdint.h>
#include "plat.h"

#define APP_NAME "DCS-FM1"
#define APP_SPLASH_RGB RGB(80, 220, 120)
#define APP_BLOCK 256u                   /* audio block (the platform still runs it; we render silence) */

/* the store: only the platform's panel calibration object (keep the template's flash offset for it) */
enum { OBJ_PANEL, OBJ_NOBJ };
#define APP_STORE_MAP {0xDC000u}

/* the Mapper's frames arrive as SysEx over USB-MIDI (plat.h APP_SYSEX) */
#define APP_SYSEX
int app_sysex(const uint8_t *p, uint32_t n);

/* the contract: the platform calls these */
void app_init(void);
void app_render(int32_t *lr, uint32_t n, uint32_t master_q12);
void app_panic(void);
void app_ui_init(void);
void app_frame(void);
void app_input_only(void);
void app_say(const char *a, const char *b);
