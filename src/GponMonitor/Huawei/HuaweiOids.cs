namespace GponMonitor.Huawei;

/// <summary>
/// OID-y z HUAWEI-XPON-MIB (V2.14) i HUAWEI-ETHERLIKE-EXT-MIB. Wspólne dla MA5800 i MA5600T.
/// Indeks tabel ONT: ifIndex portu GPON . ONT ID (tabela portów ETH: ... . numer portu).
/// </summary>
public static class HuaweiOids
{
    // IF-MIB / SNMPv2-MIB
    public const string SysDescr = "1.3.6.1.2.1.1.1.0";
    public const string SysUpTime = "1.3.6.1.2.1.1.3.0";
    public const string SysName = "1.3.6.1.2.1.1.5.0";
    public const string IfDescr = "1.3.6.1.2.1.2.2.1.2";

    private const string Gpon = "1.3.6.1.4.1.2011.6.128.1.1.2";

    // hwGponDeviceOltControlTable (indeks: ifIndex portu)
    public const string OltPortStatus = Gpon + ".21.1.10";     // 1 up, 2 down
    public const string OltPortOntNum = Gpon + ".21.1.16";
    public const string OltPortAutofindEnable = Gpon + ".21.1.4"; // 1 enable, 2 disable

    // hwGponDeviceAutoFindOntInfoTable (indeks: ifIndex.numer na liście autofind)
    public const string AutoFindSn = Gpon + ".48.1.2";
    public const string AutoFindPassword = Gpon + ".48.1.3";
    public const string AutoFindVersion = Gpon + ".48.1.5";
    public const string AutoFindSoftVer = Gpon + ".48.1.6";
    public const string AutoFindEquipmentId = Gpon + ".48.1.7";
    public const string AutoFindTime = Gpon + ".48.1.8";

    // hwGponDeviceOntConfigInfoTable
    public const string OntSn = Gpon + ".43.1.3";
    public const string OntLineProfile = Gpon + ".43.1.7";
    public const string OntServiceProfile = Gpon + ".43.1.8";
    public const string OntDescription = Gpon + ".43.1.9";
    public const string OntEntryStatus = Gpon + ".43.1.10";    // RowStatus, 4 = createAndGo, 6 = destroy
    public const string OntAuthMethod = Gpon + ".43.1.2";      // 1 sn, 2 sn+hasło, 3 always-on ...
    public const string OntManagementMode = Gpon + ".43.1.6";  // 1 omci, 2 snmp

    // hwGponDeviceOntIpConfigInfoTable (indeks: ifIndex.ontId.ipIndex)
    public const string OntIpConfigMode = Gpon + ".49.1.1";     // 1 dhcp, 2 static
    public const string OntIpConfigVlan = Gpon + ".49.1.8";
    public const string OntIpConfigPriority = Gpon + ".49.1.9";

    // Profile line / service (indeks: nazwa profilu zakodowana w OID)
    public const string LineProfileBindNum = "1.3.6.1.4.1.2011.6.128.1.1.3.61.1.2";
    public const string SrvProfileBindNum = "1.3.6.1.4.1.2011.6.128.1.1.3.65.1.2";

    // hwGponDeviceOntVersionTable
    public const string OntVendorId = Gpon + ".45.1.2";
    public const string OntEquipmentId = Gpon + ".45.1.4";     // model, np. HG8245H
    public const string OntMainSoftVer = Gpon + ".45.1.5";

    // hwGponDeviceOntControlInfoTable
    public const string OntReset = Gpon + ".46.1.2";           // SET 1 = reset
    public const string OntRunStatus = Gpon + ".46.1.15";      // 1 up, 2 down
    public const string OntConfigStatus = Gpon + ".46.1.16";
    public const string OntMatchStatus = Gpon + ".46.1.18";
    public const string OntRanging = Gpon + ".46.1.20";        // m
    public const string OntMacCount = Gpon + ".46.1.21";
    public const string OntLastUpTime = Gpon + ".46.1.22";     // DateAndTime
    public const string OntLastDownTime = Gpon + ".46.1.23";   // DateAndTime
    public const string OntLastDownCause = Gpon + ".46.1.24";
    public const string OntLastDyingGasp = Gpon + ".46.1.25";

    // hwGponDeviceOntOpticalDdmInfoTable
    public const string OntTemperature = Gpon + ".51.1.1";     // °C
    public const string OntBiasCurrent = Gpon + ".51.1.2";     // mA
    public const string OntTxPower = Gpon + ".51.1.3";         // 0.01 dBm
    public const string OntRxPower = Gpon + ".51.1.4";         // 0.01 dBm
    public const string OntVoltage = Gpon + ".51.1.5";         // mV
    public const string OltRxOntPower = Gpon + ".51.1.6";      // (v - 10000) / 100 dBm

    // hwGponDeviceOntEthernetPortCfgTable (indeks: ifIndex.ontId.portId)
    public const string EthDuplex = Gpon + ".62.1.3";
    public const string EthSpeed = Gpon + ".62.1.4";
    public const string EthOperateStatus = Gpon + ".62.1.5";
    public const string EthDefaultVlan = Gpon + ".62.1.7";
    public const string EthActualType = Gpon + ".62.1.21";
    public const string EthLinkState = Gpon + ".62.1.22";      // 1 linkup, 2 linkdown

    // hwExtSrvFlowTable – service-porty (indeks: numer service-portu)
    private const string SrvFlow = "1.3.6.1.4.1.2011.5.14.5.2.1";
    public const string SrvFlowFrame = SrvFlow + ".2";
    public const string SrvFlowSlot = SrvFlow + ".3";
    public const string SrvFlowPort = SrvFlow + ".4";
    public const string SrvFlowOntId = SrvFlow + ".5";
    public const string SrvFlowGemPort = SrvFlow + ".6";
    public const string SrvFlowVlan = SrvFlow + ".8";
    public const string SrvFlowRowStatus = SrvFlow + ".15";    // 4 = createAndGo, 6 = destroy
    public const string SrvFlowParaType = SrvFlow + ".7";
    public const string SrvFlowRxTrafficIndex = SrvFlow + ".9";
    public const string SrvFlowTxTrafficIndex = SrvFlow + ".10";
    public const string SrvFlowMultiServiceType = SrvFlow + ".11";
    public const string SrvFlowUserPara = SrvFlow + ".12";        // user VLAN
    public const string SrvFlowAdminStatus = SrvFlow + ".13";
    public const string SrvFlowInnerVlan = SrvFlow + ".16";
    public const string SrvFlowDesc = SrvFlow + ".17";
    public const string SrvFlowTagTransform = SrvFlow + ".18";
    public const string SrvFlowOutboundTable = SrvFlow + ".21";
    public const string SrvFlowInboundTable = SrvFlow + ".22";
    // hwIpTrafficTable – tabele ruchu (indeks SNMP; nazwa np. ip-traffic-table_6)
    public const string TrafficTableName = "1.3.6.1.4.1.2011.5.14.3.8.1.2";
    public const string SrvFlowIndexNext = "1.3.6.1.4.1.2011.5.14.5.1.0";

    // hwGponOltOpticsDdmInfoTable – moduły optyczne portów PON na OLT (indeks: ifIndex portu)
    public const string OltSfpTemperature = Gpon + ".23.1.1";   // °C
    public const string OltSfpVoltage = Gpon + ".23.1.2";       // 0.01 V
    public const string OltSfpTxPower = Gpon + ".23.1.4";       // 0.01 dBm

    // HWMUSA-DEV-MIB hwMusaSlotConfExtTable – karty OLT (indeks: rama.slot)
    private const string Board = "1.3.6.1.4.1.2011.2.6.7.1.1.2.1";
    public const string BoardCpu = Board + ".5";                // %
    public const string BoardRam = Board + ".6";                // %
    public const string BoardDesc = Board + ".7";
    public const string BoardTemperature = Board + ".10";       // °C

    // HUAWEI-DEVICE-MIB hwSlotTable – stan kart (indeks: rama.slot)
    public const string SlotOperStatus = "1.3.6.1.4.1.2011.6.3.3.2.1.8";
}
