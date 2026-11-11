@echo off
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d %~dp0
if not exist out mkdir out
cl /nologo /D_CRT_SECURE_NO_WARNINGS /W4 /WX /TC /Fo:out\ /Fe:out\test_switcher.exe test_switcher.c ..\core\switcher.c || exit /b 1
out\test_switcher.exe
