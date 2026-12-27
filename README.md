# GPON Monitor – Huawei MA5800 / MA5600T

Aplikacja ASP.NET Core 8 do podglądu pracy OLT Huawei MA5800 i MA5600(T) oraz podłączonych ONT, wzorowana na
[GPONMonitor](https://github.com/bartekkois/GPONMonitor). Dane czytane są na żądanie przez **SNMP v2c**, bez bazy danych.

## Funkcje

- **Lista OLT** z pliku `devicesconfiguration.json`: sysName, uptime, liczba ONT online/offline, porty PON up.
- **Lista ONT per OLT**: F/S/P : ID, SN, opis, stan, moc Rx (kolor gdy poza normą), ostatnia przyczyna
  i czas rozłączenia. Wyszukiwarka (SN, opis, F/S/P, ID), filtry stanu, portu i mocy Rx, sortowanie kolumn.
- **Karta ONT na żywo** (odświeżanie co 10 s): stan, uptime, ostatnie włączenie/rozłączenie i przyczyna,
  dying-gasp, ONT Rx / OLT Rx / ONT Tx, odległość, temperatura, napięcie, prąd lasera, model (Equipment ID),
  producent, wersja oprogramowania, line/service profile, liczba MAC, porty ETH (link, prędkość, duplex, VLAN).
- **Nowe ONT (autofind)**: lista ONT wykrytych przez OLT, a jeszcze niedodanych, dla wybranego portu albo całego OLT.
  Pokazuje SN (tekstowo i hex), model, wersję HW i oprogramowania, czas wykrycia. Ostrzega o portach z wyłączonym
  `ont-auto-find`.
- **Diagnostyka**: czasy ostatnich zapytań SNMP do OLT (liczba PDU, najwolniejsze PDU, czas w kolejce, błędy).
  Pełny log: `logs/snmp.log` (rotowany przy 5 MB). Operacje dłuższe niż 3 s i błędy trafiają też do
  `journalctl -u gponmonitor`.
- **Historia mocy Rx**: odczyt mocy całego OLT w tle jest zapisywany do SQLite (`data/history.db`) co
  `HistoryIntervalMinutes` (15), przechowywany `HistoryRetentionDays` (90 dni). W karcie ONT wykres 24 h / 7 / 30 / 90 dni.
- **Spadki sygnału**: ONT, których ostatni odczyt jest niższy od średniej z `DropBaselineDays` (7) dni o co najmniej
  `DropThresholdDb` (2 dB). Próg i okres zmienisz też na stronie.
- **Alarmy – awarie masowe z powiadomieniem e-mail** (zakładka „Alarmy”, licznik w nagłówku). Co
  `CheckIntervalSeconds` (120 s) aplikacja czyta stan ONT każdego OLT (jeden walk). Awaria portu PON: w ciągu
  `WindowMinutes` (10 min) padło co najmniej `MinOnts` (4) ONT i co najmniej `MinPercent` (50%) ONT portu, które przed
  chwilą pracowały. ONT z przyczyną rozłączenia z listy `IgnoreDownCauses` (domyślnie 13 = dying-gasp, zanik
  zasilania u klienta) nie są liczone. Koniec awarii, gdy wróci `ClearPercent` (80%) ONT. Osobny alarm, gdy OLT
  nie odpowiada na SNMP `OltUnreachableChecks` (3) razy z rzędu. E-mail przy awarii i (`NotifyRecovery`) po jej
  końcu, z listą ONT (SN, opis, przyczyna). Historia alarmów w `data/alarms.db`.
- **Aplikacja na telefonie (PWA)**: w Chrome na Androidzie menu ⋮ → „Zainstaluj aplikację” (albo „Dodaj do ekranu
  głównego”). Wymaga HTTPS. Ikony: `wwwroot/icons/` (`icon-192.png`, `icon-512.png`, `icon-maskable-512.png`,
  `apple-touch-icon.png`, `favicon-32.png`) – podmień pliki, zachowując nazwy i rozmiary. Nazwa i kolory:
  `wwwroot/manifest.webmanifest`. Kontrola HTTPS za proxy: `/api/pwa-check` (ma być `"secure": true`).
- **Układ na telefon**: na wąskim ekranie tabele zmieniają się w karty, zakładki przewija się w bok, karta ONT zajmuje
  cały ekran, a „wstecz” ją zamyka. Wartości z wykresów odczytuje się palcem.
- **Widok komputerowy na wybranych podstronach**: sekcja `Ui.DesktopPaths` w `devicesconfiguration.json` (bez
  restartu). Na tych podstronach viewport ma `width=1200` (`Ui.DesktopWidth`), na pozostałych
  `width=device-width, initial-scale=1`. Zoom gestem działa wszędzie.
- **Stan OLT** (zakładka „Stan OLT”, maks. temperatura na stronie głównej): karty – stan, temperatura, CPU, pamięć
  (HWMUSA-DEV-MIB `hwMusaSlotConfExtTable`, HUAWEI-DEVICE-MIB `hwSlotOperStatus`), moduły optyczne portów PON –
  temperatura, napięcie, moc Tx. Co `Alarms.HealthCheckSeconds` (300 s) sprawdzane w tle: alarm e-mail, gdy karta
  przekroczy `Alarms.TempAlarmC` (70°C, koniec 5°C niżej) albo przejdzie w stan awarii (`Alarms.BoardFaultAlarm`).
  Kolor żółty od `Alarms.TempWarnC` (60°C). Temperatury kart i modułów SFP zapisywane są do historii co
  `Monitoring.TempHistoryMinutes` (5 min, `Monitoring.TempHistoryEnabled`); kliknięcie temperatury w „Stan OLT”
  (albo maks. temperatury na karcie OLT na stronie głównej) pokazuje wykres z 24 h / 7 / 30 / 90 dni z progami.
- **Wykres mocy w karcie ONT**: Rx na ONT i Rx na OLT (moc odbierana od klienta) na jednym wykresie, w dwóch kolorach.
  Rx na OLT jest czytany w tle zaraz po Rx ONT (`Monitoring.OltRxInHistory`, domyślnie włączone; `false` wyłącza
  drugi walk i zmniejsza obciążenie OLT).
- **Restart ONT** (SNMP SET `hwGponDeviceOntControlReset`) – chroniony hasłem.
- **Nieużywane ONT**: ONT offline dłużej niż N dni (domyślnie 30) lub nigdy nie zarejestrowane, z liczbą
  service-portów. Zaznaczone ONT można skasować (najpierw ich service-porty, potem ONT) – wymaga hasła i wpisania
  `USUŃ`.
- **Ruch PON na żywo** (zakładka „Ruch PON”): prędkość w dół i w górę na każdym porcie GPON oraz zapełnienie
  względem 2,5G / 1,25G (`Monitoring.PonDownMbps` 2488, `Monitoring.PonUpMbps` 1244), wykres portu na żywo i
  miniwykres ostatniej godziny. Liczniki IF-MIB `ifHCOutOctets` (w dół) / `ifHCInOctets` (w górę), przy braku –
  32-bitowe. Czytane co `Monitoring.TrafficPollSeconds` (10 s) tylko, gdy zakładka jest otwarta; kilka przeglądarek
  korzysta z jednego odczytu.
- **Usuwanie dowolnego ONT** z karty ONT (przycisk „Usuń ONT”): najpierw jego service-porty, potem ONT. Działa
  także dla ONT online (z ostrzeżeniem). Wymaga hasła i wpisania `USUŃ`, przed kasowaniem sprawdza SN.
- **Rejestracja ONT z autofind** (przycisk „Zarejestruj” w zakładce Nowe ONT), w całości przez SNMP:
  wybierasz parę profili line/srv używaną na OLT, a aplikacja kopiuje z przykładowego ONT (wzoru) jego
  service-porty (VLAN, user VLAN, gemport, tryb, tabele ruchu) i ustawienia IP ONT. Wszystko można zmienić
  przed wysłaniem (np. tabele ruchu = pakiet Upload/Download). „Podgląd operacji” pokazuje dokładnie, jakie
  SNMP SET pójdą do OLT, bez zapisu. Kolejność: ONT (`hwGponDeviceOntEntryStatus` = createAndGo) → kontrola SN →
  service-porty (numer z `hwExtSrvFlowIndexNext`; SET tworzący zawiera tylko pola jak w CLI: F/S/P, ONT, gemport, VLAN, user VLAN, indeksy tabel ruchu z `hwIpTrafficTable`; tryb tagów inny niż translate, opis i stan wysyłane osobno) → IP ONT (`hwGponDeviceOntIpConfigTable`). Opis ONT tylko ASCII
  (polskie litery zamieniane automatycznie, spacje na `_`). Wymaga hasła do akcji, każdy krok w `logs/actions.log`.
  Jeśli któryś service-port się nie uda, ONT zostaje dodany, a aplikacja pokazuje, czego brakuje.
- Zabezpieczenia akcji: hasło (hash PBKDF2 w konfiguracji), blokada po 5 błędnych próbach na 10 min,
  sprawdzenie przed akcją, że pod danym ID nadal jest ONT o tym samym SN (a przy kasowaniu – że jest offline),
  dziennik akcji w `logs/actions.log`.

## Wymagania po stronie OLT

```
# tylko odczyt (monitoring)
snmp-agent community read <community_ro>
# odczyt + zapis (restart i kasowanie ONT); pomiń, jeśli akcje mają być wyłączone
snmp-agent community write <community_rw>
snmp-agent sys-info version v2c
```

Zalecane: ACL ograniczające SNMP do adresu maszyny z aplikacją. Jeśli `WriteCommunity` jest puste,
przyciski akcji dla danego OLT się nie pokazują, a API je odrzuca.

## Konfiguracja – `devicesconfiguration.json`

```json
{
  "Olts": [
    { "Id": "olt1", "Name": "OLT Centrum", "Model": "MA5800", "Host": "10.0.0.10",
      "ReadCommunity": "ro_community", "WriteCommunity": "rw_community",
      "TimeoutMs": 5000, "Retries": 1, "MaxRepetitions": 20, "MaxConcurrentRequests": 2 }
  ],
  "Security": { "ActionPasswordHash": "PBKDF2-SHA256$...", "MaxFailedAttempts": 5, "LockoutMinutes": 10 },
  "Monitoring": { "OntListCacheSeconds": 60, "MinListRefreshSeconds": 20, "OntDetailsCacheSeconds": 15,
                  "OntCardRefreshSeconds": 30, "UnusedCacheSeconds": 120, "RxPowerInList": true, "UnusedOntDays": 30,
                  "RxLowDbm": -27.0, "RxHighDbm": -8.0, "OltRxLowDbm": -30.0 }
}
```

- `Id` – krótki identyfikator do adresów URL. Plik jest wczytywany ponownie po zapisaniu (bez restartu).
  Jeśli po zmianie plik jest błędny (np. ten sam klucz wpisany dwa razy w jednym OLT, brak przecinka), aplikacja
  zostaje przy poprzedniej konfiguracji i pokazuje czerwony komunikat na stronie głównej (oraz w journalctl).
- `MaxRepetitions` – wielkość GETBULK. Przy dużym OLT (800+ ONT) większa wartość (40–50) to mniej zapytań i
  szybsza lista; przy timeoutach (zwłaszcza MA5600T) zmniejsz do 10. Zakładka Diagnostyka pokazuje, co pomaga. Gdy GETBULK nie zdąży w `TimeoutMs`, aplikacja sama
  zmniejsza porcję (do 2 razy) i kontynuuje walk – widać to w Diagnostyce jako „porcja GETBULK zmniejszona”.
- Wolne OLT (pojedyncze odpowiedzi ponad 3–4 s): `"TimeoutMs": 10000, "Retries": 2, "MaxRepetitions": 10`.
- **Ochrona OLT przed przeciążeniem:** do jednego OLT idzie naraz najwyżej `MaxConcurrentRequests` zapytań SNMP
  (reszta czeka w kolejce). Lista ONT jest czytana z OLT najwyżej raz na `OntListCacheSeconds` i wspólna dla
  wszystkich użytkowników; przycisk „Odśwież z OLT” działa najwyżej raz na `MinListRefreshSeconds`. Karta ONT
  odświeża się co `OntCardRefreshSeconds`, a kilka osób patrzących na ten sam ONT korzysta z jednego odczytu
  (`OntDetailsCacheSeconds`). Wynik „Nieużywanych ONT” jest pamiętany `UnusedCacheSeconds`; samo kasowanie zawsze
  czyta service-porty od nowa.
- **Moc Rx na liście** jest czytana w tle, osobno od listy: lista pokazuje się od razu, a kolumna Rx uzupełnia się
  sama, gdy OLT skończy (MA5800 liczy moc każdego ONT na żywo – przy ~900 ONT to kilka minut). Odczyt jest ważny
  `RxCacheMinutes` (15), walk używa `RxWalkTimeoutMs` (20000) i porcji `RxWalkMaxRepetitions` (10).
  `RxPowerInList: false` wyłącza ten odczyt całkiem (moc nadal widać w karcie ONT).

**Alarmy i e-mail** – sekcja `Alarms`:

```json
"Alarms": {
  "Enabled": true, "CheckIntervalSeconds": 120, "WindowMinutes": 10, "MinOnts": 4, "MinPercent": 50,
  "ClearPercent": 80, "OltUnreachableChecks": 3, "IgnoreDownCauses": [ 13 ], "NotifyRecovery": true,
  "BaseUrl": "http://10.0.0.5", "RetentionDays": 365,
  "Smtp": { "Host": "smtp.example.com", "Port": 587, "Security": "StartTls",
            "Username": "gpon@example.com", "Password": "haslo", "From": "gpon@example.com",
            "To": [ "noc@example.com", "admin@example.com" ], "SubjectPrefix": "[GPON]" }
}
```

- `Security`: `StartTls` (port 587), `SslOnConnect` (port 465), `None` (serwer w sieci lokalnej, port 25) lub `Auto`.
  Bez loginu zostaw `Username` puste.
- `BaseUrl` – adres aplikacji, z którego w e-mailu powstaje link do OLT i alarmów (puste = bez linku).
- `IgnoreDownCauses: []` – liczy także ONT z zanikiem zasilania. Inne kody przyczyn: zakładka ONT, kolumna przyczyny.
- Pojedynczy OLT można wyłączyć z monitoringu: `"AlarmsEnabled": false` w jego wpisie.
- Przycisk „Wyślij testowy e-mail” w zakładce Alarmy (wymaga hasła do akcji) sprawdza ustawienia SMTP.
- Hasło SMTP jest w pliku konfiguracji – instalator ustawia mu prawa 640 (czyta tylko root i usługa).
- Po starcie aplikacji pierwsze sprawdzenie tylko zapamiętuje stan; ONT, które były offline już wcześniej, nie są
  traktowane jako nowa awaria. Trwające alarmy są śledzone dalej po restarcie.

**Widok komputerowy** – sekcja `Ui`:

```json
"Ui": { "DesktopPaths": [ "/olt/*/diag" ], "DesktopWidth": 1200 }
```

Ścieżka to część adresu po `#`, np. `https://serwer:5000/#/olt/olt1/diag` → `/olt/olt1/diag`.
`*` – dowolny fragment jednego członu (`/olt/*/diag` = diagnostyka każdego OLT), `/*` na końcu – ta ścieżka i
wszystko pod nią (`/olt/olt1/*` = wszystkie zakładki olt1), `**` – cokolwiek. Podstrony aplikacji: `/` (lista OLT),
`/olt/ID` (lista ONT), `/olt/ID/autofind`, `/olt/ID/drops`, `/olt/ID/unused`, `/olt/ID/diag`, `/alarms`.
Pusta lista `[]` albo brak klucza = wszędzie widok telefonu
(domyślnie od 1.12.0; program w wersji 1.11.0 i starszej potrzebuje do tego wpisu `[ "-" ]`).

**Sam wygląd bez nowego programu:** `deploy/uklad-telefon.sh` podmienia `wwwroot` w `/opt/gponmonitor` i wyłącza widok
komputerowy. Robi kopię, nie zatrzymuje usługi. Paczka: skrypt i katalog `wwwroot` obok siebie.

Hash hasła do akcji:

```
./GponMonitor --hash-password            # zapyta o hasło
./GponMonitor --hash-password 'MojeHaslo123'
```

Wynik wklej do `Security.ActionPasswordHash`.

## Instalacja na maszynie wirtualnej (Ubuntu 22.04/24.04, Debian 12)

Paczka `gponmonitor-linux-x64` jest samowystarczalna (nie trzeba instalować .NET). Polecenia wykonuj jako root
(na systemie z sudo poprzedź je `sudo`).

```
mkdir gponmonitor && tar xzf gponmonitor-1.12.0-linux-x64.tar.gz -C gponmonitor && cd gponmonitor
bash install.sh
nano /opt/gponmonitor/devicesconfiguration.json        # OLT-y, community, hash hasła
/opt/gponmonitor/GponMonitor --hash-password           # wynik wklej do Security.ActionPasswordHash
systemctl restart gponmonitor
```

Jest też wersja `.zip` (jeśli `unzip` zgubi prawa wykonywania, `bash install.sh` i tak zadziała).

Aplikacja nasłuchuje na `http://<IP_VM>:5000`. Logi: `journalctl -u gponmonitor -f`, dziennik akcji:
`/opt/gponmonitor/logs/actions.log`. Aktualizacja: rozpakuj nową wersję i ponownie uruchom `bash install.sh`
(konfiguracja zostaje).

Aplikacja nie ma logowania do podglądu (tak jak oryginał), więc wystaw ją tylko w sieci zarządzającej
albo za nginx z HTTPS i `auth_basic`. Przykład w `deploy/nginx-gponmonitor.conf`.

### Windows Server

Paczka `gponmonitor-win-x64`: uruchom `GponMonitor.exe --urls http://0.0.0.0:5000` albo zainstaluj jako
usługę: `sc.exe create GponMonitor binPath= "C:\GponMonitor\GponMonitor.exe --urls http://0.0.0.0:5000" start= auto`.

## Budowanie ze źródeł

```
dotnet test
dotnet publish src/GponMonitor -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o out
```

## Wykorzystane OID (HUAWEI-XPON-MIB)

| Dane | OID | Uwagi |
|---|---|---|
| SN / line / service profile / opis | `1.3.6.1.4.1.2011.6.128.1.1.2.43.1.3 / .7 / .8 / .9` | indeks `ifIndex.ontId` |
| Kasowanie ONT | `...2.43.1.10` = 6 (destroy) | |
| Producent / model / soft | `...2.45.1.2 / .4 / .5` | |
| Reset | `...2.46.1.2` = 1 | |
| Stan / konfiguracja / zgodność | `...2.46.1.15 / .16 / .18` | 1 online, 2 offline |
| Odległość / MAC / ostatnie up / down / przyczyna / dying-gasp | `...2.46.1.20 / .21 / .22 / .23 / .24 / .25` | DateAndTime |
| Temp. / bias / Tx / Rx / napięcie / OLT Rx | `...2.51.1.1 / .2 / .3 / .4 / .5 / .6` | Rx/Tx w 0,01 dBm; OLT Rx = (v−10000)/100 |
| Porty ETH ONT | `...2.62.1.3 / .4 / .5 / .7 / .21 / .22` | indeks `ifIndex.ontId.port` |
| Service-porty | `1.3.6.1.4.1.2011.5.14.5.2.1.2–.6 / .15` | F, S, P, ONT ID, GEM; RowStatus 6 = usuń |
| Porty GPON | `IF-MIB ifDescr` („GPON 0/1/0”) | |

## Testy

`dotnet test` – testy parserów (SN, DateAndTime, moce, F/S/P, hasło). Integracyjnie aplikację sprawdzono
z symulatorem SNMP (`snmpsim`) zasilanym danymi z `tools/make_snmprec.py`:

```
python3 tools/make_snmprec.py data/public.snmprec && cp data/public.snmprec data/private.snmprec
snmpsim-command-responder --data-dir=data --agent-udpv4-endpoint=127.0.0.1:1161
```

Pierwsze uruchomienie na prawdziwym OLT warto zacząć od community tylko do odczytu, a restart i kasowanie
sprawdzić na testowym ONT.
