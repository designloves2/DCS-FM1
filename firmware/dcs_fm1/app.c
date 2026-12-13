/* SPDX-License-Identifier: MPL-2.0 */
/* DCS-FM1 firmware app. Compiled in fm1-base's unity build (device/unity.c includes app.c), so the
 * canvas calls (cv_*), fonts and colours of device/gfx.c are in scope, as in template/app.c.
 *
 * Input ids (must match dcsfm1/device.py VirtualFM1.INPUTS):
 *   buttons 1..14 = B_* + 1, encoders 20..26 = EN_* + 20, MASTER pot 30, keys 32..58 = key + 32
 */
#if defined(PLAT_HOST) || defined(DCS_HOST_TEST)
#include <string.h>
#else                                    /* the device build has no libc headers: felucca-bsp chip/libc.c provides these */
void *memset(void *d, int c, unsigned n);
void *memcpy(void *d, const void *s, unsigned n);
int memcmp(const void *a, const void *b, unsigned n);
#endif
#include "fastmath.h"                    /* fm_sinf / fm_cosf: the knob pointer */
#include "dcs_proto.h"
#include "dcs_proto.c"

#define PROTO_MAJOR 1
#define PROTO_MINOR 0
#define FW_MAJOR 0
#define FW_MINOR 1
#define MODEL_FM1 1
#define ID_BTN 1
#define ID_ENC 20
#define ID_POT 30
#define ID_KEY 32
#define N_INPUTS (NB + NE + 1 + NKEYS)

#define LONG_PRESS_MS 600u
#define LINK_TIMEOUT_MS 3000u            /* no Mapper frame for this long: "NO MAPPER" */
#define HEARTBEAT_MS 1000u
#define EVQ 64u
#define NPAGES 8u                        /* rows on the 240x240 screen */
#define ROW_H 26
#define HEAD_H 32
#define FOCUS_MS 3000u                   /* the operated page stays big this long (keep: gui/virtual_panel.py FOCUS_S) */
#define BAND1_Y HEAD_H                   /* big view: 240 x 144 centre band, then a 240 x 64 band */
#define BAND1_H 144
#define BAND2_Y (HEAD_H + BAND1_H)
#define BAND2_H 64
#define W_TEXT 0
#define W_KNOB 1
#define W_BUTTON 2

/* ---------------------------------------------------------------- state --- */
typedef struct { uint8_t id, kind; int8_t value; uint16_t seq; } event_t;

static struct {
    uint16_t session;                    /* from HELLO_ACK */
    uint8_t linked;                      /* HELLO_ACK accepted */
    uint32_t last_rx_ms;                 /* last Mapper frame */
    uint32_t usb_session;                /* plat_usb_session(): changes at each new USB connection */
    uint8_t want_hello, want_caps, want_pong;
    uint8_t pong[4];
    uint32_t last_hb_ms;
    uint16_t seq;                        /* every input event takes one, even a dropped one */
    uint16_t overflow;
    event_t q[EVQ];
    uint32_t qh, qt;                     /* ring: head = next to send */
    uint32_t btn, keys;                  /* held, previous scan */
    uint32_t btn_down_ms[NB];
    uint32_t long_sent;                  /* bit i: long press already reported for button i */
    int pot_last;
    uint8_t dirty_head;
    uint8_t dirty_row[NPAGES];
    int focus;                           /* page shown big, -1 none */
    uint32_t focus_until;
    int view;                            /* what is on screen: -1 list, else the big page */
    int knob_cur;                        /* animated knob position, 0..255 << 4 */
    uint8_t dirty_b1, dirty_b2;          /* the big view's two bands */
} g;

typedef struct { uint8_t used, flags, widget, pos, mode; char label[17], value[17], unit[5]; } page_t;
static page_t pages[NPAGES];

static const char *const BTN_NAME[NB] = {"FX", "SEL", "ENV", "LFO", "EDIT", "GLO", "HOME", "SAVE",
                                         "ARP", "SEQ", "PLAY", "REC", "OCT-", "OCT+"};

/* ------------------------------------------------------------- tx side --- */
static int tx_frame(uint8_t type, const uint8_t *pl, size_t n)
{
    uint8_t f[DCS_FRAME_MAX];
    size_t fl = dcs_encode(type, pl, n, f);
    if (!fl || plat_usb_session() == 0u || plat_sysex_room() < fl)
        return -1;
    return plat_sysex_send(f, (uint32_t)fl);   /* 0 = queued whole */
}

static void queue_event(uint8_t id, uint8_t kind, int value)
{
    event_t *e;
    uint16_t seq = g.seq++;              /* a drop is visible to the Mapper as a gap */
    if (!g.linked)
        return;                          /* nobody listening: do not build a backlog */
    if (g.qt - g.qh >= EVQ) {
        g.overflow++;
        return;
    }
    e = &g.q[g.qt++ % EVQ];
    e->id = id;
    e->kind = kind;
    e->value = (int8_t)clamp(value, -127, 127);
    e->seq = seq;
}

static void pump_tx(void)
{
    uint32_t now = plat_ms();
    uint8_t pl[32];
    if (plat_usb_session() != g.usb_session) {        /* a new USB connection: start over */
        g.usb_session = plat_usb_session();
        g.linked = 0;
        g.want_hello = g.usb_session != 0u;
        g.qh = g.qt = 0;
    }
    if (g.want_hello) {
        uint8_t uid[8] = {0};
        const uint8_t *chip = plat_chip_uid();             /* 16 bytes -> folded to the HELLO's 8 */
        uint32_t i;
        if (chip)
            for (i = 0; i < 16u; i++)
                uid[i & 7u] ^= chip[i];
        pl[0] = PROTO_MAJOR; pl[1] = PROTO_MINOR; pl[2] = FW_MAJOR; pl[3] = FW_MINOR;
        pl[4] = MODEL_FM1; pl[5] = 0; pl[6] = N_INPUTS; pl[7] = 1;
        memcpy(pl + 8, uid, 8);
        if (tx_frame(DCS_T_HELLO, pl, 16) == 0)
            g.want_hello = 0;
        return;
    }
    if (g.want_caps) {
        uint8_t c[1 + 2 * N_INPUTS + 4];
        uint32_t i, o = 0;
        c[o++] = N_INPUTS;
        for (i = 0; i < NB; i++) { c[o++] = (uint8_t)(ID_BTN + i); c[o++] = DCS_KIND_BUTTON; }
        for (i = 0; i < NE; i++) { c[o++] = (uint8_t)(ID_ENC + i); c[o++] = DCS_KIND_ENCODER; }
        c[o++] = ID_POT; c[o++] = DCS_KIND_POT;
        for (i = 0; i < NKEYS; i++) { c[o++] = (uint8_t)(ID_KEY + i); c[o++] = DCS_KIND_BUTTON; }
        c[o++] = 240; c[o++] = 0; c[o++] = 240; c[o++] = 0;   /* display width, height (u16 LE) */
        if (tx_frame(DCS_T_CAPS, c, o) == 0)
            g.want_caps = 0;
        return;
    }
    if (g.want_pong) {
        if (tx_frame(DCS_T_PONG, g.pong, 4) == 0)
            g.want_pong = 0;
        return;
    }
    while (g.qh != g.qt) {                                 /* events, in order */
        event_t *e = &g.q[g.qh % EVQ];
        pl[0] = e->id; pl[1] = e->kind; pl[2] = (uint8_t)e->value;
        pl[3] = (uint8_t)(e->seq & 0xFFu); pl[4] = (uint8_t)(e->seq >> 8);
        if (tx_frame(DCS_T_INPUT_EVENT, pl, 5) != 0)
            break;                                         /* ring full: retry next frame */
        g.qh++;
    }
    if (g.linked && now - g.last_hb_ms >= HEARTBEAT_MS) {
        pl[0] = (uint8_t)now; pl[1] = (uint8_t)(now >> 8); pl[2] = (uint8_t)(now >> 16);
        pl[3] = (uint8_t)(now >> 24);
        pl[4] = (uint8_t)((g.seq - 1u) & 0xFFu); pl[5] = (uint8_t)((g.seq - 1u) >> 8);
        if (tx_frame(DCS_T_HEARTBEAT, pl, 6) == 0)
            g.last_hb_ms = now;
    }
}

/* ------------------------------------------------------------- rx side --- */
static void copy_str(char *dst, size_t cap, const uint8_t *src, size_t n)
{
    size_t i;
    for (i = 0; i < n && i + 1u < cap; i++) {
        char c = (char)src[i];
        dst[i] = (c >= 'a' && c <= 'z') ? (char)(c - 32) : ((c < 32 || c > 126) ? '?' : c);
    }
    dst[i] = 0;
}

static void on_display(const uint8_t *p, size_t n)
{
    page_t pg;
    size_t i = 3, ll, vl, ul;
    if (n < 3u)
        return;
    ll = p[2];
    if (i + ll + 1u > n) return;
    copy_str(pg.label, sizeof pg.label, p + i, ll); i += ll;
    vl = p[i++];
    if (i + vl + 1u > n) return;
    copy_str(pg.value, sizeof pg.value, p + i, vl); i += vl;
    ul = p[i++];
    if (i + ul > n) return;
    copy_str(pg.unit, sizeof pg.unit, p + i, ul); i += ul;
    pg.flags = p[1];
    pg.used = 1;
    pg.widget = pg.pos = pg.mode = 0;
    if (i + 3u <= n) {                                    /* optional trailer: widget, pos, mode */
        pg.widget = p[i]; pg.pos = p[i + 1]; pg.mode = p[i + 2];
    }
    if (p[0] < NPAGES && memcmp(&pages[p[0]], &pg, sizeof pg) != 0) {
        pages[p[0]] = pg;
        g.dirty_row[p[0]] = 1;
        if (g.focus == p[0]) { g.dirty_b1 = 1; g.dirty_b2 = 1; }
    }
}

int app_sysex(const uint8_t *p, uint32_t n)           /* the bytes between F0 and F7 */
{
    uint8_t type, pl[DCS_MAX_PAYLOAD];
    size_t plen;
    int r = dcs_decode(p, n, &type, pl, &plen);
    if (r == -1)
        return 0;                                     /* someone else's SysEx */
    if (r != 0)
        return 1;                                     /* ours but damaged: dropped (CRC / length) */
    g.last_rx_ms = plat_ms();
    switch (type) {
    case DCS_T_HELLO_ACK:
        if (plen >= 4u) {
            g.session = (uint16_t)(pl[0] | (pl[1] << 8));
            g.linked = pl[2] == 0u;
            g.want_caps = 0;
            g.dirty_head = 1;
        }
        break;
    case DCS_T_HELLO_REQ: g.want_hello = 1; g.linked = 0; break;
    case DCS_T_GET_CAPS: g.want_caps = 1; break;
    case DCS_T_FOCUS:
        if (plen >= 1u && pl[0] < NPAGES) { g.focus = pl[0]; g.focus_until = plat_ms() + FOCUS_MS; }
        break;
    case DCS_T_DISPLAY_UPDATE: on_display(pl, plen); break;
    case DCS_T_PING:
        if (plen >= 4u) { memcpy(g.pong, pl, 4); g.want_pong = 1; }
        break;
    case DCS_T_GOODBYE: g.linked = 0; g.dirty_head = 1; break;
    default: break;                                   /* HEARTBEAT and the rest only refresh the link */
    }
    return 1;
}

/* ---------------------------------------------------------------- input --- */
static void input_scan(void)
{
    uint32_t now = plat_ms(), b = plat_buttons(), k = plat_keys(), d, i;
    int32_t e;
    int pot;
    for (i = 0; i < NB; i++) {
        uint32_t bit = 1u << i;
        if ((b ^ g.btn) & bit) {
            queue_event((uint8_t)(ID_BTN + i), DCS_KIND_BUTTON, (b & bit) ? 1 : 0);
            if (b & bit) { g.btn_down_ms[i] = now; g.long_sent &= ~bit; }
        } else if ((b & bit) && !(g.long_sent & bit) && now - g.btn_down_ms[i] >= LONG_PRESS_MS) {
            g.long_sent |= bit;
            queue_event((uint8_t)(ID_BTN + i), DCS_KIND_BUTTON, 2);
        }
    }
    g.btn = b;
    d = k ^ g.keys;
    for (i = 0; d && i < NKEYS; i++)
        if (d & (1u << i))
            queue_event((uint8_t)(ID_KEY + i), DCS_KIND_BUTTON, (k >> i) & 1u);
    g.keys = k;
    for (i = 0; i < NE; i++)
        if ((e = plat_enc((int)i)) != 0)
            queue_event((uint8_t)(ID_ENC + i), DCS_KIND_ENCODER, (int)e);
    pot = (int)((plat_master() * 127u + 2048u) / 4096u);
    if (pot > 127) pot = 127;
    if (g.pot_last < 0 || pot - g.pot_last >= 2 || g.pot_last - pot >= 2 ||
        (pot != g.pot_last && (pot == 0 || pot == 127))) {   /* hysteresis against ADC jitter */
        g.pot_last = pot;
        queue_event(ID_POT, DCS_KIND_POT, pot);
    }
}

/* -------------------------------------------------------------- display --- */
static uint16_t c_alarm(void) { return RGB(232, 76, 60); }

/* F/A-18C night cockpit: fluorescent lime-green instrument lighting on black. pal[] is the platform's five-step
 * screen palette (gfx.c); this app is a one-colour instrument, so it sets its own. C_LIGHT: the brightest accent. */
#define C_LIGHT RGB(230, 255, 168)
static void apply_theme(void)
{
    pal[0] = RGB(20, 36, 10);            /* rules, empty track */
    pal[1] = RGB(44, 74, 16);            /* inactive, stale */
    pal[2] = RGB(95, 155, 28);           /* labels */
    pal[3] = RGB(130, 215, 32);          /* secondary text */
    pal[4] = RGB(170, 255, 40);          /* values, lit parts */
}

/* the Mapper is there: HELLO accepted and a frame (its heartbeat) arrived lately. Without it the values on
 * screen are old: they are drawn dim, never as current (spec 6.2) */
static int link_ok(void) { return g.linked && plat_ms() - g.last_rx_ms < LINK_TIMEOUT_MS; }

static void draw_head(void)
{
    const char *st;
    uint16_t col;
    if (link_ok()) { st = "LINK"; col = C_HI; }
    else if (g.linked) { st = "NO MAPPER"; col = c_alarm(); }
    else { st = "WAITING"; col = C_GRAY; }
    cv_begin(240, HEAD_H, C_BLACK);
    cv_text(10, 6, &FONT_B, APP_NAME, C_LIGHT);
    cv_text(230 - text_w(&FONT_XS, st), 10, &FONT_XS, st, col);
    cv_blit(0, 0);
}

static void draw_row(uint32_t r)
{
    const page_t *p = &pages[r];
    cv_begin(240, ROW_H, C_BLACK);
    cv_rect(8, ROW_H - 1, 224, 1, C_LINE);
    if (p->used && !(p->flags & 2u)) {                    /* flags: bit0 stale, bit1 blank */
        uint16_t vc = ((p->flags & 1u) || !link_ok()) ? C_DIM : C_HI;
        char rv[9];                                       /* a list row has room for 8 */
        int32_t w;
        int n;
        for (n = 0; n < 8 && p->value[n]; n++) rv[n] = p->value[n];
        rv[n] = 0;
        w = text_w(&FONT_B, rv);
        if (p->flags & 4u) {                              /* macro list: name as large and bright as the action */
            char lb[17];
            int m = 0, room = 232 - w - (p->unit[0] ? text_w(&FONT_XS, p->unit) + 4 : 0) - 8 - 8;
            while (m < 16 && p->label[m]) { lb[m] = p->label[m]; m++; }
            lb[m] = 0;
            while (m > 0 && text_w(&FONT_B, lb) > room) lb[--m] = 0;
            cv_text(8, 3, &FONT_B, lb, vc);
        } else
            cv_text(8, 8, &FONT_XS, p->label, C_GRAY);
        cv_text(232 - w - (p->unit[0] ? text_w(&FONT_XS, p->unit) + 4 : 0), 3, &FONT_B, rv, vc);
        if (p->unit[0])
            cv_text(232 - text_w(&FONT_XS, p->unit), 10, &FONT_XS, p->unit, C_DIM);
    }
    cv_blit(0, (uint32_t)(HEAD_H + (int32_t)r * ROW_H));
}

static int isqrt_i(int v) { int r = 0; while ((r + 1) * (r + 1) <= v) r++; return r; }

static void fill_disc(int cx, int cy, int r, uint16_t c)
{
    int y;
    for (y = -r; y <= r; y++) {
        int h = isqrt_i(r * r - y * y);
        cv_rect(cx - h, cy + y, 2 * h + 1, 1, c);
    }
}

static void fill_rrect(int x, int y, int w, int h, int r, uint16_t c)
{
    int row;
    for (row = 0; row < h; row++) {
        int d = row < r ? r - row : (row >= h - r ? row - (h - r) + 1 : 0), inset = 0;
        if (d > 0) inset = r - isqrt_i(r * r - d * d);
        cv_rect(x + inset, y + row, w - 2 * inset, 1, c);
    }
}


/* a knob: track and filled arc (270 degrees, from lower left clockwise), cap, pointer */
static void draw_knob(int cx, int cy, int r, int pos16, int stale)
{
    int deg, frac_deg = pos16 * 270 / (255 * 16);
    uint16_t on = stale ? C_DIM : C_HI;
    for (deg = 0; deg <= 270; deg += 3) {
        float th = (float)(deg - 135) * 0.01745329f;           /* from straight up, clockwise */
        int x = cx + (int)(fm_sinf(th) * (float)(r - 5) + (fm_sinf(th) >= 0 ? 0.5f : -0.5f));
        int y = cy - (int)(fm_cosf(th) * (float)(r - 5) + (fm_cosf(th) >= 0 ? 0.5f : -0.5f));
        cv_rect(x - 4, y - 4, 9, 9, deg <= frac_deg ? on : C_LINE);
    }
    fill_disc(cx, cy, r - 15, C_LINE);
    fill_disc(cx, cy, r - 17, C_BLACK);
    {
        float th = (float)(frac_deg - 135) * 0.01745329f;
        int tx = cx + (int)(fm_sinf(th) * (float)(r - 20)), ty = cy - (int)(fm_cosf(th) * (float)(r - 20));
        int ox, oy;
        for (ox = -1; ox <= 1; ox++)
            for (oy = -1; oy <= 1; oy++)
                cv_line(cx + ox, cy + oy, tx + ox, ty + oy, stale ? C_GRAY : C_LIGHT);
    }
}

/* Macro screens (flags bit 2): a half-size widget, the macro's name and action large */
#define F_MACRO 4u

static void text_fit(int y, const char *s, uint16_t c)  /* centred, the largest font that fits */
{
    const felucca_font_t *f = text_w(&FONT_L, s) <= 236 ? &FONT_L : text_w(&FONT_M, s) <= 236 ? &FONT_M : &FONT_B;
    cv_text(120 - text_w(f, s) / 2, y, f, s, c);
}

static void draw_knob_small(int cx, int cy, int pos16, int stale)   /* half of draw_knob(.., 62, ..) */
{
    int deg, frac_deg = pos16 * 270 / (255 * 16);
    float th;
    for (deg = 0; deg <= 270; deg += 6) {
        th = (float)(deg - 135) * 0.01745329f;
        cv_rect(cx + (int)(fm_sinf(th) * 28.0f) - 2, cy - (int)(fm_cosf(th) * 28.0f) - 2, 5, 5,
                deg <= frac_deg ? (stale ? C_DIM : C_HI) : C_LINE);
    }
    fill_disc(cx, cy, 21, C_LINE);
    fill_disc(cx, cy, 19, C_BLACK);
    th = (float)(frac_deg - 135) * 0.01745329f;
    cv_line(cx, cy, cx + (int)(fm_sinf(th) * 16.0f), cy - (int)(fm_cosf(th) * 16.0f), stale ? C_GRAY : C_LIGHT);
}

static void draw_big_b1(const page_t *p, int stale)
{
    cv_begin(240, BAND1_H, C_BLACK);
    if (p->flags & F_MACRO) {
        if (p->widget == W_KNOB) {
            draw_knob_small(120, 36, g.knob_cur, stale);
        } else {
            fill_rrect(84, 8, 72, 24, 12, C_GRAY);
            fill_rrect(86, 10, 68, 20, 10, C_BLACK);
            cv_text(120 - text_w(&FONT_XS, "PRESS") / 2, 13, &FONT_XS, "PRESS", C_LIGHT);
        }
        text_fit(84, p->label, stale ? C_DIM : C_LIGHT);
    } else if (p->widget == W_KNOB) {
        draw_knob(120, 74, 62, g.knob_cur, stale);
    } else {
        int lit = p->pos && !stale, toggle = p->mode == 1;
        uint16_t body = !lit ? C_LINE : C_HI;
        const char *word = stale ? "----" : toggle ? (p->pos ? "ON" : "OFF") : (p->pos ? "PRESS" : "READY");
        const char *tag = toggle ? "TOGGLE" : "CLICK";
        int w = text_w(&FONT_L, word);
        fill_rrect(32, 6, 176, 96, 20, lit ? C_LIGHT : C_GRAY);
        fill_rrect(36, 10, 168, 88, 17, body);
        cv_text(120 - w / 2, 36, &FONT_L, word, lit ? C_BLACK : C_GRAY);
        fill_rrect(72, 112, 96, 24, 12, C_GRAY);
        fill_rrect(74, 114, 92, 20, 10, C_BLACK);
        cv_text(120 - text_w(&FONT_XS, tag) / 2, 117, &FONT_XS, tag, C_LIGHT);
    }
    cv_blit(0, BAND1_Y);
}

static void draw_big_b2(const page_t *p, int stale)
{
    char v[16];
    cv_begin(240, BAND2_H, C_BLACK);
    if (p->flags & F_MACRO) {
        int n = 0;
        const char *s;
        for (s = p->value; *s && n < 14; s++) v[n++] = *s;
        if (p->unit[0] == '%') v[n++] = '%';
        v[n] = 0;
        text_fit(8, v, stale ? C_DIM : C_HI);
    } else if (p->widget == W_KNOB) {
        int n = 0, w;
        const char *s;
        for (s = p->value; *s && n < 10; s++) v[n++] = *s;
        if (p->unit[0] == '%' && !stale) v[n++] = '%';
        v[n] = 0;
        w = text_w(&FONT_L, v);
        cv_text(120 - w / 2, 0, &FONT_L, v, stale ? C_DIM : C_HI);                    /* the value, big */
        cv_text(120 - text_w(&FONT_M, p->label) / 2, 36, &FONT_M, p->label, C_LIGHT);  /* the function, big too */
    } else {
        cv_text(120 - text_w(&FONT_M, p->label) / 2, 14, &FONT_M, p->label, C_HI);
    }
    cv_blit(0, BAND2_Y);
}

static void draw(void)
{
    uint32_t r;
    int link = link_ok();
    if (g.dirty_head) { g.dirty_head = 0; draw_head(); }
    if (g.view >= 0) {
        const page_t *p = &pages[g.view];
        int stale = (p->flags & 1u) || !link;
        if (g.dirty_b1) { g.dirty_b1 = 0; draw_big_b1(p, stale); }
        if (g.dirty_b2) { g.dirty_b2 = 0; draw_big_b2(p, stale); }
        return;
    }
    for (r = 0; r < NPAGES; r++)
        if (g.dirty_row[r]) { g.dirty_row[r] = 0; draw_row(r); }
}

/* which page is big right now (-1: the list): the operated one for FOCUS_MS, if it has a widget */
static int wanted_view(void)
{
    const page_t *p;
    if (g.focus < 0 || (int32_t)(plat_ms() - g.focus_until) >= 0)
        return -1;
    p = &pages[g.focus];
    return (p->used && p->widget && !(p->flags & 2u)) ? g.focus : -1;
}

static void update_view(void)
{
    int want = wanted_view(), tgt;
    uint32_t r;
    if (want != g.view) {                                  /* switch: repaint everything */
        g.view = want;
        g.dirty_head = 1;
        g.dirty_b1 = g.dirty_b2 = 1;
        for (r = 0; r < NPAGES; r++) g.dirty_row[r] = 1;
        if (want >= 0) g.knob_cur = (int)pages[want].pos * 16;
        if (want < 0) g.focus = -1;
        return;
    }
    if (want >= 0 && pages[want].widget == W_KNOB) {       /* ease the pointer toward its target */
        tgt = (int)pages[want].pos * 16;
        if (g.knob_cur != tgt) {
            int d = tgt - g.knob_cur;
            g.knob_cur += (d > -16 && d < 16) ? d : d / 3;
            g.dirty_b1 = 1;
        }
    }
}

/* ----------------------------------------------------------- the contract --- */
void app_init(void)
{
    memset(&g, 0, sizeof g);
    memset(pages, 0, sizeof pages);
    g.pot_last = -1;
    g.focus = -1;
    g.view = -1;
}

void app_render(int32_t *lr, uint32_t n, uint32_t master_q12)
{
    (void)master_q12;
    memset(lr, 0, (size_t)n * 2u * sizeof lr[0]);        /* silence: the DCS firmware makes no sound */
}

void app_panic(void) {}
void app_say(const char *a, const char *b) { (void)a; (void)b; }

void app_ui_init(void)
{
    uint32_t r;
    apply_theme();
    g.dirty_head = 1;
    for (r = 0; r < NPAGES; r++) g.dirty_row[r] = 1;
    draw();
}

void app_input_only(void) { input_scan(); }

void app_frame(void)
{
    static uint32_t last_head, last_leds_b, last_leds_k;
    static int last_link;
    uint32_t now = plat_ms(), r;
    input_scan();
    pump_tx();
    update_view();
    if (now - last_head >= 500u) {                         /* link state may have timed out */
        last_head = now;
        apply_theme();                                     /* (the platform may reset the palette) */
        g.dirty_head = 1;
    }
    if (link_ok() != last_link) {                          /* values turn dim / bright with the link */
        last_link = link_ok();
        for (r = 0; r < NPAGES; r++)
            g.dirty_row[r] = 1;
        g.dirty_b1 = g.dirty_b2 = 1;
    }
    if (g.btn != last_leds_b || g.keys != last_leds_k) {   /* local feedback: lit while held */
        last_leds_b = g.btn;
        last_leds_k = g.keys;
        plat_leds(g.btn, g.keys);
    }
    draw();
}
