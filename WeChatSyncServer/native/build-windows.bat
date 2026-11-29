@echo off
rem 构建 Windows x64 的 wcs_sqlcipher.dll（SQLCipher 4.1.0 + FTS5 + MMFtsTokenizer）。
rem 依赖：
rem   - Visual Studio 2019/2022（vcvars64.bat）
rem   - sqlcipher\sqlite3.c/h（由 Linux 侧 amalgamation 生成）
rem   - WCDB 预编译 OpenSSL 1.1.1（win64）
rem 可用环境变量覆盖：
rem   WCS_VCVARS  vcvars64.bat 路径
rem   WCS_OPENSSL OpenSSL 预编译根目录（含 include 与 windows\win64\libcrypto.lib）

setlocal
set HERE=%~dp0

if "%WCS_VCVARS%"=="" set WCS_VCVARS=D:\Microsoft Visual Studio\18\Enterprise\VC\Auxiliary\Build\vcvars64.bat
if "%WCS_OPENSSL%"=="" set WCS_OPENSSL=D:\AWeflows\wcdb\tools\prebuild\openssl

call "%WCS_VCVARS%" >nul
cd /d "%HERE%"

if not exist "%HERE%dist\win-x64" mkdir "%HERE%dist\win-x64"

cl /nologo /LD /MT /O2 ^
   /DSQLITE_HAS_CODEC /DSQLCIPHER_CRYPTO_OPENSSL ^
   /DSQLITE_ENABLE_FTS5 /DSQLITE_TEMP_STORE=2 /DSQLITE_THREADSAFE=1 ^
   /DSQLITE_API=__declspec(dllexport) /D_CRT_SECURE_NO_WARNINGS ^
   sqlcipher\sqlite3.c mmfts\mm_fts_tokenizer.cpp wcs_sqlcipher.cpp ^
   /I sqlcipher /I mmfts /I "%WCS_OPENSSL%\include" ^
   "%WCS_OPENSSL%\windows\win64\libcrypto.lib" ^
   ws2_32.lib advapi32.lib user32.lib crypt32.lib bcrypt.lib ^
   /link /OUT:dist\win-x64\wcs_sqlcipher.dll
echo EXIT=%ERRORLEVEL%
