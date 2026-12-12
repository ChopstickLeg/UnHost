param(
    [ValidateSet('start', 'reset', 'stop', 'status')]
    [string]$Action = 'start',
    [string]$Distribution = 'Ubuntu'
)

$ErrorActionPreference = 'Stop'

$script = @'
set -euo pipefail

action="$1"
name="unhost-debug-engine"
socket_dir="/tmp/unhost-debug-engine"
socket="$socket_dir/docker.sock"
admin_dir="$socket_dir/caddy-admin"
image="docker:28-dind"

if ! docker info --format '{{.ServerVersion}}' >/dev/null; then
  echo "The host Docker engine is unavailable in this WSL distribution. If you use Docker Desktop, start it and check its WSL integration." >&2
  exit 1
fi

wait_ready() {
  for _ in $(seq 1 60); do
    if [ -S "$socket" ] && curl -sf --unix-socket "$socket" http://localhost/version >/dev/null 2>&1; then
      return 0
    fi
    sleep 0.5
  done
  echo "Timed out waiting for $name at $socket" >&2
  docker logs --tail 30 "$name" >&2 || true
  return 1
}

prepare_admin_volume() {
  # The inner daemon sees the WSL socket directory at /engine. Share only
  # the admin subdirectory so Caddy cannot access the Docker socket.
  mkdir -p "$admin_dir"
  chmod 700 "$admin_dir"
  local engine=(docker --host "unix://$socket")
  local volume=unhost-caddy-admin
  if ! "${engine[@]}" volume inspect "$volume" >/dev/null 2>&1; then
    "${engine[@]}" volume create --driver local --label unhost.ingress.admin=true \
      --opt type=none --opt o=bind --opt device=/engine/caddy-admin "$volume" >/dev/null
  fi
  if [ "$("${engine[@]}" volume inspect --format '{{.Options.device}}' "$volume")" != /engine/caddy-admin ]; then
    echo "Existing $volume is not bound to /engine/caddy-admin. Leaving it untouched." >&2
    return 1
  fi
}

print_status() {
  if ! docker inspect "$name" >/dev/null 2>&1; then
    echo "Throwaway engine ($name) is not running."
    return 0
  fi
  running="$(docker inspect -f '{{.State.Running}}' "$name")"
  ip="$(docker inspect -f '{{.NetworkSettings.Networks.bridge.IPAddress}}' "$name")"
  if [ "$running" = "true" ] && [ -S "$socket" ]; then
    info="$(docker --host "unix://$socket" info --format 'version={{.ServerVersion}} swarm={{.Swarm.LocalNodeState}}' 2>/dev/null || echo 'unreachable')"
    echo "Throwaway engine ($name): running ($info)"
    echo "Socket: $socket"
    if [ -S "$admin_dir/admin.sock" ]; then
      echo "Caddy admin socket: $admin_dir/admin.sock"
    else
      echo "Caddy admin socket unavailable. Initialize or import the Swarm to start Caddy."
    fi
    echo "Advertise address: $ip (or eth0)"
  else
    echo "Throwaway engine ($name): stopped"
  fi
}

stop_engine() {
  local existing
  existing="$(docker container ls -aq --filter "name=^/${name}$")"
  if [ -n "$existing" ]; then
    docker rm -f --volumes "$existing" >/dev/null
  fi
  rm -f -- "$socket"
  if [ -d "$admin_dir" ]; then
    rm -f -- "$admin_dir/admin.sock"
    rmdir -- "$admin_dir"
  fi
  if [ -d "$socket_dir" ]; then
    rmdir -- "$socket_dir"
  fi
}

start_engine() {
  if [ "$(docker inspect -f '{{.State.Running}}' "$name" 2>/dev/null || true)" = "true" ] &&
     [ -S "$socket" ] &&
     curl -sf --unix-socket "$socket" http://localhost/version >/dev/null 2>&1; then
    prepare_admin_volume
    print_status
    return 0
  fi

  mkdir -p "$socket_dir"
  chmod 750 "$socket_dir"
  rm -f "$socket"

  if docker inspect "$name" >/dev/null 2>&1; then
    docker start "$name" >/dev/null
  else
    docker run -d --privileged --name "$name" \
      -v "$socket_dir:/engine" \
      "$image" \
      dockerd --host unix:///engine/docker.sock --group "$(id -g)" >/dev/null
  fi

  wait_ready
  prepare_admin_volume
  print_status
}

case "$action" in
  start)
    start_engine
    ;;
  reset)
    stop_engine
    start_engine
    ;;
  stop)
    stop_engine
    echo "Throwaway engine ($name) removed."
    ;;
  status)
    print_status
    ;;
esac
'@ -replace "`r`n", "`n"

$encoded = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($script))
wsl -d $Distribution --exec bash -c 'printf %s "$1" | base64 -d | bash -s -- "$2"' -- $encoded $Action
exit $LASTEXITCODE
