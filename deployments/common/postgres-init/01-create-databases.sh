#!/bin/sh
set -eu

: "${OPENPARROT_ROUTE_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_SESSION_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_SETTINGS_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_IDENTITY_POSTGRES_PASSWORD:?required}"

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  --set=route_password="$OPENPARROT_ROUTE_POSTGRES_PASSWORD" \
  --set=session_password="$OPENPARROT_SESSION_POSTGRES_PASSWORD" \
  --set=settings_password="$OPENPARROT_SETTINGS_POSTGRES_PASSWORD" \
  --set=identity_password="$OPENPARROT_IDENTITY_POSTGRES_PASSWORD" <<'SQL'
SELECT format('CREATE ROLE openparrot_route LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'route_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'openparrot_route') \gexec
SELECT format('CREATE ROLE openparrot_session LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'session_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'openparrot_session') \gexec
SELECT format('CREATE ROLE openparrot_settings LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'settings_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'openparrot_settings') \gexec
SELECT format('CREATE ROLE openparrot_identity LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'identity_password')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'openparrot_identity') \gexec
ALTER ROLE openparrot_route NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER ROLE openparrot_session NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER ROLE openparrot_settings NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER ROLE openparrot_identity NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;

SELECT 'CREATE DATABASE openparrot_route OWNER openparrot_route' WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'openparrot_route') \gexec
SELECT 'CREATE DATABASE openparrot_session OWNER openparrot_session' WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'openparrot_session') \gexec
SELECT 'CREATE DATABASE openparrot_settings OWNER openparrot_settings' WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'openparrot_settings') \gexec
SELECT 'CREATE DATABASE openparrot_identity OWNER openparrot_identity' WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'openparrot_identity') \gexec

REVOKE ALL ON DATABASE openparrot_route FROM PUBLIC;
REVOKE ALL ON DATABASE openparrot_session FROM PUBLIC;
REVOKE ALL ON DATABASE openparrot_settings FROM PUBLIC;
REVOKE ALL ON DATABASE openparrot_identity FROM PUBLIC;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_route TO openparrot_route;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_session TO openparrot_session;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_settings TO openparrot_settings;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_identity TO openparrot_identity;
SQL
