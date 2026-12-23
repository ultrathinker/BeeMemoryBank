#!/bin/bash
# Full node entrypoint: the Api on 5300 and the Web front on 5301. Both run as children of this script, and whichever exits
# first takes the container down with it, so the restart policy brings back BOTH; `docker stop` reaches both of them (the
# same shape as docker/blind/entrypoint.sh).
set -e

# docker stop sends SIGTERM to this script (PID 1); pass it on so both hosts shut down cleanly (the Api closes its database)
# instead of being SIGKILLed after the stop timeout. The trap goes first: PID 1 has no default SIGTERM handler, so a TERM
# that arrives before the trap is installed is dropped and the container never stops by itself (BMB-185). Until the hosts
# start below, $api and $web are empty and a TERM only sets $stopping, which is passed on once they are running.
stopping=
api=
web=
trap 'stopping=1; kill -TERM "$api" "$web" 2>/dev/null || true' TERM INT

data="${BMB_DATA_PATH:-/app/data}"
data="${data%/}"

# The node runs as the image's unprivileged user ("app", $APP_UID). Older images ran as root, so an existing volume or host folder
# belongs to root: the ownership is handed over here, before the privileges are dropped, at every start (a command run as root in the
# container, or a file copied in from the host, is picked up too). A container started with its own `user:` is left as it is.
#
# That user owns the data folder and can put a link anywhere in it. So root does two things only with what is there: it changes the
# owner, never following a link, and it looks. Everything that reads, writes or creates in the folder is done as that user.

# True when the node's user could have chosen what is found at this path: it can write one of the folders on the way.
planted() {
    local folder
    folder=$(dirname -- "$1")
    while :; do
        "${as_app[@]}" test -w "$folder" && return 0
        case "$folder" in / | .) return 1 ;; esac
        folder=$(dirname -- "$folder")
    done
}

# What the node cannot do without and its user cannot use: the data folder, its own folders in it, the databases, the lock files.
# Anything else in the folder that it cannot read is the node's to report, if it ever needs it.
unusable() {
    "${as_app[@]}" bash -c '
        data=$1
        shift
        shopt -s nullglob
        [ -d "$data" ] || echo "$data"
        for p in "$data" "$data/temp" "$data/media" "$data/tmp" "$data/pre-update"; do
            if [ ! -L "$p" ] && [ -d "$p" ] && ! { [ -r "$p" ] && [ -w "$p" ] && [ -x "$p" ]; }; then echo "$p"; fi
        done
        for p in "$data"/*.db "$data"/*.db-wal "$data"/*.db-shm "$data"/*.db-journal; do
            if [ ! -L "$p" ] && [ -e "$p" ] && ! { [ -r "$p" ] && [ -w "$p" ]; }; then echo "$p"; fi
        done
        # A lock file open to every user is not closed to this one by its permissions (only a read-only file system stops a write to it).
        for p in "$@"; do
            if [ -L "$p" ]; then continue; fi
            if [ ! -e "$p" ]; then
                [ -w "$(dirname -- "$p")" ] || echo "$p"
            elif [ ! -r "$p" ] || { [ ! -w "$p" ] && [ "$(stat -c %a "$p")" != 666 ]; }; then
                echo "$p"
            fi
        done
    ' _ "$data" "$data.vault.lease" "$data.seal-intent.lease"
}

# Two lock files sit beside the data folder, not in it (every start takes the first, a setup or a join the second). Where the node's
# user cannot write the folder above, they are made here; where it can, the node makes them itself.
hand_over_leases() {
    local lease
    for lease in "$data.vault.lease" "$data.seal-intent.lease"; do
        if [ -L "$lease" ]; then
            echo "WARNING: $lease is a link: it is not touched." >&2
            continue
        fi
        if [ ! -e "$lease" ] && ! "${as_app[@]}" test -w "$(dirname -- "$lease")"; then
            : >> "$lease" || echo "The lock file $lease could not be made." >&2
        fi
        # The image's own lock files are open to every user: nothing to hand over, and a read-only root file system takes no change.
        if [ -e "$lease" ] && [ "$(stat -c %a "$lease")" != 666 ]; then
            chown -h "$uid:$uid" "$lease" || echo "The lock file $lease could not be given to user $uid." >&2
        fi
    done
}

run_as=()
rm -f /run/bmb/run-as 2>/dev/null || true
if [ "$(id -u)" = 0 ]; then
    uid="${APP_UID:-1654}"
    as_app=(setpriv --reuid="$uid" --regid="$uid" --clear-groups)
    if ! "${as_app[@]}" true; then
        echo "WARNING: this container cannot switch to user $uid (are the SETUID and SETGID capabilities dropped?): the node runs as root." >&2
    else
        # A data path that goes through a link names a place where root creates and hands over nothing.
        plain=
        if [ "$(realpath -m -- "$data")" = "$(realpath -m -s -- "$data")" ]; then
            plain=1
            mkdir -p "$data" || echo "The data folder $data could not be made." >&2
            find "$data" ! -user "$uid" -exec chown -h "$uid:$uid" {} + || echo "Some files of the data folder could not be given to user $uid." >&2
            hand_over_leases
        else
            echo "WARNING: the data path $data goes through a link: nothing there is created or given to user $uid." >&2
        fi
        # What that user owns is made usable to it again, by that user: a folder before what is in it, links left alone.
        "${as_app[@]}" find "$data" -user "$uid" ! -type l \( ! -perm -u=rw -o -type d ! -perm -u=x \) -exec chmod u+rwX {} \; 2>/dev/null || true

        blocked=$(unusable) || true
        # Root only where the file system does not let the owner be changed (the handover above had no effect) and the node's user
        # cannot do without. Once the folder is that user's own, nothing that user does to it brings root back.
        if [ -n "$plain" ] && [ -n "$blocked" ] && [ "$(stat -c %u "$data" 2>/dev/null)" != "$uid" ]; then
            echo "WARNING: the owner of $data cannot be changed and user $uid cannot use it: the node runs as root, as older images did." >&2
            echo "WARNING: not usable by user $uid: $(echo "$blocked" | head -n 5 | tr '\n' ' ')" >&2
        else
            if [ -n "$blocked" ]; then
                echo "WARNING: user $uid cannot use: $(echo "$blocked" | head -n 5 | tr '\n' ' ')" >&2
                echo "WARNING: give these to user $uid on the host (chown -R $uid:$uid <folder>) and restart the container." >&2
            fi
            # The operator's auto-unlock key file (a Docker secret: read-only, often 0400 for another user) cannot be handed over. The
            # node gets a private copy in memory with the file's own permission bits, so a file that others can read is still refused.
            # Root reads it only where the node's user cannot have chosen what is there.
            key="${BMB_AUTO_UNLOCK_KEY_FILE:-}"
            if [ -n "$key" ] && [ -f "$key" ] && [ ! -L "$key" ] && ! "${as_app[@]}" test -r "$key"; then
                if ! planted "$key" && ! planted "$(realpath -- "$key")" \
                    && private=$(mktemp -d /dev/shm/bmb-unlock.XXXXXXXX) && chmod 711 "$private" \
                    && install -o "$uid" -g "$uid" -m "$(stat -c %a "$key")" "$key" "$private/key"; then
                    export BMB_AUTO_UNLOCK_KEY_FILE="$private/key"
                else
                    echo "WARNING: the auto-unlock key file could not be copied for user $uid: the node starts locked." >&2
                fi
            fi
            run_as=("${as_app[@]}")
            export HOME=/home/app
        fi
    fi
    # `docker exec` enters as root: the CLI reads this and continues as the node's user, so that it leaves no file the node cannot use
    # (0:0 when the node runs as root). A read-only root file system takes no file: the CLI then goes by the owner of the data folder.
    node_user=0:0
    if [ ${#run_as[@]} -gt 0 ]; then node_user="$uid:$uid"; fi
    { mkdir -p /run/bmb && echo "$node_user" > /run/bmb/run-as; } 2>/dev/null || true
fi

"${run_as[@]}" mkdir -p "$data" "$data/temp" "$data/media" 2>/dev/null || echo "Some folders of the node could not be made." >&2

# Auto-generate BMB_INTERNAL_KEY if not set — protects API from unauthorized local processes. The file is in the data folder, so it
# is read and made by the user the node runs as, never through a link.
if [ -z "$BMB_INTERNAL_KEY" ]; then
    BMB_INTERNAL_KEY=$("${run_as[@]}" bash -c '
        set -e -o pipefail
        if [ -L "$1" ]; then
            echo "WARNING: $1 is a link: it is not read or written through. Remove the link (not what it points to) and restart." >&2
            exit 1
        fi
        if [ -e "$1" ] && [ ! -f "$1" ]; then
            echo "WARNING: $1 is not a file." >&2
            exit 1
        fi
        if [ ! -f "$1" ]; then
            umask 077
            set -C
            head -c 32 /dev/urandom | base64 | tr -d "\n" > "$1"
        fi
        cat -- "$1"
    ' _ "$data/.internal-key") || BMB_INTERNAL_KEY=
    if [ -z "$BMB_INTERNAL_KEY" ]; then
        echo "WARNING: the internal key could not be kept in $data/.internal-key: this run has one of its own, held in memory only." >&2
        BMB_INTERNAL_KEY=$(head -c 32 /dev/urandom | base64 | tr -d '\n')
    fi
    export BMB_INTERNAL_KEY
fi

# Start API in background (port 5300), bound to 0.0.0.0 *within this container's network
# namespace*. The container is the isolation boundary here, not the process bind address: what
# decides whether the raw API surface (/api/session/unlock, /api/session/status, /api/join,
# /api/init/reset, /mcp, ...) is reachable from outside is whether the host publishes this port,
# which is why the shipped docker-compose.yml no longer publishes it at all.
#
# Do NOT "harden" this to 127.0.0.1: Docker's published-port DNAT arrives on the container's
# bridge interface, not its loopback, so a loopback-only bind silently breaks every deployment
# that publishes this port on purpose — including the reverse-proxied one where Apache/Nginx
# path-filters to /mcp, /api/sync, /api/join, /api/join/abort and forwards to a host-loopback-bound mapping
# (`127.0.0.1:5004:5300`). Bind the port on the HOST side to control exposure.
ASPNETCORE_URLS=http://0.0.0.0:5300 \
    "${run_as[@]}" dotnet /app/api/BeeMemoryBank.Api.dll &
api=$!

# The Web front (port 5301), talking to the Api over the container's own loopback.
(
    cd /app/web
    ASPNETCORE_URLS=http://0.0.0.0:5301 BMB_API_URL=http://localhost:5300 \
        exec "${run_as[@]}" dotnet BeeMemoryBank.Web.dll
) &
web=$!

# A TERM that came in during the starts reached no host: pass it on now.
if [ -n "$stopping" ]; then
    kill -TERM "$api" "$web" 2>/dev/null || true
fi

set +e
wait -n "$api" "$web"
status=$?
kill -TERM "$api" "$web" 2>/dev/null
if [ -n "$stopping" ]; then
    # Stopped from outside: the stop is clean when both hosts shut down cleanly.
    wait "$api"; api_status=$?
    wait "$web"; web_status=$?
    [ "$api_status" -eq 0 ] && [ "$web_status" -eq 0 ] && exit 0
    exit 143
fi
wait
exit "$status"
