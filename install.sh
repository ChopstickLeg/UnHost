#!/usr/bin/env bash
set -euo pipefail
umask 077

main() {
    die() {
        printf 'UnHost install: %s\n' "$*" >&2
        exit 1
    }

    if [[ ${1:-} == --help ]]; then
        printf '%s\n' \
            'Usage: curl -fsSL https://raw.githubusercontent.com/ChopstickLeg/UnHost/main/install.sh | sudo bash' \
            '   or: sudo bash install.sh' \
            'Optional environment variables:' \
            '  UNHOST_IMAGE     Container image to install (default chopstickleg/unhost:latest on first install;' \
            '                   reruns reuse the pinned digest in /opt/unhost/image.txt unless UNHOST_IMAGE is set).' \
            '  UNHOST_PORT      Loopback HTTP port for the dashboard (default 8080).' \
            '  UNHOST_GRPC_PORT Host port for the remote agent gRPC endpoint (default 8443; preserved on reruns).' \
            '  UNHOST_GRPC_BIND Host bind address for agent gRPC (default 0.0.0.0, or none to disable; preserved on reruns).' \
            'Installs to /opt/unhost. Automatic Docker installation supports Ubuntu and Debian.'
        exit 0
    fi

    [[ $# == 0 ]] || die 'Unexpected arguments. Use --help for usage.'
    [[ $(uname -s) == Linux ]] || die 'Run this installer on the Linux Docker host.'
    [[ $EUID == 0 ]] || die 'Run this installer with sudo or as root.'

    local install_dir=/opt/unhost
    local socket=/var/run/docker.sock
    local port=${UNHOST_PORT:-8080}
    if ! [[ $port =~ ^[1-9][0-9]{0,4}$ ]] || (( port > 65535 )); then
        die 'UNHOST_PORT must be an integer from 1 to 65535.'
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

    format_grpc_port_mapping() {
        local bind=$1
        local gport=$2
        if ! [[ $gport =~ ^[1-9][0-9]{0,4}$ ]] || (( gport > 65535 )); then
            die 'UNHOST_GRPC_PORT must be an integer from 1 to 65535.'
        fi
        if [[ $bind == none ]]; then
            printf ''
            return 0
        fi
        local normalized_bind=$bind
        if [[ $normalized_bind == \[*\] ]]; then
            normalized_bind=${normalized_bind#[}
            normalized_bind=${normalized_bind%]}
        fi
        local mapping=''
        if [[ $normalized_bind =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]; then
            local octet
            local -a octets
            IFS=. read -r -a octets <<< "$normalized_bind"
            for octet in "${octets[@]}"; do
                (( 10#$octet <= 255 )) || die 'UNHOST_GRPC_BIND must be a valid IPv4/IPv6 address or none.'
            done
            mapping="$normalized_bind:$gport:8443"
        elif [[ $normalized_bind == *:* && $normalized_bind =~ ^[0-9A-Fa-f:]+$ ]]; then
            mapping="[$normalized_bind]:$gport:8443"
        else
            die 'UNHOST_GRPC_BIND must be a valid IPv4/IPv6 address or none.'
        fi

        if [[ $gport == "$port" ]] &&
            [[ $normalized_bind == 0.0.0.0 || $normalized_bind == 127.0.0.1 || $normalized_bind == :: || $normalized_bind == ::1 ]]; then
            die 'UNHOST_GRPC_PORT cannot match UNHOST_PORT on the same bind address.'
        fi
        printf '%s' "$mapping"
    }

    # Fail fast on explicitly supplied gRPC or image arguments before modifying host packages.
    if [[ -n ${UNHOST_GRPC_PORT:-} ]]; then
        if ! [[ $UNHOST_GRPC_PORT =~ ^[1-9][0-9]{0,4}$ ]] || (( UNHOST_GRPC_PORT > 65535 )); then
            die 'UNHOST_GRPC_PORT must be an integer from 1 to 65535.'
        fi
    fi
    if [[ -n ${UNHOST_GRPC_BIND:-} ]]; then
        format_grpc_port_mapping "$UNHOST_GRPC_BIND" "${UNHOST_GRPC_PORT:-8443}" >/dev/null
    fi
    if [[ -n ${UNHOST_IMAGE:-} ]]; then
        validate_image_ref "$UNHOST_IMAGE" || die 'UNHOST_IMAGE is not a valid image reference.'
    fi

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
        [[ -r /etc/os-release ]] || die 'Install Docker Engine and Compose for your distribution, then rerun.'
        # shellcheck source=/dev/null
        source /etc/os-release
        case ${ID:-} in
            ubuntu|debian) ;;
            *) die 'Automatic Docker installation supports Ubuntu and Debian. Install the missing Docker components, then rerun.' ;;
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
        printf '%s\n' 'Installing Docker Engine and Compose.'
        install_docker_packages docker-ce docker-ce-cli containerd.io docker-compose-plugin ||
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
        'inactive false') printf '%s\n' 'Standalone Engine detected. Initialize Swarm from UnHost when ready.' ;;
        'active true') printf '%s\n' 'Swarm manager detected. Import the existing Swarm from UnHost.' ;;
        'active false') die 'This host is a Swarm worker. Run the installer on a Swarm manager.' ;;
        *) die "Docker reported an unexpected Swarm state ($swarm). Resolve it before installing." ;;
    esac

    if ! docker_local compose version >/dev/null 2>&1; then
        printf '%s\n' 'Installing the Docker Compose plugin.'
        command -v apt-get >/dev/null || die 'Install the Docker Compose plugin for your distribution, then rerun.'
        refresh_apt || die 'Could not refresh apt package lists before installing Compose.'
        if apt_has_package docker-compose-plugin; then
            DEBIAN_FRONTEND=noninteractive apt-get install -y --no-remove docker-compose-plugin </dev/null ||
                die 'Compose installation failed. Review the package manager output above.'
        elif apt_has_package docker-compose-v2; then
            DEBIAN_FRONTEND=noninteractive apt-get install -y --no-remove docker-compose-v2 </dev/null ||
                die 'Compose installation failed. Review the package manager output above.'
        else
            install_docker_packages docker-compose-plugin ||
                die 'Compose installation failed. Review the package manager output above.'
        fi
        docker_local compose version >/dev/null || die 'Docker Compose is still unavailable after installation.'
    fi

    if ! command -v curl >/dev/null; then
        command -v apt-get >/dev/null || die 'Install curl so the installer can check HTTP readiness.'
        refresh_apt || die 'Could not refresh apt package lists before installing curl.'
        DEBIAN_FRONTEND=noninteractive apt-get install -y --no-remove curl </dev/null ||
            die 'Could not install curl. Review the package manager output above.'
    fi

    local socket_gid
    socket_gid=$(stat -Lc '%g' "$socket") || die "Cannot read the group ID of $socket."
    install -d -m 0700 "$install_dir"
    exec 9>"$install_dir/.install.lock"
    flock -n 9 || die 'Another UnHost installer is running.'
    cd "$install_dir"

    parse_legacy_grpc_from_compose() {
        local file=$1
        local -a matches=()
        local line stripped cleaned in_ports=false ports_indent=0 indent=0
        while IFS= read -r line || [[ -n $line ]]; do
            stripped=${line%%#*}
            [[ $stripped =~ ^[[:space:]]*$ ]] && continue
            if [[ $stripped =~ ^([[:space:]]*) ]]; then
                indent=${#BASH_REMATCH[1]}
            fi
            if $in_ports && (( indent <= ports_indent )); then
                in_ports=false
            fi
            if ! $in_ports; then
                if [[ $stripped =~ ^([[:space:]]*)ports:[[:space:]]*$ ]]; then
                    in_ports=true
                    ports_indent=${#BASH_REMATCH[1]}
                fi
                continue
            fi
            cleaned=$(printf '%s' "$stripped" | sed -E "s/^[[:space:]]*-[[:space:]]*//; s/^[[:space:]]+//; s/[[:space:]]+$//; s/^[\"']//; s/[\"']$//")
            if [[ $cleaned =~ ^(.*):([0-9]{1,5}):8443(/tcp)?$ ]]; then
                matches+=("${BASH_REMATCH[1]}|${BASH_REMATCH[2]}")
            elif [[ $cleaned =~ ^([0-9]{1,5}):8443(/tcp)?$ ]]; then
                matches+=("0.0.0.0|${BASH_REMATCH[1]}")
            elif [[ $cleaned =~ (^|:)8443(/tcp)?$ ]] ||
                [[ $stripped =~ ^[[:space:]]*(-[[:space:]]*)?target:[[:space:]]*[\"\']?8443[\"\']?[[:space:]]*$ ]]; then
                printf 'UNPARSEABLE\n'
                return 0
            fi
        done < "$file"
        if (( ${#matches[@]} == 0 )); then
            printf 'NONE\n'
        elif (( ${#matches[@]} == 1 )); then
            printf '%s\n' "${matches[0]}"
        else
            printf 'UNPARSEABLE\n'
        fi
    }

    local grpc_bind=${UNHOST_GRPC_BIND:-}
    local grpc_port=${UNHOST_GRPC_PORT:-}
    local legacy_grpc=''
    if [[ ! -s grpc-bind.txt && -s compose.yaml ]] && [[ -z $grpc_bind || -z $grpc_port ]]; then
        legacy_grpc=$(parse_legacy_grpc_from_compose compose.yaml)
        if [[ $legacy_grpc == UNPARSEABLE ]]; then
            if [[ $grpc_bind != none && ( -z $grpc_bind || -z $grpc_port ) ]]; then
                die 'Existing compose.yaml has a custom port 8443 mapping that could not be migrated automatically. Set UNHOST_GRPC_BIND and UNHOST_GRPC_PORT explicitly.'
            fi
        fi
    fi

    if [[ -z $grpc_bind ]]; then
        if [[ -s grpc-bind.txt ]]; then
            IFS= read -r grpc_bind < grpc-bind.txt || [[ -n $grpc_bind ]]
        elif [[ $legacy_grpc == NONE ]]; then
            grpc_bind=none
            printf '%s\n' 'Existing installation does not publish port 8443; keeping UNHOST_GRPC_BIND=none. Pass UNHOST_GRPC_BIND=0.0.0.0 to enable remote agents.'
        elif [[ -n $legacy_grpc && $legacy_grpc != UNPARSEABLE ]]; then
            grpc_bind=${legacy_grpc%|*}
            printf 'Preserving existing gRPC bind address (%s) from compose.yaml.\n' "$grpc_bind"
        else
            grpc_bind=0.0.0.0
        fi
    fi

    if [[ -z $grpc_port ]]; then
        if [[ -s grpc-port.txt ]]; then
            IFS= read -r grpc_port < grpc-port.txt || [[ -n $grpc_port ]]
        elif [[ -n $legacy_grpc && $legacy_grpc != NONE && $legacy_grpc != UNPARSEABLE ]]; then
            grpc_port=${legacy_grpc#*|}
        else
            grpc_port=8443
        fi
    fi
    local grpc_port_mapping
    grpc_port_mapping=$(format_grpc_port_mapping "$grpc_bind" "$grpc_port")

    local image=${UNHOST_IMAGE:-}
    if [[ -z $image && -s image.txt ]]; then
        IFS= read -r image < image.txt || [[ -n $image ]]
    fi
    image=${image:-chopstickleg/unhost:latest}
    validate_image_ref "$image" || die 'UNHOST_IMAGE is not a valid image reference.'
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
    local app_uid
    app_uid=$(docker_local image inspect --format '{{.Config.User}}' "$image") ||
        die 'Could not determine the UnHost container user.'
    [[ $app_uid =~ ^[1-9][0-9]*$ ]] || die 'The UnHost image must specify a numeric non-root user.'

    if [[ ! -s bootstrap.txt ]]; then
        head -c 32 /dev/urandom | base64 > bootstrap.txt.tmp
        mv -f bootstrap.txt.tmp bootstrap.txt
    fi
    chown "$app_uid" bootstrap.txt
    chmod 0400 bootstrap.txt

    {
        cat <<EOF
services:
  unhost:
    image: "$image"
    restart: unless-stopped
    ports:
      - "127.0.0.1:$port:8080"
EOF
        if [[ -n $grpc_port_mapping ]]; then
            printf '      - "%s"\n' "$grpc_port_mapping"
        fi
        cat <<EOF
    group_add:
      - "$socket_gid"
    environment:
      UnHost__BootstrapSecretFile: /run/secrets/bootstrap
    volumes:
      - unhost-data:/data
      - unhost-caddy-admin:/run/unhost-caddy
      - type: bind
        source: $socket
        target: $socket
        bind:
          create_host_path: false
    secrets:
      - bootstrap
volumes:
  unhost-data:
  unhost-caddy-admin:
    name: unhost-caddy-admin
    labels:
      unhost.ingress.admin: "true"
secrets:
  bootstrap:
    file: ./bootstrap.txt
EOF
    } > compose.yaml.tmp
    mv -f compose.yaml.tmp compose.yaml

    compose() {
        docker_local compose --file "$install_dir/compose.yaml" --project-name unhost "$@"
    }
    compose up -d || die 'Compose could not start UnHost. Review the error above.'
    compose exec -T unhost sh -c 'test -S /var/run/docker.sock && test -w /var/run/docker.sock' ||
        die 'The UnHost container cannot write to the Docker socket. Check the mount, socket permissions, and supplemental GID.'
    compose exec -T unhost sh -c 'test -r /run/secrets/bootstrap' ||
        die 'The UnHost container cannot read the bootstrap secret. Check the secret file permissions.'

    local url="http://127.0.0.1:$port"
    local attempt status
    for ((attempt = 0; attempt < 30; attempt++)); do
        if status=$(curl --noproxy '*' -fsS --max-time 2 "$url/api/status" </dev/null 2>/dev/null) &&
            [[ $status == *'"setupComplete":false'* || $status == *'"setupComplete":true'* ]]; then
            printf '%s\n' "$image" > image.txt.tmp
            mv -f image.txt.tmp image.txt
            printf '%s\n' "$grpc_bind" > grpc-bind.txt.tmp
            mv -f grpc-bind.txt.tmp grpc-bind.txt
            printf '%s\n' "$grpc_port" > grpc-port.txt.tmp
            mv -f grpc-port.txt.tmp grpc-port.txt
            printf 'UnHost is running at %s on this server.\n' "$url"
            if [[ -n $grpc_port_mapping ]]; then
                printf 'Remote agent gRPC endpoint is listening on %s.\n' "${grpc_port_mapping%:8443}"
            else
                printf '%s\n' 'Remote agent gRPC port is not published (UNHOST_GRPC_BIND=none).'
            fi
            if [[ $status == *'"setupComplete":false'* ]]; then
                printf 'For first-run setup, read the bootstrap secret with sudo cat %s/bootstrap.txt\n' "$install_dir"
            fi
            printf 'If connecting remotely, forward port %s over SSH.\n' "$port"
            exit 0
        fi
        sleep 1
    done

    die "UnHost did not respond at $url/api/status. Inspect: docker compose -p unhost -f $install_dir/compose.yaml logs unhost"
}

main "$@"
