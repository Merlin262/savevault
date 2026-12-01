using SaveVault.Core.Manifest;
using SaveVault.Core.Paths;
using SaveVault.Core.Stores;

namespace SaveVault.Core.Scanning;

/// <summary>Um item de save: arquivo no disco ou chave de registro exportada.</summary>
public sealed class SaveItem
{
    /// <summary>Caminho portável gravado no snapshot (ex.: "&lt;winAppData&gt;/Jogo/a.sav" ou "&lt;registry&gt;/Software/Jogo").</summary>
    public required string PortablePath { get; init; }
    public string? FullPath { get; init; }
    /// <summary>Conteúdo já em memória (registro).</summary>
    public byte[]? Content { get; init; }
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }

    public bool IsRegistry => Content is not null;
}

/// <summary>Um jogo com saves nesta máquina e/ou instalado.</summary>
public sealed class DetectedGame
{
    public required GameDef Def { get; init; }
    public InstalledGame? Install { get; init; }
    public required PathMapper Mapper { get; init; }
    public required List<SaveItem> Items { get; init; }
    public List<string> Warnings { get; init; } = [];

    public string Name => Def.Name;
    public string Key => Def.Key;
    public long TotalSize => Items.Sum(i => i.Size);
    public bool HasLocalSave => Items.Count > 0;
}

public sealed class SaveScanner(GameManifest manifest, ClientConfig config, KnownFolders? folders = null)
{
    private readonly KnownFolders _folders = folders ?? KnownFolders.Current;
    private readonly HashSet<string> _ignored = new(config.IgnoredGames, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Varre o manifesto inteiro: jogos instalados (via lojas) e jogos cujos saves ficam fora da pasta de
    /// instalação (AppData, Documentos...) mesmo sem sabermos onde o jogo está instalado.
    /// </summary>
    public List<DetectedGame> ScanAll(IReadOnlyCollection<InstalledGame>? installed = null)
    {
        installed ??= StoreLocator.FindInstalled(manifest, config);
        var byName = installed.ToDictionary(g => g.Def.Name, StringComparer.Ordinal);

        var results = new List<DetectedGame>();
        foreach (var def in manifest.Games)
        {
            if (_ignored.Contains(def.Name))
                continue;
            var install = byName.GetValueOrDefault(def.Name);
            if (install is null && !CanResolveWithoutInstall(def))
                continue;

            var game = Scan(def, install);
            if (game.HasLocalSave || install is not null)
                results.Add(game);
        }
        return results;
    }

    public DetectedGame Scan(GameDef def, InstalledGame? install)
    {
        var ctx = install is null
            ? new PathContext(null, null, def.DefaultDirName, Store.Other)
            : new PathContext(install.InstallDir, install.StoreRoot, install.DirName, install.Store);
        var mapper = new PathMapper(ctx, _folders);
        var warnings = new List<string>();
        var items = new Dictionary<string, SaveItem>(StringComparer.OrdinalIgnoreCase);
        var maxFileBytes = (long)config.MaxFileSizeMb * 1024 * 1024;
        var protectedRoots = mapper.ProtectedRoots.ToList();

        foreach (var rule in def.Files)
        {
            if (!rule.Wanted(config.IncludeConfig) || !rule.AppliesTo(ctx.Store))
                continue;
            if (mapper.ExpandPattern(rule.Pattern) is not { } pattern)
                continue;

            foreach (var match in Glob.Expand(pattern))
            {
                if (Directory.Exists(match))
                {
                    if (protectedRoots.Any(root => IsSameOrAncestor(match, root)))
                    {
                        warnings.Add($"Regra ampla demais ignorada: {rule.Pattern}");
                        continue;
                    }
                    foreach (var file in Glob.FilesUnder(match))
                        AddFile(file);
                }
                else
                {
                    AddFile(match);
                }
            }
        }

        if (config.IncludeRegistry)
        {
            foreach (var rule in def.Registry)
            {
                if (!rule.Wanted(config.IncludeConfig) || !rule.AppliesTo(ctx.Store))
                    continue;
                if (RegistryCapture.ToSubKey(rule.Pattern) is not { } subKey)
                    continue;
                try
                {
                    if (RegistryCapture.Capture(subKey) is { } json)
                    {
                        var portable = PathMapper.RegistryToken + "/" + subKey.Replace('\\', '/');
                        items.TryAdd(portable, new SaveItem
                        {
                            PortablePath = portable,
                            Content = json,
                            Size = json.Length,
                            ModifiedUtc = DateTime.UnixEpoch,
                        });
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    warnings.Add($"Registro inacessível: {rule.Pattern} ({ex.Message})");
                }
            }
        }

        return new DetectedGame
        {
            Def = def,
            Install = install,
            Mapper = mapper,
            Items = items.Values.OrderBy(i => i.PortablePath, StringComparer.Ordinal).ToList(),
            Warnings = warnings,
        };

        void AddFile(string path)
        {
            FileInfo info;
            try { info = new FileInfo(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            if (!info.Exists)
                return;
            if (info.Length > maxFileBytes)
            {
                warnings.Add($"Arquivo grande demais ignorado ({info.Length / 1024 / 1024} MB): {path}");
                return;
            }
            var portable = mapper.ToPortable(info.FullName);
            items.TryAdd(portable, new SaveItem
            {
                PortablePath = portable,
                FullPath = info.FullName,
                Size = info.Length,
                ModifiedUtc = info.LastWriteTimeUtc,
            });
        }
    }

    /// <summary>Há pelo menos uma regra que não depende de saber a pasta de instalação.</summary>
    private bool CanResolveWithoutInstall(GameDef def) =>
        (config.IncludeRegistry && def.Registry.Count > 0)
        || def.Files.Any(r => r.Wanted(config.IncludeConfig)
            && !r.Pattern.Contains("<base>", StringComparison.Ordinal)
            && !r.Pattern.Contains("<root>", StringComparison.Ordinal));

    private static bool IsSameOrAncestor(string candidate, string path)
    {
        var a = PathMapper.Normalize(candidate);
        var b = PathMapper.Normalize(path);
        return b.Equals(a, StringComparison.OrdinalIgnoreCase)
            || (b.StartsWith(a, StringComparison.OrdinalIgnoreCase) && b.Length > a.Length && (a.EndsWith('\\') || b[a.Length] == '\\'));
    }
}
