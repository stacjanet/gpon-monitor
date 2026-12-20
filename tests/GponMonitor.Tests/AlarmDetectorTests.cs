using GponMonitor.Alarms;
using GponMonitor.Config;
using Xunit;

namespace GponMonitor.Tests;

public class AlarmDetectorTests
{
    private const long P1 = 4194304000, P2 = 4194304256;
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 10, 0, 0, TimeSpan.FromHours(1));
    private static readonly AlarmsConfig Cfg = new() { MinOnts = 4, MinPercent = 50, ClearPercent = 80, WindowMinutes = 10 };

    private static Dictionary<(long, int), bool> Port(long p, int count, Func<int, bool> online, Dictionary<(long, int), bool>? into = null)
    {
        var d = into ?? new();
        for (var i = 0; i < count; i++) d[(p, i)] = online(i);
        return d;
    }

    private static OltAlarmState Started(Dictionary<(long, int), bool> initial)
    {
        var st = new OltAlarmState();
        Assert.Empty(AlarmDetector.ApplyStatus(st, initial, T0));
        return st;
    }

    private static List<AlarmEvent> Step(OltAlarmState st, Dictionary<(long, int), bool> cur, DateTimeOffset at,
        Func<(long, int), int?>? cause = null)
    {
        var down = AlarmDetector.ApplyStatus(st, cur, at);
        foreach (var k in down) st.Onts[k].Cause = cause?.Invoke(k) ?? 1; // 1 = LOS
        return AlarmDetector.Evaluate(st, Cfg, at, i => i == P1 ? "0/1/0" : "0/1/1");
    }

    [Fact]
    public void Fiber_cut_on_port_raises_alarm()
    {
        var st = Started(Port(P1, 10, _ => true, Port(P2, 10, _ => true)));
        var ev = Step(st, Port(P1, 10, i => i >= 8, Port(P2, 10, _ => true)), T0.AddMinutes(2));
        var e = Assert.Single(ev);
        Assert.Equal(AlarmEventKind.Raised, e.Kind);
        Assert.Equal(P1, e.Alarm.IfIndex);
        Assert.Equal(8, e.StillDown);
        Assert.Equal(10, e.Alarm.Total);
    }

    [Fact]
    public void Power_outage_dying_gasp_is_ignored()
    {
        var st = Started(Port(P1, 10, _ => true));
        var ev = Step(st, Port(P1, 10, i => i >= 8), T0.AddMinutes(2), _ => 13);
        Assert.Empty(ev);
    }

    [Fact]
    public void Few_onts_below_threshold_do_not_alarm()
    {
        var st = Started(Port(P1, 32, _ => true));
        // 3 ONT – poniżej MinOnts
        Assert.Empty(Step(st, Port(P1, 32, i => i >= 3), T0.AddMinutes(2)));
        // 10 z 32 – poniżej 50 %
        Assert.Empty(Step(st, Port(P1, 32, i => i >= 10), T0.AddMinutes(4)));
    }

    [Fact]
    public void Onts_already_offline_at_start_are_not_an_outage()
    {
        var st = Started(Port(P1, 10, i => i >= 8));
        Assert.Empty(Step(st, Port(P1, 10, i => i >= 8), T0.AddMinutes(2)));
    }

    [Fact]
    public void Outage_spread_over_two_checks_within_window_alarms()
    {
        var st = Started(Port(P1, 8, _ => true));
        Assert.Empty(Step(st, Port(P1, 8, i => i >= 3), T0.AddMinutes(2)));
        var ev = Step(st, Port(P1, 8, i => i >= 6), T0.AddMinutes(4));
        Assert.Equal(AlarmEventKind.Raised, Assert.Single(ev).Kind);
    }

    [Fact]
    public void Old_failures_outside_window_are_not_combined()
    {
        var st = Started(Port(P1, 8, _ => true));
        Assert.Empty(Step(st, Port(P1, 8, i => i >= 3), T0.AddMinutes(2)));
        Assert.Empty(Step(st, Port(P1, 8, i => i >= 6), T0.AddMinutes(20)));
    }

    [Fact]
    public void Alarm_clears_when_most_onts_return()
    {
        var st = Started(Port(P1, 10, _ => true));
        Step(st, Port(P1, 10, i => i >= 9), T0.AddMinutes(2)); // 9 offline
        Assert.Empty(Step(st, Port(P1, 10, i => i >= 5 || i == 0), T0.AddMinutes(30))); // wróciło 1+? za mało
        var ev = Step(st, Port(P1, 10, i => i >= 1), T0.AddMinutes(40)); // nadal offline tylko ONT 0
        var e = Assert.Single(ev);
        Assert.Equal(AlarmEventKind.Cleared, e.Kind);
        Assert.Equal(1, e.StillDown);
        Assert.Empty(st.PortAlarms);
    }

    [Fact]
    public void More_onts_joining_active_alarm_give_update_not_new_alarm()
    {
        var st = Started(Port(P1, 10, _ => true));
        Step(st, Port(P1, 10, i => i >= 5), T0.AddMinutes(2));
        var ev = Step(st, Port(P1, 10, i => i >= 8), T0.AddMinutes(4));
        var e = Assert.Single(ev);
        Assert.Equal(AlarmEventKind.Updated, e.Kind);
        Assert.Equal(8, e.Alarm.Affected.Count);
    }

    [Fact]
    public void Unknown_cause_counts_towards_outage()
    {
        var st = Started(Port(P1, 6, _ => true));
        var ev = Step(st, Port(P1, 6, i => i >= 5), T0.AddMinutes(2), _ => null);
        Assert.Equal(AlarmEventKind.Raised, Assert.Single(ev).Kind);
    }

    [Fact]
    public void Empty_ignore_list_counts_dying_gasp()
    {
        var cfg = new AlarmsConfig { IgnoreDownCauses = Array.Empty<int>() };
        Assert.Empty(cfg.IgnoredCauses);
        Assert.Contains(13, new AlarmsConfig().IgnoredCauses);
    }
}
