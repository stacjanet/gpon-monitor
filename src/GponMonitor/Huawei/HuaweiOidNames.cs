using System.Reflection;

namespace GponMonitor.Huawei;

/// <summary>Czytelne nazwy OID do logów, np. "OntRxPower.4194312192.1".</summary>
public static class HuaweiOidNames
{
    private static readonly (string Oid, string Name)[] Known = typeof(HuaweiOids)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => ((string)f.GetRawConstantValue()!, f.Name))
        .OrderByDescending(x => x.Item1.Length)
        .ToArray();

    public static string Name(string oid)
    {
        var o = oid.TrimStart('.');
        foreach (var (k, n) in Known)
        {
            if (o == k) return n;
            if (o.StartsWith(k + ".", StringComparison.Ordinal)) return n + o[k.Length..];
        }
        return o;
    }
}
