using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SaveVault.Core.Manifest;

/// <summary>
/// Baixa o manifesto do Ludusavi (YAML, ~18 MB), converte para uma versão compacta só com o que interessa
/// no Windows e guarda em cache como JSON (carrega em uma fração do tempo do YAML).
/// </summary>
public static class ManifestLoader
{
    private const int CacheFormatVersion = 1;

    public static async Task<GameManifest> LoadAsync(ClientConfig config, bool forceUpdate = false, CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        var cacheFresh = File.Exists(AppPaths.ManifestCache)
            && DateTime.UtcNow - File.GetLastWriteTimeUtc(AppPaths.ManifestCache) < TimeSpan.FromHours(config.ManifestMaxAgeHours);

        if (!forceUpdate && cacheFresh && TryLoadCache() is { } cached)
            return cached;

        try
        {
            var changed = await DownloadAsync(config.ManifestUrl, ct);
            if (!changed && TryLoadCache() is { } stillValid)
            {
                File.SetLastWriteTimeUtc(AppPaths.ManifestCache, DateTime.UtcNow);
                return stillValid;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            Log.Warn($"Não foi possível atualizar o manifesto ({ex.Message}); usando a cópia local.");
            if (TryLoadCache() is { } fallback)
                return fallback;
            if (!File.Exists(AppPaths.ManifestYaml))
                throw new InvalidOperationException("Manifesto do Ludusavi indisponível: sem internet e sem cópia local.", ex);
        }

        var manifest = ParseYaml(AppPaths.ManifestYaml);
        WriteCache(manifest);
        return manifest;
    }

    /// <returns>true se um arquivo novo foi baixado.</returns>
    private static async Task<bool> DownloadAsync(string url, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SaveVault/0.1");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (File.Exists(AppPaths.ManifestYaml) && File.Exists(AppPaths.ManifestEtag))
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(File.ReadAllText(AppPaths.ManifestEtag).Trim()));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            Log.Debug("Manifesto não mudou desde o último download.");
            return false;
        }
        response.EnsureSuccessStatusCode();

        Log.Info("Baixando manifesto do Ludusavi...");
        var temp = AppPaths.ManifestYaml + ".download";
        await using (var file = File.Create(temp))
            await response.Content.CopyToAsync(file, ct);
        File.Move(temp, AppPaths.ManifestYaml, overwrite: true);

        if (response.Headers.ETag is { } etag)
            File.WriteAllText(AppPaths.ManifestEtag, etag.ToString());
        return true;
    }

    public static GameManifest ParseYaml(string path)
    {
        var sw = Stopwatch.StartNew();
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        Dictionary<string, YamlGame> raw;
        using (var reader = new StreamReader(path))
            raw = deserializer.Deserialize<Dictionary<string, YamlGame>>(reader) ?? [];

        var games = new List<GameDef>(raw.Count / 4);
        foreach (var (name, entry) in raw)
            if (Convert(name, entry) is { } def)
                games.Add(def);

        Log.Debug($"Manifesto lido: {raw.Count} entradas, {games.Count} com saves no Windows ({sw.ElapsedMilliseconds} ms).");
        return new GameManifest(games);
    }

    internal static GameDef? Convert(string name, YamlGame entry)
    {
        if (!string.IsNullOrEmpty(entry.Alias))
            return null;

        var files = ConvertRules(entry.Files, isRegistry: false);
        var registry = ConvertRules(entry.Registry, isRegistry: true);
        if (files.Count == 0 && registry.Count == 0)
            return null;

        var steamIds = new List<long>();
        if (entry.Steam?.Id is { } steamId) steamIds.Add(steamId);
        if (entry.Id?.SteamExtra is { } steamExtra) steamIds.AddRange(steamExtra);

        var gogIds = new List<long>();
        if (entry.Gog?.Id is { } gogId) gogIds.Add(gogId);
        if (entry.Id?.GogExtra is { } gogExtra) gogIds.AddRange(gogExtra);

        return new GameDef
        {
            Name = name,
            Files = files,
            Registry = registry,
            InstallDirs = entry.InstallDir?.Keys.ToList() ?? [],
            SteamIds = steamIds,
            GogIds = gogIds,
        };
    }

    private static List<PathRule> ConvertRules(Dictionary<string, YamlFile>? source, bool isRegistry)
    {
        var rules = new List<PathRule>();
        if (source is null)
            return rules;

        foreach (var (pattern, file) in source)
        {
            if (isRegistry && !pattern.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
                continue; // HKLM exigiria administrador; quase nenhum jogo guarda progresso lá.
            if (!isRegistry && (pattern.Contains("<xdg", StringComparison.Ordinal) || pattern.Contains("<reg", StringComparison.Ordinal)))
                continue; // caminhos de Linux/Wine

            var stores = new List<string>();
            var anyStore = file.When is null or { Count: 0 };
            var windows = anyStore;
            foreach (var when in file.When ?? [])
            {
                if (when.Os is not null && !when.Os.Equals("windows", StringComparison.OrdinalIgnoreCase))
                    continue;
                windows = true;
                if (when.Store is null) anyStore = true;
                else stores.Add(when.Store);
            }
            if (!windows)
                continue;

            var tags = file.Tags ?? [];
            var isSave = tags.Count == 0 || tags.Contains("save");
            var isConfig = tags.Contains("config");
            rules.Add(new PathRule(pattern, isSave, isConfig, anyStore ? [] : stores.Distinct().ToList()));
        }
        return rules;
    }

    private static GameManifest? TryLoadCache()
    {
        try
        {
            if (!File.Exists(AppPaths.ManifestCache))
                return null;
            using var stream = File.OpenRead(AppPaths.ManifestCache);
            var cache = JsonSerializer.Deserialize<ManifestCacheFile>(stream, Contracts.Protocol.Json);
            return cache is { Version: CacheFormatVersion } ? new GameManifest(cache.Games) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Warn($"Cache do manifesto inválido: {ex.Message}");
            return null;
        }
    }

    private static void WriteCache(GameManifest manifest)
    {
        var temp = AppPaths.ManifestCache + ".tmp";
        using (var stream = File.Create(temp))
            JsonSerializer.Serialize(stream, new ManifestCacheFile(CacheFormatVersion, manifest.Games.ToList()), Contracts.Protocol.Json);
        File.Move(temp, AppPaths.ManifestCache, overwrite: true);
    }

    private sealed record ManifestCacheFile(int Version, List<GameDef> Games);
}

// ----- Formato do YAML do Ludusavi (só os campos usados) -----

internal sealed class YamlGame
{
    public string? Alias { get; set; }
    public Dictionary<string, YamlFile>? Files { get; set; }
    public Dictionary<string, YamlFile>? Registry { get; set; }
    public Dictionary<string, object?>? InstallDir { get; set; }
    public YamlStoreId? Steam { get; set; }
    public YamlStoreId? Gog { get; set; }
    public YamlIds? Id { get; set; }
}

internal sealed class YamlFile
{
    public List<string>? Tags { get; set; }
    public List<YamlWhen>? When { get; set; }
}

internal sealed class YamlWhen
{
    public string? Os { get; set; }
    public string? Store { get; set; }
}

internal sealed class YamlStoreId
{
    public long? Id { get; set; }
}

internal sealed class YamlIds
{
    public List<long>? SteamExtra { get; set; }
    public List<long>? GogExtra { get; set; }
}
