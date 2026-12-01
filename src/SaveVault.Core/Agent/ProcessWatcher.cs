using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SaveVault.Core.Stores;

namespace SaveVault.Core.Agent;

/// <summary>
/// Descobre quais jogos instalados estão rodando, olhando o executável de cada processo
/// (não precisa de administrador: usa PROCESS_QUERY_LIMITED_INFORMATION).
/// </summary>
public sealed partial class ProcessWatcher
{
    private readonly Dictionary<int, string?> _pathCache = [];

    public HashSet<string> RunningGames(IEnumerable<InstalledGame> installs)
    {
        var dirs = installs
            .Select(i => (i.Def.Name, Dir: i.InstallDir.TrimEnd('\\') + "\\"))
            .ToList();
        var running = new HashSet<string>(StringComparer.Ordinal);
        var alive = new HashSet<int>();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                alive.Add(process.Id);
                if (!_pathCache.TryGetValue(process.Id, out var path))
                    _pathCache[process.Id] = path = ImagePath(process.Id);
                if (path is null)
                    continue;
                foreach (var (name, dir) in dirs)
                    if (path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                        running.Add(name);
            }
        }

        foreach (var pid in _pathCache.Keys.Where(pid => !alive.Contains(pid)).ToList())
            _pathCache.Remove(pid);
        return running;
    }

    private static string? ImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;
        try
        {
            var buffer = new char[1024];
            var size = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageName(IntPtr process, uint flags, [Out] char[] buffer, ref int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
