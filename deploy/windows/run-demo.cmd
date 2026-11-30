@echo off
setlocal
rem LineGuard MES API — local demo on Windows (SQLite file DB, no PostgreSQL needed).
rem Data is stored next to this script in lineguard-demo.db. Delete that file to reset the demo.
cd /d "%~dp0"

if not exist demo-secret.txt (
  powershell -NoProfile -Command "$b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b) | Set-Content -NoNewline demo-secret.txt"
)
set /p Jwt__SigningKey=<demo-secret.txt

if "%LINEGUARD_DEMO_PASSWORD%"=="" (
  set /p LINEGUARD_DEMO_PASSWORD=Demo password for ADM001/PM001/SPV001/OPR001/OPR002/QC001 (min 10 chars, used only on first start^): 
)

set ASPNETCORE_ENVIRONMENT=Development
set ASPNETCORE_URLS=http://localhost:5080
set Seed__DemoPassword=%LINEGUARD_DEMO_PASSWORD%
set ConnectionStrings__LineGuard=Data Source=%~dp0lineguard-demo.db
set DataProtection__KeysPath=%~dp0keys

echo.
echo LineGuard API demo running at http://localhost:5080  (Swagger: http://localhost:5080/swagger)
echo Start "LineGuard MES (local demo)" lineguard_mes.exe and sign in. Press Ctrl+C to stop.
echo.
LineGuard.Api.exe
