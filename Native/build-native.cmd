@echo off
rem Build native user-mode stealth components: AppInit.dll, AppInitTest.exe, AppInitProbe.exe, GhostStager.exe
setlocal
set ROOT=%~dp0..
call "D:\Microsoft Visual Studio\18\Enterprise\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
if errorlevel 1 (
  echo vcvars64 failed
  exit /b 1
)

pushd "%ROOT%\Native\AppInit"
cl /nologo /O2 /GS /W3 /EHsc AppInit.cpp /Fe:AppInit.dll /link /DLL /NOLOGO /IMPLIB:AppInit.lib /OUT:AppInit.dll user32.lib
if errorlevel 1 ( popd & exit /b 1 )
cl /nologo /O2 /GS /W3 /EHsc AppInitTest.cpp /Fe:AppInitTest.exe /link /SUBSYSTEM:CONSOLE /NOLOGO /OUT:AppInitTest.exe ntdll.lib
if errorlevel 1 ( popd & exit /b 1 )
cl /nologo /O2 /GS /W3 /EHsc AppInitProbe.cpp /Fe:AppInitProbe.exe /link /SUBSYSTEM:CONSOLE /NOLOGO /OUT:AppInitProbe.exe ntdll.lib user32.lib
if errorlevel 1 ( popd & exit /b 1 )
popd

pushd "%ROOT%\Native\GhostStager"
cl /nologo /O2 /GS /W3 /EHsc GhostStager.cpp /Fe:GhostStager.exe /link /SUBSYSTEM:WINDOWS /NOLOGO /OUT:GhostStager.exe ntdll.lib bcrypt.lib user32.lib shell32.lib
if errorlevel 1 ( popd & exit /b 1 )
popd

exit /b 0
