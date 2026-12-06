#!/usr/bin/env bash
# Called by the authorized deployment job. Values arrive over SSH from Actions secrets.
set -euo pipefail

# Read the four values from stdin so neither SSH nor sudo receives secret command arguments.
IFS= read -r TELEGRAM_API_ID
IFS= read -r TELEGRAM_API_HASH
IFS= read -r TELEGRAM_PHONE_NUMBER
IFS= read -r TELEGRAM_SESSION_B64

if [[ ! "${TELEGRAM_API_ID:-}" =~ ^[1-9][0-9]+$ ]] ||
   [[ ! "${TELEGRAM_API_HASH:-}" =~ ^[a-fA-F0-9]{32}$ ]] ||
   [[ ! "${TELEGRAM_PHONE_NUMBER:-}" =~ ^\+[1-9][0-9]{6,14}$ ]] ||
   [[ -z "${TELEGRAM_SESSION_B64:-}" ]]; then
  echo 'Telegram deployment secrets are missing or invalid. No credential values were printed.' >&2
  exit 1
fi

private_root=/var/lib/sinhala-news/telegram
environment_file=/etc/sinhala-news/sinhala-news.env
install -d -o sinhala-news -g sinhala-news -m 700 "$private_root" "$private_root/media"
umask 077
environment_tmp="$(mktemp /etc/sinhala-news/sinhala-news.env.XXXXXX)"
session_tmp=''
cleanup() { test -z "$environment_tmp" || rm -f -- "$environment_tmp"; test -z "$session_tmp" || rm -f -- "$session_tmp"; }
trap cleanup EXIT

# Preserve every non-Telegram service setting; replace the managed Telegram configuration atomically.
grep -Ev '^Telegram__(Enabled|ApiId|ApiHash|PhoneNumber|SessionPath|MediaStoragePath|EnableAutomaticPublishing|DefaultSyncIntervalSeconds|InitialFetchLimit|MaxPostsPerSync|RetentionDays)=' "$environment_file" > "$environment_tmp" || test "$?" -eq 1
{
  printf 'Telegram__Enabled=true\nTelegram__ApiId=%s\nTelegram__ApiHash=%s\nTelegram__PhoneNumber=%s\n' "$TELEGRAM_API_ID" "$TELEGRAM_API_HASH" "$TELEGRAM_PHONE_NUMBER"
  printf 'Telegram__SessionPath=%s/session.dat\nTelegram__MediaStoragePath=%s/media\n' "$private_root" "$private_root"
  printf 'Telegram__EnableAutomaticPublishing=false\nTelegram__DefaultSyncIntervalSeconds=60\nTelegram__InitialFetchLimit=20\nTelegram__MaxPostsPerSync=100\nTelegram__RetentionDays=30\n'
} >> "$environment_tmp"
chmod 600 "$environment_tmp"
chown root:root "$environment_tmp"

# Bootstrap once. Future deployments must preserve the newer server-maintained session.
if ! test -s "$private_root/session.dat"; then
  session_tmp="$(mktemp "$private_root/session-bootstrap.XXXXXX")"
  printf '%s' "$TELEGRAM_SESSION_B64" | base64 --decode > "$session_tmp"
  test -s "$session_tmp"
  chmod 600 "$session_tmp"
  chown sinhala-news:sinhala-news "$session_tmp"
  mv -- "$session_tmp" "$private_root/session.dat"
  session_tmp=''
fi
mv -- "$environment_tmp" "$environment_file"
environment_tmp=''
unset TELEGRAM_API_ID TELEGRAM_API_HASH TELEGRAM_PHONE_NUMBER TELEGRAM_SESSION_B64
echo 'Private Telegram configuration installed. Existing sessions preserved. Automatic publishing remains disabled.'
