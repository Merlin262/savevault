#!/usr/bin/env bash
# Instala (ou atualiza) o servidor SaveVault como serviço systemd, com atualização automática.
#
# A partir de uma release (recomendado):
#   curl -fsSL https://github.com/Merlin262/savevault/releases/latest/download/savevault-server-linux-x64.tar.gz | tar -xz -C ~/savevault
#   cd ~/savevault && sudo ./install.sh
# Ou dentro da pasta gerada por scripts/publish.ps1 (dist/server-linux-x64).
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
  echo "Rode com sudo: sudo ./install.sh" >&2
  exit 1
fi

HERE="$(cd "$(dirname "$0")" && pwd)"
APP_DIR=/opt/savevault
DATA_DIR=/var/lib/savevault
CONF_DIR=/etc/savevault
ENV_FILE="$CONF_DIR/savevault.env"
PORT="${SAVEVAULT_PORT:-5780}"

id savevault &>/dev/null || useradd --system --no-create-home --shell /usr/sbin/nologin savevault

systemctl stop savevault 2>/dev/null || true
if [[ "$HERE" != "$APP_DIR" ]]; then
  rm -rf "$APP_DIR"
  install -d -m 755 "$APP_DIR"
  cp -r "$HERE"/. "$APP_DIR"/
fi
chmod 755 "$APP_DIR/SaveVault.Server"
[[ -f "$APP_DIR/savevault-update.sh" ]] && chmod 755 "$APP_DIR/savevault-update.sh"
install -d -m 750 -o savevault -g savevault "$DATA_DIR"
install -d -m 750 -o root -g savevault "$CONF_DIR"

NEW_KEY=""
if [[ ! -f "$ENV_FILE" ]]; then
  NEW_KEY="$(head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  cat > "$ENV_FILE" <<EOF
SaveVault__ApiKey=$NEW_KEY
ASPNETCORE_URLS=http://0.0.0.0:$PORT
# Retenção (opcional):
# SaveVault__Retention__KeepLast=10
# SaveVault__Retention__KeepDaily=14
# SaveVault__Retention__KeepWeekly=8
# SaveVault__Retention__KeepMonthly=12
EOF
  chmod 640 "$ENV_FILE"
  chown root:savevault "$ENV_FILE"
fi

install -m 644 "$APP_DIR/savevault.service" /etc/systemd/system/savevault.service

# Deploy contínuo: verifica as releases do GitHub a cada 30 min.
if [[ -f "$APP_DIR/savevault-update.sh" && "${SAVEVAULT_NO_AUTO_UPDATE:-0}" != "1" ]]; then
  cat > /etc/systemd/system/savevault-update.service <<UNIT
[Unit]
Description=SaveVault - instala a última release do GitHub
After=network-online.target
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=$APP_DIR/savevault-update.sh
UNIT
  cat > /etc/systemd/system/savevault-update.timer <<'UNIT'
[Unit]
Description=SaveVault - verifica novas versões

[Timer]
OnBootSec=5min
OnCalendar=*:0/30
RandomizedDelaySec=5min
Persistent=true

[Install]
WantedBy=timers.target
UNIT
  AUTO_UPDATE=1
fi

systemctl daemon-reload
systemctl enable --now savevault
[[ -n "${AUTO_UPDATE:-}" ]] && systemctl enable --now savevault-update.timer >/dev/null

if command -v ufw &>/dev/null && ufw status | grep -q "Status: active"; then
  echo "Firewall ufw ativo: libere a porta para a sua rede, ex.: sudo ufw allow from 192.168.0.0/24 to any port $PORT proto tcp"
fi

IP="$(hostname -I | awk '{print $1}')"
echo
echo "SaveVault rodando: http://$IP:$PORT  (versão $(cat "$APP_DIR/VERSION" 2>/dev/null || echo local))"
if [[ -n "$NEW_KEY" ]]; then
  echo "Chave de API (guarde!): $NEW_KEY"
else
  echo "Chave de API: veja $ENV_FILE"
fi
[[ -n "${AUTO_UPDATE:-}" ]] && echo "Atualização automática: ligada (a cada 30 min). Desligar: sudo systemctl disable --now savevault-update.timer"
echo "No PC:  savevault config --server http://$IP:$PORT --key <chave>"
echo "Logs:   journalctl -u savevault -f"
