using System.IO.Compression;
using System.Security.Cryptography;
using SaveVault.Contracts;

namespace SaveVault.Server.Storage;

/// <summary>
/// Armazenamento endereçado por conteúdo: cada arquivo distinto é guardado uma única vez, comprimido (Brotli),
/// em blobs/ab/abcdef….br, onde o nome é o SHA-256 do conteúdo original.
/// </summary>
public sealed class BlobStore
{
    private readonly string _root;
    private readonly string _tempDir;

    public BlobStore(string dataDir)
    {
        _root = Path.Combine(dataDir, "blobs");
        _tempDir = Path.Combine(dataDir, "tmp");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_tempDir);
        foreach (var stale in Directory.EnumerateFiles(_tempDir))
            File.Delete(stale);
    }

    public string PathFor(string hash) => Path.Combine(_root, hash[..2], hash + ".br");

    public bool Exists(string hash) => File.Exists(PathFor(hash));

    /// <summary>Grava um blob já comprimido, verificando que o conteúdo descomprimido bate com o hash.</summary>
    /// <returns>Tamanho armazenado (comprimido).</returns>
    public async Task<long> PutAsync(string hash, Stream compressedBody, CancellationToken ct)
    {
        var temp = Path.Combine(_tempDir, $"{hash}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = File.Create(temp))
                await compressedBody.CopyToAsync(file, ct);

            string actual;
            try
            {
                await using var file = File.OpenRead(temp);
                await using var brotli = new BrotliStream(file, CompressionMode.Decompress);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                while ((read = await brotli.ReadAsync(buffer, ct)) > 0)
                    sha.AppendData(buffer, 0, read);
                actual = Convert.ToHexStringLower(sha.GetHashAndReset());
            }
            catch (InvalidDataException)
            {
                throw new BlobValidationException("O corpo não é um stream Brotli válido.");
            }

            if (actual != hash)
                throw new BlobValidationException($"Hash não confere: esperado {hash}, recebido {actual}.");

            var target = PathFor(hash);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var size = new FileInfo(temp).Length;
            if (!File.Exists(target))
                File.Move(temp, target);
            return size;
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    public Stream OpenRead(string hash) => File.OpenRead(PathFor(hash));

    public IEnumerable<(string Hash, FileInfo Info)> Enumerate()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*.br", SearchOption.AllDirectories))
        {
            var hash = Path.GetFileNameWithoutExtension(file);
            if (Protocol.IsValidHash(hash))
                yield return (hash, new FileInfo(file));
        }
    }

    public void Delete(string hash)
    {
        var path = PathFor(hash);
        if (File.Exists(path))
            File.Delete(path);
    }
}

public sealed class BlobValidationException(string message) : Exception(message);
