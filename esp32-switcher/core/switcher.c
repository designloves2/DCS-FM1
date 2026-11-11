#include "switcher.h"
#include <string.h>
#include <stdio.h>

uint32_t sw_crc32(const uint8_t *p, size_t n)
{
    uint32_t c = 0xFFFFFFFFu;
    while (n--) { c ^= *p++; for (int k = 0; k < 8; k++) c = (c >> 1) ^ (0xEDB88320u & (0u - (c & 1u))); }
    return ~c;
}

void sw_init(sw_ctx *s, uint32_t stock_crc, uint32_t dcs_crc)
{
    memset(s, 0, sizeof *s);
    s->stock_crc = stock_crc; s->dcs_crc = dcs_crc; s->state = SW_IDLE;
}

fw_kind sw_classify(const sw_ctx *s, uint32_t crc)
{
    if (crc == s->stock_crc) return FW_STOCK;
    if (crc == s->dcs_crc) return FW_DCS;
    return FW_OTHER;
}

void sw_backup_name(char out[40], const uint8_t uid[8], uint32_t crc)
{
    char h[17];
    for (int i = 0; i < 8; i++) snprintf(h + i * 2, 3, "%02x", uid[i]);
    snprintf(out, 40, "bk_%s_%08x", h, (unsigned)crc);
}

static sw_result fail(sw_ctx *s, sw_result r) { s->state = SW_ERROR; s->last = r; return r; }

static int find_backup(const sw_ctx *s, const uint8_t uid[8], uint32_t *crc_out)
{
    for (int i = s->backups - 1; i >= 0; i--)           /* newest first */
        if (!memcmp(s->backup_uid[i], uid, 8)) { *crc_out = s->backup_crc[i]; return 1; }
    return 0;
}

sw_result sw_run(sw_ctx *s, const sw_io *io, const uint8_t uid[8], sw_action act, uint8_t *work, uint8_t *work2)
{
    if (s->state != SW_IDLE && s->state != SW_DONE && s->state != SW_ERROR) return SW_ERR_BUSY;
    char name[40], bname[40];

    /* pick and check the image to write first, so a missing image is reported before anything is touched */
    uint32_t target_crc = 0;
    const char *img = NULL;
    if (act == SW_TO_DCS) { target_crc = s->dcs_crc; img = "img_dcs"; }
    else if (act == SW_TO_STOCK) { target_crc = s->stock_crc; img = "img_stock"; }
    else {
        if (!find_backup(s, uid, &target_crc)) return fail(s, SW_ERR_NO_BACKUP);
        sw_backup_name(bname, uid, target_crc); img = bname;
    }
    if (io->store_get(io->ctx, img, work2, SW_FLASH_SIZE) < 0 || sw_crc32(work2, SW_FLASH_SIZE) != target_crc)
        return fail(s, act == SW_RESTORE_BACKUP ? SW_ERR_NO_BACKUP : SW_ERR_NO_IMAGE);

    /* 1. back up what the unit holds now */
    s->state = SW_BACKUP;
    if (io->read_chip(io->ctx, work, SW_FLASH_SIZE)) return fail(s, SW_ERR_BACKUP_IO);
    uint32_t cur = sw_crc32(work, SW_FLASH_SIZE);
    if (cur == target_crc) { s->state = SW_DONE; s->last = SW_ERR_ALREADY; return SW_ERR_ALREADY; }   /* already there */

    sw_backup_name(name, uid, cur);
    if (io->store_put(io->ctx, name, work, SW_FLASH_SIZE)) return fail(s, SW_ERR_BACKUP_IO);

    /* 2. read the stored copy back and compare: only then is the backup trusted */
    s->state = SW_VERIFY_BACKUP;
    if (io->store_get(io->ctx, name, work, SW_FLASH_SIZE) < 0 || sw_crc32(work, SW_FLASH_SIZE) != cur)
        return fail(s, SW_ERR_BACKUP_MISMATCH);
    if (s->backups < SW_MAX_BACKUPS) {
        memcpy(s->backup_uid[s->backups], uid, 8); s->backup_crc[s->backups++] = cur;
    }

    /* 3. write the target (work2) and read it back */
    s->state = SW_WRITE;
    if (io->write_chip(io->ctx, work2, SW_FLASH_SIZE)) return fail(s, SW_ERR_WRITE_IO);
    s->state = SW_VERIFY_WRITE;
    if (io->read_chip(io->ctx, work, SW_FLASH_SIZE)) return fail(s, SW_ERR_WRITE_IO);
    if (sw_crc32(work, SW_FLASH_SIZE) != target_crc) return fail(s, SW_ERR_WRITE_MISMATCH);

    s->state = SW_DONE; s->last = SW_OK;
    return SW_OK;
}
