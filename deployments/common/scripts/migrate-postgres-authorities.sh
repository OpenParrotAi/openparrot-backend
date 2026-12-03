#!/bin/sh
set -eu

: "${POSTGRES_USER:?required}"
: "${POSTGRES_DB:?required}"
: "${OPENPARROT_ROUTE_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_SESSION_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_SETTINGS_POSTGRES_PASSWORD:?required}"
: "${OPENPARROT_IDENTITY_POSTGRES_PASSWORD:?required}"

psql_admin() {
  database=$1
  shift
  psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$database" "$@"
}

psql_admin "$POSTGRES_DB" \
  --set=route_password="$OPENPARROT_ROUTE_POSTGRES_PASSWORD" \
  --set=session_password="$OPENPARROT_SESSION_POSTGRES_PASSWORD" \
  --set=settings_password="$OPENPARROT_SETTINGS_POSTGRES_PASSWORD" \
  --set=identity_password="$OPENPARROT_IDENTITY_POSTGRES_PASSWORD" <<'SQL'
SELECT format('CREATE ROLE openparrot_route LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'route_password') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname='openparrot_route') \gexec
SELECT format('CREATE ROLE openparrot_session LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'session_password') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname='openparrot_session') \gexec
SELECT format('CREATE ROLE openparrot_settings LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'settings_password') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname='openparrot_settings') \gexec
SELECT format('CREATE ROLE openparrot_identity LOGIN PASSWORD %L NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION', :'identity_password') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname='openparrot_identity') \gexec
SELECT format('ALTER ROLE openparrot_route PASSWORD %L', :'route_password') \gexec
SELECT format('ALTER ROLE openparrot_session PASSWORD %L', :'session_password') \gexec
SELECT format('ALTER ROLE openparrot_settings PASSWORD %L', :'settings_password') \gexec
SELECT format('ALTER ROLE openparrot_identity PASSWORD %L', :'identity_password') \gexec
ALTER ROLE openparrot_route NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER ROLE openparrot_session NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER ROLE openparrot_settings NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER ROLE openparrot_identity NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION;
ALTER DATABASE openparrot_route OWNER TO openparrot_route;
ALTER DATABASE openparrot_session OWNER TO openparrot_session;
ALTER DATABASE openparrot_settings OWNER TO openparrot_settings;
ALTER DATABASE openparrot_identity OWNER TO openparrot_identity;
REVOKE ALL ON DATABASE openparrot_route FROM PUBLIC;
REVOKE ALL ON DATABASE openparrot_session FROM PUBLIC;
REVOKE ALL ON DATABASE openparrot_settings FROM PUBLIC;
REVOKE ALL ON DATABASE openparrot_identity FROM PUBLIC;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_route TO openparrot_route;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_session TO openparrot_session;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_settings TO openparrot_settings;
GRANT CONNECT, TEMPORARY ON DATABASE openparrot_identity TO openparrot_identity;
SQL

for pair in \
  openparrot_route:openparrot_route \
  openparrot_session:openparrot_session \
  openparrot_settings:openparrot_settings \
  openparrot_identity:openparrot_identity
do
  database=${pair%%:*}
  role=${pair#*:}
  psql_admin "$database" --set=old_owner="$POSTGRES_USER" --set=new_owner="$role" <<'SQL'
SELECT format('REASSIGN OWNED BY %I TO %I', :'old_owner', :'new_owner') \gexec
SELECT format('ALTER SCHEMA public OWNER TO %I', :'new_owner') \gexec
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
SQL
done

if psql_admin "$POSTGRES_DB" --tuples-only --no-align --command \
  "SELECT rolname FROM pg_roles WHERE rolname IN ('openparrot_route','openparrot_session','openparrot_settings','openparrot_identity') AND (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolinherit)" | grep -q .; then
  echo "an application role retains elevated PostgreSQL privileges" >&2
  exit 1
fi

roles='openparrot_route openparrot_session openparrot_settings openparrot_identity'
for role in $roles; do
  own_database=${role}
  for database in openparrot_route openparrot_session openparrot_settings openparrot_identity; do
    [ "$database" = "$own_database" ] && continue
    if psql_admin "$POSTGRES_DB" --tuples-only --no-align --command "SELECT has_database_privilege('$role', '$database', 'CONNECT')" | grep -qx t; then
      echo "$role unexpectedly has CONNECT on $database" >&2
      exit 1
    fi
  done
done
