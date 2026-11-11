@echo off
rem Single-file build of the Mapper into mapper-cs\dist (uses the .NET 10 runtime installed on the PC: small file).
rem For a copy that runs without .NET installed, add:  --self-contained true  (about 70 MB)
cd /d %~dp0
dotnet publish src\DcsFm1.App\DcsFm1.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
