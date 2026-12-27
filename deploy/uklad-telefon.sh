#!/usr/bin/env bash
# Wgrywa sam wygląd GPON Monitor (układ na telefon), bez wymiany programu i bez restartu usługi.
# Uruchom jako root:  bash uklad-telefon.sh     Powrót do poprzedniej wersji:  bash uklad-telefon.sh --cofnij
set -euo pipefail
SRC="$(cd "$(dirname "$0")" && pwd)"
DEST="${DEST:-/opt/gponmonitor}"
COPY="${COPY:-/root/gponmonitor-kopia-1.11.0}"
CONF="$DEST/devicesconfiguration.json"
if [ "$(id -u)" -ne 0 ]; then echo "Uruchom jako root (najpierw: sudo -i)"; exit 1; fi
if [ ! -f "$DEST/wwwroot/app.js" ] || [ ! -f "$CONF" ]; then echo "Nie ma GPON Monitor w $DEST. Nic nie zmieniono."; exit 1; fi

# Nadpisanie treści (cat), a nie podmiana pliku: właściciel i prawa konfiguracji zostają.
if [ "${1:-}" = "--cofnij" ]; then
  if [ ! -d "$COPY/wwwroot" ]; then echo "Nie ma kopii w $COPY."; exit 1; fi
  cp -r "$COPY/wwwroot/." "$DEST/wwwroot/"
  cat "$COPY/devicesconfiguration.json" > "$CONF"
  echo "Przywrócono poprzednią wersję."
  exit 0
fi

VER="$(sed -n 's/^const APP_VERSION = "\(.*\)";.*/\1/p' "$DEST/wwwroot/app.js" | head -n 1)"
case "$VER" in
  1.11.0|1.12.0) ;;
  *) echo "Na serwerze jest wersja „$VER”, a paczka pasuje do 1.11.0. Nic nie zmieniono."; exit 1 ;;
esac

if [ ! -d "$COPY" ]; then
  mkdir -m 700 "$COPY"
  cp -a "$DEST/wwwroot" "$CONF" "$COPY/"
fi

# Podstrony, które dotąd otwierały się w telefonie jak na komputerze, mają teraz własny układ.
# „-” nie pasuje do żadnej podstrony; pustej listy program 1.11.0 nie rozpoznaje.
NEW="$(mktemp)"
trap 'rm -f "$NEW"' EXIT
perl -0777 -pe '
  s/("DesktopPaths"\s*:\s*)(?:\[[^\]]*\]|null)/$1\[ "-" \]/i
  or s/("Ui"\s*:\s*\{)(\s*\})/$1 "DesktopPaths": [ "-" ] }/i
  or s/("Ui"\s*:\s*\{)/$1 "DesktopPaths": [ "-" ],/i
  or s/\{/{\n  "Ui": { "DesktopPaths": [ "-" ] },/;' "$CONF" > "$NEW"
if [ -s "$NEW" ]; then cat "$NEW" > "$CONF"; fi

cp -r "$SRC/wwwroot/." "$DEST/wwwroot/"
chmod -R a+rX "$DEST/wwwroot"
echo "Gotowe: układ na telefon wgrany. Kopia poprzedniej wersji: $COPY"
