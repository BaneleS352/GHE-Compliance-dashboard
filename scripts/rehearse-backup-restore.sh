#!/usr/bin/env bash
# Backup/restore rehearsal for the ASP.NET migration stream.
#
# Dumps a migrated source database with pg_dump, restores it into a disposable
# target, and compares the catalog plus the migration ledger. A deployment
# backup is only useful if the restored database is schema- and ledger-complete;
# this script proves that on disposable databases (never production).
#
# Usage:
#   rehearse-backup-restore.sh <source-url> <target-url>
#
# Both URLs must be postgres(ql):// URLs. The target database is dropped and
# recreated (requires CREATEDB). Exit code 0 means the restore matched.
set -euo pipefail

if [ "$#" -ne 2 ]; then
  echo "usage: $0 <source-url> <target-url>" >&2
  exit 2
fi

source_url="$1"
target_url="$2"
target_db="$(printf '%s' "$target_url" | sed -E 's#^.*/([^/?]+).*$#\1#')"
source_db="$(printf '%s' "$source_url" | sed -E 's#^.*/([^/?]+).*$#\1#')"
maintenance_url="$(printf '%s' "$target_url" | sed -E "s#/${target_db}([?].*)?\$#/postgres#")"

# Target protection: never drop the source database or a cluster template.
if [ "$target_db" = "$source_db" ]; then
  echo "::error::restore-target-equals-source target=${target_db}"
  exit 2
fi
case "$target_db" in
  postgres|template0|template1)
    echo "::error::restore-target-not-disposable target=${target_db}"
    exit 2
    ;;
esac

if [ -n "${REHEARSAL_DUMP_FILE:-}" ]; then
  # Failure-injection only (CI proves corrupt dumps are rejected).
  dump_file="$REHEARSAL_DUMP_FILE"
  cleanup_dump=0
  echo "[INFO] Using the provided dump file (failure-injection mode)."
else
  dump_file="$(mktemp "${TMPDIR:-/tmp}/ghe-restore-XXXXXX.dump")"
  cleanup_dump=1
fi
trap 'if [ "${cleanup_dump:-1}" = "1" ]; then rm -f "$dump_file"; fi' EXIT
trap 'echo "::error::restore-rehearsal-failed at line ${LINENO}"' ERR

echo "[INFO] PostgreSQL client $(pg_dump --version | awk '{print $NF}'), server $(psql "$source_url" -Atqc 'SHOW server_version;')."
if [ "${cleanup_dump}" = "1" ]; then
  echo "[INFO] Dumping the source database."
  pg_dump "$source_url" --format=custom --no-owner --no-privileges --file="$dump_file"
fi

echo "[INFO] Recreating the disposable target database ${target_db}."
psql "$maintenance_url" -v ON_ERROR_STOP=1 -q \
  -c "DROP DATABASE IF EXISTS \"${target_db}\" WITH (FORCE);" \
  -c "CREATE DATABASE \"${target_db}\";"

echo "[INFO] Restoring into the target database."
# A newer pg_dump client emits settings the older server may not know
# (PostgreSQL 17 adds `SET transaction_timeout = 0;`, rejected by 16).
# Stream the SQL through a filter and let psql stop on the first real error.
pg_restore --no-owner --no-privileges --file=- "$dump_file" \
  | sed -E '/^SET transaction_timeout/d' \
  | psql "$target_url" -v ON_ERROR_STOP=1 -q

compare() {
  local description="$1"
  local query="$2"
  local source_value target_value
  if ! source_value="$(psql "$source_url" -v ON_ERROR_STOP=1 -Atqc "$query")"; then
    echo "::error::restore-compare-query-failed source ${description}"
    return 1
  fi
  if ! target_value="$(psql "$target_url" -v ON_ERROR_STOP=1 -Atqc "$query")"; then
    echo "::error::restore-compare-query-failed restored ${description}"
    return 1
  fi
  if [ "$source_value" != "$target_value" ]; then
    echo "::error::restore-mismatch ${description}: source=[${source_value}] restored=[${target_value}]"
    return 1
  fi
  echo "[INFO] ${description}: ${source_value}"
}

echo "[INFO] Comparing source and restored catalog/ledger."
failures=0
compare "applied ledger rows" "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"finished_at\" IS NOT NULL AND \"rolled_back_at\" IS NULL" || failures=$((failures + 1))
compare "unresolved ledger attempts" "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"finished_at\" IS NULL AND \"rolled_back_at\" IS NULL" || failures=$((failures + 1))
compare "public tables" "SELECT COUNT(*) FROM pg_catalog.pg_tables WHERE schemaname = 'public'" || failures=$((failures + 1))
compare "public views" "SELECT COUNT(*) FROM pg_catalog.pg_views WHERE schemaname = 'public'" || failures=$((failures + 1))
compare "public functions" "SELECT COUNT(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public'" || failures=$((failures + 1))
compare "public triggers" "SELECT COUNT(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND NOT t.tgisinternal" || failures=$((failures + 1))
compare "check constraints" "SELECT COUNT(*) FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_namespace n ON n.oid = con.connamespace WHERE n.nspname = 'public' AND con.contype = 'c'" || failures=$((failures + 1))
compare "foreign keys" "SELECT COUNT(*) FROM pg_catalog.pg_constraint con JOIN pg_catalog.pg_namespace n ON n.oid = con.connamespace WHERE n.nspname = 'public' AND con.contype = 'f'" || failures=$((failures + 1))
compare "indexes" "SELECT COUNT(*) FROM pg_catalog.pg_indexes WHERE schemaname = 'public'" || failures=$((failures + 1))

if [ "$failures" -ne 0 ]; then
  echo "[FAIL] ${failures} restore comparison(s) failed."
  exit 1
fi

echo "[PASS] Restored database matches the source catalog and ledger."
