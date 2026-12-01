using SaveVault.Core.Paths;

namespace SaveVault.Tests;

/// <summary>Pasta temporária com um "perfil de usuário" falso, para nenhum teste tocar no seu disco real.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Root = Path.Combine(Path.GetTempPath(), "savevault-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        var home = Path.Combine(Root, "home");
        Folders = new KnownFolders(
            Home: home,
            AppData: Path.Combine(home, "AppData", "Roaming"),
            LocalAppData: Path.Combine(home, "AppData", "Local"),
            LocalAppDataLow: Path.Combine(home, "AppData", "LocalLow"),
            Documents: Path.Combine(home, "Documents"),
            Public: Path.Combine(Root, "Public"),
            ProgramData: Path.Combine(Root, "ProgramData"),
            WinDir: Path.Combine(Root, "Windows"),
            UserName: "tester");
        Directory.CreateDirectory(Folders.Documents);
    }

    public string Root { get; }
    public KnownFolders Folders { get; }

    public string Write(string path, string content)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}
