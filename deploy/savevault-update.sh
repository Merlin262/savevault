#!/usr/bin/env bash
# ──────────────────────────────────────────────────────────────
#  SaveVault — atualização automática (deploy contínuo "pull")
#  Executado como root pelo savevault-update.timer (a cada 30 min). Instala a última release do GitHub se
#  for diferente da atual; se a nova versão não responder em /health, restaura a anterior.
#
#  Manual:   sudo systemctl start savevault-update     (ou: sudo /opt/savevault/savevault-update.sh --force)
#  Status:   journalctl -u savevault-update -n 20
#  Desligar: sudo systemctl disable --now savevault-update.timer
# ──────────────────────────────────────────────────────────────
set -euo pipefail

REPO="${SAVEVAULT_REPO:-Merlin262/savevault}"
PREFIX="${SAVEVAULT_PREFIX:-/opt/savevault}"
DATA="${SAVEVAULT_DATA:-/var/lib/savevault}"
ENV_FILE="${SAVEVAULT_ENV:-/etc/savevault/savevault.env}"
FAILED_FILE="$DATA/update.failed"
FORCE=0
[[ "${1:-}" == "--force" ]] && FORCE=1

case "$(uname -m)" in
  x86_64)        RID=linux-x64 ;;
  aarch64|arm64) RID=linux-arm64 ;;
  *) echo "Arquitetura não suportada: $(uname -m)"; exit 1 ;;
esac

PORT=$(grep -m1 '^ASPNETCORE_URLS=' "$ENV_FILE" 2>/dev/null | grep -oE '[0-9]+$' || true)
PORT=${PORT:-5780}

# Última versão pelo redirecionamento de github.com/…/releases/latest (não gasta o limite da API).
LATEST=$(curl -fsSI --max-time 20 "https://github.com/$REPO/releases/latest" \
  | tr -d '\r' | sed -n 's#^[Ll]ocation: .*/releases/tag/##p' | head -n1) || true
if [[ -z "${LATEST:-}" ]]; then
  LATEST=$(curl -fsSL --max-time 20 -H "Accept: application/vnd.github+json" \
    "https://api.github.com/repos/$REPO/releases/latest" | grep -m1 '"tag_name"' | cut -d'"' -f4) || true
fi
if [[ -z "${LATEST:-}" ]]; then
  echo "Não foi possível consultar as releases de $REPO (repositório privado ou sem internet?)."
  exit 0
fi

CURRENT=$(cat "$PREFIX/VERSION" 2>/dev/null || echo "")
if [[ "$LATEST" == "$CURRENT" && $FORCE -eq 0 ]]; then
  echo "Já está na versão mais recente ($CURRENT)."
  exit 0
fi

# Não insiste numa versão que já falhou ao iniciar (evita derrubar o serviço a cada 30 min).
if [[ $FORCE -eq 0 && "$(cat "$FAILED_FILE" 2>/dev/null || true)" == "$LATEST" ]]; then
  echo "$LATEST já falhou ao iniciar; aguardando a próxima release (ou use --force)."
  exit 0
fi

echo "Atualizando ${CURRENT:-(sem versão)} → $LATEST"
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT

URL="https://github.com/$REPO/releases/download/$LATEST/savevault-server-$RID.tar.gz"
if ! curl -fsSL --max-time 600 "$URL" -o "$TMP/pkg.tgz"; then
  echo "Falha ao baixar $URL"
  exit 1
fi
mkdir "$TMP/new"
tar -xzf "$TMP/pkg.tgz" -C "$TMP/new"
if [[ ! -x "$TMP/new/SaveVault.Server" || ! -d "$TMP/new/wwwroot" ]]; then
  echo "Pacote de $LATEST inválido."
  exit 1
fi
echo "$LATEST" >"$TMP/new/VERSION"

# Troca, guardando a versão atual para rollback. Os dados (/var/lib/savevault) e a chave
# (/etc/savevault) ficam fora de $PREFIX e nunca são tocados.
rm -rf "$PREFIX.old"
cp -a "$PREFIX" "$PREFIX.old"
systemctl stop savevault
rm -rf "$PREFIX"          # o bash continua lendo este script pelo descritor já aberto
cp -a "$TMP/new" "$PREFIX"
if ! cmp -s "$PREFIX/savevault.service" /etc/systemd/system/savevault.service; then
  install -m 644 "$PREFIX/savevault.service" /etc/systemd/system/savevault.service
  systemctl daemon-reload
fi
systemctl start savevault

for _ in $(seq 1 30); do
  if curl -fs -o /dev/null --max-time 2 "http://127.0.0.1:$PORT/health"; then
    rm -rf "$PREFIX.old" "$FAILED_FILE"
    echo "Atualizado para $LATEST."
    exit 0
  fi
  sleep 1
done

echo "$LATEST não respondeu em /health; restaurando ${CURRENT:-a versão anterior}."
systemctl stop savevault || true
rm -rf "$PREFIX"
mv "$PREFIX.old" "$PREFIX"
install -m 644 "$PREFIX/savevault.service" /etc/systemd/system/savevault.service
systemctl daemon-reload
systemctl start savevault
echo "$LATEST" >"$FAILED_FILE"
exit 1
