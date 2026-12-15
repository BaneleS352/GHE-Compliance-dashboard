@echo off
setlocal

cd /d "%~dp0"

set "DUMMY_USERS_ENABLED=false"
findstr /B /C:"VITE_ENABLE_DUMMY_USERS=true" "Enterprise Compliance Platform\.env.local" >nul 2>nul
if not errorlevel 1 set "DUMMY_USERS_ENABLED=true"

:: Use this checkout's env files instead of stale app values inherited
:: from the shell that launched the batch file. `set "NAME="` removes a var.
for %%V in (DATABASE_URL DATABASE_MIGRATION_URL OIDC_AUTHORITY OIDC_ISSUER OIDC_AUDIENCE OIDC_ALLOWED_CLIENT_IDS OIDC_REQUIRED_SCOPE CORS_ORIGIN LOCAL_AUTH_ENABLED EMAIL_DELIVERY_ENABLED SMTP_HOST SMTP_PORT SMTP_FROM SMTP_USERNAME SMTP_PASSWORD HIS_BASE_URL HIS_ALLOWED_HOSTS HIS_TOKEN GHE_TEST_IDENTITY_SEED NODE_ENV ASPNETCORE_ENVIRONMENT DOTNET_ENVIRONMENT) do set "%%V="
for %%V in (VITE_ENABLE_DUMMY_USERS VITE_ENTRA_AUTHORITY VITE_ENTRA_CLIENT_ID VITE_ENTRA_API_SCOPE VITE_ENTRA_REDIRECT_URI E2E_API_URL E2E_JWKS_URL E2E_EMAIL_CAPTURE_URL NODE_TLS_REJECT_UNAUTHORIZED ENTRA_GRAPH_ACCESS_TOKEN) do set "%%V="
for %%V in (AZURITE_CONNECTION_STRING AZURITE_CONTAINER) do set "%%V="

:: Use the root settings file shared with Docker Compose. This keeps local API
:: configuration independent of the retiring Node backend directory.
if not exist ".env" (
    copy .env.example .env >nul
    echo Created .env from .env.example. Review its values before continuing.
)
if exist ".env" (
    for /f "usebackq eol=# tokens=1,* delims==" %%A in (".env") do set "%%A=%%~B"
)

:: Local PostgreSQL is commonly non-TLS. Force both host environment names
:: so the migration job and API use Development's local connection policy,
:: regardless of machine/user environment inherited by this batch process.
set "ASPNETCORE_ENVIRONMENT=Development"
set "DOTNET_ENVIRONMENT=Development"

:: The Vite development server should load SPA-only values from .env.local,
:: not inherit Docker build arguments from the shared root .env.
for %%V in (VITE_ENABLE_LOCAL_AUTH VITE_ENABLE_DUMMY_USERS VITE_ENTRA_AUTHORITY VITE_ENTRA_CLIENT_ID VITE_ENTRA_API_SCOPE VITE_ENTRA_REDIRECT_URI) do set "%%V="

:: ── Prerequisite checks ───────────────────────────────────────────
echo Checking requirements...
where node >nul 2>nul
if errorlevel 1 (
    echo.
    echo ERROR: Node.js is not installed or is not on PATH.
    echo Install Node.js 22 or later, restart Windows, then run dev.bat again.
    pause
    exit /b 1
)

where dotnet >nul 2>nul
if errorlevel 1 (
    echo.
    echo ERROR: The .NET SDK was not found. Install .NET 10 from
    echo https://dotnet.microsoft.com/download, then run dev.bat again.
    pause
    exit /b 1
)

:: The SDK chooses the build tools; net10.0 chooses the reference APIs/runtime.
:: SDK 11 can build this repository's net10.0 projects. Require SDK 10+ and
:: avoid Roslyn's named-pipe compiler server in restricted Windows setups.
for /f "tokens=1" %%V in ('dotnet --version') do set "DOTNET_SDK_VERSION=%%V"
for /f "tokens=1 delims=." %%V in ("%DOTNET_SDK_VERSION%") do set "DOTNET_SDK_MAJOR=%%V"
if %DOTNET_SDK_MAJOR% LSS 10 (
    echo.
    echo ERROR: .NET SDK 10 or later is required to build this net10.0 project.
    echo Found SDK %DOTNET_SDK_VERSION%. Install a newer SDK and try again.
    pause
    exit /b 1
)
set "DOTNET_CLI_USE_MSBUILD_SERVER=0"
set "MSBUILDDISABLENODEREUSE=1"

where npm >nul 2>nul
if errorlevel 1 (
    echo.
    echo ERROR: npm was not found. Reinstall Node.js 22 or later with npm enabled.
    pause
    exit /b 1
)

:: ── Backend setup ──────────────────────────────────────────────────
echo.
echo [1/6] Building the ASP.NET backend (first run only)...
cd Backend
dotnet build -c Debug --nologo -m:1 -p:UseSharedCompilation=false
if errorlevel 1 (
    echo.
    echo ERROR: The ASP.NET backend could not build. Review the compiler output
    echo above, fix the reported issue, then run dev.bat again.
    pause
    exit /b 1
)
cd /d "%~dp0"

:: Map the deployment variable names to the ASP.NET service settings.
if defined STAFF_API_ENDPOINT if not defined HIS_BASE_URL set "HIS_BASE_URL=%STAFF_API_ENDPOINT%"
if defined STAFF_API_ALLOWED_HOSTS if not defined HIS_ALLOWED_HOSTS set "HIS_ALLOWED_HOSTS=%STAFF_API_ALLOWED_HOSTS%"
if defined AUTH_TOKEN if not defined HIS_TOKEN set "HIS_TOKEN=%AUTH_TOKEN%"
if defined SMTP_USER if not defined SMTP_USERNAME set "SMTP_USERNAME=%SMTP_USER%"
if defined SMTP_PASS if not defined SMTP_PASSWORD set "SMTP_PASSWORD=%SMTP_PASS%"
:: Local development uses one PostgreSQL credential for both runtime and DDL;
:: production must provision separate least-privilege credentials (plan §Phase 2).
if not defined DATABASE_MIGRATION_URL set "DATABASE_MIGRATION_URL=%DATABASE_URL%"

echo.
echo [2/6] Setting up backend settings (if missing)...

findstr /B /C:"DATABASE_URL=" .env >nul
if errorlevel 1 (
    echo.
    echo ERROR: DATABASE_URL in the root .env is not configured.
    echo Set DATABASE_URL to your local PostgreSQL connection, then try again.
    pause
    exit /b 1
)

echo.
echo [3/6] Starting the local Azurite attachment emulator...
set "AZURITE_DATA_DIR=%LOCALAPPDATA%\GHEComplianceDashboard\Azurite"
if not exist "%AZURITE_DATA_DIR%" mkdir "%AZURITE_DATA_DIR%" >nul 2>nul
powershell -NoProfile -Command "if (Test-NetConnection -ComputerName 127.0.0.1 -Port 10000 -InformationLevel Quiet) { exit 0 } else { exit 1 }" >nul 2>nul
if errorlevel 1 (
    start "Azurite" cmd /k "cd /d "%~dp0" && npx --yes azurite@3.38.0 --location "%AZURITE_DATA_DIR%" --blobHost 127.0.0.1 --blobPort 10000"
    powershell -NoProfile -Command "$ready = $false; for ($i = 0; $i -lt 120; $i++) { if (Test-NetConnection -ComputerName 127.0.0.1 -Port 10000 -InformationLevel Quiet) { $ready = $true; break }; Start-Sleep -Seconds 1 }; if ($ready) { exit 0 } else { exit 1 }" >nul 2>nul
    if errorlevel 1 (
        echo.
        echo ERROR: Azurite did not start on 127.0.0.1:10000.
        echo Check the Azurite window and npm network access, then retry.
        pause
        exit /b 1
    )
) else (
    echo Azurite is already running on 127.0.0.1:10000.
)

echo.
echo Azurite attachment storage is ready.

if /I "%DUMMY_USERS_ENABLED%"=="true" (
    echo.
    echo Starting the local OpenID test provider for dummy users...
    :: Windows may reserve 55412-55511 for Hyper-V; use local ports outside that range.
    set "E2E_JWKS_URL=http://127.0.0.1:55139"
    set "E2E_EMAIL_CAPTURE_URL=http://127.0.0.1:55144"
    start "OIDC Test Provider" cmd /k "cd /d "%~dp0" && dotnet run --project Tools/GheFixtures -- serve"
    powershell -NoProfile -Command "$ready = $false; for ($i = 0; $i -lt 30; $i++) { if (Test-NetConnection -ComputerName 127.0.0.1 -Port 55139 -InformationLevel Quiet) { $ready = $true; break }; Start-Sleep -Seconds 1 }; if ($ready) { exit 0 } else { exit 1 }" >nul 2>nul
    if errorlevel 1 (
        echo.
        echo ERROR: The dummy-user OIDC provider did not start on 127.0.0.1:55139.
        pause
        exit /b 1
    )
    set "OIDC_AUTHORITY=http://127.0.0.1:55139"
    set "OIDC_ISSUER=http://127.0.0.1:55139"
    set "OIDC_AUDIENCE=ghe-test-api-audience"
    set "OIDC_ALLOWED_CLIENT_IDS=test-spa-client-id"
    set "OIDC_REQUIRED_SCOPE=access_as_user"
    echo Dummy-user mode enabled; backend will use the local OpenID provider.
)

echo.
echo [4/6] Deploying the database schema (deployment-time migration job)...
cd Backend
dotnet bin\Debug\net10.0\Backend.dll --migrate
if errorlevel 1 (
    echo.
    echo ERROR: Database setup could not finish, so the dashboard was not started.
    echo Make sure the PostgreSQL server configured in the root .env is running and
    echo that its address and login details are correct.
    echo For other errors, share this window with your support person.
    pause
    exit /b 1
)
cd /d "%~dp0"

if /I "%DUMMY_USERS_ENABLED%"=="true" (
    echo.
    echo Seeding local dummy-user accounts and test identity links...
    set "GHE_TEST_IDENTITY_SEED=true"
    set "NODE_ENV=Development"
    dotnet run --project Tools/GheFixtures -p:UseSharedCompilation=false -- seed
    if errorlevel 1 (
        echo.
        echo ERROR: Dummy-user data could not be seeded in the local database.
        echo Review the sanitized error above and verify DATABASE_URL.
        pause
        exit /b 1
    )
    set "GHE_TEST_IDENTITY_SEED="
)

:: ── Frontend setup ─────────────────────────────────────────────────
cd /d "%~dp0Enterprise Compliance Platform"

echo.
echo [5/6] Installing frontend dependencies (first run only)...

if not exist node_modules\vite\bin\vite.js (
    call npm install
    if errorlevel 1 (
        echo.
        echo ERROR: Frontend setup could not download its required files.
        echo Check your internet connection and run dev.bat again.
        pause
        exit /b 1
    )
)

:: ── Launch servers ─────────────────────────────────────────────────
cd /d "%~dp0"

echo.
echo [6/6] Starting servers...

:: Email delivery and attachment cleanup run inside the ASP.NET process
:: (internal hosted workers; plan §Phase 9 decision).
:: Ignore launchSettings.json here: its http profile binds to 5175 and would
:: override the local 3001 URL advertised to Vite above.
start "Backend" cmd /k "cd /d "%~dp0Backend" && set ASPNETCORE_ENVIRONMENT=Development&& set DOTNET_ENVIRONMENT=Development&& set ASPNETCORE_URLS=http://localhost:3001&& dotnet bin\Debug\net10.0\Backend.dll"

start "Frontend" cmd /k "cd /d "%~dp0Enterprise Compliance Platform" && set GHE_BACKEND_URL=http://localhost:3001&& npx vite"

echo.
echo ==========================================================
echo   Backend : http://localhost:3001
echo   Frontend: http://localhost:5173
echo   Sign-in: Microsoft Entra ID from .env and Enterprise Compliance Platform\.env.local
echo ==========================================================
echo.
echo Close the Backend and Frontend windows to stop the servers.
echo Close the Azurite window or press Ctrl+C there to stop local storage.
echo.

endlocal
