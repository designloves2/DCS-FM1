/* SPDX-License-Identifier: MPL-2.0 */
#include "dcs_proto.h"

uint8_t dcs_crc8(const uint8_t *d, size_t n)
{
    uint8_t crc = 0;
    size_t i;
    int b;
    for (i = 0; i < n; i++) {
        crc ^= d[i];
        for (b = 0; b < 8; b++)
            crc = (uint8_t)((crc & 0x80u) ? ((crc << 1) ^ 0x07u) : (crc << 1));
    }
    return crc;
}

size_t dcs_pack7(const uint8_t *raw, size_t n, uint8_t *out)
{
    size_t i = 0, o = 0;
    while (i < n) {
        size_t g = (n - i) < 7u ? (n - i) : 7u, j;
        uint8_t msb = 0;
        for (j = 0; j < g; j++)
            msb |= (uint8_t)((raw[i + j] >> 7) << j);
        out[o++] = msb;
        for (j = 0; j < g; j++)
            out[o++] = raw[i + j] & 0x7Fu;
        i += g;
    }
    return o;
}

int dcs_unpack7(const uint8_t *in, size_t n, uint8_t *out, size_t *outn)
{
    size_t i = 0, o = 0;
    while (i < n) {
        uint8_t msb = in[i];
        size_t g = (n - i - 1u) < 7u ? (n - i - 1u) : 7u, j;
        if (g == 0u)
            return -1;                          /* dangling MSB byte */
        for (j = 0; j < g; j++)
            out[o++] = (uint8_t)(in[i + 1u + j] | (((msb >> j) & 1u) << 7));
        i += 1u + g;
    }
    *outn = o;
    return 0;
}

static size_t packed_len(size_t n) { return n + (n + 6u) / 7u; }

size_t dcs_encode(uint8_t type, const uint8_t *payload, size_t n, uint8_t *frame)
{
    uint8_t raw[DCS_MAX_PAYLOAD + 1u], hdr[3];
    size_t i, o = 0;
    if (type >= 0x80u || n > DCS_MAX_PAYLOAD)
        return 0;
    hdr[0] = type;
    hdr[1] = (uint8_t)(n & 0x7Fu);
    hdr[2] = (uint8_t)(n >> 7);
    for (i = 0; i < n; i++)
        raw[i] = payload[i];
    {   /* crc over type, len_lo, len_hi and the raw payload */
        uint8_t crc = 0;
        int b;
        size_t k;
        for (k = 0; k < 3u + n; k++) {
            crc ^= k < 3u ? hdr[k] : raw[k - 3u];
            for (b = 0; b < 8; b++)
                crc = (uint8_t)((crc & 0x80u) ? ((crc << 1) ^ 0x07u) : (crc << 1));
        }
        raw[n] = crc;
    }
    frame[o++] = 0xF0u;
    frame[o++] = 0x7Du; frame[o++] = 0x44u; frame[o++] = 0x43u; frame[o++] = 0x53u;
    frame[o++] = hdr[0]; frame[o++] = hdr[1]; frame[o++] = hdr[2];
    o += dcs_pack7(raw, n + 1u, frame + o);
    frame[o++] = 0xF7u;
    return o;
}

int dcs_decode(const uint8_t *b, size_t n, uint8_t *type, uint8_t *payload, size_t *plen)
{
    uint8_t raw[DCS_MAX_PAYLOAD + 1u];
    size_t len, rawn, i;
    if (n < 4u || b[0] != 0x7Du || b[1] != 0x44u || b[2] != 0x43u || b[3] != 0x53u)
        return -1;
    if (n < 7u)
        return -2;
    for (i = 4; i < n; i++)
        if (b[i] & 0x80u)
            return -2;
    len = (size_t)b[5] | ((size_t)b[6] << 7);
    if (len > DCS_MAX_PAYLOAD || n - 7u != packed_len(len + 1u))
        return -2;
    if (dcs_unpack7(b + 7, n - 7u, raw, &rawn) != 0 || rawn != len + 1u)
        return -2;
    {
        uint8_t hdr[3], crc = 0;
        int bit;
        size_t k;
        hdr[0] = b[4]; hdr[1] = b[5]; hdr[2] = b[6];
        for (k = 0; k < 3u + len; k++) {
            crc ^= k < 3u ? hdr[k] : raw[k - 3u];
            for (bit = 0; bit < 8; bit++)
                crc = (uint8_t)((crc & 0x80u) ? ((crc << 1) ^ 0x07u) : (crc << 1));
        }
        if (crc != raw[len])
            return -3;
    }
    for (i = 0; i < len; i++)
        payload[i] = raw[i];
    *type = b[4];
    *plen = len;
    return 0;
}
