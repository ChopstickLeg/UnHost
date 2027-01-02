#!/usr/bin/env bash
set -euo pipefail
umask 077

main() {
    die() {
        printf 'UnHost agent install: %s\n' "$*" >&2
        exit 1
    }

    if [[ ${1:-} == --help ]]; then
        cat <<'EOF'
Usage: curl -fsSL https://raw.githubusercontent.com/ChopstickLeg/UnHost/main/install-agent.sh | sudo env \
         UNHOST_CONTROL_PLANE_URL=https://control-plane:8443 \
         UNHOST_CA_FINGERPRINT=<sha256> \
         UNHOST_CA_CERTIFICATE=<base64> \
         UNHOST_JOIN_TOKEN=<token> \
         UNHOST_CLUSTER_ID=<cluster-id> \
         bash
   or: sudo env UNHOST_CLUSTER_ID=<cluster-id> UNHOST_AGENT_IMAGE=<image> bash install-agent.sh  # upgrade
Optional environment variables:
  UNHOST_AGENT_IMAGE          Container image to install (default chopstickleg/unhost-agent:latest on first install;
                              reruns reuse the pinned digest in /opt/unhost-agent/<cluster-id>/image.txt unless set).
  UNHOST_AGENT_ENROLL_TIMEOUT Seconds to wait for first-time enrollment credentials (default 30).
Stores pinned digest metadata under /opt/unhost-agent. Automatic Docker installation supports Ubuntu and Debian.
EOF
        exit 0
    fi

    [[ $# == 0 ]] || die 'Unexpected arguments. Use --help for usage.'
    [[ $(uname -s) == Linux ]] || die 'Run this installer on the Linux Docker host.'
    [[ $EUID == 0 ]] || die 'Run this installer with sudo or as root.'

    local cluster_id=${UNHOST_CLUSTER_ID:-}
    [[ $cluster_id =~ ^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$ ]] ||
        die 'UNHOST_CLUSTER_ID is required and must contain 1 to 64 alphanumeric, dot, underscore, or hyphen characters.'

    local enroll_timeout=${UNHOST_AGENT_ENROLL_TIMEOUT:-30}
    if ! [[ $enroll_timeout =~ ^[1-9][0-9]{0,3}$ ]] || (( enroll_timeout > 3600 )); then
        die 'UNHOST_AGENT_ENROLL_TIMEOUT must be an integer from 1 to 3600.'
    fi

    validate_image_ref() {
        local ref=$1
        if [[ $ref == *@* ]]; then
            [[ $ref =~ ^[a-z0-9./:_-]+@sha256:[0-9a-f]{64}$ ]]
        elif [[ ${ref##*/} == *:* ]]; then
            local repo=${ref%:*}
            local tag=${ref##*:}
            [[ $repo =~ ^[a-z0-9./:_-]+$ && $tag =~ ^[A-Za-z0-9_.-]{1,128}$ ]]
        else
            [[ $ref =~ ^[a-z0-9./:_-]+$ ]]
        fi
    }

    local state_root=/opt/unhost-agent
    local cluster_dir="$state_root/$cluster_id"
    local socket=/var/run/docker.sock
    local container_name="unhost-agent-${cluster_id:0:8}"
    local data_volume="unhost-agent-$cluster_id"

    local control_plane_url=${UNHOST_CONTROL_PLANE_URL:-}
    if [[ -n $control_plane_url ]]; then
        control_plane_url=${control_plane_url%/}
        [[ $control_plane_url =~ ^https://[^/?#@[:space:]]+$ ]] ||
            die 'UNHOST_CONTROL_PLANE_URL must be an absolute HTTPS origin without credentials, path, query, or fragment.'
    fi
    if [[ -n ${UNHOST_AGENT_IMAGE:-} ]]; then
        validate_image_ref "$UNHOST_AGENT_IMAGE" || die 'UNHOST_AGENT_IMAGE is not a valid image reference.'
    fi

    local join_token=${UNHOST_JOIN_TOKEN:-}
    local ca_fingerprint=${UNHOST_CA_FINGERPRINT:-}
    local ca_certificate=${UNHOST_CA_CERTIFICATE:-}
    [[ $join_token != *$'\n'* && $join_token != *$'\r'* ]] || die 'UNHOST_JOIN_TOKEN must not contain newlines.'
    [[ $ca_fingerprint != *$'\n'* && $ca_fingerprint != *$'\r'* ]] || die 'UNHOST_CA_FINGERPRINT must not contain newlines.'
    [[ $ca_certificate != *$'\n'* && $ca_certificate != *$'\r'* ]] || die 'UNHOST_CA_CERTIFICATE must not contain newlines.'

    unset DOCKER_CONTEXT DOCKER_HOST
    docker_local() {
        docker --host "unix://$socket" "$@" </dev/null
    }

    local apt_refreshed=false
    refresh_apt() {
        if ! $apt_refreshed; then
            apt-get update </dev/null || return 1
            apt_refreshed=true
        fi
    }

    apt_has_package() {
        apt-cache show "$1" 2>/dev/null | awk '/^Package: / { found = 1 } END { exit !found }'
    }

    install_docker_packages() {
        [[ -r /etc/os-release ]] || die 'Install Docker Engine for your distribution, then rerun.'
        # shellcheck source=/dev/null
        source /etc/os-release
        case ${ID:-} in
            ubuntu|debian) ;;
            *) die 'Automatic Docker installation supports Ubuntu and Debian. Install Docker Engine, then rerun.' ;;
        esac
        local codename=${UBUNTU_CODENAME:-${VERSION_CODENAME:-}}
        [[ $codename =~ ^[a-z]+$ ]] || die 'Could not determine the distro release for the Docker package repository.'

        export DEBIAN_FRONTEND=noninteractive
        refresh_apt || return 1
        # Reuse a configured Docker repository instead of adding a second signing key.
        if apt_has_package "$1"; then
            apt-get install -y --no-remove "$@" </dev/null
            return $?
        fi
        apt-get install -y --no-remove ca-certificates curl </dev/null || return 1
        install -d -m 0755 /etc/apt/keyrings /etc/apt/sources.list.d || return 1
        local key architecture
        architecture=$(dpkg --print-architecture) || return 1
        key=$(mktemp) || return 1
        if ! curl -fsSL "https://download.docker.com/linux/$ID/gpg" -o "$key" </dev/null; then
            rm -f "$key"
            die 'Could not download the Docker repository signing key.'
        fi
        if ! install -m 0644 "$key" /etc/apt/keyrings/unhost-docker.asc; then
            rm -f "$key"
            return 1
        fi
        rm -f "$key"
        cat > /etc/apt/sources.list.d/unhost-docker.sources <<EOF || return 1
Types: deb
URIs: https://download.docker.com/linux/$ID
Suites: $codename
Components: stable
Architectures: $architecture
Signed-By: /etc/apt/keyrings/unhost-docker.asc
EOF
        chmod 0644 /etc/apt/sources.list.d/unhost-docker.sources || return 1
        apt-get update </dev/null || return 1
        apt-get install -y --no-remove "$@" </dev/null
    }

    if ! command -v docker >/dev/null || { [[ ! -S $socket ]] && ! command -v dockerd >/dev/null; }; then
        [[ ! -S $socket ]] || die 'A local Docker socket exists but the CLI is missing. Install a CLI compatible with the existing Engine and rerun.'
        printf '%s\n' 'Installing Docker Engine.'
        install_docker_packages docker-ce docker-ce-cli containerd.io ||
            die 'Docker installation failed. Review the package manager output above.'
    fi

    swarm_status() {
        local state
        # Some Docker CLI versions report success without server data when the daemon is down.
        state=$(docker_local info --format '{{if .ServerVersion}}{{.Swarm.LocalNodeState}} {{.Swarm.ControlAvailable}}{{end}}') || return 1
        [[ -n $state ]] || return 1
        printf '%s\n' "$state"
    }

    local swarm
    if ! swarm=$(swarm_status 2>/dev/null); then
        if command -v systemctl >/dev/null &&
            [[ $(systemctl show --property=LoadState --value docker.service 2>/dev/null) == loaded ]] &&
            ! systemctl is-active --quiet docker.service; then
            printf '%s\n' 'Starting the Docker Engine service.'
            systemctl start docker.service ||
                die 'Could not start Docker. Inspect: journalctl -u docker.service -n 50'
        fi
        swarm=$(swarm_status) ||
            die "Cannot reach Docker at $socket. Check that the local Engine is running and listening on that socket."
    fi
    case $swarm in
        'inactive false') printf '%s\n' 'Standalone Engine detected. Initialize Swarm from UnHost once connected.' ;;
        'active true') printf '%s\n' 'Swarm manager detected. Import the existing Swarm from UnHost once connected.' ;;
        'active false') die 'This host is a Swarm worker. Run the agent installer on a Swarm manager.' ;;
        *) die "Docker reported an unexpected Swarm state ($swarm). Resolve it before installing." ;;
    esac

    local socket_gid
    socket_gid=$(stat -Lc '%g' "$socket") || die "Cannot read the group ID of $socket."
    install -d -m 0700 "$state_root" "$cluster_dir"
    exec 9>"$state_root/.install.lock"
    flock -n 9 || die 'Another UnHost agent installer is running.'

    container_matches_cluster() {
        local existing_cluster existing_mounts
        existing_cluster=$(docker_local container inspect --format '{{index .Config.Labels "unhost.agent.cluster_id"}}' "$container_name" 2>/dev/null || true)
        existing_mounts=$(docker_local container inspect --format '{{range .Mounts}}{{.Name}} {{end}}' "$container_name" 2>/dev/null || true)
        [[ $existing_cluster == "$cluster_id" ]] || [[ " $existing_mounts " == *" $data_volume "* ]]
    }

    local has_existing_container=false
    if docker_local container inspect "$container_name" >/dev/null 2>&1; then
        if container_matches_cluster; then
            has_existing_container=true
        else
            die "A container named $container_name already exists for a different cluster or workload."
        fi
    fi

    if [[ -z $control_plane_url && -s "$cluster_dir/control-plane-url.txt" ]]; then
        IFS= read -r control_plane_url < "$cluster_dir/control-plane-url.txt" || [[ -n $control_plane_url ]]
    fi
    if [[ -z $control_plane_url ]] && $has_existing_container; then
        control_plane_url=$(docker_local container inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container_name" 2>/dev/null |
            awk -F= '$1 == "UNHOST_CONTROL_PLANE_URL" { sub(/^UNHOST_CONTROL_PLANE_URL=/, ""); print; exit }')
    fi
    control_plane_url=${control_plane_url%/}
    [[ $control_plane_url =~ ^https://[^/?#@[:space:]]+$ ]] ||
        die 'UNHOST_CONTROL_PLANE_URL must be an absolute HTTPS origin without credentials, path, query, or fragment.'

    volume_is_enrolled() {
        local mountpoint saved_cluster_id
        mountpoint=$(docker_local volume inspect --format '{{.Mountpoint}}' "$data_volume" 2>/dev/null || true)
        if [[ -n $mountpoint && -s "$mountpoint/cluster-id.txt" && -s "$mountpoint/ca.crt" && -s "$mountpoint/agent.pem" ]]; then
            IFS= read -r saved_cluster_id < "$mountpoint/cluster-id.txt" || [[ -n $saved_cluster_id ]]
            saved_cluster_id=${saved_cluster_id%$'\r'}
            [[ $saved_cluster_id == "$cluster_id" ]]
            return $?
        fi
        return 1
    }

    local already_enrolled=false
    if docker_local volume inspect "$data_volume" >/dev/null 2>&1 && volume_is_enrolled; then
        already_enrolled=true
    fi

    if ! $already_enrolled; then
        if $has_existing_container; then
            local existing_state existing_running existing_restarts existing_token
            existing_state=$(docker_local container inspect --format '{{.State.Running}} {{.RestartCount}}' "$container_name" 2>/dev/null || true)
            read -r existing_running existing_restarts <<< "$existing_state"
            existing_token=$(docker_local container inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container_name" 2>/dev/null |
                awk -F= '$1 == "UNHOST_JOIN_TOKEN" { sub(/^UNHOST_JOIN_TOKEN=/, ""); print; exit }')
            if [[ $existing_running == true && $existing_restarts == 0 ]] &&
                [[ -z $join_token || $join_token == "$existing_token" ]]; then
                die "Agent container $container_name is already running with enrollment in progress. Wait for it to finish or inspect: docker logs $container_name"
            fi
        fi
        [[ -n $join_token ]] || die 'UNHOST_JOIN_TOKEN is required when the agent is not yet enrolled.'
        [[ -n $ca_fingerprint ]] || die 'UNHOST_CA_FINGERPRINT is required when the agent is not yet enrolled.'
    fi

    if docker_local volume inspect unhost-caddy-admin >/dev/null 2>&1; then
        local admin_label
        admin_label=$(docker_local volume inspect --format '{{index .Labels "unhost.ingress.admin"}}' unhost-caddy-admin) ||
            die 'Could not inspect the existing unhost-caddy-admin volume.'
        [[ $admin_label == true ]] ||
            die 'A volume named unhost-caddy-admin already exists without label unhost.ingress.admin=true. Resolve the name conflict and rerun.'
    else
        docker_local volume create --label unhost.ingress.admin=true unhost-caddy-admin >/dev/null ||
            die 'Could not create the unhost-caddy-admin volume.'
    fi

    if ! docker_local volume inspect "$data_volume" >/dev/null 2>&1; then
        docker_local volume create --label "unhost.agent.cluster_id=$cluster_id" "$data_volume" >/dev/null ||
            die "Could not create the agent data volume $data_volume."
    fi

    local image=${UNHOST_AGENT_IMAGE:-}
    if [[ -z $image && -s "$cluster_dir/image.txt" ]]; then
        IFS= read -r image < "$cluster_dir/image.txt" || [[ -n $image ]]
    fi
    image=${image:-chopstickleg/unhost-agent:latest}
    validate_image_ref "$image" || die 'UNHOST_AGENT_IMAGE is not a valid image reference.'
    if [[ $image != *@sha256:* ]] || ! docker_local image inspect "$image" >/dev/null 2>&1; then
        local pull_output digest repository
        pull_output=$(docker_local pull -- "$image") || die "Could not pull $image."
        if [[ $image != *@sha256:* ]]; then
            digest=$(awk '/^Digest: sha256:/ { print $2; exit }' <<< "$pull_output")
            repository=$image
            if [[ ${image##*/} == *:* ]]; then
                repository=${image%:*}
            fi
            image="$repository@$digest"
        fi
    fi
    [[ $image =~ ^[a-z0-9./:_-]+@sha256:[0-9a-f]{64}$ ]] || die 'Docker did not return a valid image digest.'
    local image_digest=${image#*@}

    local app_uid
    app_uid=$(docker_local image inspect --format '{{.Config.User}}' "$image") ||
        die 'Could not determine the UnHost agent container user.'
    [[ $app_uid =~ ^[1-9][0-9]*$ ]] || die 'The UnHost agent image must specify a numeric non-root user.'

    local backup_name=''
    local existing_container_id=''
    local existing_was_running=false
    local staging_active=false
    local replacement_cidfile=''

    rollback_staged_container() {
        [[ ${staging_active:-false} == true && -n ${backup_name:-} && -n ${existing_container_id:-} ]] || return 0
        staging_active=false
        local replacement_id=''
        if [[ -n ${replacement_cidfile:-} && -s $replacement_cidfile ]]; then
            IFS= read -r replacement_id < "$replacement_cidfile" || [[ -n $replacement_id ]]
        fi
        rm -f "${replacement_cidfile:-}" 2>/dev/null || true

        local backup_id current_id
        backup_id=$(docker_local container inspect --format '{{.Id}}' "$backup_name" 2>/dev/null || true)
        current_id=$(docker_local container inspect --format '{{.Id}}' "$container_name" 2>/dev/null || true)
        if [[ $backup_id != "$existing_container_id" ]]; then
            if [[ $current_id == "$existing_container_id" ]]; then
                return 0
            fi
            printf 'UnHost agent install: Could not confirm backup container %s (expected ID %s). Inspect running/stopped containers and recover manually with: docker rename %s %s && docker start %s\n' \
                "$backup_name" "$existing_container_id" "$backup_name" "$container_name" "$container_name" >&2
            return 0
        fi
        if [[ -n $current_id ]]; then
            if [[ -n $replacement_id && $current_id == "$replacement_id" ]]; then
                docker_local rm -f "$replacement_id" >/dev/null 2>&1 || true
            else
                printf 'UnHost agent install: Container name %s is held by an unrecognized container (%s); leaving it untouched. Backup container remains at %s; recover manually after resolving the name conflict.\n' \
                    "$container_name" "$current_id" "$backup_name" >&2
                return 0
            fi
        fi
        if ! docker_local rename "$backup_name" "$container_name" >/dev/null 2>&1; then
            printf 'UnHost agent install: Failed to restore backup container %s. Recover manually with: docker rename %s %s && docker start %s\n' \
                "$backup_name" "$backup_name" "$container_name" "$container_name" >&2
            return 0
        fi
        if [[ $existing_was_running == true ]]; then
            local restored_running
            restored_running=$(docker_local container inspect --format '{{.State.Running}}' "$container_name" 2>/dev/null || printf 'false')
            if [[ $restored_running != true ]]; then
                if ! docker_local start "$container_name" >/dev/null 2>&1; then
                    printf 'UnHost agent install: Renamed %s back to %s, but failed to restart it. Recover manually with: docker start %s\n' \
                        "$backup_name" "$container_name" "$container_name" >&2
                    return 0
                fi
            fi
        fi
        printf 'Restored previous agent container %s.\n' "$container_name" >&2
    }

    if $has_existing_container; then
        existing_container_id=$(docker_local container inspect --format '{{.Id}}' "$container_name") ||
            die "Could not inspect ID of existing container $container_name; aborting replacement."
        [[ -n $existing_container_id ]] ||
            die "Docker returned an empty container ID for $container_name; aborting replacement."
        existing_was_running=$(docker_local container inspect --format '{{.State.Running}}' "$container_name") ||
            die "Could not inspect state of existing container $container_name; aborting replacement."
        [[ $existing_was_running == true || $existing_was_running == false ]] ||
            die "Unexpected running state ($existing_was_running) for existing container $container_name; aborting replacement."
        backup_name="${container_name}-backup-$(date +%s)-$$"
        replacement_cidfile="$cluster_dir/.replace-cid-$$"
        rm -f "$replacement_cidfile"
        printf 'Replacing existing agent container %s.\n' "$container_name"
        staging_active=true
        trap rollback_staged_container EXIT
        trap 'exit 130' INT
        trap 'exit 143' TERM
        docker_local rename "$container_name" "$backup_name" >/dev/null ||
            die "Could not stage existing container $container_name for replacement."
        if [[ $existing_was_running == true ]]; then
            docker_local stop "$backup_name" >/dev/null ||
                die "Could not stop existing agent container $container_name; aborting replacement."
        fi
    fi

    local run_args=(
        run -d
        --name "$container_name"
        --restart unless-stopped
        --label "unhost.agent.cluster_id=$cluster_id"
        --group-add "$socket_gid"
        -v "$socket:$socket"
        -v "unhost-caddy-admin:/run/unhost-caddy"
        -v "$data_volume:/data"
        -e "UNHOST_CONTROL_PLANE_URL=$control_plane_url"
        -e "UNHOST_AGENT_IMAGE_DIGEST=$image_digest"
    )
    if [[ -n $replacement_cidfile ]]; then
        run_args+=(--cidfile "$replacement_cidfile")
    fi
    if ! $already_enrolled; then
        run_args+=(
            -e "UNHOST_CA_FINGERPRINT=$ca_fingerprint"
            -e "UNHOST_JOIN_TOKEN=$join_token"
        )
        if [[ -n $ca_certificate ]]; then
            run_args+=(-e "UNHOST_CA_CERTIFICATE=$ca_certificate")
        fi
    fi

    docker_local "${run_args[@]}" "$image" >/dev/null ||
        die 'Could not start the UnHost agent container. Review the error above.'

    local attempt state running restart_count socket_verified=false enrolled_verified=false
    local max_wait=3
    if ! $already_enrolled; then
        max_wait=$enroll_timeout
    fi
    for ((attempt = 0; attempt < max_wait; attempt++)); do
        state=$(docker_local container inspect --format '{{.State.Running}} {{.RestartCount}}' "$container_name" 2>/dev/null || true)
        read -r running restart_count <<< "$state"
        if [[ $running != true || $restart_count != 0 ]]; then
            docker_local logs --tail 25 "$container_name" >&2 || true
            die "UnHost agent container $container_name failed to stay running. Inspect: docker logs $container_name"
        fi
        if ! $socket_verified; then
            docker_local exec "$container_name" sh -c 'test -S /var/run/docker.sock && test -w /var/run/docker.sock' ||
                die 'The UnHost agent container cannot write to the Docker socket. Check the mount, socket permissions, and supplemental GID.'
            socket_verified=true
        fi
        if ! $already_enrolled && volume_is_enrolled; then
            enrolled_verified=true
            break
        fi
        sleep 1
    done

    if ! $already_enrolled && ! $enrolled_verified && ! volume_is_enrolled; then
        docker_local logs --tail 25 "$container_name" >&2 || true
        die "Timed out waiting for agent enrollment to persist credentials for cluster $cluster_id. Inspect: docker logs $container_name"
    fi

    staging_active=false
    trap - EXIT INT TERM
    rm -f "${replacement_cidfile:-}" 2>/dev/null || true
    if [[ -n $backup_name ]]; then
        docker_local rm -f "$backup_name" >/dev/null 2>&1 || true
    fi

    printf '%s\n' "$image" > "$cluster_dir/image.txt.tmp"
    mv -f "$cluster_dir/image.txt.tmp" "$cluster_dir/image.txt"
    printf '%s\n' "$control_plane_url" > "$cluster_dir/control-plane-url.txt.tmp"
    mv -f "$cluster_dir/control-plane-url.txt.tmp" "$cluster_dir/control-plane-url.txt"

    printf 'UnHost agent container %s is running (%s).\n' "$container_name" "$image"
    printf 'Inspect logs with: docker logs -f %s\n' "$container_name"
}

main "$@"
