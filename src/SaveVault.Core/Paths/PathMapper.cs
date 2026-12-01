namespace SaveVault.Core.Paths;

/// <summary>Pastas conhecidas do usuário no Windows (instanciável para testes).</summary>
public sealed record KnownFolders(
    string Home,
    string AppData,
    string LocalAppData,
    string LocalAppDataLow,
    string Documents,
    string Public,
    string ProgramData,
    string WinDir,
    string UserName)
{
    public static KnownFolders Current { get; } = FromEnvironment();

    private static KnownFolders FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new KnownFolders(
            Home: home,
            AppData: Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            LocalAppData: Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            LocalAppDataLow: Path.Combine(home, "AppData", "LocalLow"),
            Documents: Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Public: Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public",
            ProgramData: Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            WinDir: Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            UserName: Environment.UserName);
    }
}

/// <summary>Onde e como um jogo está instalado; define &lt;base&gt;, &lt;root&gt; e &lt;game&gt;.</summary>
/// <param name="Base">Pasta de instalação do jogo (null se não sabemos onde está instalado).</param>
/// <param name="Root">Raiz da loja (para a Steam, a pasta da Steam, que contém "userdata").</param>
/// <param name="GameDir">Valor de &lt;game&gt;: nome da pasta de instalação.</param>
public sealed record PathContext(string? Base, string? Root, string GameDir, string Store);

/// <summary>
/// Converte entre os caminhos do manifesto/snapshot (com placeholders, independentes da máquina)
/// e caminhos reais desta máquina.
/// </summary>
public sealed class PathMapper
{
    public const string RegistryToken = "<registry>";

    private readonly PathContext _ctx;
    private readonly KnownFolders _folders;
    private readonly List<(string Token, string Path)> _byLongestPath;

    public PathMapper(PathContext ctx, KnownFolders? folders = null)
    {
        _ctx = ctx;
        _folders = folders ?? KnownFolders.Current;

        var tokens = new List<(string, string?)>
        {
            ("<base>", ctx.Base),
            ("<root>", ctx.Root),
            ("<winLocalAppDataLow>", _folders.LocalAppDataLow),
            ("<winLocalAppData>", _folders.LocalAppData),
            ("<winAppData>", _folders.AppData),
            ("<winDocuments>", _folders.Documents),
            ("<winPublic>", _folders.Public),
            ("<winProgramData>", _folders.ProgramData),
            ("<winDir>", _folders.WinDir),
            ("<home>", _folders.Home),
        };
        _byLongestPath = tokens
            .Where(t => !string.IsNullOrEmpty(t.Item2))
            .Select(t => (t.Item1, Normalize(t.Item2!)))
            .OrderByDescending(t => t.Item2.Length)
            .ToList();
    }

    /// <summary>
    /// Pastas que nunca podem ser salvas inteiras (proteção contra regras amplas demais no manifesto).
    /// </summary>
    public IEnumerable<string> ProtectedRoots => _byLongestPath.Select(t => t.Path);

    /// <summary>Substitui os placeholders de uma regra do manifesto. Retorna null se a regra depende de algo desconhecido (ex.: &lt;base&gt; sem instalação).</summary>
    public string? ExpandPattern(string pattern)
    {
        if (pattern.Contains("<base>", StringComparison.Ordinal) && _ctx.Base is null) return null;
        if (pattern.Contains("<root>", StringComparison.Ordinal) && _ctx.Root is null) return null;

        var result = pattern
            .Replace("<base>", _ctx.Base, StringComparison.Ordinal)
            .Replace("<root>", _ctx.Root, StringComparison.Ordinal)
            .Replace("<game>", _ctx.GameDir, StringComparison.Ordinal)
            .Replace("<storeUserId>", "*", StringComparison.Ordinal)
            .Replace("<osUserName>", _folders.UserName, StringComparison.Ordinal)
            .Replace("<winLocalAppDataLow>", _folders.LocalAppDataLow, StringComparison.Ordinal)
            .Replace("<winLocalAppData>", _folders.LocalAppData, StringComparison.Ordinal)
            .Replace("<winAppData>", _folders.AppData, StringComparison.Ordinal)
            .Replace("<winDocuments>", _folders.Documents, StringComparison.Ordinal)
            .Replace("<winPublic>", _folders.Public, StringComparison.Ordinal)
            .Replace("<winProgramData>", _folders.ProgramData, StringComparison.Ordinal)
            .Replace("<winDir>", _folders.WinDir, StringComparison.Ordinal)
            .Replace("<home>", _folders.Home, StringComparison.Ordinal);

        // Placeholder desconhecido (ex.: <storeGameId>) — não arriscamos.
        if (result.Contains('<') && result.Contains('>'))
            return null;
        return Normalize(result);
    }

    /// <summary>C:\Users\eu\AppData\Roaming\Jogo\a.sav → &lt;winAppData&gt;/Jogo/a.sav</summary>
    public string ToPortable(string fullPath)
    {
        var path = Normalize(fullPath);
        foreach (var (token, root) in _byLongestPath)
        {
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
                return token;
            if (path.Length > root.Length && path[root.Length] == '\\' && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return token + path[root.Length..].Replace('\\', '/');
        }
        return path.Replace('\\', '/');
    }

    /// <summary>Inverso de <see cref="ToPortable"/>. Retorna null se o placeholder não existe nesta máquina (ex.: jogo não instalado).</summary>
    public string? ToLocal(string portablePath)
    {
        if (portablePath.StartsWith(RegistryToken, StringComparison.Ordinal))
            return null;

        if (portablePath.StartsWith('<'))
        {
            var end = portablePath.IndexOf('>');
            if (end < 0) return null;
            var token = portablePath[..(end + 1)];
            var root = _byLongestPath.FirstOrDefault(t => t.Token == token).Path;
            if (root is null) return null;
            var rest = portablePath[(end + 1)..].TrimStart('/');
            return rest.Length == 0 ? root : SafeCombine(root, rest);
        }

        return Path.IsPathFullyQualified(portablePath) ? Normalize(portablePath) : null;
    }

    /// <summary>Evita que um snapshot malformado escreva fora da pasta pretendida ("..").</summary>
    private static string? SafeCombine(string root, string relative)
    {
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or ".."))
            return null;
        return Path.Combine([root, .. parts]);
    }

    public static string Normalize(string path)
    {
        var p = path.Replace('/', '\\');
        // Colapsa barras duplicadas, preservando o prefixo UNC (\\servidor\share).
        var unc = p.StartsWith(@"\\", StringComparison.Ordinal);
        while (p.Contains(@"\\", StringComparison.Ordinal))
            p = p.Replace(@"\\", @"\", StringComparison.Ordinal);
        if (unc) p = @"\" + p;
        return p.Length > 3 ? p.TrimEnd('\\') : p;
    }
}
