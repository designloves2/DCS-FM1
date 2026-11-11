// On-board simulation of the switcher rules: a virtual FM-1 (flash image in PSRAM) runs the same core code as the PC tests.
#include <Arduino.h>
extern "C" {
#include "switcher.h"
}

#define N SW_FLASH_SIZE
static uint8_t *chip, *A, *B, *C, *w1, *w2;
static struct { char n[40]; uint8_t *d; } files[16];
static int nf, writes, corrupt_store, corrupt_write;
static int fails, checks;
static const uint8_t UID[8] = {1, 2, 3, 4, 5, 6, 7, 8};

static int rd(void *, uint8_t *b, size_t n) { memcpy(b, chip, n); return 0; }
static int wr(void *, const uint8_t *b, size_t n) { memcpy(chip, b, n); writes++; if (corrupt_write) chip[100] ^= 1; return 0; }
static int put(void *, const char *nm, const uint8_t *b, size_t n)
{
    int i;
    for (i = 0; i < nf && strcmp(files[i].n, nm); i++) {}
    if (i == nf) { strcpy(files[i].n, nm); files[i].d = (uint8_t *)ps_malloc(n); nf++; }
    if (!files[i].d) return -1;
    memcpy(files[i].d, b, n);
    if (corrupt_store) files[i].d[7] ^= 1;
    return 0;
}
static int get(void *, const char *nm, uint8_t *b, size_t n)
{
    for (int i = 0; i < nf; i++) if (!strcmp(files[i].n, nm)) { memcpy(b, files[i].d, n); return 0; }
    return -1;
}

static void check(bool ok, const char *what)
{
    checks++;
    if (!ok) fails++;
    Serial.printf("  [%s] %s\n", ok ? "PASS" : "FAIL", what);
}

static sw_io io = {rd, wr, put, get, nullptr};

static void setup_case(sw_ctx *x, const char *title)
{
    Serial.printf("\n== %s\n", title);
    for (int i = 0; i < nf; i++) free(files[i].d);
    nf = 0; writes = 0; corrupt_store = 0; corrupt_write = 0;
    memset(A, 0xA1, N); memset(B, 0xB2, N); memset(C, 0xC3, N);       // stock, dcs, sloop
    sw_init(x, sw_crc32(A, N), sw_crc32(B, N));
    put(nullptr, "img_stock", A, N); put(nullptr, "img_dcs", B, N);
    memcpy(chip, C, N);                                               // the unit currently runs SLOOP
}

static void run_all()
{
    sw_ctx x; char nm[40];
    fails = checks = 0;

    uint32_t t0 = micros(); uint32_t crc = sw_crc32(A, N); uint32_t us = micros() - t0;
    Serial.printf("crc32 of %u bytes = %08x in %u us\n", (unsigned)N, (unsigned)crc, (unsigned)us);

    setup_case(&x, "SLOOP -> DCS");
    check(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_OK, "switch ok");
    check(!memcmp(chip, B, N), "chip now holds DCS");
    sw_backup_name(nm, UID, sw_crc32(C, N));
    check(get(nullptr, nm, w1, N) == 0 && !memcmp(w1, C, N), "SLOOP backup stored and identical");

    Serial.println("\n== DCS -> previous (restore backup)");
    check(sw_run(&x, &io, UID, SW_RESTORE_BACKUP, w1, w2) == SW_OK, "restore ok");
    check(!memcmp(chip, C, N), "chip holds SLOOP again");

    Serial.println("\n== to stock");
    check(sw_run(&x, &io, UID, SW_TO_STOCK, w1, w2) == SW_OK, "stock ok");
    check(!memcmp(chip, A, N), "chip holds stock");
    int w = writes;
    check(sw_run(&x, &io, UID, SW_TO_STOCK, w1, w2) == SW_ERR_ALREADY && writes == w, "already stock: nothing written");
    uint8_t other[8] = {9, 9, 9, 9, 9, 9, 9, 9};
    check(sw_run(&x, &io, other, SW_RESTORE_BACKUP, w1, w2) == SW_ERR_NO_BACKUP && writes == w, "other unit: no backup, refused");

    setup_case(&x, "corrupted backup storage");
    corrupt_store = 1;
    check(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_ERR_BACKUP_MISMATCH, "mismatch detected");
    check(writes == 0 && !memcmp(chip, C, N), "chip untouched");

    setup_case(&x, "missing DCS image");
    free(files[1].d); nf = 1;                                         // drop img_dcs
    check(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_ERR_NO_IMAGE && writes == 0, "refused before any write");

    setup_case(&x, "write reads back wrong");
    corrupt_write = 1;
    check(sw_run(&x, &io, UID, SW_TO_DCS, w1, w2) == SW_ERR_WRITE_MISMATCH && x.state == SW_ERROR, "reported as error");
    sw_backup_name(nm, UID, sw_crc32(C, N));
    check(get(nullptr, nm, w1, N) == 0, "backup still there for recovery");

    Serial.printf("\nRESULT: %d/%d passed, free PSRAM %u bytes\n", checks - fails, checks, (unsigned)ESP.getFreePsram());
    Serial.println(fails ? "SWITCHER_TEST_FAILED" : "SWITCHER_TEST_OK");
}

void setup()
{
    Serial.begin(115200);
    delay(1500);
    Serial.printf("ESP32-S3 switcher self-test, PSRAM %u bytes, image size %u\n", (unsigned)ESP.getPsramSize(), (unsigned)N);
    chip = (uint8_t *)ps_malloc(N); A = (uint8_t *)ps_malloc(N); B = (uint8_t *)ps_malloc(N);
    C = (uint8_t *)ps_malloc(N); w1 = (uint8_t *)ps_malloc(N); w2 = (uint8_t *)ps_malloc(N);
    if (!chip || !A || !B || !C || !w1 || !w2) { Serial.println("PSRAM allocation failed"); return; }
    run_all();
}

void loop()
{
    delay(5000);
    Serial.println(fails ? "SWITCHER_TEST_FAILED" : "SWITCHER_TEST_OK");
}
