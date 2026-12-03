#!/bin/sh
set -eu
export LC_ALL=C

mode=$1
container=$2
port=$3
target=$4
state_dir=$5

mkdir -p -- "$state_dir"
exec 9>"$state_dir/.deploy-$container.lock"
flock -n 9 || { echo 'Another deployment is using this container.' >&2; exit 1; }
container_id=$(docker inspect --format '{{.Id}}' "$container")
[ "$(docker inspect --format '{{.State.Running}}' "$container_id")" = true ] || {
    echo 'The target container is not running.' >&2
    exit 1
}

stage=$(mktemp -d "$state_dir/.frontend-$container.XXXXXXXX")
pending_file=''
restore_dev=false
cleanup() {
    result=$?
    trap - EXIT HUP INT TERM
    [ -z "$pending_file" ] || rm -f -- "$pending_file" || true
    if [ "$restore_dev" = true ] && [ -f "$stage/current" ]; then
        restored=true
        while IFS= read -r relative; do
            path=${relative#./}
            if [ -f "$stage/backup/$path" ]; then
                mv -fT -- "$stage/backup/$path" "$target/$path" || restored=false
            elif [ -f "$target/$path" ]; then
                rm -f -- "$target/$path" || restored=false
            fi
        done < "$stage/affected"
        if [ "$restored" = false ]; then
            echo "Dev asset restore did not complete. Remaining backups are in $stage." >&2
            exit 1
        fi
        echo 'Previous Dev assets restored.' >&2
    fi
    rm -rf -- "$stage"
    exit "$result"
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
mkdir "$stage/assets"
cat > "$stage/frontend.tar.gz"
tar -xzf "$stage/frontend.tar.gz" -C "$stage/assets" --no-same-owner
if [ -n "$(find "$stage/assets" ! -type f ! -type d -print -quit)" ]; then
    echo 'Frontend archive contains an unsupported file type.' >&2
    exit 1
fi
test -f "$stage/assets/index.html"
test -f "$stage/assets/app.js"

if [ "$mode" = Dev ]; then
    mount=$(docker inspect --format '{{range .Mounts}}{{if and (eq .Destination "/app/wwwroot") (eq .Type "bind")}}{{.Source}}{{end}}{{end}}' "$container_id")
    target=$(realpath -e -- "$target")
    workspace=$(realpath -e -- "$state_dir")
    case "$target" in
        "$workspace"/*) ;;
        *) echo 'The resolved frontend directory is outside the deployment workspace.' >&2; exit 1 ;;
    esac
    if [ -z "$mount" ] || [ "$(realpath -e -- "$mount")" != "$target" ]; then
        echo 'The running Dev container does not bind the expected frontend directory.' >&2
        exit 1
    fi

    previous="$state_dir/.frontend-$container.manifest"
    (cd "$stage/assets" && find . -type f -print) | sort > "$stage/current"
    if [ -f "$previous" ]; then
        comm -23 "$previous" "$stage/current" > "$stage/obsolete"
    else
        touch "$stage/obsolete"
    fi
    cat "$stage/current" "$stage/obsolete" > "$stage/managed"
    while IFS= read -r relative; do
        case "$relative" in
            ./*) relative=${relative#./} ;;
            *) echo 'Invalid frontend manifest entry.' >&2; exit 1 ;;
        esac
        if [ "$(realpath -m -- "$target/$relative")" != "$target/$relative" ]; then
            echo 'Frontend manifest path contains a symlink or traverses directories.' >&2
            exit 1
        fi
        if [ -e "$target/$relative" ] && [ ! -f "$target/$relative" ]; then
            echo 'Managed frontend path is occupied by a directory or non-regular file.' >&2
            exit 1
        fi
    done < "$stage/managed"
    while IFS= read -r relative; do
        cmp -s "$stage/assets/$relative" "$target/${relative#./}" || printf '%s\n' "$relative"
    done < "$stage/current" > "$stage/changed"
    cat "$stage/changed" "$stage/obsolete" > "$stage/affected"
    while IFS= read -r relative; do
        path=${relative#./}
        if [ -f "$target/$path" ]; then
            backup="$stage/backup/$path"
            mkdir -p -- "$(dirname -- "$backup")"
            cp -p -- "$target/$path" "$backup"
        fi
    done < "$stage/affected"
    restore_dev=true
    while IFS= read -r relative; do
        destination="$target/${relative#./}"
        parent=$(dirname -- "$destination")
        mkdir -p -- "$parent"
        pending_file=$(mktemp "$parent/.referencerag-frontend.XXXXXXXX")
        cp --preserve=mode,timestamps "$stage/assets/$relative" "$pending_file"
        mv -fT -- "$pending_file" "$destination"
        pending_file=''
    done < "$stage/changed"
    while IFS= read -r relative; do
        rm -f -- "$target/${relative#./}"
    done < "$stage/obsolete"
else
    docker exec -i "$container_id" tar -xzf - -C /app/wwwroot --no-same-owner < "$stage/frontend.tar.gz"
fi

for asset in index.html app.js; do
    curl --fail --silent --show-error --noproxy '*' --max-time 5 -H 'Cache-Control: no-cache' \
        -o "$stage/served" "http://127.0.0.1:$port/$asset"
    if ! cmp -s "$stage/assets/$asset" "$stage/served"; then
        echo "Served frontend file does not match the upload: $asset" >&2
        exit 1
    fi
done
if [ "$(docker inspect --format '{{.Id}}' "$container")" != "$container_id" ]; then
    echo 'The target container changed during frontend verification.' >&2
    exit 1
fi
if [ "$mode" = Dev ]; then
    mv -f -- "$stage/current" "$previous"
    restore_dev=false
fi
echo 'Frontend upload verified over HTTP.'
