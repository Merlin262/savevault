using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SaveVault.Contracts;

/// <summary>Um arquivo dentro de um snapshot. <see cref="Path"/> está em forma portável (ex.: "&lt;winAppData&gt;/Jogo/save.dat").</summary>
public sealed record SnapshotFile(string Path, string Hash, long Size, DateTimeOffset Modified);

/// <summary>Pedido do cliente para registrar um snapshot cujos blobs já foram enviados.</summary>
public sealed record CreateSnapshotRequest(string Game, string Machine, List<SnapshotFile> Files);

/// <param name="Created">false quando o conteúdo é idêntico ao último snapshot (nada novo foi gravado).</param>
public sealed record CreateSnapshotResponse(string Id, bool Created);

public sealed record Snapshot(string Id, string Game, string Machine, DateTimeOffset CreatedAt, List<SnapshotFile> Files)
{
    public SnapshotInfo ToInfo() => new(Id, Game, Machine, CreatedAt, Files.Count, Files.Sum(f => f.Size));
}

public sealed record SnapshotInfo(string Id, string Game, string Machine, DateTimeOffset CreatedAt, int FileCount, long TotalSize);

public sealed record GameSummary(string Key, string Name, int SnapshotCount, SnapshotInfo? Latest);

public sealed record StorageStats(int Games, int Snapshots, int Blobs, long StoredBytes, long LogicalBytes);

public static class Protocol
{
    public const string ApiKeyHeader = "X-Api-Key";

    /// <summary>Os blobs trafegam e ficam armazenados comprimidos com Brotli; o hash é sempre do conteúdo original.</summary>
    public const string BlobEncoding = "br";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Regex HashRegex = new("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly Regex KeyRegex = new("^[0-9a-f]{32}$", RegexOptions.Compiled);
    private static readonly Regex SnapshotIdRegex = new(@"^\d{8}-\d{6}-\d{3}(-\d{1,3})?$", RegexOptions.Compiled);

    public static bool IsValidHash(string? hash) => hash is not null && HashRegex.IsMatch(hash);
    public static bool IsValidGameKey(string? key) => key is not null && KeyRegex.IsMatch(key);
    public static bool IsValidSnapshotId(string? id) => id is not null && SnapshotIdRegex.IsMatch(id);

    /// <summary>Identificador estável (e seguro para URL/nome de pasta) derivado do nome canônico do jogo no manifesto.</summary>
    public static string GameKey(string gameName)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(gameName.Trim()));
        return Convert.ToHexStringLower(bytes, 0, 16);
    }

    public static string Sha256Hex(Stream stream) => Convert.ToHexStringLower(SHA256.HashData(stream));

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
