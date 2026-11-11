#include "../core/switcher.h"
#include <stdio.h>
#include <string.h>
#include <stdlib.h>

#define CHECK(c) do { if (!(c)) { printf("FAIL line %d: %s\n", __LINE__, #c); return 1; } } while (0)

typedef struct { uint8_t chip[SW_FLASH_SIZE]; struct { char n[40]; uint8_t *d; } f[16]; int nf;
                 int writes, corrupt_store, corrupt_write; } sim;

static int rd(void *c, uint8_t *b, size_t n) { memcpy(b, ((sim *)c)->chip, n); return 0; }
static int wr(void *c, const uint8_t *b, size_t n)
{
    sim *s = c;
    memcpy(s->chip, b, n); s->writes++; if (s->corrupt_write) s->chip[100] ^= 1; return 0;
}
static int put(void *c, const char *nm, const uint8_t *b, size_t n)
{
    sim *s = c; int i;
    for (i = 0; i < s->nf && strcmp(s->f[i].n, nm); i++);
    if (i == s->nf) { strcpy(s->f[i].n, nm); s->f[i].d = malloc(n); s->nf++; }
    memcpy(s->f[i].d, b, n); if (s->corrupt_store) s->f[i].d[7] ^= 1; return 0;
}
static int get(void *c, const char *nm, uint8_t *b, size_t n)
{
    sim *s = c;
    for (int i = 0; i < s->nf; i++) if (!strcmp(s->f[i].n, nm)) { memcpy(b, s->f[i].d, n); return 0; }
    return -1;
}

static uint8_t A[SW_FLASH_SIZE], B[SW_FLASH_SIZE], C[SW_FLASH_SIZE], w1[SW_FLASH_SIZE], w2[SW_FLASH_SIZE];
static const uint8_t UID[8] = {1, 2, 3, 4, 5, 6, 7, 8};

static void setup(sim *s, sw_ctx *x, sw_io *io)
{
    memset(s, 0, sizeof *s);
    memset(A, 0xA1, sizeof A); memset(B, 0xB2, sizeof B); memset(C, 0xC3, sizeof C);   /* stock, dcs, sloop */
    sw_init(x, sw_crc32(A, sizeof A), sw_crc32(B, sizeof B));
    io->read_chip = rd; io->write_chip = wr; io->store_put = put; io->store_get = get; io->ctx = s;
    put(s, "img_stock", A, sizeof A); put(s, "img_dcs", B, sizeof B);
    memcpy(s->chip, C, sizeof C);                         /* unit currently runs SLOOP */
}

int main(void)
{
    sim *s = malloc(sizeof *s); sw_ctx x; sw_io io; char nm[40]; int w;
    uint8_t other[8] = {9, 9, 9, 9, 9, 9, 9, 9};
    setup(s, &x, &io);
    CHECK(sw_classify(&x, sw_crc32(C, sizeof C)) == FW_OTHER);

    /* SLOOP -> DCS: backup happens, verified, then DCS is written */
    CHECK(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_OK);
    CHECK(!memcmp(s->chip, B, sizeof B));
    sw_backup_name(nm, UID, sw_crc32(C, sizeof C));
    CHECK(get(s, nm, w1, sizeof C) == 0 && !memcmp(w1, C, sizeof C));

    /* DCS -> previous (SLOOP) */
    CHECK(sw_run(&x, &io, UID, SW_RESTORE_BACKUP, w1, w2) == SW_OK);
    CHECK(!memcmp(s->chip, C, sizeof C));

    /* back to stock */
    CHECK(sw_run(&x, &io, UID, SW_TO_STOCK, w1, w2) == SW_OK);
    CHECK(!memcmp(s->chip, A, sizeof A));

    /* already on the target: nothing written */
    w = s->writes;
    CHECK(sw_run(&x, &io, UID, SW_TO_STOCK, w1, w2) == SW_ERR_ALREADY && s->writes == w);

    /* restore for an unknown unit: refused, chip untouched */
    CHECK(sw_run(&x, &io, other, SW_RESTORE_BACKUP, w1, w2) == SW_ERR_NO_BACKUP && s->writes == w);

    /* corrupted backup storage: write must NOT happen */
    setup(s, &x, &io); s->corrupt_store = 1;
    CHECK(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_ERR_BACKUP_MISMATCH);
    CHECK(s->writes == 0 && !memcmp(s->chip, C, sizeof C));

    /* missing DCS image: refused before touching anything */
    setup(s, &x, &io); s->nf = 0;
    CHECK(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_ERR_NO_IMAGE && s->writes == 0);

    /* write that reads back wrong is reported, not claimed as success */
    setup(s, &x, &io); s->corrupt_write = 1;
    CHECK(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_ERR_WRITE_MISMATCH && x.state == SW_ERROR);

    /* the backup survives a failed write, so recovery is possible */
    sw_backup_name(nm, UID, sw_crc32(C, sizeof C));
    CHECK(get(s, nm, w1, sizeof C) == 0);

    printf("switcher tests passed\n");
    return 0;
}
