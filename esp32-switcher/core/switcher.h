/* Hardware-independent rules of the ESP32-S3 portable FM-1 firmware switcher.
 * The USB host / flash layer plugs in through sw_io; everything here runs (and is tested) on the PC. */
#ifndef SWITCHER_H
#define SWITCHER_H
#include <stdint.h>
#include <stddef.h>

#ifndef SW_FLASH_SIZE
#define SW_FLASH_SIZE (1u << 20)      /* FM-1: 1 MiB SPI NOR */
#endif
#define SW_MAX_BACKUPS 8

typedef enum { SW_IDLE, SW_BACKUP, SW_VERIFY_BACKUP, SW_WRITE, SW_VERIFY_WRITE, SW_DONE, SW_ERROR } sw_state;
typedef enum { SW_TO_DCS, SW_RESTORE_BACKUP, SW_TO_STOCK } sw_action;
typedef enum { SW_OK, SW_ERR_NO_DEVICE, SW_ERR_NO_BACKUP, SW_ERR_NO_IMAGE, SW_ERR_BACKUP_IO, SW_ERR_BACKUP_MISMATCH,
               SW_ERR_WRITE_IO, SW_ERR_WRITE_MISMATCH, SW_ERR_BUSY, SW_ERR_ALREADY } sw_result;

/* what the chip holds, judged by CRC32 of the full image */
typedef enum { FW_UNKNOWN = 0, FW_STOCK, FW_DCS, FW_OTHER } fw_kind;

typedef struct {                       /* hardware / storage layer */
    int  (*read_chip)(void *ctx, uint8_t *buf, size_t len);          /* 0 = ok */
    int  (*write_chip)(void *ctx, const uint8_t *buf, size_t len);
    int  (*store_put)(void *ctx, const char *name, const uint8_t *buf, size_t len);
    int  (*store_get)(void *ctx, const char *name, uint8_t *buf, size_t len);   /* 0 = ok, <0 missing */
    void *ctx;
} sw_io;

typedef struct {
    uint32_t stock_crc, dcs_crc;       /* known good images stored on the ESP32 */
    sw_state state;
    sw_result last;
    uint32_t backup_crc[SW_MAX_BACKUPS];
    uint8_t  backup_uid[SW_MAX_BACKUPS][8];
    int      backups;
} sw_ctx;

uint32_t sw_crc32(const uint8_t *p, size_t n);
void     sw_init(sw_ctx *s, uint32_t stock_crc, uint32_t dcs_crc);
fw_kind  sw_classify(const sw_ctx *s, uint32_t crc);
/* Backup file name for one physical unit: bk_<uid hex>_<crc hex>. */
void     sw_backup_name(char out[40], const uint8_t uid[8], uint32_t crc);
/* Run one switch. Rule: nothing is written before this unit's current image is backed up and read back identical. */
sw_result sw_run(sw_ctx *s, const sw_io *io, const uint8_t uid[8], sw_action act, uint8_t *work, uint8_t *work2);
#endif
