"""A stand-in for the m-flasher command line, for tests: same commands, same output shapes
(see m-flasher src/cli.rs), a simulated unit kept in the folder FAKE_MF_DIR.

state.json: mode (running | download | none), unit_id, firmware, flash_id, model; flash.bin: 1 MiB.
Env: FAKE_MF_FLAKY=1 flips one byte on every second backup; FAKE_MF_FAIL=firmware|restore.
"""
import hashlib
import json
import os
import sys

sys.stdout.reconfigure(encoding="utf-8")
sys.stderr.reconfigure(encoding="utf-8")
DIR = os.environ["FAKE_MF_DIR"]
ST = os.path.join(DIR, "state.json")
FLASH = os.path.join(DIR, "flash.bin")
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "dcsfm1", "flashtool", "vendor"))


def load():
    return json.load(open(ST))


def save(s):
    json.dump(s, open(ST, "w"))


def refuse(msg):
    print(f"Refused: {msg}", file=sys.stderr)
    sys.exit(1)


def need_download(s):
    if s["mode"] == "none":
        refuse('no unit in download mode found (a USB disk "WL82 UBOOT1.00")')
    if s["mode"] == "running":
        refuse("the unit is running, not in download mode: `m-flasher download-mode` switches it")


def opt(args, name):
    return args[args.index(name) + 1] if name in args else None


def write_backup(directory, s):
    os.makedirs(directory, exist_ok=True)
    n = s.get("backups", 0) + 1
    s["backups"] = n
    data = bytearray(open(FLASH, "rb").read())
    if os.environ.get("FAKE_MF_FLAKY") == "1" and n % 2 == 0:
        data[100] ^= 0xFF
    path = os.path.join(directory, f"fm1-20261110-{n:06d}.bin")
    open(path, "wb").write(data)
    meta = {"model": "FM-1", "firmware": s["firmware"], "flash": s["flash_id"], "unit id": s["unit_id"],
            "sha256": hashlib.sha256(bytes(data)).hexdigest(), "saved": f"20261110-{n:06d}"}
    json.dump(meta, open(os.path.splitext(path)[0] + ".json", "w"))
    return path


def main():
    a = sys.argv[1:]
    s = load()
    cmd = a[0] if a else ""
    if cmd == "find":
        if s["mode"] == "download":
            print("fake0\tWL82 UBOOT1.00")
        elif s["mode"] == "running":
            print("midi\tFM-1 (running; download-mode switches it)")
        return
    if cmd == "download-mode":
        if s["mode"] == "none":
            refuse("no FM-1 or SMK-37 found on USB MIDI: is it switched on and connected?")
        if s["mode"] == "download":
            print("A unit is already in download mode")
            return
        s["mode"] = "download"
        save(s)
        print("In download mode: fake0\tWL82 UBOOT1.00")
        return
    need_download(s)
    print("Connecting to fake0")
    if cmd == "info":
        for k, v in [("model", s["model"]), ("bootloader", "stock"), ("firmware", s["firmware"]), ("app", "valid"),
                     ("chip key", "0x1234"), ("flash", s["flash_id"]), ("unit id", s["unit_id"]), ("loader", "ok")]:
            print(f"  {k:11} {v}")
        return
    if cmd == "backup":
        p = write_backup(a[1] if len(a) > 1 else DIR, s)
        save(s)
        print(f"Backup saved: {p}")
        return
    if cmd == "firmware":
        if os.environ.get("FAKE_MF_FAIL") == "firmware":
            refuse("simulated failure")
        import fm1_install as I
        product = I.product_of(open(a[1], "rb").read())
        bdir = opt(a, "--backup-dir")
        if bdir:
            print(f"Backup saved: {write_backup(bdir, s)}")      # M-Flasher backs up before its first write
        seed = hashlib.sha256(product.encode()).digest()
        open(FLASH, "wb").write((seed * (1 << 20))[:1 << 20])
        s["firmware"] = product
        s["mode"] = "running" if "--restart" in a else "download"
        s["writes"] = s.get("writes", 0) + 1
        save(s)
        print(f"Installed {product}")
        return
    if cmd == "restore":
        if os.environ.get("FAKE_MF_FAIL") == "restore":
            refuse("simulated failure")
        meta = json.load(open(os.path.splitext(a[1])[0] + ".json"))
        if meta.get("unit id") != s["unit_id"]:
            refuse("this backup is of another unit")
        bdir = opt(a, "--backup-dir")
        if bdir:
            print(f"Backup saved: {write_backup(bdir, s)}")      # M-Flasher backs up before its first write
        open(FLASH, "wb").write(open(a[1], "rb").read())
        s["firmware"] = meta["firmware"]
        s["mode"] = "running" if "--restart" in a else "download"
        s["writes"] = s.get("writes", 0) + 1
        save(s)
        print("Restored")
        return
    refuse("usage")


main()
