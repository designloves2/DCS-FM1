/* Minimal stand-in for fm1-base include/plat.h + device/gfx.c, ONLY for the host logic test of
 * app.c. The real signatures are those of fm1-base (checked by reading plat.h / gfx.c); whether
 * app.c builds against the real platform is verified only by tools/build.py. */
#pragma once
#include <stddef.h>
#include <stdint.h>

#define RGB(r, g, b) ((uint16_t)((((r) & 0xF8) << 8) | (((g) & 0xFC) << 3) | ((b) >> 3)))
enum { B_FX, B_SEL, B_ENV, B_LFO, B_EDIT, B_GLO, B_HOME, B_SAVE, B_ARP, B_SEQ, B_PLAY, B_REC,
       B_OCTDN, B_OCTUP, NB };
enum { EN_SELECT, EN_ALGO, EN_PRESET, EN_K1, EN_K2, EN_K3, EN_K4, NE };
#define NKEYS 27
static inline int32_t clamp(int32_t v, int32_t lo, int32_t hi) { return v < lo ? lo : v > hi ? hi : v; }

uint32_t plat_ms(void);
uint32_t plat_buttons(void);
uint32_t plat_keys(void);
int32_t plat_enc(int role);
uint32_t plat_master(void);
void plat_leds(uint32_t buttons, uint32_t keys);
uint32_t plat_usb_session(void);
uint32_t plat_sysex_room(void);
int plat_sysex_send(const uint8_t *frame, uint32_t n);
const uint8_t *plat_chip_uid(void);

typedef struct { int dummy; } felucca_font_t;
extern const felucca_font_t FONT_B, FONT_XS, FONT_M, FONT_L;
extern uint16_t pal[5];
#define C_BLACK 0x0000u
#define C_WHITE 0xFFFFu
#define C_LINE pal[0]
#define C_DIM pal[1]
#define C_GRAY pal[2]
#define C_AMB pal[3]
#define C_HI pal[4]
void cv_begin(uint32_t w, uint32_t h, uint16_t bg);
int32_t cv_text(int32_t x, int32_t y, const felucca_font_t *f, const char *s, uint16_t c);
void cv_rect(int32_t x, int32_t y, int32_t w, int32_t h, uint16_t c);
void cv_line(int32_t x0, int32_t y0, int32_t x1, int32_t y1, uint16_t c);
void cv_blit(uint32_t x, uint32_t y);
int32_t text_w(const felucca_font_t *f, const char *s);
