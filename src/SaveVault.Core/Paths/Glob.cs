using System.Text.RegularExpressions;

namespace SaveVault.Core.Paths;

/// <summary>
/// Expansão de globs no estilo do manifesto do Ludusavi: "*" e "?" dentro de um segmento e "**" para qualquer
/// número de pastas. Colchetes são tratados como texto (aparecem em nomes de jogos de verdade).
/// </summary>
public static class Glob
{
    private const int MaxRecursionDepth = 16;

    /// <summary>Retorna os arquivos e pastas existentes que casam com o padrão (caminho absoluto, separador "\").</summary>
    public static IEnumerable<string> Expand(string pattern)
    {
        var normalized = PathMapper.Normalize(pattern);
        var (root, segments) = Split(normalized);
        if (root is null)
            return [];

        // Prefixo literal: verifica existência uma única vez antes de enumerar qualquer coisa.
        var current = root;
        var i = 0;
        for (; i < segments.Length && !HasWildcard(segments[i]); i++)
            current = Path.Combine(current, segments[i]);

        if (i == segments.Length)
            return File.Exists(current) || Directory.Exists(current) ? [current] : [];
        if (!Directory.Exists(current))
            return [];

        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Match(current, segments, i, results, depth: 0);
        return results;
    }

    private static void Match(string dir, string[] segments, int index, HashSet<string> results, int depth)
    {
        if (depth > MaxRecursionDepth)
            return;

        var segment = segments[index];
        var isLast = index == segments.Length - 1;

        if (segment == "**")
        {
            // Zero pastas...
            if (isLast) results.Add(dir);
            else Match(dir, segments, index + 1, results, depth + 1);
            // ...ou uma ou mais.
            foreach (var sub in SafeEnumerate(dir, directoriesOnly: true))
                if (!IsReparsePoint(sub))
                    Match(sub, segments, index, results, depth + 1);
            return;
        }

        if (!HasWildcard(segment))
        {
            var next = Path.Combine(dir, segment);
            if (isLast)
            {
                if (File.Exists(next) || Directory.Exists(next)) results.Add(next);
            }
            else if (Directory.Exists(next))
            {
                Match(next, segments, index + 1, results, depth + 1);
            }
            return;
        }

        var regex = ToRegex(segment);
        foreach (var entry in SafeEnumerate(dir, directoriesOnly: !isLast))
        {
            if (!regex.IsMatch(Path.GetFileName(entry)))
                continue;
            if (isLast) results.Add(entry);
            else Match(entry, segments, index + 1, results, depth + 1);
        }
    }

    /// <summary>Todos os arquivos de uma pasta, recursivamente, sem seguir junções/links.</summary>
    public static IEnumerable<string> FilesUnder(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 32,
        };
        try
        {
            return Directory.EnumerateFiles(directory, "*", options).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static (string? Root, string[] Segments) Split(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\servidor\share\resto
            var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return (null, []);
            return ($@"\\{parts[0]}\{parts[1]}\", parts[2..]);
        }
        if (path.Length >= 2 && path[1] == ':')
        {
            var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            return (path[..2] + "\\", parts);
        }
        return (null, []);
    }

    private static bool HasWildcard(string segment) => segment.Contains('*') || segment.Contains('?');

    private static Regex ToRegex(string segment) =>
        new("^" + Regex.Escape(segment).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> SafeEnumerate(string dir, bool directoriesOnly)
    {
        try
        {
            return directoriesOnly
                ? Directory.EnumerateDirectories(dir).ToList()
                : Directory.EnumerateFileSystemEntries(dir).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
