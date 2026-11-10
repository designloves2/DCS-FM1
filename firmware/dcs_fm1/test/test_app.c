/* Host logic test for app.c with a stubbed platform. Prints "TX <hex>" for every SysEx frame the
 * firmware sends and "TEXT <str>" for every drawn string; tests/test_firmware_logic.py asserts on it. */
#define DCS_HOST_TEST 1
#include <stdio.h>
#include <string.h>
#include "stub/plat.h"
#include "../app.h"

/* ---- fake platform ---- */
static uint32_t t_ms, t_buttons, t_keys, t_master, t_usb = 1, t_room = 100000;
static int32_t t_enc[NE];
static uint8_t t_uid[16] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16};
const felucca_font_t FONT_B = {0}, FONT_XS = {0}, FONT_M = {0}, FONT_L = {0};
uint16_t pal[5] = {1, 2, 3, 4, 5};
uint32_t plat_ms(void) { return t_ms; }
uint32_t plat_buttons(void) { return t_buttons; }
uint32_t plat_keys(void) { return t_keys; }
int32_t plat_enc(int r) { int32_t v = t_enc[r]; t_enc[r] = 0; return v; }
uint32_t plat_master(void) { return t_master; }
void plat_leds(uint32_t b, uint32_t k) { (void)b; (void)k; }
uint32_t plat_usb_session(void) { return t_usb; }
uint32_t plat_sysex_room(void) { return t_room; }
const uint8_t *plat_chip_uid(void) { return t_uid; }
int plat_sysex_send(const uint8_t *f, uint32_t n)
{
    uint32_t i;
    printf("TX ");
    for (i = 0; i < n; i++) printf("%02x", f[i]);
    printf("\n");
    return 0;
}
void cv_begin(uint32_t w, uint32_t h, uint16_t bg) { (void)w; (void)h; (void)bg; }
int32_t cv_text(int32_t x, int32_t y, const felucca_font_t *f, const char *s, uint16_t c)
{
    (void)x; (void)y; (void)f; (void)c;
    printf("TEXT %s\n", s);
    return 0;
}
void cv_rect(int32_t x, int32_t y, int32_t w, int32_t h, uint16_t c) { (void)x; (void)y; (void)w; (void)h; (void)c; }
void cv_line(int32_t a, int32_t b, int32_t c, int32_t d, uint16_t e) { (void)a; (void)b; (void)c; (void)d; (void)e; }
void cv_blit(uint32_t x, uint32_t y) { (void)x; (void)y; }
int32_t text_w(const felucca_font_t *f, const char *s) { (void)f; return (int32_t)strlen(s) * 6; }

#include "../app.c"

/* ---- scenario helpers ---- */
static void rx(uint8_t type, const uint8_t *pl, size_t n)
{
    uint8_t f[DCS_FRAME_MAX];
    size_t fl = dcs_encode(type, pl, n, f);
    app_sysex(f + 1, (uint32_t)(fl - 2));
}
static void frames(int n, uint32_t step)
{
    while (n--) { t_ms += step; app_frame(); }
}

int main(void)
{
    uint8_t ack[4] = {7, 0, 0, 0}, disp[32], i, n;
    app_init();
    app_ui_init();

    printf("## hello\n");
    frames(1, 10);                                 /* expect HELLO */
    printf("## ack+caps\n");
    rx(DCS_T_HELLO_ACK, ack, 4);
    rx(DCS_T_GET_CAPS, NULL, 0);
    frames(2, 10);                                 /* expect CAPS */

    printf("## button\n");
    t_buttons = 1u << B_ENV; frames(1, 10);        /* press id 3 */
    t_buttons = 0; frames(1, 10);                  /* release */
    printf("## long\n");
    t_buttons = 1u << B_REC; frames(1, 10);
    frames(1, 700);                                /* long press value 2 */
    t_buttons = 0; frames(1, 10);
    printf("## encoder+pot\n");
    t_enc[EN_K1] = 2; frames(1, 10);               /* id 23, +2 */
    t_enc[EN_K1] = -1; frames(1, 10);
    t_master = 4096; frames(1, 10);                /* pot 127 */
    t_master = 4000; frames(1, 10);                /* within hysteresis of 127? 4000 -> 124 -> send */
    printf("## keys\n");
    t_keys = 1u << 5; frames(1, 10);               /* id 37 press */
    t_keys = 0; frames(1, 10);

    printf("## display\n");
    n = 0;
    disp[n++] = 0; disp[n++] = 0; disp[n++] = 10;
    for (i = 0; i < 10; i++) disp[n++] = (uint8_t)"inst light"[i];   /* lower case: uppercased */
    disp[n++] = 2; disp[n++] = '6'; disp[n++] = '5';
    disp[n++] = 1; disp[n++] = '%';
    rx(DCS_T_DISPLAY_UPDATE, disp, n);
    frames(1, 10);

    printf("## ping\n");
    { uint8_t nonce[4] = {9, 8, 7, 6}; rx(DCS_T_PING, nonce, 4); frames(1, 10); }

    printf("## corrupt\n");
    { uint8_t f[DCS_FRAME_MAX]; size_t fl = dcs_encode(DCS_T_DISPLAY_UPDATE, disp, n, f); f[9] ^= 1u;
      printf("ret %d\n", app_sysex(f + 1, (uint32_t)(fl - 2))); }
    { const uint8_t foreign[] = {0x7E, 0x00}; printf("foreign %d\n", app_sysex(foreign, 2)); }

    printf("## timeout\n");
    frames(1, 4000);                               /* no Mapper frame for 4 s */

    printf("## backlog\n");
    rx(DCS_T_HELLO_REQ, NULL, 0);                  /* resets link; Mapper must ACK again */
    frames(1, 10);
    rx(DCS_T_HELLO_ACK, ack, 4);
    t_room = 0;                                    /* USB ring full */
    for (i = 0; i < 70; i++) { t_buttons = (i & 1) ? 0 : (1u << B_FX); frames(1, 10); }
    printf("overflow %u\n", g.overflow);
    t_room = 100000; frames(1, 10);
    t_buttons = 0;
    printf("## done\n");
    return 0;
}
