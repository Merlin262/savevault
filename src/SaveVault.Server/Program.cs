using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SaveVault.Contracts;
using SaveVault.Server.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSystemd();
// Porta padrão 5780 em todas as interfaces (o servidor fica na rede de casa), a menos que
// ASPNETCORE_URLS / --urls digam outra coisa.
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://0.0.0.0:5780");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 4L * 1024 * 1024 * 1024);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = Protocol.Json.PropertyNamingPolicy;
    o.SerializerOptions.DefaultIgnoreCondition = Protocol.Json.DefaultIgnoreCondition;
});

var section = builder.Configuration.GetSection("SaveVault");
var apiKey = section["ApiKey"];
if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length < 16)
{
    Console.Error.WriteLine("""
        ERRO: defina uma chave de API com pelo menos 16 caracteres.
          - variável de ambiente SaveVault__ApiKey, ou
          - "SaveVault": { "ApiKey": "..." } no appsettings.json
        Sugestão de chave aleatória:
        """ + "\n  " + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)));
    return 1;
}

var dataDir = Path.GetFullPath(section["DataDir"] ?? "data");
var retention = section.GetSection("Retention").Get<RetentionPolicy>() ?? new RetentionPolicy();
builder.Services.AddSingleton(new BlobStore(dataDir));
builder.Services.AddSingleton(retention);
builder.Services.AddSingleton(sp => new SnapshotStore(dataDir, sp.GetRequiredService<BlobStore>(), retention, sp.GetRequiredService<ILogger<SnapshotStore>>()));
builder.Services.AddHostedService<GarbageCollector>();

var app = builder.Build();
app.Logger.LogInformation("Dados em {DataDir}. Retenção: últimos {Last}, {Daily} diários, {Weekly} semanais, {Monthly} mensais.",
    dataDir, retention.KeepLast, retention.KeepDaily, retention.KeepWeekly, retention.KeepMonthly);

// ---------- Autenticação por chave (tudo em /api) ----------
var expectedKey = Encoding.UTF8.GetBytes(apiKey);
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api"))
    {
        var provided = Encoding.UTF8.GetBytes(ctx.Request.Headers[Protocol.ApiKeyHeader].ToString());
        if (!CryptographicOperations.FixedTimeEquals(provided, expectedKey))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

var api = app.MapGroup("/api");

api.MapGet("/stats", (SnapshotStore store) => store.Stats());

// ---------- Blobs ----------
api.MapPost("/blobs/missing", (List<string> hashes, BlobStore blobs) =>
{
    if (hashes.Count > 100_000 || hashes.Any(h => !Protocol.IsValidHash(h)))
        return Results.BadRequest("Lista de hashes inválida.");
    return Results.Ok(hashes.Distinct().Where(h => !blobs.Exists(h)).ToList());
});

api.MapPut("/blobs/{hash}", async (string hash, HttpRequest request, BlobStore blobs, CancellationToken ct) =>
{
    if (!Protocol.IsValidHash(hash))
        return Results.BadRequest("Hash inválido.");
    if (blobs.Exists(hash))
        return Results.Ok();
    try
    {
        await blobs.PutAsync(hash, request.Body, ct);
        return Results.Created();
    }
    catch (BlobValidationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

api.MapGet("/blobs/{hash}", (string hash, BlobStore blobs) =>
    Protocol.IsValidHash(hash) && blobs.Exists(hash)
        ? Results.Stream(blobs.OpenRead(hash), "application/octet-stream")
        : Results.NotFound());

// ---------- Snapshots ----------
api.MapPost("/snapshots", async (CreateSnapshotRequest request, SnapshotStore store, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await store.CreateAsync(request, ct));
    }
    catch (MissingBlobsException ex)
    {
        return Results.Conflict(new { error = ex.Message, missing = ex.Missing });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

api.MapGet("/games", (SnapshotStore store) => store.ListGames());

api.MapGet("/games/{key}/snapshots", (string key, SnapshotStore store) =>
    Protocol.IsValidGameKey(key) ? Results.Ok(store.ListSnapshots(key)) : Results.BadRequest());

api.MapGet("/games/{key}/snapshots/{id}", (string key, string id, SnapshotStore store) =>
    store.GetSnapshot(key, id) is { } s ? Results.Ok(s) : Results.NotFound());

api.MapDelete("/games/{key}/snapshots/{id}", async (string key, string id, SnapshotStore store, CancellationToken ct) =>
    await store.DeleteAsync(key, id, ct) ? Results.NoContent() : Results.NotFound());

// Download de um snapshot como .zip (para abrir de qualquer lugar, sem o cliente).
api.MapGet("/games/{key}/snapshots/{id}/zip", async (string key, string id, SnapshotStore store, BlobStore blobs, CancellationToken ct) =>
{
    if (store.GetSnapshot(key, id) is not { } snapshot)
        return Results.NotFound();

    var temp = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
    await using (var zip = await ZipArchive.CreateAsync(temp, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct))
    {
        foreach (var file in snapshot.Files)
        {
            var entry = zip.CreateEntry(ZipEntryName(file.Path), CompressionLevel.Optimal);
            if (file.Modified.Year >= 1980)
                entry.LastWriteTime = file.Modified;
            await using var output = await entry.OpenAsync(ct);
            await using var blob = blobs.OpenRead(file.Hash);
            await using var brotli = new BrotliStream(blob, CompressionMode.Decompress);
            await brotli.CopyToAsync(output, ct);
        }
    }
    temp.Position = 0;
    return Results.File(temp, "application/zip", $"{SafeFileName(snapshot.Game)}-{snapshot.Id}.zip");
});

await app.RunAsync();
return 0;

static string ZipEntryName(string portablePath)
{
    // "<winAppData>/Jogo/a.sav" → "winAppData/Jogo/a.sav"; "C:/Jogos/x" → "C/Jogos/x"; registro vira .json
    var name = portablePath.Replace("<", "").Replace(">", "").Replace(":", "");
    if (portablePath.StartsWith("<registry>", StringComparison.Ordinal))
        name += ".json";
    return string.Join('/', name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p is not ("." or "..")));
}

static string SafeFileName(string name)
{
    var invalid = Path.GetInvalidFileNameChars().Concat([':', '/', '\\', '"']).ToHashSet();
    var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
    return clean.Length == 0 ? "save" : clean;
}

public partial class Program;
