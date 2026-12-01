using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using SaveVault.Contracts;

namespace SaveVault.Core.Sync;

public sealed class ServerException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>Cliente da API do servidor SaveVault.</summary>
public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;

    public ServerClient(ClientConfig config, HttpMessageHandler? handler = null)
    {
        if (!config.IsServerConfigured)
            throw new InvalidOperationException("Servidor não configurado. Rode: savevault config --server http://IP:5780 --key SUA_CHAVE");

        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(config.ServerUrl.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromMinutes(30);
        _http.DefaultRequestHeaders.Add(Protocol.ApiKeyHeader, config.ApiKey);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SaveVault/0.1");
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("api/stats", ct);
        await EnsureOk(response);
        return true;
    }

    public async Task<StorageStats> GetStatsAsync(CancellationToken ct = default) =>
        await GetJson<StorageStats>("api/stats", ct) ?? throw new ServerException("Resposta vazia.");

    public async Task<HashSet<string>> GetMissingBlobsAsync(IEnumerable<string> hashes, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("api/blobs/missing", hashes.Distinct().ToList(), Protocol.Json, ct);
        await EnsureOk(response);
        var missing = await response.Content.ReadFromJsonAsync<List<string>>(Protocol.Json, ct) ?? [];
        return missing.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Envia um blob comprimindo em streaming (não carrega o arquivo inteiro na memória).</summary>
    public async Task UploadBlobAsync(string hash, Func<Stream> openSource, CancellationToken ct = default)
    {
        using var content = new BrotliUploadContent(openSource);
        using var response = await _http.PutAsync($"api/blobs/{hash}", content, ct);
        await EnsureOk(response);
    }

    /// <summary>Baixa um blob e devolve o conteúdo já descomprimido, verificando o hash.</summary>
    public async Task<byte[]> DownloadBlobAsync(string hash, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"api/blobs/{hash}", HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureOk(response);
        await using var compressed = await response.Content.ReadAsStreamAsync(ct);
        await using var brotli = new BrotliStream(compressed, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        await brotli.CopyToAsync(buffer, ct);
        var data = buffer.ToArray();
        if (Protocol.Sha256Hex(data) != hash)
            throw new ServerException($"Blob {hash[..12]} corrompido (hash não confere).");
        return data;
    }

    public async Task<CreateSnapshotResponse> CreateSnapshotAsync(CreateSnapshotRequest request, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("api/snapshots", request, Protocol.Json, ct);
        await EnsureOk(response);
        return await response.Content.ReadFromJsonAsync<CreateSnapshotResponse>(Protocol.Json, ct)
            ?? throw new ServerException("Resposta vazia ao criar snapshot.");
    }

    public async Task<List<GameSummary>> ListGamesAsync(CancellationToken ct = default) =>
        await GetJson<List<GameSummary>>("api/games", ct) ?? [];

    public async Task<List<SnapshotInfo>> ListSnapshotsAsync(string gameKey, CancellationToken ct = default) =>
        await GetJson<List<SnapshotInfo>>($"api/games/{gameKey}/snapshots", ct) ?? [];

    /// <param name="id">Id do snapshot ou "latest".</param>
    public Task<Snapshot?> GetSnapshotAsync(string gameKey, string id = "latest", CancellationToken ct = default) =>
        GetJson<Snapshot>($"api/games/{gameKey}/snapshots/{id}", ct);

    public async Task DeleteSnapshotAsync(string gameKey, string id, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"api/games/{gameKey}/snapshots/{id}", ct);
        await EnsureOk(response);
    }

    private async Task<T?> GetJson<T>(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return default;
        await EnsureOk(response);
        return await response.Content.ReadFromJsonAsync<T>(Protocol.Json, ct);
    }

    private static async Task EnsureOk(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;
        var body = await response.Content.ReadAsStringAsync();
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Chave de API recusada pelo servidor.",
            _ => $"Servidor respondeu {(int)response.StatusCode}: {body}",
        };
        throw new ServerException(message, response.StatusCode);
    }

    public void Dispose() => _http.Dispose();

    private sealed class BrotliUploadContent : HttpContent
    {
        private readonly Func<Stream> _open;

        public BrotliUploadContent(Func<Stream> open)
        {
            _open = open;
            Headers.ContentType = new("application/octet-stream");
            Headers.ContentEncoding.Add(Protocol.BlobEncoding);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var source = _open();
            await using var brotli = new BrotliStream(stream, new BrotliCompressionOptions { Quality = 6 }, leaveOpen: true);
            await source.CopyToAsync(brotli);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
