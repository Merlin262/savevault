using System.Globalization;
using System.Text.Json;
using SaveVault.Contracts;

namespace SaveVault.Server.Storage;

public sealed class MissingBlobsException(IReadOnlyList<string> missing)
    : Exception($"{missing.Count} blob(s) ainda não enviados.")
{
    public IReadOnlyList<string> Missing { get; } = missing;
}

/// <summary>
/// Snapshots em JSON: games/&lt;chave&gt;/game.json e games/&lt;chave&gt;/snapshots/&lt;id&gt;.json.
/// Um snapshot só lista caminhos e hashes; o conteúdo fica no <see cref="BlobStore"/>.
/// </summary>
public sealed class SnapshotStore(string dataDir, BlobStore blobs, RetentionPolicy retention, ILogger<SnapshotStore> logger)
{
    /// <summary>Blobs recém-enviados ainda sem snapshot não são apagados pela limpeza durante esse tempo.</summary>
    private static readonly TimeSpan GcGracePeriod = TimeSpan.FromHours(1);

    private readonly string _gamesDir = Directory.CreateDirectory(Path.Combine(dataDir, "games")).FullName;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TimeProvider _clock = TimeProvider.System;

    private sealed record GameFile(string Name);

    public async Task<CreateSnapshotResponse> CreateAsync(CreateSnapshotRequest request, CancellationToken ct)
    {
        Validate(request);
        var missing = request.Files.Select(f => f.Hash).Distinct().Where(h => !blobs.Exists(h)).ToList();
        if (missing.Count > 0)
            throw new MissingBlobsException(missing);

        var key = Protocol.GameKey(request.Game);
        await _writeLock.WaitAsync(ct);
        try
        {
            var latest = GetSnapshot(key, "latest");
            if (latest is not null && SameContent(latest.Files, request.Files))
                return new CreateSnapshotResponse(latest.Id, Created: false);

            var gameDir = Path.Combine(_gamesDir, key);
            var snapshotsDir = Directory.CreateDirectory(Path.Combine(gameDir, "snapshots")).FullName;
            await WriteJsonAsync(Path.Combine(gameDir, "game.json"), new GameFile(request.Game.Trim()), ct);

            var now = _clock.GetUtcNow();
            var id = now.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            for (var n = 1; File.Exists(Path.Combine(snapshotsDir, id + ".json")); n++)
                id = $"{now.UtcDateTime:yyyyMMdd-HHmmss-fff}-{n}";

            var files = request.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
            var snapshot = new Snapshot(id, request.Game.Trim(), request.Machine, now, files);
            await WriteJsonAsync(Path.Combine(snapshotsDir, id + ".json"), snapshot, ct);
            logger.LogInformation("Snapshot {Id} de {Game} ({Files} arquivos, {Bytes} bytes) vindo de {Machine}",
                id, snapshot.Game, files.Count, files.Sum(f => f.Size), request.Machine);

            if (ApplyRetention(key) > 0)
                CollectGarbage();
            return new CreateSnapshotResponse(id, Created: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public List<GameSummary> ListGames()
    {
        var result = new List<GameSummary>();
        foreach (var dir in Directory.EnumerateDirectories(_gamesDir))
        {
            var key = Path.GetFileName(dir);
            if (!Protocol.IsValidGameKey(key) || ReadJson<GameFile>(Path.Combine(dir, "game.json")) is not { } game)
                continue;
            var snapshots = ListSnapshots(key);
            if (snapshots.Count > 0)
                result.Add(new GameSummary(key, game.Name, snapshots.Count, snapshots[0]));
        }
        return result.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Snapshots de um jogo, do mais recente para o mais antigo.</summary>
    public List<SnapshotInfo> ListSnapshots(string key) =>
        LoadAll(key).Select(s => s.ToInfo()).ToList();

    /// <param name="id">Id ou "latest".</param>
    public Snapshot? GetSnapshot(string key, string id)
    {
        if (!Protocol.IsValidGameKey(key))
            return null;
        if (id == "latest")
        {
            var dir = Path.Combine(_gamesDir, key, "snapshots");
            if (!Directory.Exists(dir)) return null;
            var newest = Directory.EnumerateFiles(dir, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(Protocol.IsValidSnapshotId)
                .Max(StringComparer.Ordinal);
            return newest is null ? null : GetSnapshot(key, newest);
        }
        return Protocol.IsValidSnapshotId(id)
            ? ReadJson<Snapshot>(Path.Combine(_gamesDir, key, "snapshots", id + ".json"))
            : null;
    }

    public async Task<bool> DeleteAsync(string key, string id, CancellationToken ct)
    {
        if (!Protocol.IsValidGameKey(key) || !Protocol.IsValidSnapshotId(id))
            return false;
        await _writeLock.WaitAsync(ct);
        try
        {
            var path = Path.Combine(_gamesDir, key, "snapshots", id + ".json");
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            logger.LogInformation("Snapshot {Id} apagado manualmente", id);
            CollectGarbage();
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public StorageStats Stats()
    {
        var games = 0;
        var snapshots = 0;
        long logical = 0;
        foreach (var dir in Directory.EnumerateDirectories(_gamesDir))
        {
            var all = LoadAll(Path.GetFileName(dir));
            if (all.Count == 0) continue;
            games++;
            snapshots += all.Count;
            logical += all.Sum(s => s.Files.Sum(f => f.Size));
        }
        var blobList = blobs.Enumerate().ToList();
        return new StorageStats(games, snapshots, blobList.Count, blobList.Sum(b => b.Info.Length), logical);
    }

    /// <summary>Remove blobs que nenhum snapshot referencia mais.</summary>
    public async Task<int> CollectGarbageAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try { return CollectGarbage(); }
        finally { _writeLock.Release(); }
    }

    private int CollectGarbage()
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in Directory.EnumerateDirectories(_gamesDir))
            foreach (var snapshot in LoadAll(Path.GetFileName(dir)))
                foreach (var file in snapshot.Files)
                    referenced.Add(file.Hash);

        var cutoff = _clock.GetUtcNow() - GcGracePeriod;
        var removed = 0;
        long freed = 0;
        foreach (var (hash, info) in blobs.Enumerate().ToList())
        {
            if (referenced.Contains(hash) || info.LastWriteTimeUtc > cutoff.UtcDateTime)
                continue;
            freed += info.Length;
            blobs.Delete(hash);
            removed++;
        }
        if (removed > 0)
            logger.LogInformation("Limpeza: {Count} blob(s) órfão(s) removido(s), {Bytes} bytes liberados", removed, freed);
        return removed;
    }

    private int ApplyRetention(string key)
    {
        var all = LoadAll(key);
        var keep = Retention.SelectToKeep(all.Select(s => (s.Id, s.CreatedAt)), retention);
        var deleted = 0;
        foreach (var snapshot in all.Where(s => !keep.Contains(s.Id)))
        {
            File.Delete(Path.Combine(_gamesDir, key, "snapshots", snapshot.Id + ".json"));
            deleted++;
        }
        if (deleted > 0)
            logger.LogInformation("Retenção: {Count} snapshot(s) antigo(s) de {Game} removido(s)", deleted, all[0].Game);
        return deleted;
    }

    private List<Snapshot> LoadAll(string key)
    {
        var dir = Path.Combine(_gamesDir, key, "snapshots");
        if (!Protocol.IsValidGameKey(key) || !Directory.Exists(dir))
            return [];
        return Directory.EnumerateFiles(dir, "*.json")
            .Where(f => Protocol.IsValidSnapshotId(Path.GetFileNameWithoutExtension(f)))
            .Select(ReadJson<Snapshot>)
            .OfType<Snapshot>()
            .OrderByDescending(s => s.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static bool SameContent(List<SnapshotFile> a, List<SnapshotFile> b) =>
        a.Count == b.Count
        && a.Select(f => (f.Path, f.Hash)).OrderBy(x => x.Path, StringComparer.Ordinal)
            .SequenceEqual(b.Select(f => (f.Path, f.Hash)).OrderBy(x => x.Path, StringComparer.Ordinal));

    private static void Validate(CreateSnapshotRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Game) || request.Game.Length > 300)
            throw new ArgumentException("Nome do jogo inválido.");
        if (request.Files is null || request.Files.Count == 0)
            throw new ArgumentException("Snapshot sem arquivos.");
        if (request.Files.Count > 100_000)
            throw new ArgumentException("Arquivos demais em um snapshot.");
        foreach (var file in request.Files)
        {
            if (!Protocol.IsValidHash(file.Hash))
                throw new ArgumentException($"Hash inválido: {file.Hash}");
            if (string.IsNullOrWhiteSpace(file.Path) || file.Path.Length > 2048 || file.Path.Contains('\0'))
                throw new ArgumentException($"Caminho inválido: {file.Path}");
            if (file.Size < 0)
                throw new ArgumentException($"Tamanho inválido: {file.Path}");
        }
        if (request.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Files.Count)
            throw new ArgumentException("Caminhos duplicados no snapshot.");
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Protocol.Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var temp = path + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, value, Protocol.Json, ct);
        File.Move(temp, path, overwrite: true);
    }
}
