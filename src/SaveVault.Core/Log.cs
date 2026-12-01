namespace SaveVault.Core;

/// <summary>Log simples em arquivo (com rotação) e, opcionalmente, no console.</summary>
public static class Log
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly Lock Gate = new();

    public static bool Console { get; set; }
    public static bool Verbose { get; set; }
    public static string FilePath { get; set; } = AppPaths.LogFile;

    public static void Debug(string message)
    {
        if (Verbose) Write("DBG", message);
    }

    public static void Info(string message) => Write("INF", message);
    public static void Warn(string message) => Write("WRN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERR", ex is null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}";
        lock (Gate)
        {
            if (Console)
            {
                var previous = System.Console.ForegroundColor;
                System.Console.ForegroundColor = level switch
                {
                    "ERR" => ConsoleColor.Red,
                    "WRN" => ConsoleColor.Yellow,
                    "DBG" => ConsoleColor.DarkGray,
                    _ => previous,
                };
                System.Console.Error.WriteLine(line);
                System.Console.ForegroundColor = previous;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch (IOException)
            {
                // Log nunca deve derrubar o backup.
            }
        }
    }
}
