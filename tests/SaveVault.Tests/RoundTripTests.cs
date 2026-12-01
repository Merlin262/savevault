using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using SaveVault.Contracts;
using SaveVault.Core;
using SaveVault.Core.Manifest;
using SaveVault.Core.Scanning;
using SaveVault.Core.Stores;
using SaveVault.Core.Sync;

namespace SaveVault.Tests;

/// <summary>Servidor real (em memória) + cliente real: backup, deduplicação, restauração e histórico.</summary>
public sealed class RoundTripTests : IDisposable
{
    private const string ApiKey = "chave-de-teste-1234567890";
    private readonly TempDir _tmp = new();
    private readonly WebApplicationFactory<Program> _factory;

    public RoundTripTests()
    {
        Log.FilePath = Path.Combine(_tmp.Root, "test.log");
        Environment.SetEnvironmentVariable("SaveVault__ApiKey", ApiKey);
        Environment.SetEnvironmentVariable("SaveVault__DataDir", Path.Combine(_tmp.Root, "server-data"));
        _factory = new WebApplicationFactory<Program>();
    }

    private (SyncService Sync, ServerClient Server, LocalState State) Client(string stateName = "state.json", string key = ApiKey)
    {
        var config = new ClientConfig { ServerUrl = "http://localhost", ApiKey = key, MachineName = "PC-TESTE" };
        var server = new ServerClient(config, _factory.Server.CreateHandler());
        var state = LocalState.Load(Path.Combine(_tmp.Root, stateName));
        return (new SyncService(server, config, state), server, state);
    }

    private static GameDef Game() => new()
    {
        Name = "Jogo de Teste: Edição ™",
        InstallDirs = ["JogoTeste"],
        Files =
        [
            new PathRule("<winAppData>/Estudio/JogoTeste/*.sav", true, false, []),
            new PathRule("<base>/Saves", true, false, []),
        ],
    };

    private DetectedGame Scan(GameDef def, string? installDir) =>
        new SaveScanner(new GameManifest([def]), new ClientConfig { IncludeRegistry = false }, _tmp.Folders)
            .Scan(def, installDir is null ? null : new InstalledGame(def, Store.Other, installDir, null));

    [Fact]
    public async Task BackupDeduplicatesAndRestoreBringsSavesBack()
    {
        var def = Game();
        var install = Path.Combine(_tmp.Root, "Jogos", "JogoTeste");
        var appDataSave = Path.Combine(_tmp.Folders.AppData, "Estudio", "JogoTeste", "slot1.sav");
        var baseSave = Path.Combine(install, "Saves", "world", "level.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(appDataSave)!);
        Directory.CreateDirectory(Path.GetDirectoryName(baseSave)!);
        await File.WriteAllTextAsync(appDataSave, "progresso v1");
        await File.WriteAllBytesAsync(baseSave, Enumerable.Repeat((byte)42, 200_000).ToArray());

        var (sync, server, _) = Client();

        // 1º backup: envia os dois arquivos.
        var first = await sync.BackupAsync(Scan(def, install));
        Assert.Equal(BackupStatus.Created, first.Status);
        Assert.Equal(2, first.UploadedBlobs);

        // Nada mudou: nem chega a chamar o servidor.
        var same = await sync.BackupAsync(Scan(def, install));
        Assert.Equal(BackupStatus.Unchanged, same.Status);

        // Muda um arquivo: só ele é enviado.
        await File.WriteAllTextAsync(appDataSave, "progresso v2");
        var second = await sync.BackupAsync(Scan(def, install));
        Assert.Equal(BackupStatus.Created, second.Status);
        Assert.Equal(1, second.UploadedBlobs);

        // Compressão: 200 KB repetidos ocupam quase nada no servidor.
        var stats = await server.GetStatsAsync();
        Assert.Equal(3, stats.Blobs);
        Assert.True(stats.StoredBytes < 2_000, $"armazenado {stats.StoredBytes} bytes");

        // "Apaga o jogo": some tudo do PC.
        Directory.Delete(install, recursive: true);
        File.Delete(appDataSave);

        // "Reinstala" em outro lugar, a partir de outra máquina (estado local vazio).
        var newInstall = Path.Combine(_tmp.Root, "OutroDisco", "JogoTeste");
        Directory.CreateDirectory(newInstall);
        var (otherPc, _, _) = Client("state-outro-pc.json");
        var restored = await otherPc.RestoreAsync(Scan(def, newInstall));
        Assert.Equal(2, restored.Restored);
        Assert.Empty(restored.Skipped);
        Assert.Equal("progresso v2", await File.ReadAllTextAsync(appDataSave));
        Assert.Equal(200_000, new FileInfo(Path.Combine(newInstall, "Saves", "world", "level.dat")).Length);

        // Depois de restaurar, o próximo backup não reenvia nada.
        Assert.Equal(BackupStatus.Unchanged, (await otherPc.BackupAsync(Scan(def, newInstall))).Status);

        // Histórico: dá pra voltar para a v1.
        var snapshots = await server.ListSnapshotsAsync(def.Key);
        Assert.Equal(2, snapshots.Count);
        await otherPc.RestoreAsync(Scan(def, newInstall), snapshots[^1].Id, backupFirst: false);
        Assert.Equal("progresso v1", await File.ReadAllTextAsync(appDataSave));

        var games = await server.ListGamesAsync();
        Assert.Equal(def.Name, Assert.Single(games).Name);
    }

    [Fact]
    public async Task RestoreWithoutInstallSkipsFilesInGameFolder()
    {
        var def = Game();
        var install = Path.Combine(_tmp.Root, "Jogos", "JogoTeste");
        _tmp.Write(Path.Combine(install, "Saves", "a.sav"), "na pasta do jogo");
        _tmp.Write(Path.Combine(_tmp.Folders.AppData, "Estudio", "JogoTeste", "b.sav"), "no appdata");

        var (sync, _, _) = Client();
        await sync.BackupAsync(Scan(def, install));

        var result = await sync.RestoreAsync(Scan(def, installDir: null), backupFirst: false);
        Assert.Equal(1, result.Restored);
        Assert.Equal(["<base>/Saves/a.sav"], result.Skipped);
    }

    [Fact]
    public async Task ServerRejectsBadKeyAndCorruptBlobs()
    {
        var (_, wrongKey, _) = Client(key: "chave-errada-000000000");
        var ex = await Assert.ThrowsAsync<ServerException>(() => wrongKey.ListGamesAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);

        var (_, server, _) = Client();
        var fakeHash = Protocol.Sha256Hex("conteudo real"u8);
        var upload = await Assert.ThrowsAsync<ServerException>(() =>
            server.UploadBlobAsync(fakeHash, () => new MemoryStream("conteudo adulterado"u8.ToArray())));
        Assert.Equal(HttpStatusCode.BadRequest, upload.Status);

        // Snapshot apontando para blob inexistente é recusado.
        var missing = await Assert.ThrowsAsync<ServerException>(() => server.CreateSnapshotAsync(
            new CreateSnapshotRequest("X", "PC", [new SnapshotFile("<winAppData>/x", fakeHash, 1, DateTimeOffset.UtcNow)])));
        Assert.Equal(HttpStatusCode.Conflict, missing.Status);
    }

    public void Dispose()
    {
        _factory.Dispose();
        _tmp.Dispose();
    }
}
