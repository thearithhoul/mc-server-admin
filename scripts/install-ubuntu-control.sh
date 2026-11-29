#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# Installs a lightweight, locked-down systemd path bridge on Ubuntu so the
# Dockerized Minecraft Admin panel can Start / Stop / Restart minecraft.service
# without SSH, Docker socket access, or extra open ports.
#
# Usage:
#   sudo bash install-ubuntu-control.sh --dir /opt/minecraft --service minecraft
# ==============================================================================

MC_DIR="/opt/minecraft"
MC_SERVICE="minecraft"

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
    -h|--help)
      echo "Usage: sudo bash $0 [--dir /opt/minecraft] [--service minecraft]"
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

MC_DIR="${MC_DIR%/}"
MC_SERVICE="${MC_SERVICE%.service}"
CONTROL_DIR="${MC_DIR}/.admin-control"

mkdir -p "$CONTROL_DIR"
chmod 775 "$CONTROL_DIR"

# 1. Install the locked-down handler script (ONLY allows start/stop/restart)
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

OK="false"
MSG=""
case "$ACTION" in
  start)
    if systemctl --no-block start "${SERVICE_NAME}.service" 2>/tmp/mc-ctrl-err; then
      OK="true"
      MSG="Starting ${SERVICE_NAME}.service..."
    else
      MSG="Failed to start ${SERVICE_NAME}.service: $(tr '\n' ' ' < /tmp/mc-ctrl-err)"
    fi
    ;;
  stop)
    if systemctl --no-block stop "${SERVICE_NAME}.service" 2>/tmp/mc-ctrl-err; then
      OK="true"
      MSG="Stopping ${SERVICE_NAME}.service gracefully..."
    else
      MSG="Failed to stop ${SERVICE_NAME}.service: $(tr '\n' ' ' < /tmp/mc-ctrl-err)"
    fi
    ;;
  restart)
    if systemctl --no-block restart "${SERVICE_NAME}.service" 2>/tmp/mc-ctrl-err; then
      OK="true"
      MSG="Restarting ${SERVICE_NAME}.service..."
    else
      MSG="Failed to restart ${SERVICE_NAME}.service: $(tr '\n' ' ' < /tmp/mc-ctrl-err)"
    fi
    ;;
  *)
    MSG="Rejected unsupported action: ${ACTION}"
    ;;
esac
rm -f /tmp/mc-ctrl-err

STATE="$(systemctl is-active "${SERVICE_NAME}.service" 2>/dev/null || true)"
NOW="$(date -u +"%Y-%m-%dT%H:%M:%SZ")"
ESCAPED_MSG="${MSG//\"/\\\"}"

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

[Service]
Type=oneshot
ExecStart=/usr/local/bin/mc-admin-control.sh "${CONTROL_DIR}" "${MC_SERVICE}"
EOF

cat <<EOF > /etc/systemd/system/minecraft-admin-control.path
[Unit]
Description=Watch Minecraft Admin Panel Power Control Requests

[Path]
PathExists=${CONTROL_DIR}/command.json
Unit=minecraft-admin-control.service

[Install]
WantedBy=multi-user.target
EOF

# 3. Write bridge marker so the Docker admin panel detects the bridge immediately
cat <<EOF > "${CONTROL_DIR}/bridge.json"
{
  "service": "${MC_SERVICE}",
  "installedAt": "$(date -u +"%Y-%m-%dT%H:%M:%SZ")"
}
EOF
chmod 644 "${CONTROL_DIR}/bridge.json"

systemctl daemon-reload
systemctl enable --now minecraft-admin-control.path

echo "Installed! Minecraft Admin can now Start / Stop / Restart '${MC_SERVICE}.service'."
echo "Check watcher status anytime with: sudo systemctl status minecraft-admin-control.path"
