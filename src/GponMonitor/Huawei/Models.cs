namespace GponMonitor.Huawei;

public sealed record OltSummary(
    string Id, string Name, string Model, string Host, string? Description, bool ActionsEnabled);

public sealed record OltStatus(
    string Id, string Name, string Model, string? SysName, string? SysDescr, string? Uptime,
    int PonPorts, int PonPortsUp, int Onts, int OntsOnline, int OntsOffline, string? Error);

public sealed record PonPort(long IfIndex, int Frame, int Slot, int Port, string Name, bool? Up)
{
    public string Fsp => $"{Frame}/{Slot}/{Port}";
}

public sealed record OntListItem(
    long IfIndex, string Fsp, int OntId, string? Sn, string? Description,
    string Status, string? LastDownCause, string? LastDownTime, double? RxPower, string? RxLevel);

public sealed record OntEthPort(int Port, string? Link, string? Speed, string? Duplex, string? AdminState, int? Vlan, string? Type);

public sealed record OntDetails(
    string OltId, string OltName, long IfIndex, string Fsp, int OntId,
    string? Sn, string? SnHex, string? Description, string? Vendor, string? Model, string? Software,
    string Status, string? ConfigStatus, string? MatchStatus,
    string? LastUpTime, string? LastDownTime, string? LastDownCause, string? LastDyingGasp, string? Uptime,
    int? DistanceM, int? MacCount,
    double? RxPower, double? TxPower, double? OltRxPower, string? RxLevel, string? OltRxLevel,
    int? Temperature, double? Voltage, int? BiasCurrent,
    string? LineProfile, string? ServiceProfile,
    IReadOnlyList<OntEthPort> EthPorts, DateTimeOffset ReadAt);

public sealed record ServicePortInfo(long Index, int? GemPort, int? Vlan);

public sealed record UnusedOnt(
    long IfIndex, string Fsp, int OntId, string? Sn, string? Description,
    string? LastDownTime, int? DaysOffline, string? LastDownCause, bool NeverOnline);

public sealed record DeleteResult(string Fsp, int OntId, string? Sn, bool Ok, int ServicePortsRemoved, string? Error);

public sealed record AutofindOnt(
    long IfIndex, string Fsp, int Index, string? Sn, string? SnHex, string? Password,
    string? Model, string? HwVersion, string? Software, string? FoundAt, string? FoundAgo);

public sealed record AutofindResult(IReadOnlyList<AutofindOnt> Items, IReadOnlyList<string> PortsWithAutofindDisabled);

public sealed record OntListView(IReadOnlyList<OntListItem> Items, bool RxEnabled, string? RxAt, bool RxLoading, string? RxError);
public sealed record RxValue(long IfIndex, int OntId, double Rx, string Level);
public sealed record RxView(string? At, bool Loading, string? Error, IReadOnlyList<RxValue> Values);

public sealed record BoardHealth(int Frame, int Slot, string? Name, string? Status, bool Faulty, int? TemperatureC,
    int? CpuPercent, int? RamPercent);

public sealed record PonOptics(long IfIndex, string Fsp, int? TemperatureC, double? VoltageV, double? TxDbm);

public sealed record OltHealth(string At, IReadOnlyList<BoardHealth> Boards, IReadOnlyList<PonOptics> Optics,
    int? MaxBoardTemperatureC, int? MaxSfpTemperatureC, int TempWarnC, int TempAlarmC, string? Note);
