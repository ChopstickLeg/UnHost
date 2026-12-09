#!/usr/bin/env bash
set -euo pipefail

# Measure container idle memory (cgroup v2 working set, current, anon),
# idle CPU over a fixed window, and HTTPS throughput/latency with hey.
#
# Usage:
#   sudo ./measure.sh <scenario> <url> [app_container_regex] [settle_s] [idle_s] [load_s] [concurrency]

SCENARIO="${1:?scenario name required}"
URL="${2:?target url required}"
APP_REGEX="${3:-^bench-app}"
SETTLE_SECS="${4:-15}"
IDLE_SECS="${5:-60}"
LOAD_SECS="${6:-30}"
CONCURRENCY="${7:-50}"

OUT_DIR="/opt/bench/results/${SCENARIO}"
mkdir -p "$OUT_DIR"

get_cgroup_dir() {
  local pid="$1"
  local rel
  rel=$(awk -F: '$1 == "0" { print $3 }' "/proc/${pid}/cgroup")
  printf '/sys/fs/cgroup%s' "$rel"
}

read_container_metrics() {
  local out_file="$1"
  : > "$out_file"
  while IFS='|' read -r cid name image; do
    [[ -z "$cid" ]] && continue
    local pid cg mem_cur inactive_file anon ws cpu_usec role
    pid=$(docker inspect --format '{{.State.Pid}}' "$cid" 2>/dev/null || echo 0)
    [[ "$pid" == "0" || ! -r "/proc/${pid}/cgroup" ]] && continue
    cg=$(get_cgroup_dir "$pid")
    mem_cur=$(cat "${cg}/memory.current" 2>/dev/null || echo 0)
    inactive_file=$(awk '$1=="inactive_file"{print $2}' "${cg}/memory.stat" 2>/dev/null || echo 0)
    anon=$(awk '$1=="anon"{print $2}' "${cg}/memory.stat" 2>/dev/null || echo 0)
    ws=$(( mem_cur > inactive_file ? mem_cur - inactive_file : 0 ))
    cpu_usec=$(awk '$1=="usage_usec"{print $2}' "${cg}/cpu.stat" 2>/dev/null || echo 0)
    role="platform"
    if [[ "$name" =~ $APP_REGEX ]]; then
      role="app"
    fi
    printf '%s|%s|%s|%s|%s|%s|%s|%s\n' "$cid" "$name" "$image" "$role" "$mem_cur" "$ws" "$anon" "$cpu_usec" >> "$out_file"
  done < <(docker ps --format '{{.ID}}|{{.Names}}|{{.Image}}')
}

echo "[${SCENARIO}] Settling for ${SETTLE_SECS}s with no traffic..."
sleep "$SETTLE_SECS"

echo "[${SCENARIO}] Recording idle window (${IDLE_SECS}s)..."
read_container_metrics "${OUT_DIR}/idle_start.tsv"
sleep "$IDLE_SECS"
read_container_metrics "${OUT_DIR}/idle_end.tsv"

python3 - "${OUT_DIR}/idle_start.tsv" "${OUT_DIR}/idle_end.tsv" "$IDLE_SECS" "${OUT_DIR}/idle_summary.json" <<'PY'
import json, sys

start_path, end_path, window_s, out_path = sys.argv[1], sys.argv[2], float(sys.argv[3]), sys.argv[4]

def load(p):
    rows = {}
    with open(p) as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            cid, name, image, role, mem_cur, ws, anon, cpu = line.split('|')
            rows[cid] = {
                "id": cid, "name": name, "image": image, "role": role,
                "mem_current_bytes": int(mem_cur),
                "working_set_bytes": int(ws),
                "anon_bytes": int(anon),
                "cpu_usec": int(cpu),
            }
    return rows

s = load(start_path)
e = load(end_path)
containers = []
totals = {
    "platform": {"working_set_mib": 0.0, "mem_current_mib": 0.0, "anon_mib": 0.0, "idle_cpu_pct": 0.0, "count": 0},
    "app": {"working_set_mib": 0.0, "mem_current_mib": 0.0, "anon_mib": 0.0, "idle_cpu_pct": 0.0, "count": 0},
    "all": {"working_set_mib": 0.0, "mem_current_mib": 0.0, "anon_mib": 0.0, "idle_cpu_pct": 0.0, "count": 0},
}

for cid, er in sorted(e.items(), key=lambda kv: kv[1]["name"]):
    sr = s.get(cid, er)
    d_cpu = max(0, er["cpu_usec"] - sr["cpu_usec"])
    cpu_pct = (d_cpu / (window_s * 1_000_000.0)) * 100.0
    ws_mib = er["working_set_bytes"] / (1024 * 1024)
    mc_mib = er["mem_current_bytes"] / (1024 * 1024)
    anon_mib = er["anon_bytes"] / (1024 * 1024)
    item = {
        "name": er["name"],
        "image": er["image"],
        "role": er["role"],
        "working_set_mib": round(ws_mib, 2),
        "mem_current_mib": round(mc_mib, 2),
        "anon_mib": round(anon_mib, 2),
        "idle_cpu_pct": round(cpu_pct, 4),
    }
    containers.append(item)
    for bucket in (er["role"], "all"):
        totals[bucket]["working_set_mib"] += ws_mib
        totals[bucket]["mem_current_mib"] += mc_mib
        totals[bucket]["anon_mib"] += anon_mib
        totals[bucket]["idle_cpu_pct"] += cpu_pct
        totals[bucket]["count"] += 1

for b in totals.values():
    b["working_set_mib"] = round(b["working_set_mib"], 2)
    b["mem_current_mib"] = round(b["mem_current_mib"], 2)
    b["anon_mib"] = round(b["anon_mib"], 2)
    b["idle_cpu_pct"] = round(b["idle_cpu_pct"], 4)

result = {"window_seconds": window_s, "containers": containers, "totals": totals}
with open(out_path, "w") as f:
    json.dump(result, f, indent=2)
print(json.dumps(result, indent=2))
PY

echo "[${SCENARIO}] Checking endpoint ${URL}..."
curl -fsS -I "$URL" | head -n 5

echo "[${SCENARIO}] Warmup load: 5s @ c=${CONCURRENCY}..."
hey -z 5s -c "$CONCURRENCY" "$URL" > "${OUT_DIR}/hey_warmup.txt"

echo "[${SCENARIO}] Measured load: ${LOAD_SECS}s @ c=${CONCURRENCY}..."
hey -z "${LOAD_SECS}s" -c "$CONCURRENCY" "$URL" > "${OUT_DIR}/hey_measured.txt"
cat "${OUT_DIR}/hey_measured.txt"

echo "[${SCENARIO}] Post-load settle (15s)..."
sleep 15
read_container_metrics "${OUT_DIR}/post_load.tsv"
python3 - "${OUT_DIR}/post_load.tsv" "${OUT_DIR}/post_load_summary.json" <<'PY'
import json, sys
p, out_path = sys.argv[1], sys.argv[2]
totals = {"platform_ws_mib": 0.0, "app_ws_mib": 0.0}
rows = []
with open(p) as f:
    for line in f:
        line = line.strip()
        if not line:
            continue
        cid, name, image, role, mem_cur, ws, anon, cpu = line.split('|')
        ws_mib = round(int(ws) / (1024 * 1024), 2)
        rows.append({"name": name, "role": role, "working_set_mib": ws_mib})
        totals[f"{role}_ws_mib"] += ws_mib
totals["platform_ws_mib"] = round(totals["platform_ws_mib"], 2)
totals["app_ws_mib"] = round(totals["app_ws_mib"], 2)
res = {"containers": rows, "totals": totals}
with open(out_path, "w") as f:
    json.dump(res, f, indent=2)
print("Post-load working set:", json.dumps(totals))
PY

docker images --digests --format '{{.Repository}}:{{.Tag}} {{.Digest}}' > "${OUT_DIR}/images.txt"
