# Use Caddy for cluster ingress

Use Caddy (`caddy:2-alpine`) as the cluster-local HTTPS reverse proxy for deployed Swarm applications. In matched benchmarks on the same Ubuntu 24.04 host ([ingress benchmark](../../benchmarks/ingress/README.md)), UnHost with Caddy used 85.26 MiB of idle platform memory compared to Dokploy's 615.26 MiB, while delivering lower p95 and p99 latency than both Dokploy's Traefik and Nginx. Caddy provides native automatic HTTPS certificate provisioning and renewal in a single 11 MiB process without mounting the Docker socket into the edge proxy.

For post-MVP scale-to-zero, Caddy keeps the hostname route and TLS certificate active while switching a sleeping application's upstream via its local admin API to a cluster-local wake handler. The wake handler scales the Swarm service up, waits up to the configured timeout for readiness, forwards the held request and restores the direct upstream when ready, or returns HTTP 503 with a `Retry-After` header on timeout.
