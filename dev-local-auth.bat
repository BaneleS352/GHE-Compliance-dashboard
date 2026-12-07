@echo off
setlocal
cd /d "%~dp0"

:: Local employee-ID flow against the ASP.NET backend and the .NET fixture
:: services (OIDC test provider, SMTP capture inbox, HTTPS HIS stub).
set "LOCAL_AUTH_ENABLED=true"
set "SMTP_HOST=127.0.0.1"
set "SMTP_PORT=2525"
set "SMTP_FROM=ghe-local@example.test"
set "VITE_ENABLE_LOCAL_AUTH=true"

if not defined GHE_E2E_SMTP_CERT (
    echo.
    echo ERROR: Set GHE_E2E_SMTP_CERT and GHE_E2E_SMTP_KEY to a PEM certificate/key pair
    echo so the SMTP capture inbox and HIS stub can serve TLS.
    pause
    exit /b 1
)

if not exist ".env" (
    copy .env.example .env >nul
    echo Created .env from .env.example. Review its values before continuing.
)
for /f "usebackq eol=# tokens=1,* delims==" %%A in (".env") do set "%%A=%%~B"
if not defined DATABASE_MIGRATION_URL set "DATABASE_MIGRATION_URL=%DATABASE_URL%"

echo.
echo Deploying the database schema (deployment-time migration job)...
pushd Backend
dotnet run --no-build -c Debug -- --migrate
if errorlevel 1 (
    popd
    echo ERROR: Database setup failed. Check DATABASE_URL in the root .env.
    pause
    exit /b 1
)
popd

echo.
echo Seeding the local fixture dataset...
dotnet run --project Tools/GheFixtures -- seed
if errorlevel 1 (
    echo ERROR: Seeding failed. Check DATABASE_URL in the root .env.
    pause
    exit /b 1
)

echo.
echo Starting the local fixture services...
start "Local fixtures (OIDC + SMTP + HIS)" cmd /k "cd /d "%~dp0" && dotnet run --project Tools/GheFixtures -- serve"
powershell -NoProfile -Command "$ready = $false; for ($i = 0; $i -lt 30; $i++) { if (Test-NetConnection -ComputerName 127.0.0.1 -Port 2525 -InformationLevel Quiet) { $ready = $true; break }; Start-Sleep -Seconds 1 }; if ($ready) { exit 0 } else { exit 1 }" >nul 2>nul
if errorlevel 1 (
    echo ERROR: The fixture host did not start on 127.0.0.1:2525.
    pause
    exit /b 1
)

start "Backend" cmd /k "cd /d "%~dp0Backend" && set ASPNETCORE_ENVIRONMENT=Development&& set LOCAL_AUTH_ENABLED=true&& set SMTP_HOST=127.0.0.1&& set SMTP_PORT=2525&& set SMTP_FROM=ghe-local@example.test&& set ASPNETCORE_URLS=http://localhost:3001&& dotnet run --no-build -c Debug"
start "Frontend" cmd /k "cd /d "%~dp0Enterprise Compliance Platform" && set VITE_ENABLE_LOCAL_AUTH=true&& npx vite"

echo.
echo Local employee authentication started against the ASP.NET backend.
echo   Backend : http://localhost:3001
echo   Frontend: http://localhost:5173
echo   Email inbox: http://127.0.0.1:55444/messages
echo.
echo Close the Backend, Frontend, and fixture windows to stop the services.
endlocal
