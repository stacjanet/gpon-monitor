using System.Text;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;

namespace GponMonitor.Huawei;

/// <summary>Konwersje wartości SNMP Huawei na czytelne dane.</summary>
public static partial class HuaweiParsers
{
    /// <summary>Huawei zwraca 2147483647 lub -1 gdy wartość jest niedostępna (ONT offline).</summary>
    public static bool IsInvalidInt(int v) => v == int.MaxValue || v == -1 || v == int.MinValue;

    public static int? ToInt(ISnmpData? d)
    {
        if (d is null) return null;
        switch (d.TypeCode)
        {
            case SnmpType.Integer32: return ((Integer32)d).ToInt32();
            case SnmpType.Gauge32: return (int)Math.Min(int.MaxValue, ((Gauge32)d).ToUInt32());
            case SnmpType.Counter32: return (int)Math.Min(int.MaxValue, ((Counter32)d).ToUInt32());
            case SnmpType.OctetString when int.TryParse(d.ToString(), out var i): return i;
            default: return null;
        }
    }

    public static int? ToValidInt(ISnmpData? d)
    {
        var v = ToInt(d);
        return v is null || IsInvalidInt(v.Value) ? null : v;
    }

    public static string? ToText(ISnmpData? d)
    {
        if (d is null || d.TypeCode != SnmpType.OctetString) return d is null || IsMissing(d) ? null : d.ToString();
        var bytes = ((OctetString)d).GetRaw();
        var s = Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
        return s.Length == 0 ? null : s;
    }

    public static bool IsMissing(ISnmpData d) =>
        d.TypeCode is SnmpType.NoSuchInstance or SnmpType.NoSuchObject or SnmpType.EndOfMibView or SnmpType.Null;

    /// <summary>ONT SN: 8 bajtów, 4 pierwsze to Vendor ID w ASCII. Zwraca np. ("HWTC1A2B3C4D", "485754431A2B3C4D").</summary>
    public static (string? Display, string? Hex) ParseSerial(ISnmpData? d)
    {
        if (d is null || d.TypeCode != SnmpType.OctetString) return (null, null);
        var b = ((OctetString)d).GetRaw();
        if (b.Length == 0) return (null, null);
        var hex = Convert.ToHexString(b);
        if (b.Length == 8 && b.Take(4).All(x => x is >= 0x20 and < 0x7F))
            return (Encoding.ASCII.GetString(b, 0, 4) + Convert.ToHexString(b, 4, 4), hex);
        // Niektóre firmware zwracają SN jako tekst hex (16 znaków).
        var txt = Encoding.ASCII.GetString(b);
        if (b.Length == 16 && HexRegex().IsMatch(txt))
        {
            var raw = Convert.FromHexString(txt);
            if (raw.Take(4).All(x => x is >= 0x20 and < 0x7F))
                return (Encoding.ASCII.GetString(raw, 0, 4) + txt[8..].ToUpperInvariant(), txt.ToUpperInvariant());
            return (txt.ToUpperInvariant(), txt.ToUpperInvariant());
        }
        return (hex, hex);
    }

    /// <summary>SNMPv2-TC DateAndTime (8 lub 11 bajtów). Brak strefy = czas lokalny OLT.</summary>
    public static DateTimeOffset? ParseDateAndTime(ISnmpData? d, TimeSpan? assumeOffset = null)
    {
        if (d is null || d.TypeCode != SnmpType.OctetString) return null;
        var b = ((OctetString)d).GetRaw();
        if (b.Length < 7) return null;
        var year = (b[0] << 8) | b[1];
        if (year < 1990 || b[2] is < 1 or > 12 || b[3] is < 1 or > 31 || b[4] > 23 || b[5] > 59 || b[6] > 60)
            return null;
        var offset = assumeOffset ?? TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
        if (b.Length >= 11 && (b[8] == '+' || b[8] == '-') && b[9] <= 14 && b[10] <= 59)
        {
            offset = new TimeSpan(b[9], b[10], 0);
            if (b[8] == '-') offset = -offset;
        }
        try
        {
            return new DateTimeOffset(year, b[2], b[3], b[4], b[5], Math.Min((int)b[6], 59), offset);
        }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Moc ONT Rx/Tx: jednostka 0.01 dBm.</summary>
    public static double? ParseOntPower(ISnmpData? d)
    {
        var v = ToValidInt(d);
        if (v is null) return null;
        var dbm = v.Value / 100.0;
        return dbm is < -60 or > 15 ? null : Math.Round(dbm, 2);
    }

    /// <summary>Moc odbierana na OLT od ONT: (wartość - 10000) / 100 dBm.</summary>
    public static double? ParseOltRxPower(ISnmpData? d)
    {
        var v = ToValidInt(d);
        if (v is null) return null;
        var dbm = (v.Value - 10000) / 100.0;
        return dbm is < -60 or > 15 ? null : Math.Round(dbm, 2);
    }

    /// <summary>Port GPON z opisu interfejsu, np. "GPON 0/1/0".</summary>
    public static (int Frame, int Slot, int Port)? ParseGponIfDescr(string? descr)
    {
        if (string.IsNullOrWhiteSpace(descr)) return null;
        var m = GponDescrRegex().Match(descr);
        if (!m.Success) return null;
        return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
    }

    /// <summary>
    /// Zapasowe dekodowanie ifIndex portu GPON Huawei (0xFA000000 + slot*8192 + port*256, ramka w bitach 18+).
    /// Używane tylko gdy ifDescr nie zawiera F/S/P.
    /// </summary>
    public static (int Frame, int Slot, int Port)? DecodeGponIfIndex(long ifIndex)
    {
        if ((ifIndex & 0xFE000000L) != 0xFA000000L) return null;
        var rest = ifIndex - 0xFA000000L;
        var frame = (int)(rest >> 18);
        var slot = (int)((rest >> 13) & 0x1F);
        var port = (int)((rest >> 8) & 0x1F);
        return (frame, slot, port);
    }

    public static string FormatUptime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.Days > 0 ? $"{t.Days} d {t.Hours} h {t.Minutes} min" : $"{t.Hours} h {t.Minutes} min {t.Seconds} s";
    }

    public static string? FormatTime(DateTimeOffset? t) => t?.ToString("yyyy-MM-dd HH:mm:ss");

    public static string RunStatus(int? v) => v switch
    {
        1 => "online",
        2 => "offline",
        _ => "nieznany",
    };

    public static string? LastDownCause(int? v) => v switch
    {
        null or -1 => null,
        1 => "LOS (utrata sygnału)",
        2 => "LOSi/LOBi (utrata sygnału ONT)",
        3 => "LOFi (utrata ramki)",
        4 => "SFi (błąd sygnału)",
        5 => "LOAi (brak potwierdzenia)",
        6 => "LOAMi (utrata PLOAM)",
        7 => "Nieudana deaktywacja ONT",
        8 => "Deaktywacja ONT",
        9 => "Reset ONT",
        10 => "Ponowna rejestracja ONT",
        11 => "Pop up fail",
        13 => "Dying-gasp (zanik zasilania)",
        15 => "LOKi (utrata synchronizacji kluczy)",
        18 => "Deaktywacja ONT przez pętlę (ring)",
        30 => "Wyłączony moduł optyczny ONT",
        31 => "Reset ONT komendą",
        32 => "Reset ONT przyciskiem",
        33 => "Reset ONT przez oprogramowanie",
        34 => "Deaktywacja – atak broadcast",
        35 => "Operator check fail",
        37 => "Wykryty rogue ONT",
        _ => $"Kod {v}",
    };

    public static string? SlotStatus(int? v) => v switch
    {
        null => null,
        1 => "online", 2 => "normalny", 3 => "AWARIA", 4 => "zablokowana", 5 => "autofind", 6 => "konfiguracja",
        7 => "offline", 8 => "NIEPRAWIDŁOWA", 9 => "zła wersja", 10 => "ładowanie", 11 => "wyłączona z pracy",
        12 => "wyłączanie", 13 => "wyłączona", 14 => "oszczędzanie energii", 15 => "WYŁĄCZONA – TEMPERATURA",
        16 => "wyłączona ręcznie", 17 => "niezgodna", 18 => "wyłączona – brak zasilania AC",
        _ => $"kod {v}",
    };

    /// <summary>Stany karty, które oznaczają awarię (alarm).</summary>
    public static bool SlotFaulty(int? v) => v is 3 or 8 or 15 or 18;

    /// <summary>Temperatura w °C; 0, wartości ujemne i nierealne = brak czujnika.</summary>
    public static int? ParseTemperature(ISnmpData? d)
    {
        var v = ToValidInt(d);
        return v is null or <= 0 or >= 150 ? null : v;
    }

    /// <summary>Procent 0–100; -1 i inne = brak danych.</summary>
    public static int? ParsePercent(ISnmpData? d)
    {
        var v = ToValidInt(d);
        return v is null or < 0 or > 100 ? null : v;
    }

    public static string? ConfigStatus(int? v) => v switch
    {
        1 => "inicjalizacja", 2 => "normalny", 3 => "błąd", 4 => "nie przywrócono", 5 => "konfiguracja", _ => null,
    };

    public static string? MatchStatus(int? v) => v switch
    {
        1 => "inicjalizacja", 2 => "zgodny", 3 => "niezgodny", _ => null,
    };

    public static string? EthSpeed(int? v) => v switch
    {
        1 => "10M", 2 => "100M", 3 => "1000M", 4 => "auto", 5 => "auto 10M", 6 => "auto 100M",
        7 => "auto 1000M", 8 => "10G", 9 => "auto 10G", 10 => "2500M", 11 => "auto 2500M", _ => null,
    };

    public static string? EthDuplex(int? v) => v switch
    {
        1 => "half", 2 => "full", 3 => "auto", 4 => "auto half", 5 => "auto full", _ => null,
    };

    public static string? EthLink(int? v) => v switch { 1 => "up", 2 => "down", _ => null };
    public static string? EthAdmin(int? v) => v switch { 1 => "włączony", 2 => "wyłączony", _ => null };

    public static string? EthType(int? v) => v switch
    {
        1 => "FE", 2 => "GE", 3 => "10GE", 4 => "2.5GE", _ => null,
    };

    /// <summary>Ocena poziomu mocy: ok / low / high.</summary>
    public static string? RxLevel(double? dbm, double low, double high) =>
        dbm is null ? null : dbm < low ? "low" : dbm > high ? "high" : "ok";

    /// <summary>Rozbija OID na sufiks indeksu względem korzenia kolumny.</summary>
    public static uint[] IndexOf(ObjectIdentifier id, string columnOid)
    {
        var all = id.ToNumerical();
        var rootLen = columnOid.TrimStart('.').Split('.').Length;
        return all.Skip(rootLen).ToArray();
    }

    [GeneratedRegex(@"GPON\s*(\d+)\s*/\s*(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex GponDescrRegex();

    [GeneratedRegex("^[0-9A-Fa-f]{16}$")]
    private static partial Regex HexRegex();
}
