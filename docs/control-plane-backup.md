# Control-plane backup and recovery

UnHost stores all control-plane state under `UnHost:DataDirectory` (`/data`, backed by the `unhost-data` Docker volume created by `install.sh`). This guide explains what is captured in an encrypted control-plane backup, how to protect the backup and encryption passphrase, and how to recover onto a replacement Linux host without interrupting running Swarm services or established HTTPS routes.

## What is backed up vs. what stays on the Swarms

Every encrypted UnHost backup archive (`.uhbk`) captures a consistent snapshot of the entire control plane:

1. **SQLite database (`unhost.db`)** — snapshotted online via SQLite's Online Backup API (`SqliteConnection.BackupDatabase`) and verified with `PRAGMA integrity_check` and `PRAGMA foreign_key_check` before archiving:
   - Operator account and setup state (`AspNetUsers`, `InstallationSetup`)
   - Local and remote Swarm cluster identities and enrolled remote agents (`LocalSwarms`, `RemoteAgents`, `AgentJoinTokens`)
   - Managed applications, deployment history, node-local volume tracking, and Git build sources (`SwarmApplications`, `ApplicationDeployments`, `SwarmVolumes`, `ApplicationGitSources`, `GitBuilds`)
   - Encrypted connection credentials (`RegistryCredentials`, `ApplicationGitSources.EncryptedToken`, and saved S3 `BackupLocations`)
2. **Credential encryption keys (`DataProtection-Keys/*.xml`)** — the ASP.NET Core Data Protection keys required to decrypt saved registry credentials, Git personal access tokens, S3 backup location secrets, and session cookies.
3. **Agent mTLS PKI (`agent-pki/`)** — `ca.crt`, `ca.key`, `server.pem`, `server.sans`, and any in-progress CA rotation files (`ca-next.crt`, `ca-next.key`, `ca-prev.crt`). Restoring the original CA allows enrolled remote `Unhost.Agent` instances to reconnect automatically without re-enrolling, even if a backup was taken mid-rotation.
4. **Integrity manifest (`manifest.json`)** — records format version, UTC creation timestamp, applied database migrations, and SHA-256 checksums for every archived file.

The following workload state lives on your Swarm nodes rather than inside the control-plane backup:

- **Caddy TLS certificates and active ingress config:** persisted in Swarm-scoped volumes (`unhost-caddy-data-<swarmId>` and `unhost-caddy-config-<swarmId>`) on the manager node running `unhost-caddy`. Existing routes continue serving HTTPS traffic even while UnHost is stopped or being replaced.
- **Application data volumes:** see [docs/local-volumes.md](local-volumes.md) for backing up and migrating node-local Docker named volumes.
- **Docker Swarm secrets:** stored encrypted inside Swarm's Raft log on your manager nodes.

## Protecting your backup and encryption passphrase

Each `.uhbk` backup archive bundles the SQLite database together with `DataProtection-Keys/` and `agent-pki/ca.key`. Because anyone who has both the archive and the passphrase can recover your stored credentials and impersonate your control-plane CA:

- **Encryption format:** UnHost encrypts every `.uhbk` archive client-side before uploading to S3 using **PBKDF2-HMAC-SHA256 (600,000 iterations)** and **AES-256-GCM** with authenticated header data (`UHBK` v1).
- **Separate key custody:** UnHost **never stores** your backup passphrase in SQLite or S3. Generate a strong passphrase (at least 12 characters—ideally a random 24+ character passphrase) and store it in a password manager or offline vault **separate** from your S3 bucket and S3 IAM credentials.
- **Least-privilege S3 credentials:** Create a dedicated IAM user or access key scoped only to the backup bucket and prefix (`s3:ListBucket`, `s3:GetObject`, `s3:PutObject`, and `s3:DeleteObject` for connection probe cleanup). Enable bucket versioning, server-side encryption (SSE-S3 or SSE-KMS), and Block Public Access.
- **Multiple S3 locations:** You can save multiple S3-compatible destinations (for example, AWS S3 plus a secondary Cloudflare R2, Backblaze B2, or self-hosted MinIO/Garage bucket) and export backups to more than one provider.
- **Host install config:** Also record any custom host-level environment variables you added to `/opt/unhost/compose.yaml` (such as `UNHOST_PORT`, `UnHost__AgentGrpcHostnames`, published gRPC port `8443`, or dedicated `UnHost__Builder__*` settings).

## 1. Connect an S3 backup location and export a backup

1. Sign in to UnHost and open **Backups**.
2. Select **Add S3 location** and enter:
   - **Name**: a descriptive label (for example, `Primary S3 Backups`).
   - **Bucket** and **Region** (use `auto` for Cloudflare R2 if applicable).
   - **Endpoint URL (optional)**: leave blank for standard AWS S3, or enter your S3-compatible origin (for example, `https://s3.example.com` or `https://<account>.r2.cloudflarestorage.com`).
   - **Key prefix (optional)**: folder prefix inside the bucket (for example, `control-plane/prod`).
   - **Access key ID** and **Secret access key**.
   - **Use path-style S3 URLs**: enable for MinIO, Garage, or self-hosted S3-compatible endpoints that do not use virtual-hosted bucket subdomains.
3. Select **Test connection** to verify list and write access to the bucket, then select **Add verified location** (UnHost re-verifies connectivity before saving and encrypts the secret access key at rest).
4. On the saved location, select **Back up now**, enter and confirm your backup encryption passphrase, and select **Upload encrypted backup**.
5. Record the backup passphrase in your separate password manager.

You can also trigger this workflow over the API (with an authenticated operator session):

- `POST /api/backups/s3/test` — test S3 connectivity before saving.
- `GET` / `POST` / `PUT` / `DELETE /api/backups/locations` — manage multiple S3 backup locations.
- `POST /api/backups/locations/{id}/test` — re-test a saved location.
- `POST /api/backups/locations/{id}/export` — export an encrypted `.uhbk` snapshot (`{"passphrase": "..."}`).
- `GET /api/backups/locations/{id}/snapshots` — list `.uhbk` snapshots in a location.

## 2. Restore onto a replacement Linux host

Running Swarm services and Caddy HTTPS routes remain online throughout this procedure.

### Step 1: Prepare the replacement host

1. Install UnHost on the replacement Linux host:

   ```bash
   curl -fsSL https://raw.githubusercontent.com/ChopstickLeg/UnHost/main/install.sh | sudo bash
   ```

2. `install.sh` publishes port `8443` by default. If this control plane manages **remote agents** and the replacement host has a new DNS hostname or IP address, add it to `UnHost__AgentGrpcHostnames` in `/opt/unhost/compose.yaml` so UnHost signs its gRPC server certificate with the new SAN under the restored CA:

   ```yaml
   environment:
     UnHost__BootstrapSecretFile: /run/secrets/bootstrap
     UnHost__AgentGrpcHostnames: "control-plane-new.example.com"
   ports:
     - "127.0.0.1:8080:8080"
     - "8443:8443"
   ```

   Apply any `compose.yaml` changes with:

   ```bash
   sudo docker compose -p unhost -f /opt/unhost/compose.yaml up -d
   ```

3. Read the new host's one-time bootstrap secret:

   ```bash
   sudo cat /opt/unhost/bootstrap.txt
   ```

### Step 2: Restore from S3 through first-run setup

1. Open the replacement UnHost UI (for example over SSH port forwarding: `ssh -L 8080:127.0.0.1:8080 user@replacement-host` and browse to `http://localhost:8080`).
2. On the **Set up UnHost** screen, select **Restore from S3 backup**.
3. Enter the replacement host's **Setup key** (`bootstrap.txt`) and your S3 bucket, region, endpoint URL (if any), key prefix, and read credentials, then select **Test connection & list backups**.
4. Select the desired `.uhbk` snapshot, enter your **Backup encryption passphrase**, and select **Restore control plane**.
5. UnHost downloads the archive, decrypts and verifies every file's SHA-256 digest, checks SQLite integrity and schema compatibility, verifies `DataProtection-Keys` and `agent-pki`, stages the restore atomically, and restarts cleanly (`restart: unless-stopped`).
6. When the login screen appears, sign in with your **original operator email and password**.

> **API equivalent on a fresh host** (only accepted while `setupComplete` is `false` and the request supplies the valid `bootstrapSecret`):
> - `POST /api/backups/restore/snapshots` — verify read access and list snapshots.
> - `POST /api/backups/restore` — decrypt, verify, stage, and restart into the selected snapshot.

### Step 3: Verify access, credentials, and Swarm reconnection

1. **Operator access & setup lock:** confirm you can sign in with your original operator credentials and that first-run setup stays blocked.
2. **Stored credentials:**
   - Open **Registries** and run **Validate** on your saved private registry credentials to confirm `DataProtection-Keys` decrypted them cleanly.
   - Open **Backups** and run **Test** on your saved S3 backup locations.
3. **Reconnect to Swarms without duplicates or route interruption:**
   - **Remote agent-managed Swarms:** if DNS points to the replacement host's IP (with the same `UNHOST_CONTROL_PLANE_URL`), enrolled agents reconnect automatically using their existing mTLS client certificates—no re-enrollment needed. If the control plane's hostname or IP changed, update `UNHOST_CONTROL_PLANE_URL` on each agent host and restart the agent container.
   - **Formerly local Swarm — Topology A (replacement host is a manager of the same Swarm):** if the replacement host is already a manager node of the original Swarm (or joins it as a manager), UnHost detects the matching Swarm ID on `/var/run/docker.sock` immediately as already imported.
   - **Formerly local Swarm — Topology B (replacement host is a dedicated standalone control plane):** enroll an `Unhost.Agent` on one of the surviving Swarm manager nodes. Because the replacement host's local Docker Engine is not managing that Swarm, UnHost automatically transitions the Swarm from local to remote-agent ownership while preserving all existing applications, deployment history, volumes, and Caddy routes.
   - **Caddy ingress note:** if the old failed machine was also the single manager node pinned to `unhost-caddy`, ensure another Swarm manager holds or restores the `unhost-caddy-data-<swarmId>` and `unhost-caddy-config-<swarmId>` volumes (or run **Set up ingress** on the surviving manager so Caddy re-provisions on that node).
4. **Confirm non-disruptive management:** inspect an existing managed application, verify its established HTTPS route still responds, and perform a routine action (such as inspect or scale) to confirm UnHost updates the existing Swarm service in place without creating duplicates.
