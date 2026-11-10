@echo off
call "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d %~dp0
cl /nologo /W4 /WX /TC /Fo:out\ /Fe:out\test_proto.exe test_proto.c ..\dcs_proto.c || exit /b 1
out\test_proto.exe
