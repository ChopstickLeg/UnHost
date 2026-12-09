# Ingress benchmark vs Dokploy

This benchmark compares candidate cluster ingress proxies for UnHost against a matched Dokploy deployment on the same Linux VM, application image, TLS certificate, and traffic profile. It fulfills [issue #4](https://github.com/ChopstickLeg/UnHost/issues/4) and establishes the procedure that release qualification ([#16](https://github.com/ChopstickLeg/UnHost/issues/16)) repeats.

## Decision

UnHost uses **Caddy** (`caddy:2-alpine`) for cluster ingress. See [ADR 0011](../../docs/adr/0011-use-caddy-for-cluster-ingress.md).

- UnHost + Caddy uses **85.26 MiB** of idle platform memory compared to Dokploy's **615.26 MiB** (7.2x less, saving 530 MiB).
- Among candidates with native automatic HTTPS (ACME), Caddy uses the least idle memory (**11.07 MiB** vs Traefik's **17.51 MiB**) and post-load memory (**103.31 MiB** total vs **124.50 MiB**).
- Caddy delivered the lowest tail latency of all HTTPS candidates (p95 **15.7 ms**, p99 **21.8 ms**) at **7,874 req/s**.
- Nginx used less proxy memory (**4.89 MiB**), but lacks built-in ACME certificate management. Adding an ACME sidecar container and reload loop removes its simplicity advantage and closes the 6 MiB gap, while Nginx also had higher p95/p99 latency (**19.8 ms** / **28.9 ms**) under HTTP/2 TLS load.
- A separate Kestrel/YARP proxy was not chosen because [ADR 0005](../../docs/adr/0005-keep-application-ingress-in-each-cluster.md) requires cluster ingress to run independently of UnHost. Neither Kestrel nor YARP includes native ACME provisioning and renewal, so UnHost would have to build and maintain certificate management instead of using Caddy's single 11 MiB binary.

## Measured results

All runs executed on **2026-12-09** on a fresh rollback of the same Proxmox VM (`unhost-bench`):

- **Host:** Ubuntu 24.04.5 LTS, kernel `6.8.0-142-generic`, 4 vCPUs (AMD Ryzen 5 3600, `cpu: host`), 4 GiB RAM, 0 swap
- **Runtime:** Docker Engine `29.10.1`, Docker Compose `v5.8.1`, cgroup v2
- **Load generator:** `hey` `0.1.4` (5s warmup + 30s measured at concurrency 50, verified TLS against local CA, HTTP/2 over HTTPS for all ingress runs, 0 errors across all runs)

### Platform summary

Idle memory is cgroup v2 working set (`memory.current - inactive_file`), measured after settling with zero traffic. Idle CPU is the cgroup v2 `cpu.stat` `usage_usec` delta over a 60-second window expressed as a percentage of one CPU core. Platform totals include every control-plane, database, and ingress container and exclude the test application container.

| Scenario | Platform containers | Platform idle working set | Platform idle anon | Proxy idle working set | Platform idle CPU | Post-load platform working set | Throughput (req/s) | Avg latency | p50 (+added) | p95 (+added) | p99 (+added) | Native ACME |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Direct Swarm app (HTTP baseline) | 0 | 0.00 MiB | 0.00 MiB | n/a | 0.0000% | 0.00 MiB | 16,070 | 3.1 ms | 2.2 ms | 8.8 ms | 12.7 ms | n/a |
| Dokploy v0.31.8 (Traefik v3.8.0) | 3 | 615.26 MiB | 479.50 MiB | 21.97 MiB | 0.2378% | 646.50 MiB | 7,305 | 6.8 ms | 5.2 ms (+3.0 ms) | 17.8 ms (+9.0 ms) | 25.4 ms (+12.7 ms) | Yes |
| UnHost + Caddy v2.11.9 | 2 | 85.26 MiB | 39.23 MiB | 11.07 MiB | 0.0165% | 103.31 MiB | 7,874 | 6.3 ms | 5.2 ms (+3.0 ms) | 15.7 ms (+6.9 ms) | 21.8 ms (+9.1 ms) | Yes |
| UnHost + Traefik v3.8.0 | 2 | 90.40 MiB | 44.21 MiB | 17.51 MiB | 0.0164% | 124.50 MiB | 8,108 | 6.2 ms | 4.5 ms (+2.3 ms) | 16.0 ms (+7.2 ms) | 22.8 ms (+10.1 ms) | Yes |
| UnHost + Nginx 1.27.5 | 2 | 77.98 MiB | 31.69 MiB | 4.89 MiB | 0.0166% | 79.27 MiB | 7,497 | 6.7 ms | 3.7 ms (+1.5 ms) | 19.8 ms (+11.0 ms) | 28.9 ms (+16.2 ms) | No |

### Per-container idle breakdown

| Scenario | Container | Role | Working set | `memory.current` | Anon | Idle CPU |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| Dokploy v0.31.8 | `dokploy` | platform | 551.14 MiB | 580.29 MiB | 445.82 MiB | 0.1997% |
| Dokploy v0.31.8 | `dokploy-postgres` | platform | 42.15 MiB | 80.93 MiB | 13.07 MiB | 0.0195% |
| Dokploy v0.31.8 | `dokploy-traefik` | platform | 21.97 MiB | 21.99 MiB | 20.61 MiB | 0.0186% |
| Dokploy v0.31.8 | `bench-app` | app | 1.68 MiB | 1.68 MiB | 1.20 MiB | 0.0001% |
| UnHost + Caddy | `unhost` | platform | 74.19 MiB | 74.98 MiB | 28.95 MiB | 0.0153% |
| UnHost + Caddy | `unhost-caddy` | platform | 11.07 MiB | 11.13 MiB | 10.27 MiB | 0.0012% |
| UnHost + Caddy | `bench-app` | app | 6.88 MiB | 6.89 MiB | 1.03 MiB | 0.0000% |
| UnHost + Traefik | `unhost` | platform | 72.89 MiB | 73.69 MiB | 27.68 MiB | 0.0163% |
| UnHost + Traefik | `unhost-traefik` | platform | 17.51 MiB | 17.54 MiB | 16.52 MiB | 0.0001% |
| UnHost + Traefik | `bench-app` | app | 6.90 MiB | 6.91 MiB | 1.14 MiB | 0.0000% |
| UnHost + Nginx | `unhost` | platform | 73.09 MiB | 73.89 MiB | 27.72 MiB | 0.0162% |
| UnHost + Nginx | `unhost-nginx` | platform | 4.89 MiB | 4.97 MiB | 3.96 MiB | 0.0004% |
| UnHost + Nginx | `bench-app` | app | 6.95 MiB | 6.96 MiB | 1.19 MiB | 0.0006% |

## Pinned versions and digests

| Component | Version / Tag | Digest / Commit |
| --- | --- | --- |
| Test application | `traefik/whoami:v1.10.3` | `sha256:43a68d10b9dfcfc3ffbfe4dd42100dc9aeaf29b3a5636c856337a5940f1b4f1c` |
| UnHost | Native AOT build from `main` | commit `3ce64dd` (image `sha256:ec71e16e0019f4a7c2f1e31c09615db991956691c7af923b4f99b026174c0836`) |
| Dokploy | `dokploy/dokploy:v0.31.8` | `sha256:2540a406b4256c74236e7fbd3ebeb093d0a3b4694134238eb83abba01f29e329` |
| Dokploy Postgres | `postgres:16` | `sha256:ce81150802644ddfac1db4da9e63be6f2a3818aa6ee98a7a28838aeea65dc37a` |
| Traefik (Dokploy and UnHost) | `traefik:v3.8.0` | `sha256:00c9734983e74ae35a1fc18eaee9e9da13f3dde95c4e45b3b8c3b60e0dbd2d17` |
| Caddy | `caddy:2-alpine` (`v2.11.9`) | `sha256:003a97808e781aa9f7e75cc2f43d34d461099031faf5e20faefb9f61126836f0` |
| Nginx | `nginx:1.27-alpine` (`1.27.5`) | `sha256:65645c7bb6a0661892a8b03b89d0743208a18dd2f3f17a54ef4b76fb8e2f2a10` |

## Repeatable procedure

### 1. Prepare a clean base VM snapshot

Start with Ubuntu 24.04 (4 vCPUs, 4 GiB RAM, cgroup v2) and install Docker Engine, `hey`, `jq`, `openssl`, and a trusted local CA with a leaf certificate for `app.bench.local`:

```bash
sudo apt-get update
sudo apt-get install -y ca-certificates curl jq openssl hey
# Install Docker Engine + Compose plugin from download.docker.com
# Generate /opt/bench/tls/{ca.pem,cert.pem,key.pem} for SAN=DNS:app.bench.local
sudo cp /opt/bench/tls/ca.pem /usr/local/share/ca-certificates/unhost-bench-ca.crt
sudo update-ca-certificates
sudo cp benchmarks/ingress/measure.sh /opt/bench/measure.sh
sudo chmod +x /opt/bench/measure.sh
```

Take a VM snapshot (`clean-base`) before initializing Swarm or installing any platform. Roll back to `clean-base` before each scenario so every run starts from the same clean kernel and Docker daemon state. Ensure `/etc/hosts` maps `127.0.0.1 app.bench.local` at the start of each run.

### 2. Direct Swarm baseline

Initialize Swarm, publish `traefik/whoami` directly on port 8081, and measure:

```bash
sudo docker swarm init --advertise-addr <VM_IP>
sudo docker service create --name bench-app --replicas 1 \
  --publish published=8081,target=80,mode=host \
  traefik/whoami@sha256:43a68d10b9dfcfc3ffbfe4dd42100dc9aeaf29b3a5636c856337a5940f1b4f1c
sudo /opt/bench/measure.sh direct-baseline http://127.0.0.1:8081 '^bench-app' 15 30 30 50
```

### 3. Dokploy baseline

Roll back to `clean-base`, install Dokploy `v0.31.8`, deploy `bench-app` onto `dokploy-network`, add the `app.bench.local` TLS route under `/etc/dokploy/traefik/dynamic/`, and measure:

```bash
curl -sSL https://dokploy.com/install.sh | sudo ADVERTISE_ADDR=<VM_IP> sh
# Remove the empty `routers: {}` stub in /etc/dokploy/traefik/dynamic/dokploy.yml
# if Traefik v3.8.0 rejects it on fresh install.
sudo sed -i '/^  routers: {}$/d' /etc/dokploy/traefik/dynamic/dokploy.yml
sudo cp /opt/bench/tls/cert.pem /etc/dokploy/traefik/dynamic/certificates/bench-cert.pem
sudo cp /opt/bench/tls/key.pem /etc/dokploy/traefik/dynamic/certificates/bench-key.pem
# Write /etc/dokploy/traefik/dynamic/bench-app.yml routing Host(`app.bench.local`) -> http://bench-app:80
sudo docker service create --name bench-app --network dokploy-network --replicas 1 \
  traefik/whoami@sha256:43a68d10b9dfcfc3ffbfe4dd42100dc9aeaf29b3a5636c856337a5940f1b4f1c
sudo /opt/bench/measure.sh dokploy https://app.bench.local/ '^bench-app' 15 60 30 50
```

### 4. UnHost + ingress candidates

Roll back to `clean-base`, install UnHost (or start the local Native AOT image using the `install.sh` Compose layout), complete first-run setup (`POST /api/auth/setup`), initialize Swarm and the attachable `unhost-ingress` overlay network, and deploy `bench-app` onto `unhost-ingress`.

Then start one candidate per clean rollback, attached to `unhost-ingress` on ports 80/443 with `/opt/bench/tls/{cert,key}.pem` routing `app.bench.local` to `http://bench-app:80`, and run:

```bash
sudo /opt/bench/measure.sh unhost-<candidate> https://app.bench.local/ '^bench-app' 15 60 30 50
```

## Scale-to-zero wake handler path

[ADR 0005](../../docs/adr/0005-keep-application-ingress-in-each-cluster.md) requires sleeping applications to keep their HTTPS route active, hold the first request until readiness up to an operator-configured timeout, and return `HTTP 503` with a retry hint on timeout.

With Caddy, each cluster runs Caddy alongside a lightweight cluster-local wake handler on the `unhost-ingress` overlay network (for example `unhost-wake:8080`).

1. **Normal state (replicas >= 1):** Caddy routes `https://<hostname>` directly to `http://<service-name>:<port>` with zero wake-handler overhead on the hot path.
2. **Scale-to-zero transition:** When an application scales to 0 replicas, UnHost (or the cluster-local idle watcher) updates only that route's upstream in Caddy's JSON Admin API (`127.0.0.1:2019`, persisted to Caddy's config volume) from `<service-name>:<port>` to `unhost-wake:8080`, preserving the original `Host` header. The TLS certificate and route stay active.
3. **First request while sleeping:** Caddy terminates TLS and proxies the request to `unhost-wake:8080`. The wake handler looks up the Swarm service for `Host`, scales it from 0 to 1, and polls task readiness up to the operator-configured timeout.
4. **Ready or timeout:**
   - If the service becomes ready before the timeout, the wake handler proxies the held request to `<service-name>:<port>` and switches Caddy's upstream for `<hostname>` back to `<service-name>:<port>` so subsequent requests bypass the wake handler.
   - If the timeout expires first, the wake handler returns `HTTP 503 Service Unavailable` with a `Retry-After` header.
5. **Control-plane outage:** Because Caddy and the wake handler live in the cluster and persist route state locally, sleeping and awake apps continue to serve and wake even while UnHost is stopped.
