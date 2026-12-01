using System.Text.Json;
using SaveVault.Contracts;

namespace SaveVault.Core;

public static class AppPaths
{
    /// <summary>%APPDATA%\SaveVault — configuração. Pode ser trocada com a variável SAVEVAULT_CONFIG_DIR.</summary>
    public static string ConfigDir { get; } = Environment.GetEnvironmentVariable("SAVEVAULT_CONFIG_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SaveVault");

    /// <summary>%LOCALAPPDATA%\SaveVault — cache do manifesto, estado local e logs. Variável: SAVEVAULT_DATA_DIR.</summary>
    public static string DataDir { get; } = Environment.GetEnvironmentVariable("SAVEVAULT_DATA_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaveVault");

    public static string ConfigFile => Path.Combine(ConfigDir, "config.json");
    public static string ManifestYaml => Path.Combine(DataDir, "manifest.yaml");
    public static string ManifestEtag => Path.Combine(DataDir, "manifest.etag");
    public static string ManifestCache => Path.Combine(DataDir, "manifest.cache.json");
    public static string StateFile => Path.Combine(DataDir, "state.json");
    public static string LogFile => Path.Combine(DataDir, "savevault.log");
}

public sealed class ClientConfig
{
    public const string DefaultManifestUrl = "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";

    /// <summary>Endereço do servidor, ex.: http://192.168.0.10:5780</summary>
    public string ServerUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";

    /// <summary>Nome desta máquina gravado em cada snapshot.</summary>
    public string MachineName { get; set; } = Environment.MachineName;

    /// <summary>Intervalo da varredura completa feita pelo agente (além do backup ao fechar o jogo).</summary>
    public int ScanIntervalMinutes { get; set; } = 30;

    /// <summary>Restaura sozinho quando um jogo instalado não tem save local mas tem save no servidor.</summary>
    public bool AutoRestore { get; set; } = true;

    /// <summary>Por padrão só arquivos marcados como "save" (ou sem marcação). Ligue para incluir também configurações.</summary>
    public bool IncludeConfig { get; set; }

    /// <summary>Muitos jogos (Unity, por exemplo) guardam o progresso no registro (HKCU).</summary>
    public bool IncludeRegistry { get; set; } = true;

    /// <summary>Arquivos maiores que isso são ignorados.</summary>
    public int MaxFileSizeMb { get; set; } = 512;

    /// <summary>Jogos cujo save passa disso não são enviados (evita mandar uma pasta de instalação inteira por engano).</summary>
    public int MaxGameSizeMb { get; set; } = 2048;

    /// <summary>Pastas extras onde cada subpasta é um jogo instalado (jogos sem loja, ex.: D:\Jogos).</summary>
    public List<string> ExtraGameRoots { get; set; } = [];

    /// <summary>Nomes de jogos (como no manifesto) que nunca devem ser salvos.</summary>
    public List<string> IgnoredGames { get; set; } = [];

    public string ManifestUrl { get; set; } = DefaultManifestUrl;
    public int ManifestMaxAgeHours { get; set; } = 24;

    /// <summary>
    /// Atualiza, a partir do arquivo, as opções que o agente pode aplicar sem reiniciar
    /// (o que é varrido e ignorado). Servidor e chave só mudam ao reiniciar o agente.
    /// </summary>
    public void RefreshScanSettings(string? path = null)
    {
        var fresh = Load(path);
        IgnoredGames = fresh.IgnoredGames;
        ExtraGameRoots = fresh.ExtraGameRoots;
        IncludeConfig = fresh.IncludeConfig;
        IncludeRegistry = fresh.IncludeRegistry;
        AutoRestore = fresh.AutoRestore;
        MaxFileSizeMb = fresh.MaxFileSizeMb;
        MaxGameSizeMb = fresh.MaxGameSizeMb;
        ScanIntervalMinutes = fresh.ScanIntervalMinutes;
    }

    public bool IsServerConfigured => !string.IsNullOrWhiteSpace(ServerUrl) && !string.IsNullOrWhiteSpace(ApiKey);

    public static ClientConfig Load(string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        if (!File.Exists(path))
            return new ClientConfig();
        return JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(path), Protocol.Json) ?? new ClientConfig();
    }

    public void Save(string? path = null)
    {
        path ??= AppPaths.ConfigFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions(Protocol.Json) { WriteIndented = true }));
    }
}
