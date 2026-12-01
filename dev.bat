@echo off
setlocal

cd /d "%~dp0"

set "DUMMY_USERS_ENABLED=false"
findstr /B /C:"VITE_ENABLE_DUMMY_USERS=true" "Enterprise Compliance Platform\.env.local" >nul 2>nul
if not errorlevel 1 set "DUMMY_USERS_ENABLED=true"
set "EMAIL_DELIVERY_ENABLED_LOCAL=false"
findstr /R /I /C:"^EMAIL_DELIVERY_ENABLED=.*true" "NodejsBackend\.env" >nul 2>nul
if not errorlevel 1 set "EMAIL_DELIVERY_ENABLED_LOCAL=true"

:: Use this checkout's env files instead of stale app values inherited
:: from the shell that launched the batch file. `set "NAME="` removes a var.
for %%V in (DATABASE_URL OIDC_AUTHORITY OIDC_ISSUER OIDC_AUDIENCE OIDC_ALLOWED_CLIENT_IDS OIDC_REQUIRED_SCOPE CORS_ORIGIN PORT NODE_ENV SEED_ON_BOOT GHE_ALLOW_PROD_SEED GHE_TEST_IDENTITY_SEED LOCAL_AUTH_ENABLED EMAIL_DELIVERY_ENABLED SMTP_HOST SMTP_PORT SMTP_SECURE SMTP_USER SMTP_PASS SMTP_FROM) do set "%%V="
for %%V in (VITE_ENABLE_DUMMY_USERS VITE_ENTRA_AUTHORITY VITE_ENTRA_CLIENT_ID VITE_ENTRA_API_SCOPE VITE_ENTRA_REDIRECT_URI E2E_API_URL E2E_JWKS_URL NODE_TLS_REJECT_UNAUTHORIZED ENTRA_GRAPH_ACCESS_TOKEN) do set "%%V="
for %%V in (STAFF_API_ENDPOINT STAFF_API_ALLOWED_HOSTS AUTH_TOKEN AUTH_TOKEN_HEADER AUTH_TOKEN_SCHEME STAFF_PROFILE_SYNC_ENABLED STAFF_BRANCH_ORG_MAP) do set "%%V="
for %%V in (AZURITE_CONNECTION_STRING AZURITE_CONTAINER EMAIL_DELIVERY_ENABLED SMTP_HOST SMTP_PORT SMTP_SECURE SMTP_USER SMTP_PASS SMTP_FROM EMAIL_WORKER_POLL_INTERVAL_MS EMAIL_WORKER_BATCH_SIZE EMAIL_WORKER_LOCK_TIMEOUT_MS) do set "%%V="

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

node -e "if (Number(process.versions.node.split('.')[0]) < 22) process.exit(1)" >nul 2>nul
if errorlevel 1 (
    echo.
    echo ERROR: This local setup requires Node.js 22 or later for Azurite.
    echo Install Node.js 22 LTS or later, then run dev.bat again.
    pause
    exit /b 1
)

where npm >nul 2>nul
if errorlevel 1 (
    echo.
    echo ERROR: npm was not found. Reinstall Node.js 22 or later with npm enabled.
    pause
    exit /b 1
)

:: ── Backend setup ──────────────────────────────────────────────────
echo.
echo [1/6] Installing backend dependencies (first run only)...
cd NodejsBackend

if not exist node_modules\prisma\build\index.js (
    call npm install
    if errorlevel 1 (
        echo.
        echo ERROR: Backend setup could not download its required files.
        echo Check your internet connection and run dev.bat again.
        pause
        exit /b 1
    )
)

echo.
echo [2/6] Setting up backend settings (if missing)...

if not exist .env (
    copy .env.example .env >nul
    echo   Created .env from .env.example
)

findstr /B /C:"DATABASE_URL=" .env >nul
if errorlevel 1 (
    echo.
    echo ERROR: The database address in NodejsBackend\.env is not configured.
    echo Restore the default DATABASE_URL from .env.example, then try again.
    pause
    exit /b 1
)

echo.
echo [3/6] Starting the local Azurite attachment emulator...
powershell -NoProfile -Command "if (Test-NetConnection -ComputerName 127.0.0.1 -Port 10000 -InformationLevel Quiet) { exit 0 } else { exit 1 }" >nul 2>nul
if errorlevel 1 (
    start "Azurite" cmd /k "cd /d "%~dp0NodejsBackend" && npm run attachments:dev"
    powershell -NoProfile -Command "$ready = $false; for ($i = 0; $i -lt 30; $i++) { if (Test-NetConnection -ComputerName 127.0.0.1 -Port 10000 -InformationLevel Quiet) { $ready = $true; break }; Start-Sleep -Seconds 1 }; if ($ready) { exit 0 } else { exit 1 }" >nul 2>nul
    if errorlevel 1 (
        echo.
        echo ERROR: Azurite did not start on 127.0.0.1:10000.
        echo Check the Azurite window for errors, then run dev.bat again.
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
    start "OIDC Test Provider" cmd /k "cd /d "%~dp0NodejsBackend" && npm run test:provider"
    powershell -NoProfile -Command "$ready = $false; for ($i = 0; $i -lt 30; $i++) { if (Test-NetConnection -ComputerName 127.0.0.1 -Port 55439 -InformationLevel Quiet) { $ready = $true; break }; Start-Sleep -Seconds 1 }; if ($ready) { exit 0 } else { exit 1 }" >nul 2>nul
    if errorlevel 1 (
        echo.
        echo ERROR: The dummy-user OIDC provider did not start on 127.0.0.1:55439.
        pause
        exit /b 1
    )
    set "OIDC_AUTHORITY=http://127.0.0.1:55439"
    set "OIDC_ISSUER=http://127.0.0.1:55439"
    set "OIDC_AUDIENCE=ghe-test-api-audience"
    set "OIDC_ALLOWED_CLIENT_IDS=test-spa-client-id"
    set "OIDC_REQUIRED_SCOPE=access_as_user"
    set "GHE_TEST_IDENTITY_SEED=true"
    set "SEED_ON_BOOT=true"
    echo Dummy-user mode enabled; backend will use the local OpenID provider.
)

echo.
echo [4/6] Checking PostgreSQL and preparing the database...
set "NODE_ENV=development"
call npm run db:pg:up
if errorlevel 1 (
    echo.
    echo ERROR: Database setup could not finish, so the dashboard was not started.
    echo Make sure the PostgreSQL server in NodejsBackend\.env is running and
    echo that its address and login details are correct.
    echo If the message mentions EPERM or a file in use, close any other
    echo GHE dashboard or Node.js windows, then run dev.bat again.
    echo For other errors, share this window with your support person.
    pause
    exit /b 1
)

if /I "%EMAIL_DELIVERY_ENABLED_LOCAL%"=="true" (
    echo.
    echo Starting the durable email notification worker...
    start "GHE Email Worker" cmd /k "cd /d "%~dp0NodejsBackend" && npm run email:worker"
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

start "Backend" cmd /k "cd /d "%~dp0NodejsBackend" && npx tsx src/index.ts"

start "Frontend" cmd /k "cd /d "%~dp0Enterprise Compliance Platform" && npx vite"

echo.
echo ==========================================================
echo   Backend : http://localhost:3001
echo   Frontend: http://localhost:5173
echo   Sign-in: Microsoft Entra ID from NodejsBackend\.env and Enterprise Compliance Platform\.env.local
echo ==========================================================
echo.
echo Close the Backend and Frontend windows to stop the servers.
echo Close the Azurite window or press Ctrl+C there to stop local storage.
echo.

endlocal
