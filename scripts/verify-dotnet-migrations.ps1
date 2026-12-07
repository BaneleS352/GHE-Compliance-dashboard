# Migration-stream verification against real PostgreSQL (Phase 2 evidence).
# Applies the 30 frozen scripts in filename order with per-script
# transactions and a runner-shaped _prisma_migrations ledger, then verifies
# the catalog. Credentials come from the root .env and are never printed.
$ErrorActionPreference = "Stop"

$bin = "C:\Program Files\PostgreSQL\18\bin"
if (-not (Test-Path "$bin\psql.exe")) { throw "psql.exe not found" }

$envFile = if (Test-Path ".env") { ".env" } else { ".env.example" }
$raw = ((Get-Content $envFile | Select-String '^DATABASE_URL=').Line) -replace '^DATABASE_URL=','' -replace '"',''
$uri = [Uri]$raw
$user = [Uri]::UnescapeDataString($uri.UserInfo.Split(':')[0])
$env:PGPASSWORD = [Uri]::UnescapeDataString($uri.UserInfo.Split(':')[1])
$commonPsqlArgs = @("-X", "-q", "-h", $uri.Host, "-p", $uri.Port, "-U", $user)
$dbToolArgs = @("-h", $uri.Host, "-p", $uri.Port, "-U", $user)

$freshDb = "ghe_dotnet_migration_fresh"

# Recreate the disposable target database.
& "$bin\dropdb.exe" @dbToolArgs --if-exists --force $freshDb 2>$null
& "$bin\createdb.exe" @dbToolArgs $freshDb
if ($LASTEXITCODE -ne 0) { throw "createdb failed (no CREATEDB privilege?)" }
Write-Output "created disposable database $freshDb"

# Runner-shaped ledger DDL (matches PostgresMigrationRunner.EnsureLedgerAsync).
$ledgerDdl = @"
CREATE TABLE IF NOT EXISTS public."_prisma_migrations" (
    "id" VARCHAR(36) NOT NULL PRIMARY KEY,
    "checksum" VARCHAR(64) NOT NULL,
    "finished_at" TIMESTAMPTZ,
    "migration_name" VARCHAR(255) NOT NULL,
    "logs" TEXT,
    "rolled_back_at" TIMESTAMPTZ,
    "started_at" TIMESTAMPTZ NOT NULL DEFAULT now(),
    "applied_steps_count" INTEGER NOT NULL DEFAULT 0
);
"@

$migrations = Get-ChildItem "Backend\Database\Migrations" -Filter "*.sql" | Sort-Object Name
Write-Output "applying $($migrations.Count) migration scripts in filename order..."

$applied = 0
foreach ($migration in $migrations) {
    $name = $migration.BaseName
    $checksum = ((Get-FileHash $migration.FullName -Algorithm SHA256).Hash).ToLowerInvariant()
    $id = [guid]::NewGuid().ToString()

    $combined = Join-Path $env:TEMP ("ghe_" + ($name -replace '[^a-z0-9_]', '_') + ".sql")
    @"
$ledgerDdl
INSERT INTO public."_prisma_migrations" ("id", "checksum", "migration_name", "applied_steps_count")
VALUES ('$id', '$checksum', '$name', 0);
$($migration | Get-Content -Raw)
UPDATE public."_prisma_migrations" SET "finished_at" = clock_timestamp() WHERE "id" = '$id';
"@ | Set-Content $combined -Encoding UTF8

    & "$bin\psql.exe" @commonPsqlArgs -d $freshDb -v ON_ERROR_STOP=1 -1 -f $combined 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Output "FAILED at migration: $name"
        & "$bin\psql.exe" @commonPsqlArgs -d $freshDb -v ON_ERROR_STOP=1 -1 -f $combined 2>&1 | Select-Object -First 6
        throw "migration stream failed at $name"
    }
    $applied++
    Remove-Item $combined -ErrorAction SilentlyContinue
}
Write-Output "applied $applied scripts successfully (ledger updated in each transaction)"

# Catalog verification.
$queries = [ordered]@{
    "ledger rows finished" = 'SELECT COUNT(*) FROM public."_prisma_migrations" WHERE "finished_at" IS NOT NULL AND "rolled_back_at" IS NULL;'
    "latest migration recorded" = 'SELECT COUNT(*) FROM public."_prisma_migrations" WHERE "migration_name" = ''0026_remove_local_phone_auth'' AND "finished_at" IS NOT NULL;'
    "core tables" = 'SELECT COUNT(*) FROM (SELECT to_regclass(t.reg) FROM (VALUES (''public."User"''),(''public."Declaration"''),(''public."EmailOutbox"''),(''public."AttachmentCleanupOutbox"''),(''public."WorkflowInstanceStep"''),(''public."DeclarationAuditEvent"''),(''public."SystemConfig"''),(''public."ApprovalOption"'')) AS t(reg) WHERE to_regclass(t.reg) IS NOT NULL) s;'
    "reporting views" = 'SELECT COUNT(*) FROM (SELECT to_regclass(t.reg) FROM (VALUES (''public.v_declaration_status_summary''),(''public.v_declarations_monthly''),(''public.v_declaration_type_breakdown''),(''public.v_workflow_current_step''),(''public.v_workflow_step_sla''),(''public.v_counterparty_concentration''),(''public.v_high_value_declarations'')) AS t(reg) WHERE to_regclass(t.reg) IS NOT NULL) s;'
    "audit trigger function" = 'SELECT COUNT(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname=''public'' AND p.proname=''reject_declaration_audit_mutation'';'
    "email enqueue procedure" = 'SELECT COUNT(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname=''public'' AND p.proname=''enqueue_email_notification'';'
}

foreach ($entry in $queries.GetEnumerator()) {
    $value = & "$bin\psql.exe" @commonPsqlArgs -d $freshDb -t -A -c $entry.Value
    Write-Output ("{0}: {1}" -f $entry.Key, $value)
}

# Read-only parity check on the existing development database ledger.
$devLedgerSql = 'SELECT COUNT(*) FROM public."_prisma_migrations" WHERE "finished_at" IS NOT NULL AND "rolled_back_at" IS NULL;'
$devLedger = & "$bin\psql.exe" @commonPsqlArgs -d $uri.AbsolutePath.TrimStart('/') -t -A -c $devLedgerSql 2>&1
Write-Output "dev database (ghe_compliance) finished ledger rows: $devLedger"

