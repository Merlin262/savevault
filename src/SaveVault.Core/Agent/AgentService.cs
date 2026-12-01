using SaveVault.Core.Manifest;
using SaveVault.Core.Scanning;
using SaveVault.Core.Stores;
using SaveVault.Core.Sync;

namespace SaveVault.Core.Agent;

public interface IAgentNotifier
{
    /// <summary>Notificação visível ao usuário (balão da bandeja ou console).</summary>
    void Notify(string title, string message, bool isError = false);

    /// <summary>Linha curta de status (tooltip da bandeja).</summary>
    void Status(string text);
}

/// <summary>
/// Loop do agente:
/// <list type="bullet">
/// <item>a cada 5 s vê quais jogos estão abertos; quando um fecha, faz o backup dele;</item>
/// <item>a cada 1 min procura jogos recém-instalados e, se não tiverem save local, restaura do servidor;</item>
/// <item>a cada <see cref="ClientConfig.ScanIntervalMinutes"/> faz uma varredura completa (pega também jogos sem loja).</item>
/// </list>
/// Tudo roda numa única tarefa, então não há duas operações sobre o mesmo save ao mesmo tempo.
/// </summary>
public sealed class AgentService(ClientConfig config, IAgentNotifier notifier)
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InstallCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BackupDelayAfterExit = TimeSpan.FromSeconds(15);

    private readonly ProcessWatcher _processes = new();
    private readonly Dictionary<string, DateTime> _pendingBackups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoRestoreAttempted = new(StringComparer.Ordinal);
    private HashSet<string> _running = new(StringComparer.Ordinal);
    private List<InstalledGame> _installed = [];
    private volatile bool _fullCycleRequested;
    private bool _serverDownNotified;

    private GameManifest _manifest = null!;
    private SaveScanner _scanner = null!;
    private SyncService _sync = null!;
    private ServerClient _server = null!;
    private LocalState _state = null!;

    public DateTime? LastFullCycle { get; private set; }

    /// <summary>Pede uma varredura completa imediata (menu "Fazer backup agora").</summary>
    public void RequestFullCycle() => _fullCycleRequested = true;

    public async Task RunAsync(CancellationToken ct)
    {
        Log.Info("Agente iniciado.");
        notifier.Status("Carregando manifesto...");
        _manifest = await ManifestLoader.LoadAsync(config, ct: ct);
        _state = LocalState.Load();
        _server = new ServerClient(config);
        _sync = new SyncService(_server, config, _state);
        _scanner = new SaveScanner(_manifest, config);

        var nextFull = DateTime.UtcNow;
        var nextInstallCheck = DateTime.UtcNow + InstallCheckInterval;

        using var timer = new PeriodicTimer(Tick);
        do
        {
            try
            {
                var now = DateTime.UtcNow;
                if (_fullCycleRequested || now >= nextFull)
                {
                    _fullCycleRequested = false;
                    await FullCycleAsync(ct);
                    nextFull = DateTime.UtcNow + TimeSpan.FromMinutes(Math.Max(1, config.ScanIntervalMinutes));
                    nextInstallCheck = DateTime.UtcNow + InstallCheckInterval;
                }
                else if (now >= nextInstallCheck)
                {
                    await InstallCheckAsync(ct);
                    nextInstallCheck = DateTime.UtcNow + InstallCheckInterval;
                }

                await WatchProcessesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error("Erro no ciclo do agente", ex);
            }
        }
        while (await WaitTick(timer, ct));

        _server.Dispose();
        Log.Info("Agente encerrado.");
    }

    private static async Task<bool> WaitTick(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task FullCycleAsync(CancellationToken ct)
    {
        notifier.Status("Procurando saves...");
        try { config.RefreshScanSettings(); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { Log.Warn($"Configuração não relida: {ex.Message}"); }
        // Atualiza o manifesto quando o cache expira (uma vez por dia, por padrão).
        _manifest = await ManifestLoader.LoadAsync(config, ct: ct);
        _scanner = new SaveScanner(_manifest, config);

        _installed = StoreLocator.FindInstalled(_manifest, config);
        _running = _processes.RunningGames(_installed);
        TrackInstalls();

        var games = _scanner.ScanAll(_installed);
        var serverKeys = await ServerGameKeysAsync(ct);
        if (serverKeys is null)
            return;

        int created = 0, failed = 0;
        foreach (var game in games)
        {
            ct.ThrowIfCancellationRequested();
            if (_running.Contains(game.Name))
                continue; // o backup acontece quando o jogo fechar

            if (game.HasLocalSave)
            {
                var result = await _sync.BackupAsync(game, ct: ct);
                Report(result);
                if (result.Status == BackupStatus.Created) created++;
                if (result.Status == BackupStatus.Failed) failed++;
            }
            else
            {
                await MaybeAutoRestoreAsync(game, serverKeys, ct);
            }
        }

        LastFullCycle = DateTime.Now;
        var withSave = games.Count(g => g.HasLocalSave);
        Log.Info($"Varredura completa: {withSave} jogo(s) com save, {created} atualizado(s), {failed} falha(s).");
        notifier.Status($"{withSave} jogos protegidos · última verificação {DateTime.Now:HH:mm}");
    }

    /// <summary>Checagem leve (só lê os arquivos das lojas) para pegar instalações novas rapidamente.</summary>
    private async Task InstallCheckAsync(CancellationToken ct)
    {
        var known = _installed.Select(i => i.Def.Name).ToHashSet(StringComparer.Ordinal);
        _installed = StoreLocator.FindInstalled(_manifest, config);
        TrackInstalls();

        var fresh = _installed.Where(i => !known.Contains(i.Def.Name)).ToList();
        if (fresh.Count == 0)
            return;

        var serverKeys = await ServerGameKeysAsync(ct);
        if (serverKeys is null)
            return;
        foreach (var install in fresh)
        {
            Log.Info($"Jogo instalado detectado: {install.Def.Name}");
            var game = _scanner.Scan(install.Def, install);
            if (!game.HasLocalSave)
                await MaybeAutoRestoreAsync(game, serverKeys, ct);
        }
    }

    private async Task WatchProcessesAsync(CancellationToken ct)
    {
        if (_installed.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var running = _processes.RunningGames(_installed);
        foreach (var started in running.Except(_running))
            Log.Info($"Jogo aberto: {started}");
        foreach (var stopped in _running.Except(running))
        {
            Log.Info($"Jogo fechado: {stopped} — backup em {BackupDelayAfterExit.TotalSeconds:0} s");
            _pendingBackups[stopped] = now + BackupDelayAfterExit;
        }
        _running = running;

        foreach (var (name, due) in _pendingBackups.ToList())
        {
            if (due > now || _running.Contains(name))
                continue;
            _pendingBackups.Remove(name);
            var install = _installed.FirstOrDefault(i => i.Def.Name == name);
            if (install is null)
                continue;
            var game = _scanner.Scan(install.Def, install);
            var result = await _sync.BackupAsync(game, ct: ct);
            Report(result, notifyOnCreate: true);
        }
    }

    private void TrackInstalls()
    {
        var installedNames = _installed.Select(i => i.Def.Name).ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var gameState in _state.Games.Values)
        {
            if (gameState.WasInstalled && !installedNames.Contains(gameState.Name))
            {
                Log.Info($"Jogo desinstalado: {gameState.Name} — o save continua no servidor e volta ao reinstalar.");
                gameState.WasInstalled = false;
                gameState.PendingAutoRestore = true;
                changed = true;
            }
        }
        foreach (var install in _installed)
        {
            var gameState = _state.For(install.Def.Key, install.Def.Name);
            if (!gameState.WasInstalled)
            {
                gameState.WasInstalled = true;
                changed = true;
            }
        }
        if (changed)
            _state.Save();
    }

    /// <summary>
    /// Restaura sozinho só quando é seguro: o jogo está instalado, não tem save local, existe save no servidor e
    /// (a) esta máquina nunca sincronizou esse jogo (PC novo/formatado) ou (b) o jogo foi desinstalado e reinstalado.
    /// Se você apagou o save de propósito sem desinstalar, nada acontece (use "savevault restore").
    /// </summary>
    private async Task MaybeAutoRestoreAsync(DetectedGame game, HashSet<string> serverKeys, CancellationToken ct)
    {
        if (!config.AutoRestore || game.Install is null || game.HasLocalSave || !serverKeys.Contains(game.Key))
            return;
        if (_running.Contains(game.Name) || !_autoRestoreAttempted.Add(game.Key))
            return;

        var gameState = _state.For(game.Key, game.Name);
        if (!gameState.NeverSynced && !gameState.PendingAutoRestore)
            return;

        try
        {
            var result = await _sync.RestoreAsync(game, backupFirst: false, ct: ct);
            gameState.PendingAutoRestore = false;
            _state.Save();
            Log.Info($"Restaurado automaticamente: {game.Name} ({result.Restored} arquivo(s), snapshot {result.SnapshotId}).");
            notifier.Notify("Save restaurado", $"{game.Name}: seu progresso foi trazido do servidor.");
        }
        catch (Exception ex) when (ex is ServerException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Log.Error($"Falha ao restaurar {game.Name}", ex);
            notifier.Notify("Falha ao restaurar", $"{game.Name}: {ex.Message}", isError: true);
        }
    }

    private async Task<HashSet<string>?> ServerGameKeysAsync(CancellationToken ct)
    {
        try
        {
            var games = await _server.ListGamesAsync(ct);
            if (_serverDownNotified)
            {
                _serverDownNotified = false;
                notifier.Notify("Servidor de volta", "Conexão com o servidor de saves restabelecida.");
            }
            var keys = games.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            if (_state.ReconcileWith(config.ServerUrl, keys))
                Log.Info("Estado local reconciliado com o servidor (jogos ausentes no servidor serão reenviados).");
            return keys;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ServerException && !ct.IsCancellationRequested)
        {
            Log.Warn($"Servidor indisponível: {ex.Message}");
            notifier.Status("Servidor indisponível — tentando de novo depois");
            if (!_serverDownNotified)
            {
                _serverDownNotified = true;
                notifier.Notify("Servidor indisponível", ex.Message, isError: true);
            }
            return null;
        }
    }

    private void Report(BackupResult result, bool notifyOnCreate = false)
    {
        switch (result.Status)
        {
            case BackupStatus.Created:
                Log.Info($"Backup: {result.Game} → snapshot {result.SnapshotId} ({result.UploadedBlobs} arquivo(s) novo(s), {result.UploadedBytes / 1024.0:0.#} KB)");
                if (notifyOnCreate)
                    notifier.Notify("Save salvo", $"{result.Game} está guardado no servidor.");
                break;
            case BackupStatus.Unchanged:
                Log.Debug($"Sem mudanças: {result.Game}");
                break;
            case BackupStatus.Skipped:
                Log.Warn($"Pulado: {result.Game} — {result.Message}");
                break;
            case BackupStatus.Failed:
                Log.Error($"Falha no backup de {result.Game}: {result.Message}");
                if (notifyOnCreate)
                    notifier.Notify("Falha no backup", $"{result.Game}: {result.Message}", isError: true);
                break;
        }
    }
}
