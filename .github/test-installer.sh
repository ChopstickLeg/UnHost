#!/usr/bin/env bash
set -euo pipefail

# These scenarios stop, uninstall, or reconfigure the host's Docker Engine.
[[ ${GITHUB_ACTIONS:-} == true && ${RUNNER_ENVIRONMENT:-} == github-hosted ]] ||
    { echo 'Run this test on a disposable GitHub-hosted VM.' >&2; exit 1; }

if [[ $# == 1 ]]; then
    installer_script=api
    host_state=$1
elif [[ $# == 2 ]]; then
    installer_script=$1
    host_state=$2
else
    echo 'Usage: test-installer.sh [api|agent] <clean|stopped|manager|worker>' >&2
    exit 1
fi

case $installer_script in
    api|agent) ;;
    *) echo "Unknown installer script: $installer_script" >&2; exit 1 ;;
esac

test_dir=$(mktemp -d)
registry_pid=
cleanup() {
    if [[ -n $registry_pid ]]; then
        kill "$registry_pid" 2>/dev/null || true
    fi
    rm -rf -- "$test_dir"
}
trap cleanup EXIT

if [[ $host_state == worker ]]; then
    # The host joins a second Engine running as the manager on its bridge network.
    docker run --privileged -d --name installer-swarm-manager docker:28-dind \
        dockerd --host=unix:///var/run/docker.sock
    for ((attempt = 0; attempt < 30; attempt++)); do
        if docker exec installer-swarm-manager docker info >/dev/null 2>&1; then
            break
        fi
        sleep 1
    done
    manager_ip=$(docker inspect -f '{{.NetworkSettings.Networks.bridge.IPAddress}}' installer-swarm-manager)
    docker exec installer-swarm-manager docker swarm init --advertise-addr "$manager_ip" >/dev/null
    token=$(docker exec installer-swarm-manager docker swarm join-token -q worker)
    docker swarm join --token "$token" "$manager_ip:2377"
    [[ $(docker info -f '{{.Swarm.LocalNodeState}} {{.Swarm.ControlAvailable}}') == 'active false' ]]

    if [[ $installer_script == api ]]; then
        # shellcheck disable=SC2024
        if sudo bash install.sh >"$test_dir/output" 2>&1; then
            echo 'Installer unexpectedly accepted a Swarm worker.' >&2
            exit 1
        fi
        output=$(cat "$test_dir/output")
        printf '%s\n' "$output"
        [[ $output == *'This host is a Swarm worker.'* ]]
        sudo test ! -e /opt/unhost
    else
        # shellcheck disable=SC2024
        if sudo env \
            UNHOST_CONTROL_PLANE_URL=https://127.0.0.1:8443 \
            UNHOST_CA_FINGERPRINT=test-fingerprint \
            UNHOST_JOIN_TOKEN=test-token \
            UNHOST_CLUSTER_ID=worker-test-1234 \
            bash install-agent.sh >"$test_dir/output" 2>&1; then
            echo 'Agent installer unexpectedly accepted a Swarm worker.' >&2
            exit 1
        fi
        output=$(cat "$test_dir/output")
        printf '%s\n' "$output"
        [[ $output == *'This host is a Swarm worker.'* ]]
        sudo test ! -e /opt/unhost-agent
    fi
    exit 0
fi

# Run the fixture registry directly on the VM so it survives stopping or
# removing Docker.
registry_container=$(docker create registry:2)
docker cp "$registry_container:/bin/registry" "$test_dir/registry"
docker rm "$registry_container" >/dev/null
cat >"$test_dir/registry.yaml" <<EOF
version: 0.1
storage:
  filesystem:
    rootdirectory: $test_dir/images
http:
  addr: 127.0.0.1:5000
EOF
"$test_dir/registry" serve "$test_dir/registry.yaml" >"$test_dir/registry.log" 2>&1 &
registry_pid=$!
curl -fsS --retry 10 --retry-connrefused --retry-delay 1 http://127.0.0.1:5000/v2/ >/dev/null

cluster_id=12345678-abcd-ef01-2345-6789abcdef01
broken_agent_image=127.0.0.1:5000/unhost-agent-broken:BrokenTag

if [[ $installer_script == api ]]; then
    image=127.0.0.1:5000/unhost-fixture:CI
    docker build -t "$image" - <<'EOF'
FROM busybox:1.37
RUN mkdir -p /www/api && printf '%s\n' '{"setupComplete":false}' > /www/api/status
USER 1654
CMD ["httpd", "-f", "-p", "8080", "-h", "/www"]
EOF
    docker push "$image"
else
    image=127.0.0.1:5000/unhost-agent-fixture:CI
    # Sleep 4s before persisting credentials to verify install-agent.sh waits for delayed enrollment.
    docker build -t "$image" - <<EOF
FROM busybox:1.37
RUN mkdir -p /data && chown 1654 /data
USER 1654
CMD ["sh", "-c", "if [ ! -s /data/agent.pem ]; then sleep 4; printf '%s\n' '$cluster_id' > /data/cluster-id.txt && printf '%s\n' ca > /data/ca.crt && printf '%s\n' key > /data/agent.pem; fi; sleep 300"]
EOF
    docker push "$image"

    docker build -t "$broken_agent_image" - <<'EOF'
FROM busybox:1.37
USER 1654
CMD ["sh", "-c", "echo simulated-crash >&2; exit 1"]
EOF
    docker push "$broken_agent_image"
fi

case $host_state in
    clean)
        if [[ $installer_script == api ]]; then
            expected='Installing Docker Engine and Compose.'
        else
            expected='Installing Docker Engine.'
        fi
        sudo systemctl stop docker.service docker.socket
        packages=()
        for package in docker-ce docker-ce-cli docker-ce-rootless-extras docker-buildx-plugin \
            docker-compose-plugin containerd.io docker.io docker-compose-v2 containerd runc; do
            if [[ $(dpkg-query -W -f='${db:Status-Status}' "$package" 2>/dev/null) == installed ]]; then
                packages+=("$package")
            fi
        done
        (( ${#packages[@]} > 0 ))
        sudo apt-get purge -y "${packages[@]}"
        sudo rm -f /var/run/docker.sock
        # Bash can still resolve the executable from its command cache after apt removes it.
        hash -r
        ! command -v docker && ! command -v dockerd && [[ ! -S /var/run/docker.sock ]] ||
            { echo 'The runner still has Docker installed.' >&2; exit 1; }
        for source in /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do
            [[ -f $source ]] || continue
            if [[ $(<"$source") == *download.docker.com/linux/* ]]; then
                sudo mv -- "$source" "$source.disabled-for-unhost-test"
            fi
        done
        ;;
    stopped)
        expected='Starting the Docker Engine service.'
        sudo systemctl stop docker.service docker.socket
        if sudo docker info >/dev/null 2>&1; then
            echo 'Docker should be unreachable before the installer runs.' >&2
            exit 1
        fi
        ;;
    manager)
        expected='Swarm manager detected.'
        docker swarm init >/dev/null
        ;;
    *)
        echo "Unknown host state: $host_state" >&2
        exit 1
        ;;
esac

if [[ $installer_script == api ]]; then
    # Exercise piped stdin invocation (matching curl -fsSL ... | sudo bash).
    # shellcheck disable=SC2002
    cat install.sh | sudo env UNHOST_IMAGE="$image" bash | tee "$test_dir/output"
    output=$(cat "$test_dir/output")
    [[ $output == *"$expected"* ]]
    [[ $output == *'UnHost is running at http://127.0.0.1:8080'* ]]
    [[ $output == *'Remote agent gRPC endpoint is listening on 0.0.0.0:8443.'* ]]
    [[ $(curl -fsS http://127.0.0.1:8080/api/status) == '{"setupComplete":false}' ]]
    sudo docker compose version
    pinned_image=$(sudo cat /opt/unhost/image.txt)
    [[ $pinned_image =~ ^127\.0\.0\.1:5000/unhost-fixture@sha256:[a-f0-9]{64}$ ]]
    sudo grep -q '"0.0.0.0:8443:8443"' /opt/unhost/compose.yaml

    if [[ $host_state == clean ]]; then
        sudo test -s /etc/apt/sources.list.d/unhost-docker.sources
        sudo test -s /etc/apt/keyrings/unhost-docker.asc
    fi

    if [[ $host_state == stopped ]]; then
        bootstrap_checksum=$(sudo sha256sum /opt/unhost/bootstrap.txt)
        # Remove the newline to also exercise a manually edited, otherwise valid pin.
        printf '%s' "$pinned_image" | sudo tee /opt/unhost/image.txt >/dev/null
        kill "$registry_pid"
        wait "$registry_pid" || true
        registry_pid=
        sudo env UNHOST_GRPC_BIND=none bash install.sh
        [[ $(sudo cat /opt/unhost/image.txt) == "$pinned_image" ]]
        [[ $(sudo sha256sum /opt/unhost/bootstrap.txt) == "$bootstrap_checksum" ]]
        if sudo grep -q ':8443' /opt/unhost/compose.yaml; then
            echo 'Unexpected 8443 port mapping when UNHOST_GRPC_BIND=none.' >&2
            exit 1
        fi
        # Image-only rerun must preserve UNHOST_GRPC_BIND=none rather than republishing 0.0.0.0:8443.
        sudo env UNHOST_IMAGE="$pinned_image" bash install.sh
        if sudo grep -q ':8443' /opt/unhost/compose.yaml; then
            echo 'Image-only rerun unexpectedly republished port 8443.' >&2
            exit 1
        fi
        # Legacy compose.yaml with a private gRPC mapping (and no grpc-bind.txt/grpc-port.txt) must preserve its bind and host port.
        sudo rm -f /opt/unhost/grpc-bind.txt /opt/unhost/grpc-port.txt
        sudo sed -i 's|"127.0.0.1:8080:8080"|"127.0.0.1:8080:8080"\n      - "127.0.0.1:9443:8443"|' /opt/unhost/compose.yaml
        sudo env UNHOST_IMAGE="$pinned_image" bash install.sh
        sudo grep -q '"127.0.0.1:9443:8443"' /opt/unhost/compose.yaml
        [[ $(sudo cat /opt/unhost/grpc-bind.txt) == '127.0.0.1' ]]
        [[ $(sudo cat /opt/unhost/grpc-port.txt) == '9443' ]]
    fi
else
    container_name=unhost-agent-12345678
    data_volume="unhost-agent-$cluster_id"

    # Exercise piped stdin invocation (matching curl -fsSL ... | sudo env ... bash).
    # shellcheck disable=SC2002
    cat install-agent.sh | sudo env \
        UNHOST_AGENT_IMAGE="$image" \
        UNHOST_CONTROL_PLANE_URL=https://10.0.0.10:8443 \
        UNHOST_CA_FINGERPRINT=0123456789abcdef \
        UNHOST_CA_CERTIFICATE=dGVzdC1jYQ== \
        UNHOST_JOIN_TOKEN=test-join-token \
        UNHOST_CLUSTER_ID="$cluster_id" \
        bash | tee "$test_dir/output"
    output=$(cat "$test_dir/output")
    [[ $output == *"$expected"* ]]
    [[ $output == *"UnHost agent container $container_name is running"* ]]

    pinned_image=$(sudo cat "/opt/unhost-agent/$cluster_id/image.txt")
    [[ $pinned_image =~ ^127\.0\.0\.1:5000/unhost-agent-fixture@sha256:[a-f0-9]{64}$ ]]
    [[ $(sudo cat "/opt/unhost-agent/$cluster_id/control-plane-url.txt") == 'https://10.0.0.10:8443' ]]
    [[ $(sudo docker volume inspect --format '{{index .Labels "unhost.ingress.admin"}}' unhost-caddy-admin) == true ]]
    sudo docker volume inspect "$data_volume" >/dev/null
    [[ $(sudo docker container inspect --format '{{.State.Running}}' "$container_name") == true ]]
    container_env=$(sudo docker container inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container_name")
    [[ $container_env == *'UNHOST_CONTROL_PLANE_URL=https://10.0.0.10:8443'* ]]
    [[ $container_env == *'UNHOST_JOIN_TOKEN=test-join-token'* ]]
    [[ $container_env == *'UNHOST_CA_FINGERPRINT=0123456789abcdef'* ]]
    [[ $container_env == *'UNHOST_CA_CERTIFICATE=dGVzdC1jYQ=='* ]]
    [[ $container_env == *"UNHOST_AGENT_IMAGE_DIGEST=${pinned_image#*@}"* ]]

    if [[ $host_state == clean ]]; then
        sudo test -s /etc/apt/sources.list.d/unhost-docker.sources
        sudo test -s /etc/apt/keyrings/unhost-docker.asc
    fi

    if [[ $host_state == stopped ]]; then
        # Failed upgrade must roll back and restore the working container.
        # shellcheck disable=SC2024
        if sudo env UNHOST_CLUSTER_ID="$cluster_id" UNHOST_AGENT_IMAGE="$broken_agent_image" bash install-agent.sh >"$test_dir/rollback" 2>&1; then
            echo 'Agent installer unexpectedly succeeded with a crashing image.' >&2
            exit 1
        fi
        [[ $(sudo docker container inspect --format '{{.State.Running}}' "$container_name") == true ]]
        [[ $(sudo docker container inspect --format '{{.Config.Image}}' "$container_name") == "$pinned_image" ]]

        # Exercise idempotent re-run / upgrade after enrollment without saved URL file or registry.
        sudo rm -f "/opt/unhost-agent/$cluster_id/control-plane-url.txt"
        printf '%s' "$pinned_image" | sudo tee "/opt/unhost-agent/$cluster_id/image.txt" >/dev/null
        kill "$registry_pid"
        wait "$registry_pid" || true
        registry_pid=
        sudo env UNHOST_CLUSTER_ID="$cluster_id" bash install-agent.sh
        [[ $(sudo cat "/opt/unhost-agent/$cluster_id/image.txt") == "$pinned_image" ]]
        [[ $(sudo cat "/opt/unhost-agent/$cluster_id/control-plane-url.txt") == 'https://10.0.0.10:8443' ]]
        upgraded_env=$(sudo docker container inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container_name")
        [[ $upgraded_env == *'UNHOST_CONTROL_PLANE_URL=https://10.0.0.10:8443'* ]]
        [[ $upgraded_env != *'UNHOST_JOIN_TOKEN='* ]]
    fi
fi
