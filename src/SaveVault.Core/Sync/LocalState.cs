using System.Text.Json;
using SaveVault.Contracts;

namespace SaveVault.Core.Sync;

/// <summary>
/// O que já foi enviado de cada jogo a partir desta máquina. Permite pular o hash/upload quando nada mudou
/// (compara tamanho e data de modificação) — por isso a varredura periódica é barata.
/// </summary>
public sealed class LocalState
{
    public Dictionary<string, GameState> Games { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Servidor a que este estado se refere; se mudar, tudo é reenviado.</summary>
    public string? ServerUrl { get; set; }

    public sealed class GameState
    {
        public string Name { get; set; } = "";
        public string? LastSnapshotId { get; set; }
        public DateTime LastSyncUtc { get; set; }
        public Dictionary<string, FileFingerprint> Files { get; set; } = new(StringComparer.Ordinal);

        /// <summary>O jogo estava instalado na última varredura.</summary>
        public bool WasInstalled { get; set; }

        /// <summary>O jogo foi desinstalado depois de ter sido visto instalado: ao reinstalar, o save é restaurado sozinho.</summary>
        public bool PendingAutoRestore { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool NeverSynced => LastSyncUtc == default;
    }

    public sealed record FileFingerprint(long Size, long ModifiedTicks, string Hash);

    private static readonly Lock Gate = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public string FilePath { get; private set; } = AppPaths.StateFile;

    public static LocalState Load(string? path = null)
    {
        path ??= AppPaths.StateFile;
        lock (Gate)
        {
            var state = new LocalState();
            try
            {
                if (File.Exists(path))
                    state = JsonSerializer.Deserialize<LocalState>(File.ReadAllText(path), Protocol.Json) ?? new();
            }
            catch (JsonException ex)
            {
                Log.Warn($"Estado local corrompido, recomeçando do zero: {ex.Message}");
            }
            state.Games = new Dictionary<string, GameState>(state.Games, StringComparer.Ordinal);
            state.FilePath = path;
            return state;
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Protocol.Json));
            File.Move(temp, FilePath, overwrite: true);
        }
    }

    /// <summary>
    /// Esquece o que "já foi enviado" quando o servidor não tem mais o jogo (servidor trocado, apagado ou
    /// restaurado de backup). Assim o próximo backup reenvia em vez de achar que está tudo em dia.
    /// </summary>
    public bool ReconcileWith(string serverUrl, IReadOnlySet<string> serverGameKeys)
    {
        var changed = false;
        lock (Gate)
        {
            var sameServer = string.Equals(ServerUrl, serverUrl, StringComparison.OrdinalIgnoreCase);
            foreach (var (key, game) in Games)
            {
                if (game.LastSnapshotId is not null && (!sameServer || !serverGameKeys.Contains(key)))
                {
                    game.LastSnapshotId = null;
                    game.Files.Clear();
                    changed = true;
                }
            }
            if (!sameServer)
            {
                ServerUrl = serverUrl;
                changed = true;
            }
        }
        if (changed)
            Save();
        return changed;
    }

    /// <summary>Esquece tudo o que esta máquina sabe sobre um jogo (usado ao apagá-lo do servidor).</summary>
    public void Forget(string key)
    {
        bool removed;
        lock (Gate)
            removed = Games.Remove(key);
        if (removed)
            Save();
    }

    public GameState For(string key, string name)
    {
        lock (Gate)
        {
            if (!Games.TryGetValue(key, out var state))
                Games[key] = state = new GameState { Name = name };
            return state;
        }
    }
}
