# Builds release\DCS-FM1-Mapper-<version>-portable.zip and -setup.exe (needs .NET SDK 10 and Inno Setup 6).
param([string]$Version = "0.2.1", [string]$Firmware = "C:\AI\fm1-firmware")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
if (Test-Path release) { Remove-Item release -Recurse -Force }
dotnet test -c Release
if ($LASTEXITCODE) { throw "tests failed" }
dotnet publish src/DcsFm1.App -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=none -o release/app
if ($LASTEXITCODE) { throw "publish failed" }
Copy-Item ../LICENSE release/app/LICENSE.txt
Copy-Item README.md release/app/README.md

# what the firmware window needs on a PC without a build set-up: M-Flasher, the DCS firmware, their licences
$base = "$Firmware\fm1-base"
Copy-Item "$Firmware\m-flasher\target\release\m-flasher.exe", "$base\dcs_fm1\build\dcsfm1.fwsc" release/app
$lic = New-Item -ItemType Directory release/app/licenses
Copy-Item "$Firmware\m-flasher\LICENSE" "$lic/M-Flasher-MIT.txt"
Copy-Item "$Firmware\m-flasher\data\NOTICE.md" "$lic/M-Flasher-bundled-files.md"
Copy-Item "$base\LICENSE" "$lic/fm1-base-MPL-2.0.txt"
Copy-Item "$base\LICENSING.md", "$base\CREDITS.md", "$base\LICENSES\*" $lic
Copy-Item "$base\bsp\NOTICE" "$lic/felucca-bsp-NOTICE.txt"
Copy-Item "$base\assets\fonts\*.txt" $lic
Copy-Item ../firmware/dcs_fm1/fm1-base-windows.patch $lic
@"
dcsfm1.fwsc is built from:
- the DCS-FM1 app: https://github.com/designloves2/DCS-FM1/tree/v$Version/firmware/dcs_fm1
- fm1-base (MPL-2.0): https://github.com/charlesvestal/fm1-base commit b0976f2, changed by fm1-base-windows.patch (this folder)
- felucca-bsp (MPL-2.0): https://github.com/hugelton/felucca-bsp commit 5b0879b
- three JieLi AC79 SDK files (Apache-2.0): uboot.boot, cfg_tool.bin, eq_cfg_hw.bin
m-flasher.exe: https://github.com/jvitkauskas/m-flasher (MIT)
"@ | Set-Content -Encoding utf8 "$lic/SOURCES.txt"
Compress-Archive release/app/* "release/DCS-FM1-Mapper-$Version-portable.zip"
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 not found" }
& $iscc /Qp "/DVersion=$Version" installer.iss
if ($LASTEXITCODE) { throw "installer failed" }
