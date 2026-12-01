using System.Text.Json;
using Microsoft.Win32;
using SaveVault.Core.Manifest;

namespace SaveVault.Core.Stores;

/// <summary>Um jogo encontrado instalado nesta máquina.</summary>
/// <param name="StoreRoot">Raiz da loja (Steam: pasta de instalação da Steam; usada por &lt;root&gt;).</param>
public sealed record InstalledGame(GameDef Def, string Store, string InstallDir, string? StoreRoot)
{
    public string DirName => Path.GetFileName(InstallDir.TrimEnd('\\'));
}

/// <summary>Localiza jogos instalados nas lojas e os associa a entradas do manifesto.</summary>
public static class StoreLocator
{
    public static List<InstalledGame> FindInstalled(GameManifest manifest, ClientConfig config)
    {
        var found = new Dictionary<string, InstalledGame>(StringComparer.Ordinal);

        void Add(InstalledGame game)
        {
            if (Directory.Exists(game.InstallDir))
                found.TryAdd(game.Def.Name, game);
        }

        TryRun("Steam", () => { foreach (var g in FindSteam(manifest)) Add(g); });
        TryRun("Epic", () => { foreach (var g in FindEpic(manifest)) Add(g); });
        TryRun("GOG", () => { foreach (var g in FindGog(manifest)) Add(g); });
        TryRun("pastas extras", () => { foreach (var g in FindInRoots(manifest, config.ExtraGameRoots)) Add(g); });

        return found.Values.ToList();
    }

    private static void TryRun(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Warn($"Falha ao procurar jogos ({what}): {ex.Message}"); }
    }

    // ---------------- Steam ----------------

    public static string? SteamPath()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        var path = key?.GetValue("SteamPath") as string;
        if (path is null)
        {
            using var machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            path = machine?.GetValue("InstallPath") as string;
        }
        return path is null ? null : Path.GetFullPath(path.Replace('/', '\\'));
    }

    public static IEnumerable<InstalledGame> FindSteam(GameManifest manifest)
    {
        var steam = SteamPath();
        if (steam is null || !Directory.Exists(steam))
            yield break;

        var libraries = new List<string> { steam };
        var libraryFile = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(libraryFile))
        {
            var root = Vdf.Parse(File.ReadAllText(libraryFile));
            var folders = root.Child("libraryfolders");
            foreach (var lib in folders?.Children.Values ?? Enumerable.Empty<Vdf.Node>())
                if (lib["path"] is { } p)
                    libraries.Add(Path.GetFullPath(p));
            // Formato antigo: "1" "D:\\SteamLibrary"
            foreach (var (k, v) in folders?.Values ?? new Dictionary<string, string>())
                if (int.TryParse(k, out _))
                    libraries.Add(Path.GetFullPath(v));
        }

        foreach (var library in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var steamapps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(steamapps))
                continue;
            foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
            {
                Vdf.Node? app;
                try { app = Vdf.Parse(File.ReadAllText(acf)).Child("AppState"); }
                catch (IOException) { continue; }
                if (app is null || !long.TryParse(app["appid"], out var appId) || app["installdir"] is not { } dir)
                    continue;

                var def = manifest.BySteamId.GetValueOrDefault(appId)
                    ?? manifest.FindByInstallDir(dir)
                    ?? (app["name"] is { } name ? manifest.FindByTitle(name) : null);
                if (def is not null)
                    yield return new InstalledGame(def, Store.Steam, Path.Combine(steamapps, "common", dir), steam);
            }
        }
    }

    // ---------------- Epic ----------------

    public static IEnumerable<InstalledGame> FindEpic(GameManifest manifest)
    {
        var manifests = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(manifests))
            yield break;

        foreach (var item in Directory.EnumerateFiles(manifests, "*.item"))
        {
            EpicItem? data;
            try { data = JsonSerializer.Deserialize<EpicItem>(File.ReadAllText(item)); }
            catch (Exception ex) when (ex is JsonException or IOException) { continue; }
            if (data?.InstallLocation is not { Length: > 0 } location || data.bIsIncompleteInstall)
                continue;

            var dirName = Path.GetFileName(location.TrimEnd('\\', '/'));
            var def = manifest.FindByInstallDir(dirName)
                ?? (data.DisplayName is { } title ? manifest.FindByTitle(title) : null);
            if (def is not null)
                yield return new InstalledGame(def, Store.Epic, Path.GetFullPath(location), null);
        }
    }

    private sealed class EpicItem
    {
        public string? DisplayName { get; set; }
        public string? InstallLocation { get; set; }
        public bool bIsIncompleteInstall { get; set; }
    }

    // ---------------- GOG ----------------

    public static IEnumerable<InstalledGame> FindGog(GameManifest manifest)
    {
        using var games = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (games is null)
            yield break;

        foreach (var name in games.GetSubKeyNames())
        {
            using var key = games.OpenSubKey(name);
            if (key?.GetValue("path") is not string path || path.Length == 0)
                continue;

            GameDef? def = null;
            if (long.TryParse(key.GetValue("gameID") as string ?? name, out var gogId))
                def = manifest.ByGogId.GetValueOrDefault(gogId);
            def ??= manifest.FindByInstallDir(Path.GetFileName(path.TrimEnd('\\')));
            if (def is null && key.GetValue("gameName") is string title)
                def = manifest.FindByTitle(title);

            if (def is not null)
                yield return new InstalledGame(def, Store.Gog, Path.GetFullPath(path), null);
        }
    }

    // ---------------- Pastas configuradas pelo usuário ----------------

    public static IEnumerable<InstalledGame> FindInRoots(GameManifest manifest, IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
                continue;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                var def = manifest.FindByInstallDir(name) ?? manifest.FindByTitle(name);
                if (def is not null)
                    yield return new InstalledGame(def, Store.Other, dir, root);
            }
        }
    }
}
