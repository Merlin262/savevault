namespace SaveVault.Core.Manifest;

/// <summary>Versão compacta (só Windows) de uma entrada do manifesto do Ludusavi.</summary>
public sealed class GameDef
{
    public required string Name { get; init; }
    public List<PathRule> Files { get; init; } = [];
    public List<PathRule> Registry { get; init; } = [];
    public List<string> InstallDirs { get; init; } = [];
    public List<long> SteamIds { get; init; } = [];
    public List<long> GogIds { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => Contracts.Protocol.GameKey(Name);

    /// <summary>Nome usado no lugar de &lt;game&gt; quando a pasta de instalação não é conhecida.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DefaultDirName => InstallDirs.Count > 0 ? InstallDirs[0] : Name;

    public override string ToString() => Name;
}

/// <param name="Pattern">Caminho com placeholders, ex.: "&lt;winAppData&gt;/Studio/Game/*.sav" (ou chave do registro).</param>
/// <param name="Stores">Lojas em que a regra vale; vazio = qualquer loja.</param>
public sealed record PathRule(string Pattern, bool IsSave, bool IsConfig, List<string> Stores)
{
    public bool AppliesTo(string? store) =>
        Stores.Count == 0 || store is null || store == Store.Other || Stores.Contains(store, StringComparer.OrdinalIgnoreCase);

    public bool Wanted(bool includeConfig) => IsSave || (includeConfig && IsConfig);
}

public static class Store
{
    public const string Steam = "steam";
    public const string Epic = "epic";
    public const string Gog = "gog";
    public const string Other = "other";
}

public sealed class GameManifest
{
    public GameManifest(IReadOnlyList<GameDef> games)
    {
        Games = games;
        foreach (var game in games)
        {
            ByName.TryAdd(game.Name, game);
            ByNormalizedName.TryAdd(Normalize(game.Name), game);
            foreach (var id in game.SteamIds) BySteamId.TryAdd(id, game);
            foreach (var id in game.GogIds) ByGogId.TryAdd(id, game);
            foreach (var dir in game.InstallDirs)
            {
                if (!ByInstallDir.TryGetValue(dir, out var list))
                    ByInstallDir[dir] = list = [];
                list.Add(game);
            }
        }
    }

    public IReadOnlyList<GameDef> Games { get; }
    public Dictionary<string, GameDef> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, GameDef> ByNormalizedName { get; } = new(StringComparer.Ordinal);
    public Dictionary<long, GameDef> BySteamId { get; } = [];
    public Dictionary<long, GameDef> ByGogId { get; } = [];
    public Dictionary<string, List<GameDef>> ByInstallDir { get; } = new(StringComparer.OrdinalIgnoreCase);

    public GameDef? FindByInstallDir(string dirName) =>
        ByInstallDir.TryGetValue(dirName, out var list) ? list[0] : null;

    public GameDef? FindByTitle(string title) =>
        ByName.GetValueOrDefault(title) ?? ByNormalizedName.GetValueOrDefault(Normalize(title));

    /// <summary>Busca por nome para a linha de comando: exato, depois normalizado, depois "contém" (se único).</summary>
    public IReadOnlyList<GameDef> Search(string query)
    {
        if (FindByTitle(query) is { } exact)
            return [exact];
        var needle = Normalize(query);
        return Games.Where(g => Normalize(g.Name).Contains(needle, StringComparison.Ordinal)).Take(20).ToList();
    }

    /// <summary>Minúsculas, só letras e dígitos: "Half-Life: Alyx™" → "halflifealyx".</summary>
    public static string Normalize(string name)
    {
        Span<char> buffer = stackalloc char[name.Length];
        var n = 0;
        foreach (var c in name)
            if (char.IsLetterOrDigit(c))
                buffer[n++] = char.ToLowerInvariant(c);
        return new string(buffer[..n]);
    }
}
