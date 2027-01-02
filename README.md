# UnHost

UnHost is a self-hosted application deployment platform for Docker Swarm, built to explore .NET Native AOT.

See the [roadmap](docs/roadmap.md) for the first release and follow-up work, and the [glossary](CONTEXT.md) for project terminology.

## Tests and CI

Install .NET 11, Node.js 24, and the UI dependencies, then run the C# unit and integration tests from the repository root:

```powershell
npm.cmd ci --prefix unhost-ui
dotnet test UnHost.slnx --configuration Release -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false --filter "Category!=Smoke" --logger "trx;LogFileName=backend.trx" --results-directory TestResults
npm.cmd run build --prefix unhost-ui
npm.cmd run test:ci --prefix unhost-ui
```

The C# suite uses xUnit, the real Minimal API through `WebApplicationFactory`, and isolated SQLite databases. It checks bootstrap validation and concurrency, authentication, lockout, CSRF, migration history, and conflicting database writes. `UnHost:DataDirectory` selects the directory for the database and cookie keys, and defaults to the working directory. Each test installation uses its own temporary directory.

The TypeScript suite uses Vitest. Auth-client unit tests mock HTTP responses. Vue integration tests mount the real app and auth client to check setup, login, session restoration, duplicate submission, errors, and logout. Tests are included in the TypeScript type check. Use `npm.cmd run test:watch --prefix unhost-ui` during development.

Run the published Linux Native AOT smoke test with Docker Desktop in Linux container mode:

```powershell
docker build --tag unhost-ci:local .
$env:UNHOST_SMOKE_IMAGE = 'unhost-ci:local'
dotnet test UnHost.slnx --configuration Release -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false --filter "Category=Smoke" --logger "trx;LogFileName=smoke.trx" --results-directory TestResults
```

The smoke test starts a temporary container and volume. It checks the bundled UI and assets, bootstrap and password errors, account creation, protected API access, login, logout, and operator/session persistence after deleting and recreating the container. It removes its container and volume when finished. This HTTP-level session check replays the issued cookie directly.

Run the Playwright browser tests against the same published image:

```powershell
npm.cmd exec --prefix unhost-ui -- playwright install chromium
$env:UNHOST_SMOKE_IMAGE = 'unhost-ci:local'
npm.cmd run test:e2e --prefix unhost-ui
```

Playwright starts a fresh container and volume for each test and drives headless Chromium through the actual UI. It checks bootstrap and password errors, account creation, rejected sign-in, anonymous access, login, reload, session restoration after container recreation, and logout. The browser manages cookies normally and all API requests reach the Native AOT executable. No responses or application modules are mocked. Each test cleans up its container and volume. Reports go to `TestResults/browser.xml` and `TestResults/playwright-report`; failed tests retain screenshots, traces, and container logs in the report artifacts. Browser tests are included in the TypeScript type check.

[CI](.github/workflows/ci.yml) runs on pull requests, pushes to `main`, and manual dispatch. C# and TypeScript checks must pass before it builds the Linux x64 Native AOT image and runs the HTTP smoke tests and Playwright browser tests against it. Successful runs upload the test reports and a `unhost-linux-x64` artifact containing the executable and UI. Pushes to `main` also publish the exact tested image to `ghcr.io/chopstickleg/unhost:latest` and `ghcr.io/chopstickleg/unhost:sha-<full-commit-sha>`, using the workflow's `GITHUB_TOKEN`. Pull requests do not publish images. The repository must allow GitHub Actions and grant its token package write access for publication.

## Debug locally in Visual Studio

Use the **Debug** configuration and the **http** launch profile for `Unhost.API`. Press **F5** to use managed breakpoints. The profile uses `http://localhost:5189` and saves SQLite data and session keys in `.secrets/debug-data`.

On a fresh checkout, create `.secrets/bootstrap.txt` using the PowerShell snippet under [Run locally with Docker Compose](#run-locally-with-docker-compose). Both Visual Studio profiles read this file. Run `.\scripts\show-setup-key.ps1` to display the saved setup key. Run the Vue dev server from the repository root for hot reload.

```powershell
npm.cmd ci --prefix unhost-ui
npm.cmd run dev --prefix unhost-ui
```

Open `http://localhost:54902` and use the bootstrap secret to create your local operator. The Vue dev server proxies API requests to Visual Studio.

For Docker and Swarm breakpoints, start the isolated throwaway Docker engine (`docker:28-dind`) so Swarm changes never touch Docker Desktop, then select **Ubuntu (WSL)** and press **F5**:

```powershell
.\scripts\debug-engine.ps1 start
```

The start script needs a working host Docker engine from Ubuntu. If you use Docker Desktop, start it and enable WSL integration for Ubuntu. The **Ubuntu (WSL)** profile connects to the throwaway engine socket at `/tmp/unhost-debug-engine/docker.sock`.

Run the start script before initializing or importing the Swarm. It prepares the `unhost-caddy-admin` volume so Caddy can share `/tmp/unhost-debug-engine/caddy-admin/admin.sock` with the **Ubuntu (WSL)** profile. The socket appears when Caddy starts. Restart an existing debug session after changing the launch profile. The admin API stays off the network.

Visual Studio needs the **.NET Debugging with WSL** component, and Ubuntu needs .NET 11 on `PATH`. The profile uses the same API port and bootstrap key as the Windows profile and stores its database in `.secrets/wsl-debug-data`. Use `eth0` (or the container IP printed by the script) as the advertise address when initializing Swarm.

Run `.\scripts\reset-debug-engine.ps1` to delete the throwaway engine and its Docker data and start a fresh standalone engine. The app database is stored separately. Run `.\scripts\debug-engine.ps1 status` to check the engine or `.\scripts\debug-engine.ps1 stop` to remove it.

To wipe the WSL debug app database, stop the app and run `.\scripts\wipe-app-db.ps1`. The app creates a fresh database on its next launch. Use `-WhatIf` to preview which files the script will delete.

Use the Compose path for Linux Native AOT checks.

## Run locally with Docker Compose

Use Docker Desktop with Linux containers. From the repository root, create a local bootstrap secret once:

```powershell
New-Item -ItemType Directory -Force .secrets | Out-Null
if (-not (Test-Path .secrets/bootstrap.txt)) {
    $secretBytes = New-Object byte[] 32
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($secretBytes)
    [System.IO.File]::WriteAllText("$PWD/.secrets/bootstrap.txt", [Convert]::ToBase64String($secretBytes))
}
docker compose up --build
```

Open [http://localhost:8080](http://localhost:8080). Compose builds the existing Dockerfile, including the Vue UI, and runs the API in Development mode. Set `$env:UNHOST_PORT = '8081'` before starting to use another port. HTTP access is bound to loopback for local development; use HTTPS for remote access.

On a fresh volume, create the operator account from another PowerShell window. Replace the example password before running:

```powershell
$body = @{
    email = 'admin@example.com'
    password = 'Replace-With-Your-Own-Password1!'
    bootstrapSecret = (Get-Content .secrets/bootstrap.txt -Raw).TrimEnd("`r", "`n")
} | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri 'http://localhost:8080/api/auth/setup' -ContentType 'application/json' -Body $body
```

Then sign in through the UI. The secret stays out of Git and the image build context and mounts read-only through a Compose secret.

Re-run `docker compose up --build` after code changes. This setup runs the published Native AOT executable, so it does not provide hot reload or managed debugger attachment. Use `docker compose logs -f unhost` to follow logs. `docker compose down` stops the app and keeps the SQLite database and cookie keys in the `unhost-data` volume. To erase local data and repeat first-run setup, use `docker compose down --volumes`.

## Install on a Linux server

Run this command from a checkout on the host that will run UnHost.

```bash
sudo bash install.sh
```

The installer can install Docker Engine and the Compose plugin on Ubuntu and Debian releases supported by Docker's package repository. On other Linux distributions, install Docker Engine, the Compose plugin, and curl first. The installer checks the local Engine, stops on a Swarm worker, and starts UnHost on a standalone Engine or a manager. Swarm initialization and import are separate operator actions.

UnHost uses a named data volume and keeps its installer configuration under `/opt/unhost`. The installer pins the image digest on first install and reuses it on subsequent runs. Use `sudo UNHOST_IMAGE=ghcr.io/chopstickleg/unhost:sha-<commit> bash install.sh` to select a specific published build. The installer mounts the local Docker socket, which grants UnHost administrative access to the Engine.

The setup page listens on loopback. To open it from another machine, run `ssh -L 8080:127.0.0.1:8080 user@server` and browse to `http://localhost:8080`. Read the bootstrap secret on the server with `sudo cat /opt/unhost/bootstrap.txt`. Set `UNHOST_PORT` when running the installer to use a different port.

CI exercises the installer on separate Ubuntu VMs with Docker removed, Docker stopped, an active Swarm manager, and an active worker. The installer tests use a local fixture image. The Native AOT smoke and browser jobs exercise the UnHost application image.

## First-run setup

Mount a persistent volume at `/data`. UnHost applies the SQLite schema at startup and stores the database and cookie keys on that volume.

Before setup, generate a random bootstrap secret and save it outside the checkout. Mount it as a read-only file that the container user can read. Set `UnHost__BootstrapSecretFile` to the path inside the container. Send the secret as `bootstrapSecret` alongside `email` and `password` in a JSON request to `POST /api/auth/setup` over HTTPS. After setup succeeds, remove the secret mount and its configuration.

## Deploy to a remote swarm

1. Publish the API's agent gRPC port on an address reachable by the remote manager. The API image listens on TCP 8443 by default. The development Compose file publishes only the dashboard port. Add a mapping for 8443 on your private network and allow connections from the manager.
2. Open **Remote swarms → Add remote swarm**. Enter the reachable HTTPS address (for example `https://10.0.0.10:8443` or `https://unhost.internal:8443`) and follow the generated instructions on the remote Linux host. UnHost automatically adds that host or IP to the control plane's gRPC TLS certificate without a restart. For headless or pre-configured deployments, you can also seed extra certificate SANs with `UnHost__AgentGrpcHostnames` (comma-separated DNS names or IPs, for example `UnHost__AgentGrpcHostnames=10.0.0.10,unhost.internal`). The agent needs Docker socket access. Keep the single-use token private.
3. Select the connected manager. Choose **Initialize Swarm** for a standalone engine or **Set up ingress** if an existing swarm needs it.
4. Open **Applications** on that manager to deploy a web app or worker. Open **Public routes** to publish a managed web app. Point DNS at the remote ingress manager. The workspace URL includes both the agent and swarm IDs. Open an application to stream its logs. Set **Tail** to 0 and select **Reconnect** to see only new output.

Build the API and agent from the same revision. When upgrading the agent, recreate it with its existing `/data` volume, Docker socket and Caddy admin volume. The agent's `/data` volume stores only its mTLS identity; application ownership records, deployment history, and the control-plane CA live in the control plane's `/data` volume and should be backed up there. Run one managing agent per swarm.

To test remote ingress, run `docker build -f Dockerfile.agent -t unhost-agent:local .` and set `$env:UNHOST_SMOKE_AGENT_IMAGE = 'unhost-agent:local'` alongside `UNHOST_SMOKE_IMAGE` before running the smoke tests. Leave the agent variable unset to test local ingress.

## External Swarm services

The **External Swarm services** list shows services managed outside UnHost on local and remote Swarms. You can inspect status, tasks, and logs when the logging driver supports them. These services are read-only in the UI and API. Use the tool that deployed the service to scale, restart, update, or remove it.

## Publish a web application

Initialize or import the Swarm to create its Caddy service and ingress network. Caddy publishes TCP 80 and TCP/UDP 443 in host mode on the pinned Swarm manager, so point the application's DNS A or AAAA records at that manager's public address (or a load balancer forwarding those ports to that manager) and allow inbound TCP 80 and TCP/UDP 443. Other Swarm nodes do not automatically accept ingress traffic. If those ports are already reserved by another reverse proxy or Swarm service, free them before retrying setup. On an upgraded Compose installation, recreate the UnHost container with the new admin volume and select **Set up ingress** on the **Local cluster** page (or call `POST /api/docker/import`) to provision or repair the Caddy service.

With an authenticated operator session, use the following API calls with the selected Swarm ID:

- `POST /api/caddy?swarmId=<id>` with `{"name":"web","hostname":"app.example.com","port":8080}` creates or replaces the web application's route. The application must listen on that internal port on its container network interface.
- `GET /api/caddy/web?swarmId=<id>` reports the configured route, DNS lookup, HTTPS reachability, and certificate errors. The HTTPS probe connects to the connected Swarm manager. Use the Caddy service logs for the full ACME history.
- `DELETE /api/caddy/web?swarmId=<id>` removes the route. Removing the application also removes its route.

Caddy stores certificates and routes on its pinned manager. Back up the `unhost-caddy-data-<swarm-id>` and `unhost-caddy-config-<swarm-id>` volumes to preserve that state if the manager is lost.

### HTTPS probes and private certificates

The remote agent checks HTTPS on the ingress manager using the route hostname. For a local swarm, the API runs the same check. [Caddy issues local certificates](https://caddyserver.com/docs/automatic-https#local-https) for names such as `east.localhost`. Its private root CA is usually absent from the probe container's trust store, so a working route can show a certificate error. The agent's enrollment CA authenticates the control plane separately.

For a private deployment, verify the CA fingerprint independently and add its **public root certificate** to a PEM bundle containing the standard roots you want to keep. Never copy the CA private key. On Linux, add these options before the image name in the agent's Docker command, preserving its existing volumes when recreating it.

```sh
--mount type=bind,src=/etc/unhost/ca-bundle.pem,dst=/run/unhost-ca.pem,readonly \
-e SSL_CERT_FILE=/run/unhost-ca.pem
```

The file must be readable by the container user. This changes [system trust for the process](https://learn.microsoft.com/en-us/dotnet/standard/security/cross-platform-cryptography#x509store) across all routes it probes. Browsers and other clients still need their own trust configuration. For public routes, use a publicly trusted certificate.

## Configure application environment variables and secrets

UnHost separates ordinary runtime configuration from sensitive values.

- **Environment variables** hold non-sensitive settings such as `LOG_LEVEL` or `ASPNETCORE_ENVIRONMENT`. UnHost displays configured and active running-task environment variables for UnHost-managed applications and hides raw environment variables on unmanaged external Swarm services.
- **Secrets** hold passwords, API keys, certificates, and tokens. UnHost sends secret values directly to Docker Swarm (`POST /secrets/create`) and never persists plaintext secret values in SQLite, returns them from read APIs, or writes them to platform logs.

### How applications read secrets

Docker Swarm mounts each attached secret as a read-only file inside the container at `/run/secrets/<target>` with mode `0444`, so both root and non-root container users can read it. When you omit `target`, Docker mounts the file at `/run/secrets/<name>`.

- **Images supporting `*_FILE` variables** (such as official `postgres`, `mariadb`, or `mysql` images): attach a secret named `db_password` and set an ordinary environment variable `POSTGRES_PASSWORD_FILE=/run/secrets/db_password`.
- **.NET applications**: call `builder.Configuration.AddKeyPerFile("/run/secrets", optional: true)` or read `File.ReadAllText("/run/secrets/db_password")`.
- **Node.js applications**: call `fs.readFileSync('/run/secrets/db_password', 'utf8')`.
- **Shell or entrypoint scripts**: read the file contents directly instead of hardcoding values in `Env` (note that POSIX command substitution strips trailing newlines).

UnHost writes the exact UTF-8 bytes supplied to the API without trimming leading or trailing whitespace. Read the raw file contents unless your secret source intentionally includes a trailing newline you want to normalize.

### Secret rotation

Docker Swarm secrets are immutable. When you rotate a secret in UnHost, UnHost creates a new versioned Swarm secret, updates the service to mount that new version at the same `/run/secrets/<target>` path, and lets Swarm roll out replacement tasks. The UI and `GET /api/docker/service/{id}` show which secret version is desired and which version is active on running tasks until the rollout completes. Superseded secrets remain available while `PreviousSpec` or active tasks reference them, and UnHost deletes all application-owned secrets when you remove the application.

### Runtime settings API

With an authenticated operator session and CSRF token, pass `?swarmId=<id>` (or use `/api/agents/{clusterId}/docker/...` for a remote Swarm):

- `POST /api/docker/service?swarmId=<id>` accepts optional `environmentVariables` (`[{"name":"LOG_LEVEL","value":"info"}]`) and write-only `secrets` (`[{"name":"db_password","value":"...","target":"db_password"}]`) for applications that require a secret on first boot.
- `GET /api/docker/service/{id}?swarmId=<id>` returns `settings`, including desired and active running-task `environmentVariables` and secret metadata (`name`, `target`, `mountPath`, `version`, `updatedAt`, `activeOnRunningTasks`, `activeVersion`). Secret values are never returned.
- `PUT /api/docker/service/{id}/env?swarmId=<id>&version=<index>` replaces the application's environment variables with `{"variables":[{"name":"LOG_LEVEL","value":"debug"}]}`.
- `POST /api/docker/service/{id}/secrets?swarmId=<id>&version=<index>` creates and attaches a new secret with `{"name":"db_password","value":"...","target":"db_password"}` (500 KiB Docker Swarm limit).
- `POST /api/docker/service/{id}/secrets/{secretName}/rotate?swarmId=<id>&version=<index>` rotates an existing secret with `{"value":"..."}`.
- `DELETE /api/docker/service/{id}/secrets/{secretName}?swarmId=<id>&version=<index>` detaches the secret from the service.

## Build and deploy from a Git repository

UnHost builds public and private HTTPS Git repositories on an installation-configured Docker builder, pushes the resulting image to the **UnHost-managed internal container registry** by default (or an operator-configured external registry), and deploys the pushed `sha256` digest through the standard Swarm image workflow so cluster nodes can pull the artifact consistently across rollouts, restarts, and rollbacks.

### UnHost-managed internal container registry

Git and GitHub deployments work out of the box without configuring an external registry or registry credential:

- **Automatic provisioning & security:** UnHost automatically provisions and maintains a `registry:2` container (`unhost-registry`) backed by a persistent Docker volume (`unhost-registry-data`) and auto-generated HTTP Basic Auth (`htpasswd`, encrypted at rest with ASP.NET Core Data Protection). The local loopback port (default `127.0.0.1:5050`) is bound strictly to host loopback.
- **Cross-cluster access (local + remote agents):**
  - **Zero-config default (loopback + agent mTLS gRPC tunnel):** Local single-node builds push and pull via `127.0.0.1:5050`. Remote `unhost-agent` instances expose a read-only OCI pull proxy on `127.0.0.1:5050` (`-p 127.0.0.1:5050:5050`) that streams image layers over the existing mTLS gRPC connection (`ProxyRegistry`) — no DNS or `daemon.json` changes required.
  - **Optional HTTPS domain via Caddy (direct multi-node/remote pulls):** Configure a public HTTPS hostname (for example `registry.example.com`) under **Registries** (`/registries`). UnHost attaches `unhost-registry` and `unhost-caddy` to an attachable overlay network (`unhost-registry-ingress`) and configures automatic HTTPS in Caddy so every local and remote Swarm manager, worker node, and dedicated builder pulls directly over trusted HTTPS.
- **Retention & garbage collection:** UnHost retains the latest *N* builds per application (default `5`), always protects active Swarm service digests and rollback-eligible working deployments across all clusters, deletes expired unreferenced manifests, and runs `registry garbage-collect` both on a configurable schedule (daily by default) and on demand.
- **Per-app external override:** Operators can still supply a custom **Target image repository** (and optional **Container registry credential**) on any application to push to GHCR, Docker Hub, or a private registry.
- **Endpoints & optional environment variables:**
  - `GET /api/registries/internal`, `PUT /api/registries/internal`, `POST /api/registries/internal/provision`, `POST /api/registries/internal/gc`, `POST /api/registries/internal/rotate-credentials`.
  - `UnHost__InternalRegistry__LocalPort` (default `5050`), `UnHost__InternalRegistry__Image` (default `registry:2`), `UnHost__InternalRegistry__GcCheckIntervalSeconds` (default `900`, `0` to disable scheduled GC), `UnHost__InternalRegistry__InternalEndpoint` (optional explicit internal API URL override).
  - Agent environment variable: `UNHOST_REGISTRY_PROXY_LISTEN` (defaults to `0.0.0.0:5050` inside the agent container; publish `-p 127.0.0.1:5050:5050` on the remote host).

### Builder configuration

By default, UnHost uses its local Docker Engine (`UnHost__DockerSocketPath` or `/var/run/docker.sock`) as the builder. To isolate builds on a dedicated Docker builder daemon or disable builds:

- `UnHost__Builder__Enabled`: set to `false` to disable Git builds (defaults to `true`).
- `UnHost__Builder__DockerHost`: dedicated builder Docker Engine endpoint (`unix:///path/to/builder.sock`, `https://builder.internal:2376`, or loopback `http://127.0.0.1:2375` for local testing).
- `UnHost__Builder__TlsCaFile`, `UnHost__Builder__TlsCertFile`, `UnHost__Builder__TlsKeyFile`: optional PEM files for authenticating to an HTTPS Docker builder daemon.

### Git build workflow and security

- **Public and private HTTPS repositories**: provide an `https://` repository URL (plaintext `http://` is restricted to loopback hosts for local testing). Do not embed credentials in the URL; supply the Git username and personal access token in the dedicated credential fields. Git tokens are encrypted at rest with ASP.NET Core Data Protection, scoped to the repository origin during clone, and redacted from all build logs, SSE streams, and error messages alongside registry credentials.
- **Stage isolation**: builds execute in four stages (`clone`, `build`, `push`, `deploy`) and record the resolved 40-character Git commit SHA as soon as clone succeeds. A failure during `clone`, `build`, or `push` stops before touching Docker Swarm, leaves the running application in place, and reports which stage failed.
- **Endpoints** (pass `?swarmId=<id>`, or prefix with `/api/agents/{clusterId}` for remote Swarms):
  - `GET /api/builder` reports configured builder mode and reachability.
  - `POST /api/docker/git-builds/deploy?swarmId=<id>` builds a new application from Git and deploys its pushed digest.
  - `GET` / `PUT` / `DELETE /api/docker/service/{id}/git-source?swarmId=<id>` manages the saved Git source on an existing application.
  - `GET` / `POST /api/docker/service/{id}/builds?swarmId=<id>` lists build history or starts a manual build for a branch, tag, or commit SHA.
  - `GET /api/docker/git-builds/{buildId}?swarmId=<id>`, `GET /api/docker/git-builds/{buildId}/stream?swarmId=<id>` (SSE), and `POST /api/docker/git-builds/{buildId}/cancel?swarmId=<id>` inspect, stream, or cancel a build.

### GitHub Apps and verified push webhooks

UnHost supports connecting one or more private GitHub Apps via the GitHub App Manifest flow (**GitHub** tab at `/github`) so operators can browse accessible repositories and branches, clone private repositories using short-lived GitHub installation tokens (no personal access tokens), and opt applications into automatic deployments on verified `push` webhooks.

- **One-click Manifest setup:** Open **GitHub** (`/github`), enter a unique GitHub App name (and optional organization slug), confirm UnHost's reachable public URL, and click **Create GitHub App on GitHub**. UnHost exchanges the one-time callback code and stores the App private key, client secret, and webhook secret encrypted at rest with ASP.NET Core Data Protection.
- **Verified & deduplicated webhooks:** Each connected GitHub App receives webhooks at its isolated endpoint `POST /api/webhooks/github/{appId}` and verifies `X-Hub-Signature-256` (HMAC-SHA256) in constant time. Deliveries are deduplicated atomically by `(appId, X-GitHub-Delivery)` so redeliveries never start duplicate builds.
- **Coalescing & deployment history:** Matching pushes build the exact commit SHA from the webhook payload on the existing builder, coalesce overlapping pushes to the latest commit while a build is active, and record both the `GitHub push` trigger and outcome (including pre-deploy build failures) in deployment history.
- **Optional environment variables:**
  - `UnHost__PublicBaseUrl`: default public URL pre-filled for GitHub App callbacks and webhooks when running behind a reverse proxy or tunnel.
  - `UnHost__GitHub__ApiBaseUrl` / `UnHost__GitHub__WebBaseUrl`: override GitHub API and web base URLs (defaults to `https://api.github.com` and `https://github.com`).

## Deployment history and automatic failure recovery

UnHost persists every deployment attempt in SQLite across restarts, recording the pinned image digest, resolved Git commit (when present), monotonically increasing configuration version, environment variables, secret references (never plaintext secret values), status, and failure or recovery outcome.

- **Last working version vs. latest attempt**: `GET /api/docker/service/{id}?swarmId=<id>` and `GET /api/docker/service/{id}/deployments?swarmId=<id>` distinguish the most recent deployment attempt (`latestDeployment`) from the last verified working version (`lastWorkingDeployment`).
- **Automatic failure recovery**: a background rollout monitor watches active deployments on both local and remote agent-managed Swarms. When an update fails Swarm rollout or readiness checks (such as `paused` updates, repeated task failures, or rollout timeouts), UnHost attempts to restore the previous working service configuration while preserving existing volume mounts and ingress routes, and records whether recovery succeeded or failed.
- **Manual redeploy**: operators can redeploy any earlier successful version from the **Deployments & recovery** panel or via `POST /api/docker/service/{id}/deployments/{deploymentId}/redeploy?swarmId=<id>&version=<index>` (with optional `{"keepCurrentSecrets": true}` if a historical secret was deleted from Docker Swarm). Rolling back an image or settings leaves volume contents intact.
- **Endpoints** (pass `?swarmId=<id>`, or prefix with `/api/agents/{clusterId}` for remote Swarms):
  - `GET /api/docker/service/{id}/deployments?swarmId=<id>` lists persisted deployment history along with `latestDeployment` and `lastWorkingDeployment`.
  - `GET /api/docker/service/{id}/deployments/{deploymentId}?swarmId=<id>` inspects a single deployment record.
  - `POST /api/docker/service/{id}/deployments/{deploymentId}/redeploy?swarmId=<id>&version=<index>` redeploys a previous successful version.
- **Optional tuning variables**:
  - `UnHost__Deployments__PollIntervalMs`: rollout monitor poll interval in milliseconds (default `2000`).
  - `UnHost__Deployments__RolloutTimeoutSeconds`: rollout readiness timeout before marking failed and attempting recovery (default `120`).
  - `UnHost__Deployments__RecoveryTimeoutSeconds`: timeout for verifying automatic recovery convergence (default `120`).

## Node-local application volumes

UnHost lets operators create or attach one or more Docker named volumes per application and pin the application to the Swarm node holding its data with a hard `node.id==<nodeId>` placement constraint.

- **Single writer & `stop-first`:** Applications with writable local named volumes run at most `1` replica and automatically enforce `stop-first` (`Parallelism = 1`) on both updates and rollbacks so the old writer stops before a replacement starts.
- **Retention & separate deletion:** Volume data survives task replacement, image rollbacks, volume detachment, and application removal. Deleting a volume is a separate confirmed action (`DELETE /api/docker/volumes/{name}?swarmId=<id>`) and is blocked while any Swarm service mounts it.
- **Unavailable storage node:** If the pinned storage node is down, drained, paused, or removed from the Swarm, the application stays pinned in a `waiting` state with an explicit explanation instead of starting with an empty volume on another node.
- **Endpoints** (pass `?swarmId=<id>`, or prefix with `/api/agents/{clusterId}` for remote Swarms):
  - `POST /api/docker/service?swarmId=<id>` and `POST /api/docker/git-builds/deploy?swarmId=<id>` accept optional `storageNodeId` and `volumes` (`[{"volumeName":"app-data","mountPath":"/data","readOnly":false}]`).
  - `PUT /api/docker/service/{id}/volumes?swarmId=<id>&version=<index>` attaches, updates, detaches (`{"volumes":[]}`), or reattaches an application's named volumes onto a selected storage node.
  - `GET /api/docker/volumes?swarmId=<id>`, `POST /api/docker/volumes?swarmId=<id>`, and `DELETE /api/docker/volumes/{name}?swarmId=<id>` list, create, and separately delete detached volumes.

See [docs/local-volumes.md](docs/local-volumes.md) for the complete backup, restore onto another node, and reattachment runbook.

## Control-plane backup and recovery

UnHost supports saving multiple S3-compatible backup locations (AWS S3, Cloudflare R2, Backblaze B2, MinIO, Garage, etc.), testing live bucket access before saving, exporting passphrase-encrypted consistent backups (SQLite database, `DataProtection-Keys`, and `agent-pki`), and restoring directly onto a replacement Linux host from first-run setup.

- **Encryption at rest and in transit:** backups (`.uhbk`) are encrypted client-side with PBKDF2-HMAC-SHA256 + AES-256-GCM using an operator-supplied passphrase that is never stored by UnHost. Saved S3 secret access keys are encrypted with ASP.NET Core Data Protection.
- **Atomic replacement-host recovery:** restoring validates archive integrity, SQLite `PRAGMA integrity_check`, schema compatibility, and PKI/key completeness before staging and restarting cleanly into the restored state without interrupting running Swarm services or Caddy HTTPS routes.
- **Endpoints:**
  - `POST /api/backups/s3/test` tests an S3 connection before saving.
  - `GET` / `POST` / `PUT` / `DELETE /api/backups/locations` manages saved S3 backup locations.
  - `POST /api/backups/locations/{id}/test`, `GET /api/backups/locations/{id}/snapshots`, `POST /api/backups/locations/{id}/export`, and `POST /api/backups/locations/{id}/restore` test, list, export, and restore using a saved location.
  - `POST /api/backups/restore/snapshots` and `POST /api/backups/restore` (first-run only, guarded by `BootstrapSecret`) restore onto a fresh replacement host.

See [docs/control-plane-backup.md](docs/control-plane-backup.md) for the complete backup, key custody, and replacement-host recovery runbook.

## Remote MCP server and API keys

UnHost serves its public operator surface over Streamable HTTP MCP at `/mcp` using independently revocable bearer API keys (`read` or `write` scope).

- **API key management:** Sign in to the UI and open **API keys** (`/api-keys`), or call the cookie-authenticated endpoints `GET /api/api-keys`, `POST /api/api-keys`, `POST /api/api-keys/{id}/revoke`, and `DELETE /api/api-keys/{id}`. Raw tokens (`unhost_...`) are shown once at creation time and stored only as SHA-256 hashes.
- **Scoped access & auditing:** Read-only keys only see and invoke read tools; write tools require `write` scope and emit structured audit logs (`Unhost.API.Mcp.Audit`) recording API key identity, operator identity, client name, non-secret targets, and outcome while updating `LastUsedAt`.
- **Full tool catalog & endpoint mapping:** See [docs/mcp.md](docs/mcp.md) for Codex setup, the complete tool catalog across local and remote clusters, and the test-checked HTTP-to-MCP mapping.

## Add a database migration

From the repository root, restore the pinned EF Core CLI and scaffold a migration after changing the Unhost.Database model:

```powershell
dotnet tool restore
dotnet tool run dotnet-ef migrations add AddClusters --project Unhost.Database --startup-project Unhost.Database --output-dir Migrations
```

Export the SQL for that single step. Replace `InitialCreate` with the previous migration name and `<migration-id>` with the full generated filename stem, including its timestamp.

```powershell
dotnet tool run dotnet-ef migrations script InitialCreate AddClusters --no-transactions --project Unhost.Database --startup-project Unhost.Database --output "Unhost.Database/Migrations/Sql/<migration-id>.sql"
```

Review and check in the migration, model snapshot, and SQL together. The native app embeds the SQL, applies it inside a transaction, and uses EF's migration history to resume at the next pending migration. Use `0` as the starting migration when exporting the initial script.

If you manually provisioned a development database before the initial migration existed, use a fresh volume or back up and baseline the existing database before starting this version.
