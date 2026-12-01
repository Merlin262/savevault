using System.Text.Json;
using Microsoft.Win32;
using SaveVault.Contracts;

namespace SaveVault.Core.Scanning;

/// <summary>
/// Saves no registro (HKCU) são exportados como um JSON determinístico, tratado como um "arquivo" do snapshot.
/// </summary>
public static class RegistryCapture
{
    private const string HkcuPrefix = "HKEY_CURRENT_USER";

    public sealed record RegValue(string Kind, string? S = null, long? N = null, string[]? M = null, string? B = null);

    public sealed class RegKey
    {
        public SortedDictionary<string, RegValue> Values { get; init; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, RegKey> Keys { get; init; } = new(StringComparer.Ordinal);
    }

    /// <summary>"HKEY_CURRENT_USER/Software/Estudio/Jogo" → "Software\Estudio\Jogo"; null se não for HKCU.</summary>
    public static string? ToSubKey(string manifestKey)
    {
        var normalized = manifestKey.Replace('/', '\\').TrimEnd('\\');
        if (!normalized.StartsWith(HkcuPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = normalized[HkcuPrefix.Length..].TrimStart('\\');
        return rest.Length == 0 || rest.Contains('*') ? null : rest;
    }

    /// <returns>JSON da chave e subchaves, ou null se a chave não existir.</returns>
    public static byte[]? Capture(string subKey)
    {
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        if (key is null)
            return null;
        return JsonSerializer.SerializeToUtf8Bytes(Read(key, depth: 0), Protocol.Json);
    }

    public static void Restore(string subKey, byte[] json)
    {
        var data = JsonSerializer.Deserialize<RegKey>(json, Protocol.Json)
            ?? throw new InvalidDataException("JSON de registro inválido.");
        using var key = Registry.CurrentUser.CreateSubKey(subKey, writable: true);
        Write(key, data);
    }

    private static RegKey Read(RegistryKey key, int depth)
    {
        var result = new RegKey();
        foreach (var name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            result.Values[name] = raw switch
            {
                string s => new RegValue(kind.ToString(), S: s),
                int i => new RegValue(kind.ToString(), N: unchecked((uint)i)),
                long l => new RegValue(kind.ToString(), N: l),
                string[] m => new RegValue(kind.ToString(), M: m),
                byte[] b => new RegValue(kind.ToString(), B: Convert.ToBase64String(b)),
                _ => new RegValue(kind.ToString()),
            };
        }
        if (depth < 16)
        {
            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                if (sub is not null)
                    result.Keys[name] = Read(sub, depth + 1);
            }
        }
        return result;
    }

    private static void Write(RegistryKey key, RegKey data)
    {
        foreach (var (name, value) in data.Values)
        {
            if (!Enum.TryParse<RegistryValueKind>(value.Kind, out var kind))
                continue;
            object? payload = kind switch
            {
                RegistryValueKind.String or RegistryValueKind.ExpandString => value.S ?? "",
                RegistryValueKind.DWord => unchecked((int)(uint)(value.N ?? 0)),
                RegistryValueKind.QWord => value.N ?? 0,
                RegistryValueKind.MultiString => value.M ?? [],
                _ => value.B is null ? null : Convert.FromBase64String(value.B),
            };
            if (payload is null)
                continue;
            key.SetValue(name, payload, kind is RegistryValueKind.Unknown or RegistryValueKind.None ? RegistryValueKind.Binary : kind);
        }
        foreach (var (name, child) in data.Keys)
        {
            using var sub = key.CreateSubKey(name, writable: true);
            Write(sub, child);
        }
    }
}
