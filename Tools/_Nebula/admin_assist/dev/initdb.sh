#!/bin/sh
set -e

run() { psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" "$@"; }

run -f /aa/fixtures/game_schema.sql
run -v ro_password=local_ro -v rw_password=local_rw -v game_role="$POSTGRES_USER" -f /aa/ops/admin_assist.sql
