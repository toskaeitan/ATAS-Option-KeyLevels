#!/bin/bash
# Deploys the key-level engine to the server named in deploy/.env (SSH key login) as a systemd service
# behind Caddy with automatic HTTPS. Safe to run again: it updates the code and restarts.
# Installs the Debian/Ubuntu packages rsync, caddy and python3-venv when they are missing.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(dirname "$HERE")"
[ -f "$HERE/.env" ] || { echo "先复制 deploy/.env.example 为 deploy/.env 并填写" >&2; exit 2; }
set -a; . "$HERE/.env"; set +a
: "${SERVER_HOST:?}" "${SERVER_USER:?}" "${ENGINE_DOMAIN:?}"
PORT="${SERVER_PORT:-22}"
PY="${ENGINE_PYTHON:-$ROOT/.venv/bin/python}"
LICENSE_DIR="${LICENSE_DIR:-$ROOT/engine/public-license}"
: "${DATABENTO_OPRA_API_KEY:?set DATABENTO_OPRA_API_KEY explicitly in deploy/.env or the process environment}"
KEY="${SSH_KEY:-$HOME/.ssh/cr_levels_deploy}"   # a key without a passphrase, used only for this server
KEY_OPT=(); [ -f "$KEY" ] && KEY_OPT=(-i "$KEY" -o IdentitiesOnly=yes)
SSH=(ssh -p "$PORT" "${KEY_OPT[@]}" -o BatchMode=yes -o ConnectTimeout=10 "$SERVER_USER@$SERVER_HOST")
"${SSH[@]}" true || { echo "SSH 密钥登录失败。先运行: ssh-copy-id -i $KEY.pub -p $PORT $SERVER_USER@$SERVER_HOST" >&2; exit 3; }
DEST=/opt/cr-levels

echo "== seeding archived levels"
STAGE="$(mktemp -d)"; trap 'rm -rf "$STAGE"' EXIT
mkdir -p "$STAGE/levels"
if [ -n "${ATAS_OPTION_ARCHIVE:-}" ]; then
  "$PY" -W ignore "$ROOT/engine/seed_levels.py" --archive "$ATAS_OPTION_ARCHIVE" --out "$STAGE/levels"
fi
# Sessions this machine has already computed, so the server need not download them again.
LOCAL_LEVELS="${LOCAL_LEVELS:-}"
[ -d "$LOCAL_LEVELS" ] && cp -n "$LOCAL_LEVELS"/20*.json "$STAGE/levels/" 2>/dev/null || true
mkdir -p "$STAGE/license"
cp "$LICENSE_DIR/public.json" "$STAGE/license/"            # the private key never leaves this machine
[ -f "$LICENSE_DIR/revoked.txt" ] && cp "$LICENSE_DIR/revoked.txt" "$STAGE/license/"
umask 077
printf 'DATABENTO_OPRA_API_KEY=%s\nENGINE_DOMAIN=%s\n' "$DATABENTO_OPRA_API_KEY" "$ENGINE_DOMAIN" > "$STAGE/server.env"

echo "== copying to $SERVER_HOST:$DEST"
"${SSH[@]}" "export DEBIAN_FRONTEND=noninteractive; command -v rsync >/dev/null && command -v caddy >/dev/null && python3 -c 'import venv, ensurepip' 2>/dev/null || { apt-get update -qq && apt-get install -y -qq rsync caddy python3-venv >/dev/null; }"
"${SSH[@]}" "mkdir -p $DEST/engine $DEST/deploy $DEST/server-data/levels $DEST/server-data/license"
RSYNC=(rsync -az -e "ssh -p $PORT ${KEY_OPT[*]} -o BatchMode=yes")
"${RSYNC[@]}" --delete --exclude __pycache__ "$ROOT/engine/" "$SERVER_USER@$SERVER_HOST:$DEST/engine/"
"${RSYNC[@]}" "$HERE/requirements.txt" "$SERVER_USER@$SERVER_HOST:$DEST/deploy/"
"${RSYNC[@]}" --ignore-existing "$STAGE/levels/" "$SERVER_USER@$SERVER_HOST:$DEST/server-data/levels/"
"${RSYNC[@]}" "$STAGE/license/" "$SERVER_USER@$SERVER_HOST:$DEST/server-data/license/"
"${RSYNC[@]}" "$STAGE/server.env" "$SERVER_USER@$SERVER_HOST:$DEST/deploy/.env"

echo "== starting (systemd service + Caddy)"
# No Docker here: its firewall rules can disturb other services on a shared server. deploy/Dockerfile
# and docker-compose.yml remain as the alternative for a dedicated host.
"${SSH[@]}" "set -e
  export DEBIAN_FRONTEND=noninteractive
  id cr-levels >/dev/null 2>&1 || useradd --system --home-dir $DEST --shell /usr/sbin/nologin cr-levels
  [ -x $DEST/venv/bin/python ] || python3 -m venv $DEST/venv
  $DEST/venv/bin/pip install -q --disable-pip-version-check -r $DEST/deploy/requirements.txt
  chown -R cr-levels:cr-levels $DEST/server-data
  chown -R root:root $DEST/engine $DEST/deploy
  chmod 600 $DEST/deploy/.env
  cat > /etc/systemd/system/cr-levels.service <<UNIT
[Unit]
Description=CR option key levels engine
After=network-online.target
Wants=network-online.target

[Service]
User=cr-levels
WorkingDirectory=$DEST
EnvironmentFile=$DEST/deploy/.env
ExecStart=$DEST/venv/bin/python -W ignore engine/server.py --host 127.0.0.1 --data $DEST/server-data --license-dir $DEST/server-data/license --env /nonexistent
Restart=always
RestartSec=5
Nice=10
MemoryHigh=1100M
MemoryMax=1500M
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
ReadWritePaths=$DEST/server-data

[Install]
WantedBy=multi-user.target
UNIT
  printf '%s {\n\tencode gzip\n\treverse_proxy 127.0.0.1:47615\n}\n' '$ENGINE_DOMAIN' > /etc/caddy/Caddyfile
  systemctl daemon-reload
  systemctl enable -q cr-levels caddy
  systemctl restart cr-levels
  systemctl reload caddy 2>/dev/null || systemctl restart caddy
  sleep 5
  systemctl is-active cr-levels caddy | tr '\n' ' '; echo
  journalctl -u cr-levels -n 5 --no-pager -o cat"
echo "== health: https://$ENGINE_DOMAIN/v1/health"
for i in 1 2 3 4 5 6; do curl -fsS -m 10 "https://$ENGINE_DOMAIN/v1/health" && { echo; exit 0; }; sleep 10; done
echo "尚未通过 HTTPS 应答（证书签发可能还在进行，或 80/443 端口未放行）" >&2; exit 4
