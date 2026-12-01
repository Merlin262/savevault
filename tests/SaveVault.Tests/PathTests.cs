using SaveVault.Core.Paths;

namespace SaveVault.Tests;

public class PathTests
{
    private static readonly KnownFolders Folders = new(
        Home: @"C:\Users\eu",
        AppData: @"C:\Users\eu\AppData\Roaming",
        LocalAppData: @"C:\Users\eu\AppData\Local",
        LocalAppDataLow: @"C:\Users\eu\AppData\LocalLow",
        Documents: @"D:\OneDrive\Documentos",
        Public: @"C:\Users\Public",
        ProgramData: @"C:\ProgramData",
        WinDir: @"C:\Windows",
        UserName: "eu");

    private static PathMapper Installed() =>
        new(new PathContext(@"E:\Steam\steamapps\common\Celeste", @"C:\Program Files (x86)\Steam", "Celeste", "steam"), Folders);

    private static PathMapper NotInstalled() => new(new PathContext(null, null, "Celeste", "other"), Folders);

    [Theory]
    [InlineData("<winAppData>/Studio/<game>/*.sav", @"C:\Users\eu\AppData\Roaming\Studio\Celeste\*.sav")]
    [InlineData("<home>/AppData/LocalLow/Team Cherry/Hollow Knight", @"C:\Users\eu\AppData\LocalLow\Team Cherry\Hollow Knight")]
    [InlineData("<base>/Saves", @"E:\Steam\steamapps\common\Celeste\Saves")]
    [InlineData("<root>/userdata/<storeUserId>/504230/remote", @"C:\Program Files (x86)\Steam\userdata\*\504230\remote")]
    [InlineData("<winDocuments>/My Games/<game>", @"D:\OneDrive\Documentos\My Games\Celeste")]
    public void ExpandsPlaceholders(string pattern, string expected) =>
        Assert.Equal(expected, Installed().ExpandPattern(pattern));

    [Fact]
    public void PatternNeedingInstallIsSkippedWhenNotInstalled()
    {
        Assert.Null(NotInstalled().ExpandPattern("<base>/Saves"));
        Assert.Null(NotInstalled().ExpandPattern("<root>/userdata/x"));
        Assert.NotNull(NotInstalled().ExpandPattern("<winAppData>/x"));
    }

    [Fact]
    public void UnknownPlaceholderIsSkipped() =>
        Assert.Null(Installed().ExpandPattern("<storeGameId>/x"));

    [Theory]
    [InlineData(@"C:\Users\eu\AppData\LocalLow\TC\HK\user1.dat", "<winLocalAppDataLow>/TC/HK/user1.dat")]
    [InlineData(@"C:\Users\eu\AppData\Roaming\X\a.sav", "<winAppData>/X/a.sav")]
    [InlineData(@"C:\Users\eu\Saved Games\X\a.sav", "<home>/Saved Games/X/a.sav")]
    [InlineData(@"E:\Steam\steamapps\common\Celeste\Saves\0.celeste", "<base>/Saves/0.celeste")]
    [InlineData(@"D:\OneDrive\Documentos\My Games\x.sav", "<winDocuments>/My Games/x.sav")]
    [InlineData(@"F:\Outro\lugar.sav", "F:/Outro/lugar.sav")]
    public void PortableRoundTrip(string full, string portable)
    {
        var mapper = Installed();
        Assert.Equal(portable, mapper.ToPortable(full));
        Assert.Equal(full, mapper.ToLocal(portable));
    }

    [Fact]
    public void PortablePathMapsToOtherMachine()
    {
        var otherPc = new PathMapper(
            new PathContext(@"D:\Jogos\Celeste", null, "Celeste", "other"),
            Folders with { Home = @"C:\Users\outro", AppData = @"C:\Users\outro\AppData\Roaming" });
        Assert.Equal(@"C:\Users\outro\AppData\Roaming\X\a.sav", otherPc.ToLocal("<winAppData>/X/a.sav"));
        Assert.Equal(@"D:\Jogos\Celeste\Saves\0.celeste", otherPc.ToLocal("<base>/Saves/0.celeste"));
    }

    [Fact]
    public void ToLocalRejectsTraversalAndMissingTokens()
    {
        Assert.Null(Installed().ToLocal("<winAppData>/../../Windows/evil.dll"));
        Assert.Null(NotInstalled().ToLocal("<base>/Saves/0.celeste"));
        Assert.Null(Installed().ToLocal("<registry>/Software/X"));
        Assert.Null(Installed().ToLocal("relativo/x.sav"));
    }

    [Fact]
    public void PrefixMustEndAtSeparator() =>
        // "Roaming2" não pode virar "<winAppData>2"
        Assert.Equal("<home>/AppData/Roaming2/x", Installed().ToPortable(@"C:\Users\eu\AppData\Roaming2\x"));

    [Fact]
    public void GlobMatchesWildcardsAndDoubleStar()
    {
        using var tmp = new TempDir();
        tmp.Write(@"saves\slot1.sav", "1");
        tmp.Write(@"saves\slot2.sav", "2");
        tmp.Write(@"saves\notes.txt", "x");
        tmp.Write(@"saves\deep\a\b\slot3.sav", "3");
        tmp.Write(@"[Brackets] Game\data.bin", "b");

        var flat = Glob.Expand(Path.Combine(tmp.Root, "saves", "*.sav")).Select(Path.GetFileName).Order();
        Assert.Equal(["slot1.sav", "slot2.sav"], flat);

        var deep = Glob.Expand(Path.Combine(tmp.Root, "saves", "**", "*.sav")).Select(Path.GetFileName).Order();
        Assert.Equal(["slot1.sav", "slot2.sav", "slot3.sav"], deep);

        Assert.Single(Glob.Expand(Path.Combine(tmp.Root, "[Brackets] Game", "data.bin")));
        Assert.Single(Glob.Expand(Path.Combine(tmp.Root, "SAVES", "SLOT?.SAV").Replace("SLOT?", "slot1")));
        Assert.Empty(Glob.Expand(Path.Combine(tmp.Root, "nao-existe", "*.sav")));
    }
}
