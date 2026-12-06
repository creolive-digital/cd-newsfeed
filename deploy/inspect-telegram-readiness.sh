#!/usr/bin/env bash
# Read-only production checks. Never print environment files, passwords or session contents.
set -euo pipefail

mapfile -t target < <(python3 - <<'PY'
import pathlib, re
settings = {}
for line in pathlib.Path('/etc/sinhala-news/sinhala-news.env').read_text().splitlines():
    line = line.strip()
    if not line or line.startswith('#') or '=' not in line:
        continue
    key, value = line.split('=', 1)
    settings[key] = value.strip().strip('"').strip("'")
connection = settings.get('ConnectionStrings__DefaultConnection', '')
database = re.search(r'(?:^|;)\s*(?:Database|Initial Catalog)\s*=\s*([^;]+)', connection, re.I)
server = re.search(r'(?:^|;)\s*(?:Server|Data Source)\s*=\s*([^;]+)', connection, re.I)
if not database or not server:
    raise SystemExit('Could not identify the service database safely. No changes made.')
name = database.group(1).strip()
if not re.fullmatch(r'[A-Za-z_][A-Za-z0-9_]{0,127}', name):
    raise SystemExit('Database identifier requires manual review. No changes made.')
print(name)
print(server.group(1).strip())
print('true' if settings.get('Telegram__Enabled', '').lower() == 'true' else 'false')
PY
)
if [[ ${#target[@]} -ne 3 ]]; then
  echo 'Unable to identify the production target; readiness check stopped.' >&2
  exit 1
fi
database="${target[0]}"
container="${SQL_CONTAINER:-creolive-sql2025}"
printf 'Database target: %s on %s (container %s)\n' "$database" "${target[1]}" "$container"
printf 'Telegram currently enabled on server: %s\n' "${target[2]}"
printf 'Service environment files: '
systemctl show sinhala-news.service --property=EnvironmentFiles --value
if systemctl is-active --quiet sinhala-news.service; then echo 'Application service: active'; else echo 'Application service: inactive'; fi
if test -s /var/lib/sinhala-news/telegram/session.dat; then echo 'Persistent Telegram session: present'; else echo 'Persistent Telegram session: absent'; fi
printf 'Current homepage HTTP status: '
curl --silent --output /dev/null --write-out '%{http_code}\n' --max-time 15 http://127.0.0.1:4050/

sa_password="$(docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container" | sed -nE 's/^(MSSQL_SA_PASSWORD|SA_PASSWORD)=(.*)$/\2/p' | sed -n '1p')"
if [[ -z "$sa_password" ]]; then echo 'Database credentials unavailable for read-only inspection.' >&2; exit 1; fi
sqlcmd_path="$(docker exec "$container" sh -c 'command -v sqlcmd || test ! -x /opt/mssql-tools18/bin/sqlcmd || echo /opt/mssql-tools18/bin/sqlcmd')"
if [[ -z "$sqlcmd_path" ]]; then echo 'Database inspection tool unavailable.' >&2; exit 1; fi
query="SET NOCOUNT ON; SELECT DB_NAME() AS VerifiedDatabase; IF OBJECT_ID(N'dbo.__EFMigrationsHistory',N'U') IS NOT NULL SELECT MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId; SELECT CASE WHEN COL_LENGTH(N'dbo.Posts',N'FeedType') IS NULL THEN 0 ELSE 1 END AS TelegramMigrationPresent; IF OBJECT_ID(N'dbo.TelegramChannels',N'U') IS NOT NULL SELECT COUNT(*) AS TelegramChannelCount FROM dbo.TelegramChannels;"
printf '%s\n' "$sa_password" | docker exec -i "$container" sh -c '
  IFS= read -r SQLCMDPASSWORD
  export SQLCMDPASSWORD
  exec "$@"
' sh "$sqlcmd_path" -S localhost -U sa -C -b -d "$database" -Q "$query"
unset sa_password
echo 'Read-only readiness check finished. No database migrations or service restarts performed.'
