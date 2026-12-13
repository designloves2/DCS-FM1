# DCS-FM1 Mapper (C#)

Windows app that lives in the system tray and maps FM-1 buttons/knobs to DCS-BIOS controls.
Port of the Python reference in `../dcsfm1/` (which stays as the test oracle).

| Folder | What |
| --- | --- |
| `src/DcsFm1.Core` | protocol, DCS-BIOS, mapping engine, devices, firmware switching (no UI) |
| `src/DcsFm1.App` | WPF app: main window, virtual FM-1, Firmware window, tray (NotifyIcon) |
| `tests/DcsFm1.Core.Tests` | xUnit. Replays golden values produced by the Python reference |
| `tools/gen_golden*.py` | regenerate the golden JSON files from the Python code |

Build / test: `dotnet test DcsFm1.slnx` (.NET 10 SDK). Single-file build: `dotnet publish src\DcsFm1.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist` (or `publish.bat`).

Run: `DcsFm1Mapper.exe` (window) | `--tray` (start hidden in the tray) | `--demo` (virtual FM-1 + fake DCS-BIOS, no hardware).
Developer aids: `--screenshot FILE`, `--demo-shots DIR`, `--firmware-shot FILE`.

Verified without hardware: protocol/engine behave like the Python reference on 4,400+ scenario steps; tray residency
(no window with `--tray`, shell registers the icon, closing the window keeps the process, second start reuses it).
NOT verified: real FM-1 USB-MIDI (NAudio/WinMM, SysEx), real DCS multicast, real M-Flasher flashing.
Windows 11 hides new tray icons in the overflow: tray menu -> "Show icon next to the clock...".

## Real-time path and persistence
- FM-1 input -> engine -> DCS-BIOS command runs on its own thread (`CoreLoop`), woken by the MIDI driver; the UI is never on this path.
  Measured with `DcsFm1Mapper.exe --bench out.txt [--bench-load 10]` (loopback virtual FM-1): p99 0.33 ms quiet, 2.05 ms under heavy CPU load (was 18.3 / 25.7 ms).
- Start-up warm-up (pre-JIT) and 1 ms timer resolution.
- Profile autosaved to `%APPDATA%\DCS-FM1\profile.json`, errors logged to `%APPDATA%\DCS-FM1\logs\error.log`, RUN starts automatically, FM-1 hot-plug rescan every 3 s.

## Macro mode
The **mode button** (main window or tray) switches by hand between DCS and Macro. In Macro mode nothing is sent to DCS;
FM-1 inputs type keys and mouse actions, per foreground app (`*` = all other apps). Actions are made by pressing the keys (scan), recording, or picking from lists (hooks are active only while scanning or recording);
saved to `%APPDATA%\DCS-FM1\macros.json`. Same firmware for both modes. Programs run as administrator ignore the
input unless the Mapper is run as administrator too.

## 다른 PC에서 쓰기

릴리즈(설치 파일·포터블)에는 M-Flasher와 DCS 펌웨어가 함께 들어 있습니다(라이선스는 `licenses` 폴더). 「⇄ 펌웨어 전환」만 누르면
백업 후 설치합니다. 이미 DCS 펌웨어인 FM-1을 다른 PC에서 되돌리려면, 처음 설치한 PC의 백업 폴더
(`문서\DCS-FM1\backups`)를 함께 옮겨야 합니다.

## DCS-BIOS 설치 (DCS 모드에 필요)

DCS-BIOS가 없으면 DCS 모드는 잠기고, 메뉴의 DCS World를 누르면 설치 안내가 나옵니다.

1. https://github.com/DCS-Skunkworks/dcs-bios/releases/latest 에서 압축 파일을 받습니다.
2. `DCS-BIOS` 폴더를 `저장된 게임\DCS\Scripts\` 안에 넣습니다.
3. 같은 `Scripts` 폴더의 `Export.lua`에 `dofile(lfs.writedir() .. [[Scripts\DCS-BIOS\BIOS.lua]])` 한 줄을 추가합니다.
4. DCS를 다시 시작하고, 안내 창에서 「다시 확인」을 누릅니다.
