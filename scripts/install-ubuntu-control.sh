#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# Installs a lightweight, locked-down systemd path bridge on Ubuntu so the
# Dockerized Minecraft Admin panel can Start / Stop / Restart minecraft.service
# without SSH, Docker socket access, or extra open ports.
#
# Usage:
#   docker exec minecraft-admin cat /app/scripts/install-ubuntu-control.sh | sudo bash
#   # or with explicit options:
#   sudo bash install-ubuntu-control.sh --dir /opt/minecraft --service minecraft
# ==============================================================================

MC_DIR=""
MC_SERVICE="minecraft"
CONTAINER_NAME="minecraft-admin"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --dir)
      MC_DIR="$2"
      shift 2
      ;;
    --service)
      MC_SERVICE="$2"
      shift 2
      ;;
    --container)
      CONTAINER_NAME="$2"
      shift 2
      ;;
    -h|--help)
      echo "Usage: sudo bash $0 [--dir /opt/minecraft] [--service minecraft] [--container minecraft-admin]"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

if [[ $EUID -ne 0 ]]; then
  echo "Please run as root (use sudo)." >&2
  exit 1
fi

if ! command -v systemctl >/dev/null 2>&1; then
  echo "[ERROR] systemctl was not found. This installer must be run on the Ubuntu host (not inside Docker)." >&2
  exit 1
fi

# Auto-detect mounted host directory from the running minecraft-admin Docker container if --dir was omitted
if [[ -z "$MC_DIR" ]]; then
  if command -v docker >/dev/null 2>&1; then
    DETECTED_DIR="$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/mc-server"}}{{.Source}}{{end}}{{end}}' "$CONTAINER_NAME" 2>/dev/null || true)"
    if [[ -n "$DETECTED_DIR" && -d "$DETECTED_DIR" ]]; then
      MC_DIR="$DETECTED_DIR"
      echo "[INFO] Auto-detected Minecraft server directory from Docker container '$CONTAINER_NAME': $MC_DIR"
    fi
  fi
fi

if [[ -z "$MC_DIR" ]]; then
  MC_DIR="/opt/minecraft"
fi

MC_DIR="${MC_DIR%/}"
MC_SERVICE="${MC_SERVICE%.service}"
CONTROL_DIR="${MC_DIR}/.admin-control"

if [[ ! -d "$MC_DIR" ]]; then
  echo "[WARN] Directory '$MC_DIR' does not exist yet — creating it. Make sure this matches MC_SERVER_DIR in your docker-compose.yml!" >&2
fi

if ! systemctl cat "${MC_SERVICE}.service" >/dev/null 2>&1; then
  echo "[WARN] systemd unit '${MC_SERVICE}.service' was not found on this host." >&2
  FOUND_UNITS="$(systemctl list-unit-files '*minecraft*' --no-legend 2>/dev/null | awk '{print $1}' | tr '\n' ' ' || true)"
  if [[ -n "$FOUND_UNITS" ]]; then
    echo "       Found matching units: ${FOUND_UNITS}" >&2
    echo "       If your service has a different name, re-run with: --service <name>" >&2
  else
    echo "       Make sure your Minecraft systemd service is installed (e.g. via setup-ubuntu.sh)." >&2
  fi
fi

mkdir -p "$CONTROL_DIR"
chmod 775 "$CONTROL_DIR"

# 1. Install the locked-down handler script (ONLY allows start/stop/restart/status)
cat <<'HANDLER' > /usr/local/bin/mc-admin-control.sh
#!/usr/bin/env bash
set -euo pipefail

CONTROL_DIR="$1"
SERVICE_NAME="$2"
CMD_FILE="${CONTROL_DIR}/command.json"
RES_FILE="${CONTROL_DIR}/result.json"
TMP_FILE="${CONTROL_DIR}/result.tmp"

if [[ ! -f "$CMD_FILE" ]]; then
  exit 0
fi

# Extract JSON fields safely (no jq/python required)
REQ_ID="$(grep -ioE '"id"[[:space:]]*:[[:space:]]*"[a-fA-F0-9]+"' "$CMD_FILE" | head -n1 | sed -E 's/.*"([^"]+)"$/\1/' || true)"
ACTION="$(grep -ioE '"action"[[:space:]]*:[[:space:]]*"[a-z]+"' "$CMD_FILE" | head -n1 | sed -E 's/.*"([^"]+)"$/\1/' | tr '[:upper:]' '[:lower:]' || true)"

# Remove command file immediately so systemd path unit does not re-trigger in a loop
rm -f "$CMD_FILE"

if [[ -z "$REQ_ID" ]]; then
  exit 0
fi

ERR_FILE="$(mktemp)"
trap 'rm -f "$ERR_FILE"' EXIT

OK="false"
MSG=""
case "$ACTION" in
  start)
    if systemctl --no-block start "${SERVICE_NAME}.service" 2>"$ERR_FILE"; then
      OK="true"
      MSG="Starting ${SERVICE_NAME}.service..."
    else
      MSG="Failed to start ${SERVICE_NAME}.service: $(tr '\r\n\t' '   ' < "$ERR_FILE")"
    fi
    ;;
  stop)
    if systemctl --no-block stop "${SERVICE_NAME}.service" 2>"$ERR_FILE"; then
      OK="true"
      MSG="Stopping ${SERVICE_NAME}.service gracefully..."
    else
      MSG="Failed to stop ${SERVICE_NAME}.service: $(tr '\r\n\t' '   ' < "$ERR_FILE")"
    fi
    ;;
  restart)
    if systemctl --no-block restart "${SERVICE_NAME}.service" 2>"$ERR_FILE"; then
      OK="true"
      MSG="Restarting ${SERVICE_NAME}.service..."
    else
      MSG="Failed to restart ${SERVICE_NAME}.service: $(tr '\r\n\t' '   ' < "$ERR_FILE")"
    fi
    ;;
  status)
    OK="true"
    MSG="Queried ${SERVICE_NAME}.service status."
    ;;
  *)
    MSG="Rejected unsupported action: ${ACTION}"
    ;;
esac

sleep 0.35
STATE="$(systemctl is-active "${SERVICE_NAME}.service" 2>/dev/null || true)"
NOW="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"

# Escape backslashes and double quotes for valid JSON
ESCAPED_MSG="${MSG//\\/\\\\}"
ESCAPED_MSG="${ESCAPED_MSG//\"/\\\"}"

cat <<EOF > "$TMP_FILE"
{
  "id": "${REQ_ID}",
  "ok": ${OK},
  "action": "${ACTION}",
  "serviceState": "${STATE}",
  "message": "${ESCAPED_MSG}",
  "completedAt": "${NOW}"
}
EOF
chmod 644 "$TMP_FILE"
mv -f "$TMP_FILE" "$RES_FILE"
HANDLER

chmod 755 /usr/local/bin/mc-admin-control.sh

# 2. Install systemd service & path units
cat <<EOF > /etc/systemd/system/minecraft-admin-control.service
[Unit]
Description=Minecraft Admin Panel Power Control Handler (${MC_SERVICE}.service)
StartLimitIntervalSec=0

[Service]
Type=oneshot
ExecStart=/usr/local/bin/mc-admin-control.sh "${CONTROL_DIR}" "${MC_SERVICE}"
EOF

cat <<EOF > /etc/systemd/system/minecraft-admin-control.path
[Unit]
Description=Watch Minecraft Admin Panel Power Control Requests

[Path]
PathExists=${CONTROL_DIR}/command.json
MakeDirectory=yes
Unit=minecraft-admin-control.service

[Install]
WantedBy=multi-user.target
EOF

# 3. Write bridge marker so the Docker admin panel detects the bridge immediately
cat <<EOF > "${CONTROL_DIR}/bridge.json"
{
  "service": "${MC_SERVICE}",
  "controlDir": "${CONTROL_DIR}",
  "installedAt": "$(date -u +"%Y-%m-%dT%H:%M:%SZ")"
}
EOF
chmod 644 "${CONTROL_DIR}/bridge.json"

systemctl daemon-reload
systemctl enable --now minecraft-admin-control.path
systemctl restart minecraft-admin-control.path

echo ""
echo "================================================================"
echo " Installed! Minecraft Admin Power Control Bridge is ACTIVE."
echo "================================================================"
echo " Control Dir : ${CONTROL_DIR}"
echo " Service     : ${MC_SERVICE}.service"
echo " Path Unit   : $(systemctl is-active minecraft-admin-control.path 2>/dev/null || echo unknown)"
echo "================================================================"
echo " Return to the web panel and click Start / Stop / Restart."
