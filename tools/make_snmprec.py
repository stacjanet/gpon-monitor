"""Generuje plik .snmprec symulujący OLT Huawei (do testów z snmpsim)."""
import sys, datetime, random
random.seed(7)
G = "1.3.6.1.4.1.2011.6.128.1.1.2"
rows = []
def add(oid, t, v): rows.append((oid, t, v))
def dt(d):
    b = d.year.to_bytes(2, "big") + bytes([d.month, d.day, d.hour, d.minute, d.second, 0, ord("+"), 1, 0])
    return b.hex()
now = datetime.datetime.now()
add("1.3.6.1.2.1.1.1.0", "4", "Huawei Integrated Access Software MA5800")
add("1.3.6.1.2.1.1.3.0", "67", "123456789")
add("1.3.6.1.2.1.1.5.0", "4", "SIM-MA5800")
ports = []
for slot in (1, 2):
    for port in range(4):
        idx = 0xFA000000 + slot * 8192 + port * 256
        ports.append((idx, slot, port))
        add(f"1.3.6.1.2.1.2.2.1.2.{idx}", "4", f"GPON 0/{slot}/{port}")
        add(f"{G}.21.1.10.{idx}", "2", "1" if port < 3 else "2")
        add(f"{G}.21.1.4.{idx}", "2", "2" if (slot, port) == (2, 3) else "1")
add("1.3.6.1.2.1.2.2.1.2.4194304000", "4", "ethernet0/9/0")
for n, (slot, port) in enumerate([(1, 0), (1, 0), (2, 1)]):
    idx = 0xFA000000 + slot * 8192 + port * 256
    s = f".{idx}.{n}"
    add(f"{G}.48.1.2{s}", "4x", (b"HWTC" + bytes([0xAB, 0xCD, 0x10, n])).hex())
    add(f"{G}.48.1.3{s}", "4", "")
    add(f"{G}.48.1.5{s}", "4", "10C7.A")
    add(f"{G}.48.1.6{s}", "4", "V5R020C00S050")
    add(f"{G}.48.1.7{s}", "4", "EG8145V5")
    add(f"{G}.48.1.8{s}", "4x", dt(now - datetime.timedelta(minutes=7 + n)))
srv = 1
for idx, slot, port in ports[:3]:
    for ont in range(5):
        s = f".{idx}.{ont}"
        online = ont not in (3, 4)
        sn = b"HWTC" + bytes(random.randrange(256) for _ in range(4))
        add(f"{G}.43.1.3{s}", "4x", sn.hex())
        add(f"{G}.43.1.2{s}", "2", "1")
        add(f"{G}.43.1.6{s}", "2", "1")
        add(f"{G}.43.1.7{s}", "4", "LP_INTERNET" if ont != 2 else "LP_IPTV")
        add(f"{G}.43.1.8{s}", "4", "SRV_HG8245" if ont != 2 else "SRV_BRIDGE")
        add(f"{G}.49.1.1{s}.0", "2", "1")
        add(f"{G}.49.1.8{s}.0", "2", "99")
        add(f"{G}.49.1.9{s}.0", "2", "5")
        add(f"{G}.43.1.9{s}", "4", f"Klient {slot}{port}{ont} ul. Testowa {ont+1}")
        add(f"{G}.43.1.10{s}", "2:writecache", "value=1")
        add(f"{G}.45.1.2{s}", "4", "HWTC")
        add(f"{G}.45.1.4{s}", "4", "HG8245H")
        add(f"{G}.45.1.5{s}", "4", "V3R017C10S115")
        add(f"{G}.46.1.2{s}", "2:writecache", "value=-1")
        add(f"{G}.46.1.15{s}", "2", "1" if online else "2")
        add(f"{G}.46.1.16{s}", "2", "2")
        add(f"{G}.46.1.18{s}", "2", "2")
        add(f"{G}.46.1.20{s}", "2", str(1200 + ont * 300) if online else "-1")
        add(f"{G}.46.1.21{s}", "2", "3" if online else "-1")
        up = now - datetime.timedelta(days=ont + 1, hours=3)
        down = now - datetime.timedelta(days=(45 if ont == 3 else 2), hours=5)
        if ont == 4 and port == 0:
            add(f"{G}.46.1.22{s}", "4x", "")
            add(f"{G}.46.1.23{s}", "4x", "")
        else:
            add(f"{G}.46.1.22{s}", "4x", dt(up))
            add(f"{G}.46.1.23{s}", "4x", dt(down))
        add(f"{G}.46.1.24{s}", "2", "13" if ont % 2 else "1")
        add(f"{G}.46.1.25{s}", "4x", dt(down))
        add(f"{G}.51.1.1{s}", "2", "45" if online else "2147483647")
        add(f"{G}.51.1.2{s}", "2", "12" if online else "2147483647")
        add(f"{G}.51.1.3{s}", "2", "221" if online else "2147483647")
        rx = [-1850, -2290, -2810, 0, 0][ont]
        add(f"{G}.51.1.4{s}", "2", str(rx) if online else "2147483647")
        add(f"{G}.51.1.5{s}", "2", "3300" if online else "2147483647")
        add(f"{G}.51.1.6{s}", "2", str(10000 - 2150) if online else "2147483647")
        for eth in (1, 2, 3, 4):
            e = f"{s}.{eth}"
            add(f"{G}.62.1.3{e}", "2", "5")
            add(f"{G}.62.1.4{e}", "2", "7" if eth == 1 else "4")
            add(f"{G}.62.1.5{e}", "2", "1")
            add(f"{G}.62.1.7{e}", "2", "100")
            add(f"{G}.62.1.21{e}", "2", "2")
            add(f"{G}.62.1.22{e}", "2", "1" if eth == 1 else "2")
        for gem in (1, 2):
            f = "1.3.6.1.4.1.2011.5.14.5.2.1"
            for col, v in ((2, 0), (3, slot), (4, port), (5, ont), (6, gem), (7, 4), (8, (100, 99)[gem - 1]),
                           (11, 2), (12, (10, 99)[gem - 1]), (13, 1), (18, 2), (9, -1), (10, -1), (16, -1)):
                add(f"{f}.{col}.{srv}", "2", str(v))
            add(f"{f}.21.{srv}", "4", ("DOWN_300M", "MGMT_10M")[gem - 1])
            add(f"{f}.22.{srv}", "4", ("UP_100M", "MGMT_10M")[gem - 1])
            add(f"{f}.17.{srv}", "4", "")
            add(f"{f}.15.{srv}", "2:writecache", "value=1")
            srv += 1
add("1.3.6.1.4.1.2011.5.14.5.1.0", "2", str(srv))
def pidx(name): return ".".join([str(len(name))] + [str(ord(c)) for c in name])
for n in ("LP_INTERNET", "LP_IPTV", "LP_NOWY_500M"):
    add(f"1.3.6.1.4.1.2011.6.128.1.1.3.61.1.2.{pidx(n)}", "2", "1")
for n in ("SRV_HG8245", "SRV_BRIDGE"):
    add(f"1.3.6.1.4.1.2011.6.128.1.1.3.65.1.2.{pidx(n)}", "2", "1")

# karty OLT (HWMUSA-DEV-MIB: indeks rama.slot) i stan kart (HUAWEI-DEVICE-MIB)
B = "1.3.6.1.4.1.2011.2.6.7.1.1.2.1"
for slot, name, temp, cpu, ram, st in [(1, "H901GPHF", 52, 12, 38, 2), (2, "H901GPHF", 48, 9, 35, 2),
                                       (8, "H901MPLA", 41, 23, 61, 2), (9, "H901MPLA", 0, -1, -1, 7),
                                       (10, "H901PILA", 36, -1, -1, 2)]:
    add(f"{B}.5.0.{slot}", "2", str(cpu)); add(f"{B}.6.0.{slot}", "2", str(ram))
    add(f"{B}.7.0.{slot}", "4", name); add(f"{B}.10.0.{slot}", "2", str(temp))
    add(f"1.3.6.1.4.1.2011.6.3.3.2.1.8.0.{slot}", "2", str(st))
# moduły optyczne portów PON
for idx, slot, port in ports:
    add(f"{G}.23.1.1.{idx}", "2", str(38 + port))
    add(f"{G}.23.1.2.{idx}", "2", "328")
    add(f"{G}.23.1.4.{idx}", "2", str(420 + port * 10))
# liczniki ruchu portów PON (IF-MIB HC) – rosnące z różną prędkością (bajty/s)
for n, (idx, slot, port) in enumerate(ports):
    down = [180e6, 95e6, 12e6, 0, 230e6, 40e6, 5e6, 0][n]
    add(f"1.3.6.1.2.1.31.1.1.1.6.{idx}", "70:numeric", f"rate={int(down/400)},deviation=0,cumulative=1,initial=1000000")
    add(f"1.3.6.1.2.1.31.1.1.1.10.{idx}", "70:numeric", f"rate={int(down/50)},deviation=0,cumulative=1,initial=5000000")
rows.sort(key=lambda r: [int(x) for x in r[0].split(".")])
with open(sys.argv[1], "w") as fh:
    for o, t, v in rows:
        fh.write(f"{o}|{t}|{v}\n")
print(len(rows), "wierszy")
