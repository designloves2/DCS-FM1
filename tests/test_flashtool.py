import hashlib
import os
import shutil
import tempfile
import unittest

from dcsfm1.flashtool.backup import (BackupError, backup, chip_name, load_backup,
                                     restore, write_image)
from dcsfm1.flashtool.flash import (CAPACITY, GuardedFlash, PowerLossError,
                                    UnknownFlashError, VirtualFlash, WriteProtectError)

PUYA, UCUN = 0x856014, 0xB36014


def image(seed: int) -> bytes:
    return bytes((i * 31 + seed) & 0xFF for i in range(CAPACITY))


def dev(jedec, seed, uid_byte):
    return GuardedFlash(VirtualFlash(jedec, bytes([uid_byte]) * 8, image(seed)))


class Base(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()

    def tearDown(self):
        shutil.rmtree(self.dir, ignore_errors=True)


class BackupTests(Base):
    def test_bak001_two_devices_independent_hash(self):
        a, b = dev(PUYA, 1, 0xA1), dev(UCUN, 2, 0xB2)
        ma, mb = backup(a, self.dir), backup(b, self.dir)
        self.assertEqual(ma.sha256, hashlib.sha256(image(1)).hexdigest())
        self.assertEqual(mb.sha256, hashlib.sha256(image(2)).hexdigest())
        self.assertNotEqual(ma.image_file, mb.image_file)   # A/B never mixed
        self.assertEqual(load_backup(a, self.dir)[1], image(1))

    def test_corrupt_backup_detected(self):
        a = dev(PUYA, 1, 0xA1)
        m = backup(a, self.dir)
        with open(os.path.join(self.dir, m.image_file), "r+b") as f:
            f.write(b"\x00\x00")
        with self.assertRaises(BackupError):
            load_backup(a, self.dir)

    def test_unstable_read_refuses_backup(self):
        raw = VirtualFlash(PUYA, b"\x01" * 8, image(1))
        orig = raw.read
        state = {"n": 0}

        def flaky(addr, n):
            state["n"] += 1
            d = bytearray(orig(addr, n))
            if state["n"] > 256:  # second pass differs
                d[0] ^= 1
            return bytes(d)
        raw.read = flaky
        with self.assertRaises(BackupError):
            backup(raw, self.dir)


class WriteGateTests(Base):
    def test_no_backup_no_write(self):
        a = dev(PUYA, 1, 0xA1)
        with self.assertRaises(BackupError):
            write_image(a, image(9), self.dir)
        self.assertEqual(a.read(0, 16), image(1)[:16])

    def test_other_devices_backup_does_not_unlock(self):
        a, b = dev(PUYA, 1, 0xA1), dev(UCUN, 2, 0xB2)
        backup(b, self.dir)
        with self.assertRaises(BackupError):
            write_image(a, image(9), self.dir)

    def test_bak003_unknown_blocks_write_and_erase(self):
        u = GuardedFlash(VirtualFlash(0x123456, b"\x07" * 8, image(3)))
        self.assertEqual(chip_name(u), "UNKNOWN")
        self.assertEqual(len(backup(u, self.dir).sha256), 64)   # reading is fine
        with self.assertRaises(UnknownFlashError):
            u.erase_sector(0)
        with self.assertRaises(UnknownFlashError):
            u.write(0, b"\x00")
        with self.assertRaises(UnknownFlashError):
            write_image(u, image(4), self.dir)
        self.assertEqual(u.read(0, 16), image(3)[:16])

    def test_wrong_capacity_blocked(self):
        small = GuardedFlash(VirtualFlash(PUYA, b"\x01" * 8, b"\xFF" * 4096, capacity=4096))
        with self.assertRaises(UnknownFlashError):
            small.erase_sector(0)


class RestoreTests(Base):
    def test_bak004_restore_after_custom_write(self):
        a = dev(UCUN, 1, 0xA1)
        backup(a, self.dir)
        rep = write_image(a, image(7), self.dir)               # "custom firmware"
        self.assertTrue(rep.verified)
        self.assertEqual(a.read(0, CAPACITY), image(7))
        rep = restore(a, self.dir)
        self.assertTrue(rep.verified)
        self.assertEqual(a.read(0, CAPACITY), image(1))

    def test_only_changed_sectors_touched(self):
        a = dev(PUYA, 1, 0xA1)
        backup(a, self.dir)
        img = bytearray(image(1))
        img[5000] ^= 0xFF
        rep = write_image(a, bytes(img), self.dir)
        self.assertEqual(rep.sectors_erased, 1)
        self.assertEqual(rep.sectors_skipped, CAPACITY // 4096 - 1)

    def test_power_loss_mid_write_then_recover(self):
        raw = VirtualFlash(PUYA, b"\x01" * 8, image(1))
        a = GuardedFlash(raw)
        backup(a, self.dir)
        raw.power_loss_after = 1000
        with self.assertRaises(PowerLossError):
            write_image(a, image(7), self.dir)
        self.assertNotEqual(a.read(0, CAPACITY), image(1))      # torn state
        restore(a, self.dir)                                    # backup brings it back
        self.assertEqual(a.read(0, CAPACITY), image(1))

    def test_power_loss_mid_erase(self):
        raw = VirtualFlash(PUYA, b"\x01" * 8, image(1))
        a = GuardedFlash(raw)
        backup(a, self.dir)
        raw.power_loss_after = 0
        with self.assertRaises(PowerLossError):
            raw.erase_sector(0)
        restore(a, self.dir)
        self.assertEqual(a.read(0, CAPACITY), image(1))

    def test_write_protect(self):
        raw = VirtualFlash(PUYA, b"\x01" * 8, image(1))
        a = GuardedFlash(raw)
        backup(a, self.dir)
        raw.write_protected = True
        with self.assertRaises(WriteProtectError):
            write_image(a, image(7), self.dir)

    def test_restore_rejects_swapped_chip(self):
        a = dev(PUYA, 1, 0xA1)
        backup(a, self.dir)
        a._d.jedec = UCUN       # same uid, different chip ID -> something is off
        with self.assertRaises(BackupError):
            restore(a, self.dir)

    def test_bak005_persists_across_power_cycle(self):
        raw = VirtualFlash(UCUN, b"\x01" * 8, image(1))
        a = GuardedFlash(raw)
        backup(a, self.dir)
        write_image(a, image(7), self.dir)
        reopened = GuardedFlash(VirtualFlash(UCUN, b"\x01" * 8, bytes(raw.mem)))
        self.assertEqual(reopened.read(0, CAPACITY), image(7))


class SimFlashCombos(Base):
    """SIM-FLASH-01..06 (spec 18.5)."""

    def run_pair(self, ja, jb):
        a, b = dev(ja, 1, 0xA1), dev(jb, 2, 0xB2)
        backup(a, self.dir)
        backup(b, self.dir)
        out = []
        for d, seed in ((a, 11), (b, 12)):
            try:
                write_image(d, image(seed), self.dir)
                out.append(d.read(0, CAPACITY) == image(seed))
            except UnknownFlashError:
                out.append(False)
        return out

    def test_combinations(self):
        for ja, jb, exp in [(PUYA, PUYA, [True, True]), (PUYA, UCUN, [True, True]),
                            (UCUN, PUYA, [True, True]), (UCUN, UCUN, [True, True]),
                            (PUYA, 0x999999, [True, False]), (UCUN, 0x999999, [True, False])]:
            with self.subTest(ja=hex(ja), jb=hex(jb)):
                shutil.rmtree(self.dir, ignore_errors=True)
                self.dir = tempfile.mkdtemp()
                self.assertEqual(self.run_pair(ja, jb), exp)


if __name__ == "__main__":
    unittest.main()
