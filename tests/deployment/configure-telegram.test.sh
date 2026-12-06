#!/usr/bin/env bash
# Isolated fixture-only checks; never load real deployment or User Secrets values.
set -euo pipefail
scratch="$(mktemp -d)"
fixture_root="$scratch/private"
fixture_environment="$scratch/service.env"
export fixture_root
sed -e "s|private_root=/var/lib/sinhala-news/telegram|private_root=$fixture_root|" \
    -e "s|environment_file=/etc/sinhala-news/sinhala-news.env|environment_file=$fixture_environment|" \
    -e "s|mktemp /etc/sinhala-news/sinhala-news.env.XXXXXX|mktemp $scratch/service.env.XXXXXX|" \
    deploy/configure-telegram.sh > "$scratch/configure.sh"

# Ownership needs a real service user in production; sandbox this command only for fixture tests.
install() {
  for argument in "$@"; do
    if [[ "$argument" == "$fixture_root" || "$argument" == "$fixture_root/media" ]]; then mkdir -p -- "$argument"; fi
  done
}
chown() { :; }
export -f install chown

printf 'PublicBaseUrl=https://fixture.invalid\nConnectionStrings__DefaultConnection=fixture-only\nTelegram__Enabled=false\nTelegram__MaxImagePixels=20000000\n' > "$fixture_environment"
fixture_input() {
  printf '%s\n' '12345' '00000000000000000000000000000000' '+10000000000' "$1"
}
first_session="$(printf 'fixture-session-first' | base64 | tr -d '\n')"
second_session="$(printf 'fixture-session-second' | base64 | tr -d '\n')"
fixture_input "$first_session" | bash "$scratch/configure.sh" > /dev/null
grep -q '^PublicBaseUrl=https://fixture.invalid$' "$fixture_environment"
grep -q '^ConnectionStrings__DefaultConnection=fixture-only$' "$fixture_environment"
grep -q '^Telegram__MaxImagePixels=20000000$' "$fixture_environment"
grep -q '^Telegram__Enabled=true$' "$fixture_environment"
grep -q '^Telegram__EnableAutomaticPublishing=false$' "$fixture_environment"
test "$(grep -c '^Telegram__ApiId=' "$fixture_environment")" -eq 1
test "$(cat "$fixture_root/session.dat")" = 'fixture-session-first'
fixture_input "$second_session" | bash "$scratch/configure.sh" > /dev/null
test "$(cat "$fixture_root/session.dat")" = 'fixture-session-first'
test "$(grep -c '^Telegram__ApiId=' "$fixture_environment")" -eq 1
cp "$fixture_environment" "$scratch/before-invalid.env"
if printf '%s\n' '12345' 'invalid-fixture-hash' '+10000000000' "$first_session" | bash "$scratch/configure.sh" > /dev/null 2>&1; then
  echo 'Invalid configuration unexpectedly succeeded.' >&2
  exit 1
fi
cmp -s "$fixture_environment" "$scratch/before-invalid.env"
echo 'Deployment fixture checks passed: settings preserved, auto-publish disabled, sessions not overwritten, invalid input rejected.'
