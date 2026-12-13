# Builds release\DCS-FM1-Mapper-<version>-portable.zip and -setup.exe (needs .NET SDK 10 and Inno Setup 6).
param([string]$Version = "0.1.0")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
if (Test-Path release) { Remove-Item release -Recurse -Force }
dotnet test -c Release
if ($LASTEXITCODE) { throw "tests failed" }
dotnet publish src/DcsFm1.App -c Release -r win-x64 --self-contained true -p:Version=$Version -p:DebugType=none -o release/app
if ($LASTEXITCODE) { throw "publish failed" }
Copy-Item ../LICENSE release/app/LICENSE.txt
Copy-Item README.md release/app/README.md
Compress-Archive release/app/* "release/DCS-FM1-Mapper-$Version-portable.zip"
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 not found" }
& $iscc /Qp "/DVersion=$Version" installer.iss
if ($LASTEXITCODE) { throw "installer failed" }
