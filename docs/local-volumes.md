# Node-local application volumes: backup, restore, and reattachment

UnHost attaches Docker named volumes to applications pinned to an operator-selected Swarm node with a hard placement constraint (`node.id==<storage-node-id>`).

- **Single writer:** Applications with one or more writable local named volumes run at most `1` replica (`0` for maintenance/backup, `1` for normal operation).
- **Stop-first rollouts:** UnHost enforces `Order = stop-first` and `Parallelism = 1` on both `UpdateConfig` and `RollbackConfig` so the old task stops before a replacement starts writing to the same volume.
- **Multiple volumes per app:** You can attach multiple named volumes to one application; all of them share the application's pinned storage node.
- **Data retention:** Volume data survives task replacements, image rollbacks, volume detachment, and application removal. Deleting a volume is a separate action that is blocked while any service mounts it.
- **Missing or unavailable storage node:** If the pinned storage node goes down, is drained/paused, or leaves the Swarm, Swarm will not silently start the app with an empty volume on another node. UnHost shows the application as waiting with an explanation until the node returns or you restore and reattach the volume onto another node.

## 1. Back up a named volume

To capture a crash-consistent filesystem snapshot, scale the application to `0` replicas first (or take a database-native dump such as `pg_dump` while the database is running):

1. In UnHost, open the application and scale **Replicas** to `0` (wait until running replicas reaches `0`).
2. SSH to the Swarm node holding the volume (`Storage node` shown in the application's **Local storage volumes** panel), confirm the named volume exists on that node, and archive its contents to a compressed tarball:

```bash
VOLUME_NAME="my-app-data"
ARCHIVE_NAME="${VOLUME_NAME}-$(date -u +%Y%m%dT%H%M%SZ).tar.gz"
BACKUP_FILE="/tmp/${ARCHIVE_NAME}"

# Verify the volume exists on this node before mounting so Docker cannot silently create and archive an empty volume.
docker volume inspect "${VOLUME_NAME}" >/dev/null && \
docker run --rm \
  -v "${VOLUME_NAME}:/source:ro" \
  -v /tmp:/backup \
  alpine:3.21 \
  tar -C /source -czf "/backup/${ARCHIVE_NAME}" .
```

3. Verify the archive is readable and contains the expected application files before migrating or deleting anything:

```bash
tar -tzf "${BACKUP_FILE}" | head -n 20
```

4. If you are only taking a routine backup (not migrating immediately), scale the application back to `1` replica in UnHost.

## 2. Restore the volume onto another Swarm node

1. Copy the backup archive from the source node to `/tmp/` on the destination Swarm node (note the exact filename printed by `echo "${ARCHIVE_NAME}"`):

```bash
echo "${ARCHIVE_NAME}"
scp "${BACKUP_FILE}" user@target-node:/tmp/
```

2. SSH to the destination Swarm node, set `ARCHIVE_NAME` to the exact copied filename, verify the file exists, create the target named volume, and extract the archive while preserving ownership and permissions:

```bash
TARGET_VOLUME="my-app-data"
ARCHIVE_NAME="my-app-data-20261226T000000Z.tar.gz" # Replace with the exact filename copied in step 1
RESTORE_ARCHIVE="/tmp/${ARCHIVE_NAME}"

test -f "${RESTORE_ARCHIVE}" && \
docker volume create "${TARGET_VOLUME}" && \
docker run --rm \
  -v "${TARGET_VOLUME}:/target" \
  -v /tmp:/backup:ro \
  alpine:3.21 \
  tar -C /target -xzpf "/backup/${ARCHIVE_NAME}"
```

3. Verify the restored files are present inside the volume on the destination node:

```bash
docker run --rm -v "${TARGET_VOLUME}:/target:ro" alpine:3.21 ls -la /target
```

## 3. Reattach the volume in UnHost and verify recovery

### Reattaching an existing application

1. In UnHost, open the application and expand **Local storage volumes → Edit volumes & node**.
2. Select the destination Swarm node in **Storage node (hard placement constraint)**.
3. Confirm the restored **Named volume** and **Container mount path** (and any additional volumes you restored onto that same node), then select **Save storage volumes**.
4. Scale the application back to `1` replica if it was scaled to `0`.
5. Wait for the task to reach `ready` on the destination node, then verify through the application UI, HTTP endpoint, or **Application logs** that the recovered application reads the restored data.

### Reattaching after removing the application

1. Deploy a new application with the desired image (or Git source) and `1` replica.
2. Open **Attach local storage volumes**, select the destination Swarm node, and enter the restored volume name and container mount path.
3. Deploy the application and confirm it reads the restored data.

## 4. Delete an old or detached volume

Deleting an application leaves its named volumes intact so you can reattach or back them up.

- **Volumes on the connected Swarm manager:** Open **Named volumes → Detached volumes**, select **Delete volume**, and confirm. UnHost refuses to delete any volume still mounted by a Swarm service.
- **Volumes on a worker node:** Docker Swarm does not expose remote volume deletion over the manager API. Run `docker volume rm <volume-name>` directly on that worker node once you no longer need the data, then select **Forget record** in UnHost to remove the tracking entry.
