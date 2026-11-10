@echo off
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
cd /d %~dp0
if not exist out mkdir out
cl /nologo /W3 /TC /I stub /Fo:out\ /Fe:out\test_app.exe test_app.c || exit /b 1
