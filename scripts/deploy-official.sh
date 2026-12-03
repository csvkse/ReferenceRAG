#!/bin/sh
set -eu

container=$1
port=$2
variant=$3
image=$4
lock=$5
operation=$6
shift 6

# The lock covers staging, cutover, health checks and recovery on the remote host.
exec 9>"$lock"
flock -n 9 || { echo 'Another deployment is using this container.' >&2; exit 1; }
command -v timeout >/dev/null
command -v curl >/dev/null

case "$image" in
    *@sha256:*) docker pull "$image" ;;
    sha256:*) ;; # Explicitly selected local image ID.
    *) echo 'An immutable image reference is required.' >&2; exit 1 ;;
esac
actual_variant=$(docker image inspect --format '{{index .Config.Labels "io.referencerag.hardware"}}' "$image")
if [ "$actual_variant" != "$variant" ]; then
    echo "Image hardware variant does not match the selected deployment profile ($variant)." >&2
    exit 1
fi

await_health() {
    health_id=$1
    deadline=$(($(date +%s) + 45))
    while [ "$(date +%s)" -lt "$deadline" ]; do
        status=$(timeout 3 docker inspect --format '{{.State.Status}}{{if .State.Health}} {{.State.Health.Status}}{{end}}' "$health_id" 2>/dev/null) || status=''
        case "$status" in
            'running healthy') return 0 ;;
            'running'|'running starting')
                http_code=$(curl --silent --noproxy '*' --max-time 2 --output /dev/null --write-out '%{http_code}' \
                    "http://127.0.0.1:$port/api/system/health") || http_code=''
                [ "$http_code" != 200 ] || return 0
                ;;
            'running unhealthy'|exited|dead) return 1 ;;
        esac
        sleep 2
    done
    return 1
}

containers=$(docker ps -a --no-trunc --format '{{.Names}} {{.ID}}')
old_id=$(printf '%s\n' "$containers" | awk -v name="$container" '$1 == name { print $2 }')
old_running=false
if [ -n "$old_id" ]; then
    old_running=$(docker inspect --format '{{.State.Running}}' "$old_id")
fi
candidate_name="$container.candidate-$operation"
backup_name="$container.previous-$operation"
candidate_id=''
committed=false

recover() {
    result=$?
    trap - EXIT HUP INT TERM
    if [ "$committed" = true ]; then
        exit "$result"
    fi
    if [ -z "$candidate_id" ]; then
        candidate_id=$(docker inspect --format '{{.Id}}' "$candidate_name" 2>/dev/null) || candidate_id=''
    fi
    if [ -n "$candidate_id" ] && ! docker rm -f "$candidate_id" >/dev/null; then
        echo "Could not remove the failed candidate. Inspect it and any retained container named $backup_name." >&2
        exit 1
    fi
    if [ -n "$old_id" ]; then
        if ! old_name=$(docker inspect --format '{{.Name}}' "$old_id"); then
            echo "Could not inspect the original container. Check container $old_id or $backup_name on the deployment host." >&2
            exit 1
        fi
        if [ "$old_name" = "/$backup_name" ]; then
            if ! docker rename "$old_id" "$container"; then
                echo "Could not restore the original container name. The previous container is retained as $backup_name." >&2
                exit 1
            fi
            if [ "$old_running" = true ]; then
                if ! docker start "$old_id" >/dev/null || ! await_health "$old_id"; then
                    echo "The original container was restored as $container but did not become healthy." >&2
                    exit 1
                fi
                echo 'Previous container restored and healthy.' >&2
            else
                echo 'Previous container restored in its original stopped state.' >&2
            fi
        fi
    fi
    exit "$result"
}

trap recover EXIT
trap 'exit 1' HUP INT TERM
candidate_id=$(docker create "$@" --name "$candidate_name" -- "$image")
if [ -n "$old_id" ]; then
    docker rename "$old_id" "$backup_name"
    if [ "$old_running" = true ]; then
        docker stop "$old_id" >/dev/null
    fi
fi
docker rename "$candidate_id" "$container"
docker start "$candidate_id" >/dev/null
if ! await_health "$candidate_id"; then
    echo 'Production container did not reach healthy status.' >&2
    exit 1
fi
committed=true
if [ -n "$old_id" ] && ! docker rm "$old_id" >/dev/null; then
    echo "New container is healthy. The stopped previous container remains as $backup_name." >&2
fi
echo 'Production container is healthy.'
