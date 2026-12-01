using SaveVault.Contracts;
using SaveVault.Core.Paths;
using SaveVault.Core.Scanning;

namespace SaveVault.Core.Sync;

public enum BackupStatus { Created, Unchanged, Skipped, Failed }

public sealed record BackupResult(
    string Game, BackupStatus Status, string? SnapshotId = null, int Files = 0,
    int UploadedBlobs = 0, long UploadedBytes = 0, string? Message = null);

public sealed record RestoreResult(string Game, string SnapshotId, int Restored, List<string> Skipped);

/// <summary>Envia e restaura saves. Só os blobs que o servidor ainda não tem são enviados.</summary>
public sealed class SyncService(ServerClient server, ClientConfig config, LocalState state)
{
    private const FileShare ReadShare = FileShare.ReadWrite | FileShare.Delete;

    public async Task<BackupResult> BackupAsync(DetectedGame game, bool force = false, CancellationToken ct = default)
    {
        if (!game.HasLocalSave)
            return new BackupResult(game.Name, BackupStatus.Skipped, Message: "nenhum save local");
        if (game.TotalSize > (long)config.MaxGameSizeMb * 1024 * 1024)
            return new BackupResult(game.Name, BackupStatus.Skipped,
                Message: $"save tem {game.TotalSize / 1024 / 1024} MB (limite MaxGameSizeMb = {config.MaxGameSizeMb})");

        var gameState = state.For(game.Key, game.Name);

        // 1) Hash (reaproveitando o hash anterior quando tamanho e data não mudaram).
        var entries = new List<(SaveItem Item, string Hash)>(game.Items.Count);
        foreach (var item in game.Items)
        {
            ct.ThrowIfCancellationRequested();
            string hash;
            if (item.IsRegistry)
                hash = Protocol.Sha256Hex(item.Content);
            else if (gameState.Files.TryGetValue(item.PortablePath, out var fp) && fp.Size == item.Size && fp.ModifiedTicks == item.ModifiedUtc.Ticks)
                hash = fp.Hash;
            else
            {
                try
                {
                    await using var stream = new FileStream(item.FullPath!, FileMode.Open, FileAccess.Read, ReadShare);
                    hash = Protocol.Sha256Hex(stream);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new BackupResult(game.Name, BackupStatus.Skipped, Message: $"arquivo em uso ou inacessível: {item.FullPath} ({ex.Message})");
                }
            }
            entries.Add((item, hash));
        }

        var unchanged = gameState.LastSnapshotId is not null
            && gameState.Files.Count == entries.Count
            && entries.All(e => gameState.Files.TryGetValue(e.Item.PortablePath, out var fp) && fp.Hash == e.Hash);
        if (unchanged && !force)
            return new BackupResult(game.Name, BackupStatus.Unchanged, gameState.LastSnapshotId, entries.Count);

        try
        {
            // 2) Envia só o que falta no servidor.
            var missing = await server.GetMissingBlobsAsync(entries.Select(e => e.Hash), ct);
            var uploaded = 0;
            long uploadedBytes = 0;
            foreach (var (item, hash) in entries.DistinctBy(e => e.Hash).Where(e => missing.Contains(e.Hash)))
            {
                await server.UploadBlobAsync(hash, () => item.IsRegistry
                    ? new MemoryStream(item.Content!, writable: false)
                    : new FileStream(item.FullPath!, FileMode.Open, FileAccess.Read, ReadShare), ct);
                uploaded++;
                uploadedBytes += item.Size;
            }

            // 3) Registra o snapshot.
            var request = new CreateSnapshotRequest(game.Name, config.MachineName, entries
                .Select(e => new SnapshotFile(e.Item.PortablePath, e.Hash, e.Item.Size, new DateTimeOffset(e.Item.ModifiedUtc, TimeSpan.Zero)))
                .ToList());
            var response = await server.CreateSnapshotAsync(request, ct);

            gameState.LastSnapshotId = response.Id;
            gameState.LastSyncUtc = DateTime.UtcNow;
            gameState.Files = entries.ToDictionary(
                e => e.Item.PortablePath,
                e => new LocalState.FileFingerprint(e.Item.Size, e.Item.ModifiedUtc.Ticks, e.Hash),
                StringComparer.Ordinal);
            state.Save();

            return new BackupResult(game.Name, response.Created ? BackupStatus.Created : BackupStatus.Unchanged,
                response.Id, entries.Count, uploaded, uploadedBytes);
        }
        catch (Exception ex) when (ex is ServerException or HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new BackupResult(game.Name, BackupStatus.Failed, Message: ex.Message);
        }
    }

    /// <summary>
    /// Restaura um snapshot sobre o save local. Com <paramref name="backupFirst"/>, o save atual é enviado antes
    /// (vira um snapshot no histórico), então nada se perde.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(DetectedGame game, string snapshotId = "latest", bool backupFirst = true, CancellationToken ct = default)
    {
        var snapshot = await server.GetSnapshotAsync(game.Key, snapshotId, ct)
            ?? throw new ServerException($"Nenhum snapshot \"{snapshotId}\" de {game.Name} no servidor.");

        if (backupFirst && game.HasLocalSave)
        {
            var safety = await BackupAsync(game, ct: ct);
            if (safety.Status is BackupStatus.Failed or BackupStatus.Skipped)
                throw new InvalidOperationException($"Não consegui guardar o save atual antes de restaurar ({safety.Message}). Use --no-backup para forçar.");
        }

        var skipped = new List<string>();
        var restored = new Dictionary<string, LocalState.FileFingerprint>(StringComparer.Ordinal);
        var cache = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var file in snapshot.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!cache.TryGetValue(file.Hash, out var data))
                cache[file.Hash] = data = await server.DownloadBlobAsync(file.Hash, ct);

            if (file.Path.StartsWith(PathMapper.RegistryToken + "/", StringComparison.Ordinal))
            {
                var subKey = file.Path[(PathMapper.RegistryToken.Length + 1)..].Replace('/', '\\');
                RegistryCapture.Restore(subKey, data);
                restored[file.Path] = new(file.Size, DateTime.UnixEpoch.Ticks, file.Hash);
                continue;
            }

            if (game.Mapper.ToLocal(file.Path) is not { } local)
            {
                skipped.Add(file.Path);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            var temp = local + ".savevault-tmp";
            await File.WriteAllBytesAsync(temp, data, ct);
            File.SetLastWriteTimeUtc(temp, file.Modified.UtcDateTime);
            File.Move(temp, local, overwrite: true);
            restored[file.Path] = new(file.Size, file.Modified.UtcDateTime.Ticks, file.Hash);
        }

        var gameState = state.For(game.Key, game.Name);
        gameState.Files = restored;
        gameState.LastSnapshotId = skipped.Count == 0 ? snapshot.Id : null;
        gameState.LastSyncUtc = DateTime.UtcNow;
        state.Save();

        if (skipped.Count > 0)
            Log.Warn($"{game.Name}: {skipped.Count} arquivo(s) não restaurado(s) — o jogo precisa estar instalado para caminhos com <base>/<root>.");
        return new RestoreResult(game.Name, snapshot.Id, restored.Count, skipped);
    }
}
