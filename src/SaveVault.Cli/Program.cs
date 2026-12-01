using System.Diagnostics;
using Microsoft.Win32;
using SaveVault.Core;
using SaveVault.Core.Agent;
using SaveVault.Core.Manifest;
using SaveVault.Core.Scanning;
using SaveVault.Core.Stores;
using SaveVault.Core.Sync;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Log.Console = true;

var cli = new Args(args);
Log.Verbose = cli.Flag("verbose") || cli.Flag("v");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    return cli.Command switch
    {
        "config" => Commands.Config(cli),
        "status" => await Commands.Status(cts.Token),
        "scan" => await Commands.Scan(cli, cts.Token),
        "backup" => await Commands.Backup(cli, cts.Token),
        "list" => await Commands.List(cts.Token),
        "snapshots" => await Commands.Snapshots(cli, cts.Token),
        "delete" => await Commands.Delete(cli, cts.Token),
        "restore" => await Commands.Restore(cli, cts.Token),
        "manifest" => await Commands.Manifest(cts.Token),
        "agent" => await Commands.Agent(cts.Token),
        "install-agent" => Commands.InstallAgent(),
        "uninstall-agent" => Commands.UninstallAgent(),
        null or "help" or "--help" or "-h" => Commands.Help(),
        var other => Commands.Unknown(other),
    };
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelado.");
    return 130;
}
catch (Exception ex) when (ex is InvalidOperationException or ServerException or HttpRequestException)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"Erro: {ex.Message}");
    Console.ResetColor();
    return 1;
}

static class Commands
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "SaveVault";

    public static int Help()
    {
        Console.WriteLine("""
            SaveVault — backup automático de saves de jogos no seu servidor.

            Configuração:
              savevault config --server http://IP:5780 --key CHAVE   configura o servidor
              savevault config                                       mostra a configuração
                 [--machine NOME] [--add-root D:\Jogos] [--remove-root D:\Jogos]
                 [--ignore "Nome do Jogo"] [--unignore "Nome"] [--include-config true|false]
                 [--auto-restore true|false] [--interval MINUTOS]
              savevault status                                       testa a conexão e mostra o uso do servidor

            Uso:
              savevault scan [filtro] [--files]        lista os jogos com save neste PC
              savevault backup [jogo ...] | --all      envia os saves (só o que mudou) [--force]
              savevault list                           jogos guardados no servidor
              savevault snapshots <jogo>               versões guardadas de um jogo
              savevault restore <jogo> [--snapshot ID] [--no-backup] [--yes]
              savevault delete <jogo> [--snapshot ID] [--yes]   apaga do servidor (o jogo inteiro passa a ser ignorado)
              savevault manifest                       força atualizar o manifesto do Ludusavi

            Automático:
              savevault install-agent                  inicia o agente (bandeja) ao entrar no Windows
              savevault uninstall-agent
              savevault agent                          roda o agente neste console (depuração)

            Opções gerais: --verbose
            """);
        return 0;
    }

    public static int Unknown(string command)
    {
        Console.Error.WriteLine($"Comando desconhecido: {command}. Use \"savevault help\".");
        return 2;
    }

    public static int Config(Args cli)
    {
        var config = ClientConfig.Load();
        var changed = false;
        if (cli.Option("server") is { } server) { config.ServerUrl = server.TrimEnd('/'); changed = true; }
        if (cli.Option("key") is { } key) { config.ApiKey = key; changed = true; }
        if (cli.Option("machine") is { } machine) { config.MachineName = machine; changed = true; }
        if (cli.Option("interval") is { } interval && int.TryParse(interval, out var minutes)) { config.ScanIntervalMinutes = minutes; changed = true; }
        if (cli.Option("include-config") is { } ic && bool.TryParse(ic, out var includeConfig)) { config.IncludeConfig = includeConfig; changed = true; }
        if (cli.Option("auto-restore") is { } ar && bool.TryParse(ar, out var autoRestore)) { config.AutoRestore = autoRestore; changed = true; }
        if (cli.Option("add-root") is { } addRoot)
        {
            var full = Path.GetFullPath(addRoot);
            if (!config.ExtraGameRoots.Contains(full, StringComparer.OrdinalIgnoreCase)) config.ExtraGameRoots.Add(full);
            changed = true;
        }
        if (cli.Option("remove-root") is { } removeRoot)
        {
            config.ExtraGameRoots.RemoveAll(r => r.Equals(Path.GetFullPath(removeRoot), StringComparison.OrdinalIgnoreCase));
            changed = true;
        }
        if (cli.Option("ignore") is { } ignore)
        {
            if (!config.IgnoredGames.Contains(ignore, StringComparer.OrdinalIgnoreCase)) config.IgnoredGames.Add(ignore);
            changed = true;
        }
        if (cli.Option("unignore") is { } unignore)
        {
            config.IgnoredGames.RemoveAll(g => g.Equals(unignore, StringComparison.OrdinalIgnoreCase));
            changed = true;
        }

        if (changed)
        {
            config.Save();
            Console.WriteLine($"Configuração salva em {AppPaths.ConfigFile}");
        }

        Console.WriteLine($"""
              Servidor:          {(config.ServerUrl.Length > 0 ? config.ServerUrl : "(não configurado)")}
              Chave:             {(config.ApiKey.Length > 0 ? new string('•', 8) + config.ApiKey[^Math.Min(4, config.ApiKey.Length)..] : "(não configurada)")}
              Máquina:           {config.MachineName}
              Varredura a cada:  {config.ScanIntervalMinutes} min
              Restauração auto:  {(config.AutoRestore ? "sim" : "não")}
              Incluir configs:   {(config.IncludeConfig ? "sim" : "não (só saves)")}
              Registro (HKCU):   {(config.IncludeRegistry ? "sim" : "não")}
              Pastas extras:     {(config.ExtraGameRoots.Count > 0 ? string.Join("; ", config.ExtraGameRoots) : "-")}
              Ignorados:         {(config.IgnoredGames.Count > 0 ? string.Join("; ", config.IgnoredGames) : "-")}
            """);
        return 0;
    }

    public static async Task<int> Status(CancellationToken ct)
    {
        var config = ClientConfig.Load();
        using var server = new ServerClient(config);
        var stats = await server.GetStatsAsync(ct);
        Console.WriteLine($"Conectado a {config.ServerUrl}");
        Console.WriteLine($"  {stats.Games} jogos, {stats.Snapshots} snapshots, {stats.Blobs} arquivos únicos");
        Console.WriteLine($"  {Format.Bytes(stats.StoredBytes)} ocupados no disco (seriam {Format.Bytes(stats.LogicalBytes)} sem compressão/deduplicação)");
        return 0;
    }

    public static async Task<int> Scan(Args cli, CancellationToken ct)
    {
        var (config, manifest) = await LoadAsync(ct);
        var sw = Stopwatch.StartNew();
        var installed = StoreLocator.FindInstalled(manifest, config);
        var games = new SaveScanner(manifest, config).ScanAll(installed);
        var filter = cli.Positional.FirstOrDefault();
        if (filter is not null)
            games = games.Where(g => GameManifest.Normalize(g.Name).Contains(GameManifest.Normalize(filter), StringComparison.Ordinal)).ToList();

        var showFiles = cli.Flag("files");
        foreach (var game in games.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            var where = game.Install is { } i ? $"[{i.Store}]" : "[sem loja]";
            var save = game.HasLocalSave ? $"{game.Items.Count} arquivo(s), {Format.Bytes(game.TotalSize)}" : "sem save local";
            Console.WriteLine($"{game.Name,-50} {where,-11} {save}");
            if (showFiles)
            {
                foreach (var item in game.Items)
                    Console.WriteLine($"    {item.PortablePath}  ({Format.Bytes(item.Size)})");
                foreach (var warning in game.Warnings)
                    Console.WriteLine($"    ! {warning}");
            }
        }
        Console.WriteLine();
        Console.WriteLine($"{games.Count(g => g.HasLocalSave)} jogo(s) com save, {installed.Count} instalado(s) reconhecido(s) — {sw.ElapsedMilliseconds} ms");
        return 0;
    }

    public static async Task<int> Backup(Args cli, CancellationToken ct)
    {
        var (config, manifest) = await LoadAsync(ct);
        var installed = StoreLocator.FindInstalled(manifest, config);
        var scanner = new SaveScanner(manifest, config);

        List<DetectedGame> games;
        if (cli.Flag("all") || cli.Positional.Count == 0)
        {
            games = scanner.ScanAll(installed).Where(g => g.HasLocalSave).ToList();
        }
        else
        {
            games = [];
            foreach (var query in cli.Positional)
                if (ResolveGame(manifest, query) is { } def)
                    games.Add(scanner.Scan(def, installed.FirstOrDefault(i => i.Def.Name == def.Name)));
        }

        using var server = new ServerClient(config);
        var state = LocalState.Load();
        var serverKeys = (await server.ListGamesAsync(ct)).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        state.ReconcileWith(config.ServerUrl, serverKeys);
        var sync = new SyncService(server, config, state);
        int created = 0, unchanged = 0, problems = 0;
        foreach (var game in games)
        {
            var r = await sync.BackupAsync(game, cli.Flag("force"), ct);
            switch (r.Status)
            {
                case BackupStatus.Created:
                    created++;
                    Console.WriteLine($"  ✔ {r.Game}: snapshot {r.SnapshotId} — {r.UploadedBlobs} de {r.Files} arquivo(s) enviados ({Format.Bytes(r.UploadedBytes)})");
                    break;
                case BackupStatus.Unchanged:
                    unchanged++;
                    if (Log.Verbose || cli.Positional.Count > 0) Console.WriteLine($"  = {r.Game}: sem mudanças");
                    break;
                default:
                    problems++;
                    Console.WriteLine($"  ✘ {r.Game}: {r.Message}");
                    break;
            }
        }
        Console.WriteLine($"{created} enviado(s), {unchanged} sem mudanças, {problems} com problema.");
        return problems > 0 ? 1 : 0;
    }

    public static async Task<int> List(CancellationToken ct)
    {
        using var server = new ServerClient(ClientConfig.Load());
        var games = await server.ListGamesAsync(ct);
        foreach (var g in games)
            Console.WriteLine($"{g.Name,-50} {g.SnapshotCount,3} versão(ões)  {Format.Bytes(g.Latest?.TotalSize ?? 0),9}  último: {g.Latest?.CreatedAt.LocalDateTime:g} ({g.Latest?.Machine})");
        Console.WriteLine($"{games.Count} jogo(s) no servidor.");
        return 0;
    }

    /// <summary>
    /// Apaga do servidor uma versão (--snapshot) ou todas as versões de um jogo. Os saves locais nunca são
    /// tocados. Ao apagar o jogo inteiro, ele passa a ser ignorado; do contrário a próxima varredura o reenviaria.
    /// </summary>
    public static async Task<int> Delete(Args cli, CancellationToken ct)
    {
        var (config, manifest) = await LoadAsync(ct);
        if (cli.Positional.FirstOrDefault() is not { } query || ResolveGame(manifest, query) is not { } def)
            return Usage("savevault delete <jogo> [--snapshot ID] [--yes]");

        using var server = new ServerClient(config);
        var snapshots = await server.ListSnapshotsAsync(def.Key, ct);
        if (cli.Option("snapshot") is { } id)
            snapshots = snapshots.Where(s => s.Id == id).ToList();
        if (snapshots.Count == 0)
        {
            Console.Error.WriteLine($"Nada para apagar: nenhum snapshot{(cli.Option("snapshot") is { } s ? $" \"{s}\"" : "")} de {def.Name} no servidor.");
            return 1;
        }

        var wholeGame = cli.Option("snapshot") is null;
        Console.WriteLine($"{def.Name}: apagar {snapshots.Count} versão(ões) do servidor ({Format.Bytes(snapshots.Sum(s => s.TotalSize))}). Os saves deste PC não são alterados.");
        if (wholeGame)
            Console.WriteLine("O jogo também passará a ser ignorado nos próximos backups (desfaça com: savevault config --unignore \"" + def.Name + "\").");
        Console.WriteLine("Isso não pode ser desfeito.");
        if (!cli.Flag("yes") && !Confirm("Continuar?"))
            return 1;

        if (wholeGame)
        {
            // Ignora antes de apagar, para o agente não reenviar no meio do caminho.
            if (!config.IgnoredGames.Contains(def.Name, StringComparer.OrdinalIgnoreCase))
            {
                config.IgnoredGames.Add(def.Name);
                config.Save();
            }
            LocalState.Load().Forget(def.Key);
        }

        foreach (var snapshot in snapshots)
            await server.DeleteSnapshotAsync(def.Key, snapshot.Id, ct);
        Console.WriteLine($"✔ {snapshots.Count} versão(ões) apagada(s). O espaço é liberado na próxima limpeza do servidor.");
        if (wholeGame)
            Console.WriteLine("Se o agente estiver rodando, reinicie-o para ele aplicar a nova lista de ignorados.");
        return 0;
    }

    public static async Task<int> Snapshots(Args cli, CancellationToken ct)
    {
        var (config, manifest) = await LoadAsync(ct);
        if (cli.Positional.FirstOrDefault() is not { } query || ResolveGame(manifest, query) is not { } def)
            return Usage("savevault snapshots <jogo>");
        using var server = new ServerClient(config);
        var snapshots = await server.ListSnapshotsAsync(def.Key, ct);
        Console.WriteLine(def.Name);
        foreach (var s in snapshots)
            Console.WriteLine($"  {s.Id}   {s.CreatedAt.LocalDateTime:g}   {s.Machine,-15} {s.FileCount,4} arquivo(s)  {Format.Bytes(s.TotalSize)}");
        if (snapshots.Count == 0)
            Console.WriteLine("  (nenhum snapshot)");
        return 0;
    }

    public static async Task<int> Restore(Args cli, CancellationToken ct)
    {
        var (config, manifest) = await LoadAsync(ct);
        if (cli.Positional.FirstOrDefault() is not { } query || ResolveGame(manifest, query) is not { } def)
            return Usage("savevault restore <jogo> [--snapshot ID] [--no-backup] [--yes]");

        var install = StoreLocator.FindInstalled(manifest, config).FirstOrDefault(i => i.Def.Name == def.Name);
        var game = new SaveScanner(manifest, config).Scan(def, install);
        var snapshotId = cli.Option("snapshot") ?? "latest";
        var backupFirst = !cli.Flag("no-backup");

        using var server = new ServerClient(config);
        var snapshot = await server.GetSnapshotAsync(def.Key, snapshotId, ct);
        if (snapshot is null)
        {
            Console.Error.WriteLine($"Nenhum snapshot \"{snapshotId}\" de {def.Name} no servidor.");
            return 1;
        }

        Console.WriteLine($"{def.Name}: restaurar snapshot {snapshot.Id} de {snapshot.CreatedAt.LocalDateTime:g} ({snapshot.Machine}, {snapshot.Files.Count} arquivo(s), {Format.Bytes(snapshot.Files.Sum(f => f.Size))}).");
        if (game.HasLocalSave)
            Console.WriteLine(backupFirst
                ? $"O save atual ({game.Items.Count} arquivo(s)) será enviado ao servidor antes, então pode ser recuperado depois."
                : "ATENÇÃO: o save atual será sobrescrito sem backup.");
        if (install is null && snapshot.Files.Any(f => f.Path.StartsWith("<base>") || f.Path.StartsWith("<root>")))
            Console.WriteLine("Aviso: o jogo não foi encontrado instalado; arquivos que ficam na pasta do jogo serão pulados.");

        if (!cli.Flag("yes") && !Confirm("Continuar?"))
            return 1;

        var sync = new SyncService(server, config, LocalState.Load());
        var result = await sync.RestoreAsync(game, snapshot.Id, backupFirst, ct);
        Console.WriteLine($"✔ {result.Restored} arquivo(s) restaurado(s).");
        foreach (var skipped in result.Skipped)
            Console.WriteLine($"  pulado: {skipped}");
        return 0;
    }

    public static async Task<int> Manifest(CancellationToken ct)
    {
        var manifest = await ManifestLoader.LoadAsync(ClientConfig.Load(), forceUpdate: true, ct);
        Console.WriteLine($"Manifesto atualizado: {manifest.Games.Count} jogos com saves conhecidos no Windows.");
        return 0;
    }

    public static async Task<int> Agent(CancellationToken ct)
    {
        var config = ClientConfig.Load();
        if (!config.IsServerConfigured)
            throw new InvalidOperationException("Servidor não configurado. Rode: savevault config --server http://IP:5780 --key SUA_CHAVE");
        Console.WriteLine("Agente rodando. Ctrl+C para sair.");
        await new AgentService(config, new ConsoleNotifier()).RunAsync(ct);
        return 0;
    }

    public static int InstallAgent()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SaveVault.Agent.exe");
        if (!File.Exists(exe))
        {
            Console.Error.WriteLine($"Não encontrei {exe}. Publique o agente na mesma pasta do savevault.exe (veja o README).");
            return 1;
        }
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            key.SetValue(RunValue, $"\"{exe}\"");
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        Console.WriteLine("Agente instalado: vai iniciar sozinho quando você entrar no Windows (e já foi iniciado agora).");
        return 0;
    }

    public static int UninstallAgent()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            key?.DeleteValue(RunValue, throwOnMissingValue: false);
        foreach (var p in Process.GetProcessesByName("SaveVault.Agent"))
            using (p) p.Kill();
        Console.WriteLine("Agente removido da inicialização e encerrado.");
        return 0;
    }

    private static async Task<(ClientConfig, GameManifest)> LoadAsync(CancellationToken ct)
    {
        var config = ClientConfig.Load();
        var manifest = await ManifestLoader.LoadAsync(config, ct: ct);
        return (config, manifest);
    }

    private static GameDef? ResolveGame(GameManifest manifest, string query)
    {
        var matches = manifest.Search(query);
        if (matches.Count == 1)
            return matches[0];
        if (matches.Count == 0)
        {
            Console.Error.WriteLine($"Nenhum jogo no manifesto parecido com \"{query}\".");
            return null;
        }
        Console.Error.WriteLine($"\"{query}\" é ambíguo. Use o nome completo entre aspas:");
        foreach (var m in matches)
            Console.Error.WriteLine($"  {m.Name}");
        return null;
    }

    private static bool Confirm(string question)
    {
        Console.Write($"{question} [s/N] ");
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        return answer is "s" or "sim" or "y" or "yes";
    }

    private static int Usage(string usage)
    {
        Console.Error.WriteLine($"Uso: {usage}");
        return 2;
    }

    private sealed class ConsoleNotifier : IAgentNotifier
    {
        public void Notify(string title, string message, bool isError = false)
        {
            if (isError) Log.Warn($"[{title}] {message}");
            else Log.Info($"[{title}] {message}");
        }

        public void Status(string text) => Log.Debug($"status: {text}");
    }
}

static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var i = 0;
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{value:0.#} {units[i]}";
    }
}

/// <summary>Parser simples: comando, posicionais, --flag e --opcao valor.</summary>
sealed class Args
{
    private static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
        { "all", "force", "files", "yes", "no-backup", "verbose", "v" };
    private readonly Dictionary<string, string> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

    public Args(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (Command is null && !a.StartsWith("--"))
            {
                Command = a.ToLowerInvariant();
            }
            else if (a.StartsWith('-') && a.Length > 1)
            {
                var name = a.TrimStart('-');
                var eq = name.IndexOf('=');
                if (eq > 0) _options[name[..eq]] = name[(eq + 1)..];
                else if (KnownFlags.Contains(name) || i + 1 >= args.Length) _flags.Add(name);
                else _options[name] = args[++i];
            }
            else
            {
                Positional.Add(a);
            }
        }
    }

    public string? Command { get; }
    public List<string> Positional { get; } = [];
    public bool Flag(string name) => _flags.Contains(name);
    public string? Option(string name) => _options.GetValueOrDefault(name);
}
