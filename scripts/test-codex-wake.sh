#!/usr/bin/env bash
set -euo pipefail

if [[ -z "${PARLEY_LIVE_CODEX_SID:-}" ]]; then
    echo 'set PARLEY_LIVE_CODEX_SID to a thread currently loaded by the Codex app-server' >&2
    exit 64
fi

suffix=
for _ in {1..5}; do
    printf -v letter "\\$(printf '%03o' "$((97 + RANDOM % 26))")"
    suffix+=$letter
done
channel="wake-live-$suffix"
test_root=$(mktemp -d "${TMPDIR:-/tmp}/parley-live-wake.XXXXXX")
trap 'rm -rf "$test_root"' EXIT
export PARLEY_HOME="$test_root"

parley join "$channel" --as sender --sid live-wake-sender --wake never >/dev/null
parley join "$channel" --as recipient --sid "$PARLEY_LIVE_CODEX_SID" --wake codex >/dev/null
send_output="$test_root/send.out"
parley send "$channel" --as sender --sid live-wake-sender --to recipient --close \
    -m $'Live Codex app-server delivery test.\nThis second line also belongs in the recipient context.' \
    2>&1 | tee "$send_output"
grep -Fq 'submitted to recipient through Codex app-server' "$send_output"
echo "Parley message submitted on channel $channel. Confirm both lines and the [closed] marker in Codex."
