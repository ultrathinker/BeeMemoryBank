#!/bin/bash
# The full node's container entrypoint (docker-entrypoint.sh) on its own, without Docker: real files, links and permissions of the user
# running this, and stand-ins for what only root could do (id, setpriv, chown) and for the two hosts (dotnet). Linux, not as root.
# Nothing is removed: every case leaves its folder in the temporary folder printed at the end.
set -u

[ "$(uname -s)" = Linux ] || { echo "SKIP: Linux only"; exit 0; }
[ "$(command id -u)" != 0 ] || { echo "SKIP: needs an ordinary user (root ignores permissions)"; exit 0; }

repo="$(cd "$(dirname "$0")/../.." && pwd)"
work="$(mktemp -d "${TMPDIR:-/tmp}/bmb-entrypoint.XXXXXXXX")"
me="$(command id -u)"
failed=0

mkdir -p "$work/bin"
cat > "$work/bin/id" <<'STUB'
#!/bin/bash
[ "$1" = -u ] && { echo "${FAKE_UID:-0}"; exit 0; }
exec /usr/bin/id "$@"
STUB
cat > "$work/bin/setpriv" <<'STUB'
#!/bin/bash
[ -n "${FAKE_NO_SETPRIV:-}" ] && exit 1
while [ "${1#--}" != "$1" ]; do shift; done
printf 'as-node: %s %s\n' "$1" "${!#}" >> "$TRACE"
# As in the container, the node's user writes the data folder only; the folders around it are root's (the same account is both here).
if [ "$1" = test ] && [ "$2" = -w ]; then
    case "$3" in "$NODE_WRITES" | "$NODE_WRITES"/*) ;; *) exit 1 ;; esac
fi
# A file the case declares closed to the node's user.
if [ "$1" = test ] && [ "$2" = -r ] && [ "$3" = "${FAKE_CLOSED_FILE:-/nonexistent}" ]; then exit 1; fi
NODE_USER=1 exec "$@"
STUB
cat > "$work/bin/chown" <<'STUB'
#!/bin/bash
printf 'chown: %s\n' "$*" >> "$TRACE"
STUB
cat > "$work/bin/install" <<'STUB'
#!/bin/bash
# install -o UID -g UID -m MODE source target
printf 'install: %s\n' "$*" >> "$TRACE"
cp "$7" "$8" && chmod "$6" "$8"
STUB
cat > "$work/bin/stat" <<'STUB'
#!/bin/bash
# "-c %u": the owner of the data folder as a case wants the system to answer after the handover.
if [ "$2" = %u ] && [ -n "${FAKE_OWNER:-}" ]; then echo "$FAKE_OWNER"; exit 0; fi
exec /usr/bin/stat "$@"
STUB
cat > "$work/bin/dotnet" <<'STUB'
#!/bin/bash
printf 'host: %s node_user=%s key=%s unlock=%s\n' "$(basename "$1")" "${NODE_USER:-0}" "$BMB_INTERNAL_KEY" "${BMB_AUTO_UNLOCK_KEY_FILE:-}" >> "$TRACE"
sleep 1
STUB
chmod +x "$work/bin/"*

# A new case: its own copy of the script with the container's fixed places moved under it.
new_case() {
    name="$1"
    c="$work/$name"
    mkdir -p "$c/app/data" "$c/app/web" "$c/app/api" "$c/run" "$c/shm" "$c/outside"
    sed -e "s#/app/#$c/app/#g" -e "s#/run/bmb#$c/run/bmb#g" -e "s#/dev/shm#$c/shm#g" "$repo/docker-entrypoint.sh" > "$c/entrypoint.sh"
    data="$c/app/data"
    trace="$c/trace"
    : > "$trace"
}

# start [VAR=value ...]
start() {
    env -u BMB_INTERNAL_KEY -u BMB_AUTO_UNLOCK_KEY_FILE PATH="$work/bin:$PATH" TRACE="$trace" NODE_WRITES="$data" BMB_DATA_PATH="$data" APP_UID="$me" "$@" \
        timeout 30 bash "$c/entrypoint.sh" > "$c/out" 2>&1
}

check() { # description, command...
    local what="$1"; shift
    if "$@"; then echo "ok   $name: $what"; else echo "FAIL $name: $what"; failed=1; sed 's/^/     out: /' "$c/out"; sed 's/^/     trace: /' "$trace"; fi
}
as_node_user() { grep -q '^host: BeeMemoryBank.Api.dll node_user=1' "$trace" && grep -q '^host: BeeMemoryBank.Web.dll node_user=1' "$trace"; }
as_root()      { grep -q '^host: BeeMemoryBank.Api.dll node_user=0' "$trace" && grep -q '^host: BeeMemoryBank.Web.dll node_user=0' "$trace"; }
said()         { grep -qF -- "$1" "$c/out"; }
quiet()        { ! grep -q WARNING "$c/out"; }
key_of_run()   { sed -n 's/^host: BeeMemoryBank.Api.dll .* key=\([^ ]*\) .*/\1/p' "$trace"; }
not_traced()   { ! grep -qF -- "$1" "$trace"; }
no_lease_chown() { ! grep -q '^chown:.*\.lease' "$trace"; }
same()         { [ "$1" = "$2" ]; }
not_same()     { [ "$1" != "$2" ]; }
absent()       { [ ! -e "$1" ]; }
present()      { [ -e "$1" ]; }

new_case ordinary
printf db > "$data/beememorybank.db"
start
check "runs as the node's user" as_node_user
check "says nothing is wrong" quiet
check "the key is made by the node's user" grep -q '^as-node: bash .*\.internal-key$' "$trace"
check "the key is used and kept" same "$(key_of_run)" "$(cat "$data/.internal-key")"
check "the key file is owner-only" same "$(/usr/bin/stat -c %a "$data/.internal-key")" 600
check "run-as is written for docker exec" same "$(cat "$c/run/bmb/run-as")" "$me:$me"
first="$(key_of_run)"; : > "$trace"; start
check "the next start uses the same key" same "$(key_of_run)" "$first"

new_case data-folder-elsewhere
data="$c/elsewhere"; mkdir "$data"
start
check "runs as the node's user" as_node_user
check "keeps its key there" same "$(key_of_run)" "$(cat "$data/.internal-key")"
check "and its folders" test -d "$data/temp" -a -d "$data/media"
check "nothing of its own in the default folder" same "$(ls -A "$c/app/data")" ""

new_case unreadable-file-and-dangling-link
printf db > "$data/beememorybank.db"
printf x > "$data/junk"; chmod 000 "$data/junk"
ln -s "$c/outside/nothing" "$data/dangling"
start
check "runs as the node's user" as_node_user
check "what the user owns is made usable again" test -r "$data/junk"
check "nothing is made behind the link" absent "$c/outside/nothing"

new_case closed-folder-and-database
mkdir -p "$data/media/deep"; printf m > "$data/media/deep/a.enc"; printf db > "$data/beememorybank.db"
chmod 000 "$data/media/deep/a.enc" "$data/media/deep" "$data/beememorybank.db"
start
check "runs as the node's user" as_node_user
check "the folder is opened again" test -x "$data/media/deep"
check "the file inside it too" test -r "$data/media/deep/a.enc"
check "the database is writable again" test -w "$data/beememorybank.db"
check "says nothing is wrong" quiet

new_case repair-follows-no-link
printf secret > "$c/outside/kept"; chmod 400 "$c/outside/kept"
ln -s "$c/outside/kept" "$data/link"
start
check "what a link points at keeps its permissions" same "$(/usr/bin/stat -c %a "$c/outside/kept")" 400

new_case database-of-somebody-else
printf db > "$data/beememorybank.db"; chmod 000 "$data/beememorybank.db"
# The handover worked for the folder, not for this file (it stays somebody else's: the repair does not reach it).
start APP_UID=4242 FAKE_OWNER=4242
check "still runs as the node's user" as_node_user
check "names what it cannot use" said "$data/beememorybank.db"

new_case a-file-the-node-does-not-need
printf x > "$data/notes.txt"; chmod 000 "$data/notes.txt"
start APP_UID=4242 FAKE_OWNER=4242
check "runs as the node's user" as_node_user
check "says nothing is wrong" quiet

new_case owner-cannot-be-changed-and-usable
printf db > "$data/beememorybank.db"
start APP_UID=4242
check "runs as the node's user" as_node_user

new_case owner-cannot-be-changed-and-unusable
printf db > "$data/beememorybank.db"; chmod 400 "$data/beememorybank.db"
start APP_UID=4242
check "runs as root, as older images did" as_root
check "says why" said "the node runs as root"
check "tells docker exec to stay root" same "$(cat "$c/run/bmb/run-as")" 0:0

new_case cannot-switch-user
start FAKE_NO_SETPRIV=1
check "runs as root" as_root
check "tells docker exec to stay root" same "$(cat "$c/run/bmb/run-as")" 0:0
check "says why" said "cannot switch to user"

new_case read-only-root-file-system
printf db > "$data/beememorybank.db"
chmod 500 "$c/run"    # nothing can be made where the file for docker exec goes
start
chmod 700 "$c/run"
check "starts all the same, as the node's user" as_node_user

new_case own-container-user
start FAKE_UID=1000
check "runs as it is" as_root
check "changes no owner" not_traced "chown:"
check "keeps its key" same "$(key_of_run)" "$(cat "$data/.internal-key")"

new_case key-is-a-link
printf 'ROOTSECRET' > "$c/outside/secret"; chmod 640 "$c/outside/secret"
ln -s "$c/outside/secret" "$data/.internal-key"
start
check "starts as the node's user" as_node_user
check "does not take the content behind the link" not_same "$(key_of_run)" ROOTSECRET
check "has a key all the same" test -n "$(key_of_run)"
check "leaves the target as it was" same "$(cat "$c/outside/secret") $(/usr/bin/stat -c %a "$c/outside/secret")" "ROOTSECRET 640"
check "says it is a link" said ".internal-key is a link"

new_case key-is-a-dangling-link
ln -s "$c/outside/made" "$data/.internal-key"
start
check "creates nothing behind it" absent "$c/outside/made"
check "says it is a link" said ".internal-key is a link"

new_case key-is-not-a-file
mkfifo "$data/.internal-key"
start
check "does not wait for it" as_node_user
check "says so" said "is not a file"

new_case lease-is-a-link
printf keep > "$c/outside/target"; chmod 640 "$c/outside/target"
ln -s "$c/outside/target" "$data.vault.lease"
ln -s "$c/outside/made" "$data.seal-intent.lease"
start
check "leaves the target as it was" same "$(cat "$c/outside/target")" keep
check "changes no owner through it" no_lease_chown
check "creates nothing behind a dangling one" absent "$c/outside/made"

new_case leases-are-made
start
check "the lock file of a start" present "$data.vault.lease"
check "the lock file of a setup" present "$data.seal-intent.lease"
check "handed over without following" grep -qF "chown: -h $me:$me $data.vault.lease" "$trace"

new_case lock-files-open-to-every-user
: > "$data.vault.lease"; : > "$data.seal-intent.lease"; chmod 666 "$data.vault.lease" "$data.seal-intent.lease"
start
check "leaves them as they are (a read-only root file system takes no change)" no_lease_chown
check "says nothing is wrong" quiet

new_case media-is-a-link
ln -s "$c/outside/made" "$data/media"
start
check "starts" as_node_user
check "creates nothing behind it" absent "$c/outside/made"

new_case data-path-through-a-link
mkdir -p "$c/outside/real"
ln -s "$c/outside/real" "$data/nested"
data="$data/nested/node"
start
check "creates and hands over nothing there as root" not_traced "chown:"
check "does not run as root" as_node_user

new_case unlock-key-closed-to-the-node
mkdir -p "$c/secrets"; printf k > "$c/secrets/unlock"; chmod 400 "$c/secrets/unlock"
start BMB_AUTO_UNLOCK_KEY_FILE="$c/secrets/unlock" FAKE_CLOSED_FILE="$c/secrets/unlock"
copied="$(sed -n 's/^host: BeeMemoryBank.Api.dll .* unlock=//p' "$trace")"
check "the node gets a copy of its own" same "$(cat "$copied" 2>/dev/null)" k
check "not the original" not_same "$copied" "$c/secrets/unlock"
check "with the file's own permissions" same "$(/usr/bin/stat -c %a "$copied")" 400

new_case unlock-key-where-the-node-can-write
printf 'ROOTSECRET' > "$c/outside/secret"
mkdir -p "$data/keys"; ln -s "$c/outside" "$data/keys/dir"
start BMB_AUTO_UNLOCK_KEY_FILE="$data/keys/dir/secret" FAKE_CLOSED_FILE="$data/keys/dir/secret"
check "root copies nothing the node's user could have chosen" not_traced "install:"
check "says it" said "could not be copied"

# Permissions back, so the folders can be cleared by whoever owns them.
chmod -R u+rwX "$work" 2>/dev/null
echo "cases are in $work"
[ "$failed" = 0 ] && echo "ENTRYPOINT TESTS PASSED" || echo "ENTRYPOINT TESTS FAILED"
exit "$failed"
