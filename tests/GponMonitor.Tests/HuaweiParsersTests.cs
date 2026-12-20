using GponMonitor.Huawei;
using GponMonitor.Security;
using Lextm.SharpSnmpLib;
using Xunit;

namespace GponMonitor.Tests;

public class HuaweiParsersTests
{
    [Fact]
    public void Serial_binary_8_bytes_gives_vendor_plus_hex()
    {
        var d = new OctetString(Convert.FromHexString("485754431A2B3C4D"));
        var (display, hex) = HuaweiParsers.ParseSerial(d);
        Assert.Equal("HWTC1A2B3C4D", display);
        Assert.Equal("485754431A2B3C4D", hex);
    }

    [Fact]
    public void Serial_as_hex_text_is_decoded()
    {
        var (display, _) = HuaweiParsers.ParseSerial(new OctetString("5a544547c1b2f8fc"));
        Assert.Equal("ZTEGC1B2F8FC", display);
    }

    [Theory]
    [InlineData(-2290, -22.9)]
    [InlineData(2147483647, null)]
    [InlineData(-1, null)]
    public void Ont_power_in_hundredths(int raw, double? expected) =>
        Assert.Equal(expected, HuaweiParsers.ParseOntPower(new Integer32(raw)));

    [Fact]
    public void Olt_rx_power_offset_10000() =>
        Assert.Equal(-21.5, HuaweiParsers.ParseOltRxPower(new Integer32(7850)));

    [Fact]
    public void DateAndTime_with_timezone()
    {
        var b = new byte[] { 0x07, 0xEA, 12, 10, 15, 27, 8, 0, (byte)'+', 1, 0 };
        var t = HuaweiParsers.ParseDateAndTime(new OctetString(b));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 15, 27, 8, TimeSpan.FromHours(1)), t);
    }

    [Fact]
    public void DateAndTime_empty_or_zero_is_null()
    {
        Assert.Null(HuaweiParsers.ParseDateAndTime(new OctetString(Array.Empty<byte>())));
        Assert.Null(HuaweiParsers.ParseDateAndTime(new OctetString(new byte[8])));
    }

    [Theory]
    [InlineData("GPON 0/1/0", 0, 1, 0)]
    [InlineData("GPON 0/17/15", 0, 17, 15)]
    public void Gpon_ifdescr(string descr, int f, int s, int p) =>
        Assert.Equal((f, s, p), HuaweiParsers.ParseGponIfDescr(descr));

    [Fact]
    public void Gpon_ifindex_fallback_decode() =>
        Assert.Equal((0, 1, 2), HuaweiParsers.DecodeGponIfIndex(4194312192L + 512));

    [Fact]
    public void Last_down_cause_dying_gasp() =>
        Assert.StartsWith("Dying-gasp", HuaweiParsers.LastDownCause(13));

    [Fact]
    public void Password_hash_roundtrip()
    {
        var h = ActionGuard.HashPassword("Tajne-haslo-1");
        Assert.True(ActionGuard.VerifyHash("Tajne-haslo-1", h));
        Assert.False(ActionGuard.VerifyHash("inne", h));
        Assert.False(ActionGuard.VerifyHash("x", "zly-format"));
    }
}
