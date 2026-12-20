#!/usr/bin/env bash
# Instalacja / aktualizacja GPON Monitor na Ubuntu/Debian.
# Uruchom jako root w katalogu rozpakowanej paczki:  bash install.sh
set -euo pipefail
if [ "$(id -u)" -ne 0 ]; then echo "Uruchom jako root (np. su - , potem: bash install.sh)"; exit 1; fi
cd "$(dirname "$0")"
DEST=/opt/gponmonitor
id gponmonitor >/dev/null 2>&1 || useradd --system --home-dir "$DEST" --no-create-home --shell /usr/sbin/nologin gponmonitor
mkdir -p "$DEST/logs" "$DEST/data"
# Przy aktualizacji zachowaj istniejącą konfigurację.
KEEP=""
if [ -f "$DEST/devicesconfiguration.json" ]; then
  KEEP=$(mktemp); cp "$DEST/devicesconfiguration.json" "$KEEP"
fi
# Działająca usługa blokuje nadpisanie pliku GponMonitor ("Text file busy") – zatrzymaj ją na czas kopiowania.
if systemctl list-unit-files gponmonitor.service >/dev/null 2>&1 && systemctl is-active --quiet gponmonitor; then
  echo "Zatrzymuję usługę gponmonitor…"
  systemctl stop gponmonitor
fi
# Plik wykonywalny podmieniany przez mv (bezpieczne nawet gdyby proces jeszcze działał).
cp ./app/GponMonitor "$DEST/GponMonitor.new"
mv -f "$DEST/GponMonitor.new" "$DEST/GponMonitor"
( cd ./app && find . -mindepth 1 -maxdepth 1 ! -name GponMonitor -exec cp -a {} "$DEST/" \; )
if [ -n "$KEEP" ]; then cp "$KEEP" "$DEST/devicesconfiguration.json"; rm -f "$KEEP"; fi
chmod 755 "$DEST/GponMonitor"
chown -R gponmonitor:gponmonitor "$DEST"
chmod 640 "$DEST/devicesconfiguration.json"
install -m 644 ./gponmonitor.service /etc/systemd/system/gponmonitor.service
systemctl daemon-reload
systemctl enable gponmonitor >/dev/null
systemctl restart gponmonitor
sleep 2
systemctl --no-pager --lines=5 status gponmonitor || true
echo
echo "Gotowe. Konfiguracja: $DEST/devicesconfiguration.json"
echo "Hash hasła do akcji:  $DEST/GponMonitor --hash-password"
echo "Adres: http://$(hostname -I | awk '{print $1}'):5000"
