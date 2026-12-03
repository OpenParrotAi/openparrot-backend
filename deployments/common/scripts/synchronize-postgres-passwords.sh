#!/bin/sh
set -eu

: "${POSTGRES_USER:?required}"
: "${POSTGRES_DB:?required}"
: "${OPENPARROT_ROUTE_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_SESSION_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_SETTINGS_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_IDENTITY_POSTGRES_PASSWORD:?required}"

psql --quiet -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  --set=route_password="$OPENPARROT_ROUTE_POSTGRES_PASSWORD" \
  --set=session_password="$OPENPARROT_SESSION_POSTGRES_PASSWORD" \
  --set=settings_password="$OPENPARROT_SETTINGS_POSTGRES_PASSWORD" \
  --set=identity_password="$OPENPARROT_IDENTITY_POSTGRES_PASSWORD" <<'SQL'
BEGIN;
SELECT format('ALTER ROLE openparrot_route PASSWORD %L', :'route_password') \gexec
SELECT format('ALTER ROLE openparrot_session PASSWORD %L', :'session_password') \gexec
SELECT format('ALTER ROLE openparrot_settings PASSWORD %L', :'settings_password') \gexec
SELECT format('ALTER ROLE openparrot_identity PASSWORD %L', :'identity_password') \gexec
COMMIT;
SQL
