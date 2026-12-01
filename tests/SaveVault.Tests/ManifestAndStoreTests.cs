using SaveVault.Core;
using SaveVault.Core.Manifest;
using SaveVault.Core.Scanning;
using SaveVault.Core.Stores;
using SaveVault.Server.Storage;

namespace SaveVault.Tests;

public class ManifestAndStoreTests
{
    private const string SampleYaml = """
        Hollow Knight:
          files:
            "<base>/hollow_knight_Data/Config.ini":
              tags:
                - config
              when:
                - os: windows
                - os: linux
            "<home>/AppData/LocalLow/Team Cherry/Hollow Knight/*.dat":
              tags:
                - save
              when:
                - os: windows
            "<home>/Library/Application Support/unity.Team Cherry.Hollow Knight":
              tags:
                - save
              when:
                - os: mac
            "<xdgConfig>/unity3d/Team Cherry/Hollow Knight":
              tags:
                - save
          installDir:
            Hollow Knight: {}
          registry:
            HKEY_CURRENT_USER/Software/Team Cherry/Hollow Knight:
              tags:
                - config
          gog:
            id: 1308320804
          steam:
            id: 367520
          id:
            steamExtra:
              - 999
            lutris: hollow-knight
        Only Linux:
          files:
            "<home>/.local/share/x":
              when:
                - os: linux
          steam:
            id: 1
        Steam Only Rule:
          files:
            "<winAppData>/SteamOnly":
              when:
                - os: windows
                  store: steam
        Alias Entry:
          alias: Hollow Knight
        """;

    private static GameManifest Parse()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, SampleYaml);
        try { return ManifestLoader.ParseYaml(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ParsesWindowsRulesOnly()
    {
        var manifest = Parse();
        Assert.Equal(["Hollow Knight", "Steam Only Rule"], manifest.Games.Select(g => g.Name).Order());

        var hk = manifest.ByName["Hollow Knight"];
        Assert.Equal(2, hk.Files.Count); // sem mac nem xdg
        var config = hk.Files.Single(f => f.Pattern.Contains("Config.ini"));
        Assert.True(config.IsConfig);
        Assert.False(config.IsSave);
        Assert.True(hk.Files.Single(f => f.Pattern.EndsWith("*.dat")).IsSave);
        Assert.Single(hk.Registry);
        Assert.Equal(["Hollow Knight"], hk.InstallDirs);

        Assert.Same(hk, manifest.BySteamId[367520]);
        Assert.Same(hk, manifest.BySteamId[999]);
        Assert.Same(hk, manifest.ByGogId[1308320804]);
        Assert.Same(hk, manifest.FindByTitle("hollow knight™"));

        var steamOnly = manifest.ByName["Steam Only Rule"].Files.Single();
        Assert.Equal(["steam"], steamOnly.Stores);
        Assert.True(steamOnly.AppliesTo("steam"));
        Assert.False(steamOnly.AppliesTo("gog"));
        Assert.True(steamOnly.AppliesTo(Store.Other));
    }

    [Fact]
    public void ScannerFindsSavesAndIgnoresConfigByDefault()
    {
        using var tmp = new TempDir();
        var manifest = Parse();
        var hk = manifest.ByName["Hollow Knight"];
        var saveDir = Path.Combine(tmp.Folders.LocalAppDataLow, "Team Cherry", "Hollow Knight");
        Directory.CreateDirectory(saveDir);
        File.WriteAllText(Path.Combine(saveDir, "user1.dat"), "progresso");
        File.WriteAllText(Path.Combine(saveDir, "shaders.cache"), "lixo");
        var install = Path.Combine(tmp.Root, "Steam", "steamapps", "common", "Hollow Knight");
        Directory.CreateDirectory(Path.Combine(install, "hollow_knight_Data"));
        File.WriteAllText(Path.Combine(install, "hollow_knight_Data", "Config.ini"), "cfg");

        var config = new ClientConfig { IncludeRegistry = false };
        var scanner = new SaveScanner(manifest, config, tmp.Folders);
        var game = scanner.Scan(hk, new InstalledGame(hk, Store.Steam, install, null));

        var item = Assert.Single(game.Items);
        Assert.Equal("<winLocalAppDataLow>/Team Cherry/Hollow Knight/user1.dat", item.PortablePath);

        config.IncludeConfig = true;
        var withConfig = new SaveScanner(manifest, config, tmp.Folders).Scan(hk, new InstalledGame(hk, Store.Steam, install, null));
        Assert.Contains(withConfig.Items, i => i.PortablePath == "<base>/hollow_knight_Data/Config.ini");
    }

    [Fact]
    public void ScannerRefusesRulesThatWouldCopyWholeFolders()
    {
        using var tmp = new TempDir();
        tmp.Write(@"home\Documents\x.txt", "x");
        var def = new GameDef { Name = "Ruim", Files = [new PathRule("<winDocuments>", true, false, [])] };
        var game = new SaveScanner(new GameManifest([def]), new ClientConfig(), tmp.Folders).Scan(def, null);
        Assert.Empty(game.Items);
        Assert.Single(game.Warnings);
    }

    [Fact]
    public void ParsesSteamLibraryFolders()
    {
        var root = Vdf.Parse("""
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "apps" { "228980" "123" }
                }
                "1" { "path" "D:\\SteamLibrary" }
            }
            """);
        var paths = root.Child("libraryfolders")!.Children.Values.Select(n => n["path"]).ToList();
        Assert.Equal([@"C:\Program Files (x86)\Steam", @"D:\SteamLibrary"], paths);
    }

    [Fact]
    public void RetentionKeepsRecentAndOnePerPeriod()
    {
        var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        // 4 snapshots por dia durante 60 dias
        var snapshots = Enumerable.Range(0, 240)
            .Select(i => ($"s{i:000}", start.AddHours(i * 6)))
            .ToList();
        var policy = new RetentionPolicy { KeepLast = 5, KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 3 };
        var keep = Retention.SelectToKeep(snapshots, policy);

        Assert.Contains("s239", keep); // o mais recente
        Assert.True(keep.Count <= 5 + 7 + 4 + 3);
        Assert.True(keep.Count >= 10);
        Assert.DoesNotContain("s001", keep);
    }

    [Fact]
    public void RetentionNeverDeletesTheOnlySnapshot()
    {
        var keep = Retention.SelectToKeep([("a", DateTimeOffset.UtcNow)], new RetentionPolicy { KeepLast = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0 });
        Assert.Equal(["a"], keep);
    }
}
