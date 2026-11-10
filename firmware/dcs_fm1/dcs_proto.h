/* SPDX-License-Identifier: MPL-2.0 */
/* DCS-FM1 device protocol codec (spec 7.1, ADR-012). Pure C99, no platform dependencies:
 * the same file is compiled into the firmware and into the host-side golden-vector test.
 * Must stay byte-identical in behaviour with dcsfm1/protocol.py. */
#pragma once
#include <stddef.h>
#include <stdint.h>

#define DCS_MAX_PAYLOAD 512u
#define DCS_PACKED_MAX (DCS_MAX_PAYLOAD + 1u + (DCS_MAX_PAYLOAD + 1u + 6u) / 7u)
#define DCS_FRAME_MAX (8u + DCS_PACKED_MAX + 1u)

/* message types (dcsfm1/messages.py) */
enum {
    DCS_T_HELLO = 0x01, DCS_T_HELLO_ACK = 0x02, DCS_T_GET_CAPS = 0x03, DCS_T_CAPS = 0x04,
    DCS_T_HELLO_REQ = 0x05, DCS_T_INPUT_EVENT = 0x10, DCS_T_DISPLAY_UPDATE = 0x20,
    DCS_T_DISPLAY_BULK = 0x21, DCS_T_FOCUS = 0x22, DCS_T_HEARTBEAT = 0x30, DCS_T_STATUS = 0x40,
    DCS_T_PING = 0x50, DCS_T_PONG = 0x51, DCS_T_GOODBYE = 0x60
};
enum { DCS_KIND_BUTTON = 0, DCS_KIND_ENCODER = 1, DCS_KIND_POT = 2 };

uint8_t dcs_crc8(const uint8_t *d, size_t n);                       /* poly 0x07, init 0 */
size_t dcs_pack7(const uint8_t *raw, size_t n, uint8_t *out);       /* returns packed length */
int dcs_unpack7(const uint8_t *in, size_t n, uint8_t *out, size_t *outn);   /* 0 ok */

/* full frame F0 .. F7 into frame[DCS_FRAME_MAX]; returns its length, 0 on error */
size_t dcs_encode(uint8_t type, const uint8_t *payload, size_t n, uint8_t *frame);

/* body = the bytes between F0 and F7 (as app_sysex() delivers them). payload[DCS_MAX_PAYLOAD].
 * returns 0 ok; -1 not ours (header differs); -2 malformed; -3 crc mismatch */
int dcs_decode(const uint8_t *body, size_t n, uint8_t *type, uint8_t *payload, size_t *plen);
