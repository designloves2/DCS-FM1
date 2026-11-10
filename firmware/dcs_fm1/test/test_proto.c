/* Host test: the firmware codec must match the Python reference byte for byte. */
#include <stdio.h>
#include <string.h>
#include "../dcs_proto.h"
#include "golden.h"

static int fails;
#define CHECK(c, msg) do { if (!(c)) { printf("FAIL: %s\n", msg); fails++; } } while (0)

int main(void)
{
    uint8_t frame[DCS_FRAME_MAX], pl[DCS_MAX_PAYLOAD], type;
    size_t i, n, plen;
    const uint8_t chk[] = {'1', '2', '3', '4', '5', '6', '7', '8', '9'};
    CHECK(dcs_crc8(chk, sizeof chk) == 0xF4, "crc8 check value");
    for (i = 0; i < N_GOLDEN; i++) {
        const golden_t *g = &GOLDEN[i];
        size_t k;
        n = dcs_encode(g->type, g->payload, g->plen, frame);
        CHECK(n == g->flen && memcmp(frame, g->frame, n) == 0, "encode matches python");
        for (k = 1; k + 1 < g->flen; k++)
            CHECK((g->frame[k] & 0x80u) == 0, "7-bit clean");
        CHECK(dcs_decode(g->frame + 1, g->flen - 2, &type, pl, &plen) == 0, "decode ok");
        CHECK(type == g->type && plen == g->plen && memcmp(pl, g->payload, plen) == 0, "roundtrip");
        if (g->flen > 10) {                    /* corrupt one data byte */
            uint8_t bad[DCS_FRAME_MAX];
            memcpy(bad, g->frame, g->flen);
            bad[9] ^= 1u;
            CHECK(dcs_decode(bad + 1, g->flen - 2, &type, pl, &plen) == -3, "crc detects corruption");
        }
    }
    {   /* not ours / malformed */
        const uint8_t other[] = {0x7D, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07};
        CHECK(dcs_decode(other, sizeof other, &type, pl, &plen) == -1, "foreign sysex ignored");
        CHECK(dcs_decode(GOLDEN[0].frame + 1, 5, &type, pl, &plen) == -2, "truncated rejected");
        CHECK(dcs_encode(0x80, pl, 0, frame) == 0, "8-bit type refused");
        CHECK(dcs_encode(0x10, pl, DCS_MAX_PAYLOAD + 1u, frame) == 0, "oversize refused");
    }
    printf(fails ? "%d FAILURES\n" : "all ok (%d cases)\n", fails ? fails : N_GOLDEN);
    return fails != 0;
}
