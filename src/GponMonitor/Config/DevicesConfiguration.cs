namespace GponMonitor.Config;

/// <summary>Zawartość pliku devicesconfiguration.json.</summary>
public sealed class DevicesConfiguration
{
    public List<OltConfig> Olts { get; set; } = new();
    public SecurityConfig Security { get; set; } = new();
    public MonitoringConfig Monitoring { get; set; } = new();
    public AlarmsConfig Alarms { get; set; } = new();
    public UiConfig Ui { get; set; } = new();
}

public sealed class OltConfig
{
    /// <summary>Krótki identyfikator używany w adresach URL, np. "olt1".</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>MA5800 lub MA5600T (informacyjnie, OID-y są wspólne).</summary>
    public string Model { get; set; } = "MA5800";
    public string Host { get; set; } = "";
    public int SnmpPort { get; set; } = 161;
    public string ReadCommunity { get; set; } = "public";
    /// <summary>Community z prawem zapisu. Puste = akcje (reboot/kasowanie) wyłączone dla tego OLT.</summary>
    public string? WriteCommunity { get; set; }
    public int TimeoutMs { get; set; } = 5000;
    public int Retries { get; set; } = 1;
    public int MaxRepetitions { get; set; } = 40;
    /// <summary>Ile zapytań SNMP może jednocześnie trafiać do tego OLT (pozostałe czekają w kolejce).</summary>
    public int MaxConcurrentRequests { get; set; } = 2;
    public string? Description { get; set; }
    /// <summary>Czy ten OLT ma być pilnowany pod kątem awarii masowych.</summary>
    public bool AlarmsEnabled { get; set; } = true;

    /// <summary>Kopia z innymi parametrami zapytań (np. dla wolnego walka mocy optycznej).</summary>
    public OltConfig WithQuery(int timeoutMs, int maxRepetitions)
    {
        var c = (OltConfig)MemberwiseClone();
        c.TimeoutMs = Math.Max(TimeoutMs, timeoutMs);
        c.MaxRepetitions = Math.Max(1, maxRepetitions);
        return c;
    }
}

public sealed class SecurityConfig
{
    /// <summary>Hash hasła do akcji w formacie PBKDF2 (generuj: GponMonitor --hash-password).</summary>
    public string ActionPasswordHash { get; set; } = "";
    public int MaxFailedAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 10;
}

public sealed class MonitoringConfig
{
    /// <summary>Ile sekund trzymać w pamięci listę ONT danego OLT.</summary>
    public int OntListCacheSeconds { get; set; } = 60;
    /// <summary>Przycisk „Odśwież z OLT” nie odpyta OLT częściej niż co tyle sekund.</summary>
    public int MinListRefreshSeconds { get; set; } = 20;
    /// <summary>Ile sekund współdzielić odczyt karty ONT między otwartymi kartami.</summary>
    public int OntDetailsCacheSeconds { get; set; } = 15;
    /// <summary>Co ile sekund przeglądarka odświeża otwartą kartę ONT.</summary>
    public int OntCardRefreshSeconds { get; set; } = 30;
    /// <summary>Ile sekund trzymać wynik wyszukiwania nieużywanych ONT i service-portów.</summary>
    public int UnusedCacheSeconds { get; set; } = 120;
    /// <summary>
    /// Czy pokazywać moc Rx na liście ONT. Moc jest czytana w tle, osobno od listy
    /// (OLT liczy ją na żywo dla każdego ONT, więc na dużym OLT trwa to minuty).
    /// </summary>
    public bool RxPowerInList { get; set; } = true;
    /// <summary>Jak długo odczyt mocy Rx całego OLT jest aktualny (minuty).</summary>
    public int RxCacheMinutes { get; set; } = 15;
    /// <summary>Timeout jednego zapytania w walku mocy Rx (ms) – odpowiedzi bywają wolne.</summary>
    public int RxWalkTimeoutMs { get; set; } = 20000;
    /// <summary>Porcja GETBULK w walku mocy Rx.</summary>
    public int RxWalkMaxRepetitions { get; set; } = 10;
    /// <summary>Zapisywać historię mocy Rx (SQLite, data/history.db). Odczyt mocy idzie wtedy cyklicznie także bez otwartej strony.</summary>
    public bool HistoryEnabled { get; set; } = true;
    /// <summary>Minimalny odstęp między zapisami historii jednego OLT (minuty).</summary>
    public int HistoryIntervalMinutes { get; set; } = 15;
    /// <summary>Zapisywać do historii także moc odbieraną na OLT od każdego ONT (drugi walk w tle).</summary>
    public bool OltRxInHistory { get; set; } = true;
    /// <summary>Zapisywanie temperatur kart i modułów SFP do historii (wykres w „Stan OLT”).</summary>
    public bool TempHistoryEnabled { get; set; } = true;
    /// <summary>Co ile minut zapisywać temperatury (1 odczyt stanu kart na OLT).</summary>
    public int TempHistoryMinutes { get; set; } = 5;
    /// <summary>Zakładka „Ruch PON”: co ile sekund czytać liczniki portów (tylko gdy zakładka jest otwarta).</summary>
    public int TrafficPollSeconds { get; set; } = 10;
    /// <summary>Przepustowość portu GPON w Mbit/s: w dół 2488 (2,5G), w górę 1244 (1,25G).</summary>
    public int PonDownMbps { get; set; } = 2488;
    public int PonUpMbps { get; set; } = 1244;
    public int HistoryRetentionDays { get; set; } = 90;
    /// <summary>Próg spadku sygnału względem średniej (dB).</summary>
    public double DropThresholdDb { get; set; } = 2.0;
    /// <summary>Z ilu dni liczyć średnią odniesienia dla spadków.</summary>
    public int DropBaselineDays { get; set; } = 7;
    /// <summary>ONT offline dłużej niż tyle dni uznawany jest za nieużywany.</summary>
    public int UnusedOntDays { get; set; } = 30;
    public double RxLowDbm { get; set; } = -27.0;
    public double RxHighDbm { get; set; } = -8.0;
    public double OltRxLowDbm { get; set; } = -30.0;
}

public sealed class AlarmsConfig
{
    /// <summary>Wykrywanie awarii masowych (wiele ONT na porcie PON naraz) i powiadomienia e-mail.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Co ile sekund sprawdzać stan ONT (jeden walk stanu na OLT).</summary>
    public int CheckIntervalSeconds { get; set; } = 120;
    /// <summary>Ile minut wstecz liczyć ONT, które przeszły w offline.</summary>
    public int WindowMinutes { get; set; } = 10;
    /// <summary>Minimalna liczba ONT na porcie, które padły (bez zaniku zasilania).</summary>
    public int MinOnts { get; set; } = 4;
    /// <summary>Minimalny odsetek ONT portu (pracujących przed awarią), które padły.</summary>
    public int MinPercent { get; set; } = 50;
    /// <summary>Awaria kończy się, gdy wróci co najmniej tyle procent ONT, które padły.</summary>
    public int ClearPercent { get; set; } = 80;
    /// <summary>Po ilu kolejnych nieudanych sprawdzeniach zgłosić brak odpowiedzi OLT (0 = nie zgłaszaj).</summary>
    public int OltUnreachableChecks { get; set; } = 3;
    /// <summary>Kody przyczyny rozłączenia pomijane przy liczeniu (13 = dying-gasp, zanik zasilania).</summary>
    /// <summary>(Brak klucza = [13]; binder dopisywałby do wartości domyślnej, więc domyślna jest liczona osobno.)</summary>
    public int[]? IgnoreDownCauses { get; set; }
    public IReadOnlyCollection<int> IgnoredCauses => IgnoreDownCauses ?? new[] { 13 };
    /// <summary>Co ile sekund czytać stan kart OLT (temperatura, CPU, pamięć, awarie kart).</summary>
    public int HealthCheckSeconds { get; set; } = 300;
    /// <summary>Temperatura karty (°C), od której stan jest oznaczany na żółto.</summary>
    public int TempWarnC { get; set; } = 60;
    /// <summary>Temperatura karty (°C), od której idzie alarm e-mail (0 = bez alarmu). Koniec alarmu 5°C niżej.</summary>
    public int TempAlarmC { get; set; } = 70;
    /// <summary>Alarm, gdy karta OLT przejdzie w stan awarii (fault, abnormal, wyłączenie przez temperaturę).</summary>
    public bool BoardFaultAlarm { get; set; } = true;
    /// <summary>Wysyłać e-mail także po usunięciu awarii.</summary>
    public bool NotifyRecovery { get; set; } = true;
    /// <summary>Adres aplikacji do linku w e-mailu, np. http://10.0.0.5 (puste = bez linku).</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Ile dni trzymać historię alarmów.</summary>
    public int RetentionDays { get; set; } = 365;
    public SmtpConfig Smtp { get; set; } = new();
}

public sealed class SmtpConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    /// <summary>StartTls (port 587), SslOnConnect (port 465), None albo Auto.</summary>
    public string Security { get; set; } = "StartTls";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public string[] To { get; set; } = Array.Empty<string>();
    public string SubjectPrefix { get; set; } = "[GPON]";
    public int TimeoutSeconds { get; set; } = 30;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From) && To.Any(t => !string.IsNullOrWhiteSpace(t));
}

public sealed class UiConfig
{
    /// <summary>
    /// Podstrony wyświetlane jak na komputerze (viewport o stałej szerokości), np. "/olt/*/diag", "/alarms".
    /// Ścieżka to część adresu po #. "*" = dowolny fragment jednego członu, "/*" na końcu = ta ścieżka i wszystko
    /// pod nią, "**" = cokolwiek. Brak klucza = domyślna lista poniżej; pusta lista = wszędzie widok telefonu.
    /// </summary>
    public string[]? DesktopPaths { get; set; }
    public IReadOnlyList<string> EffectiveDesktopPaths => DesktopPaths ?? new[] { "/olt/*/unused", "/olt/*/diag", "/alarms" };
    /// <summary>Szerokość strony w trybie komputerowym (px).</summary>
    public int DesktopWidth { get; set; } = 1200;
}
