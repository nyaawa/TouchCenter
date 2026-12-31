using System;
using System.IO;

namespace TouchCenter.Services;

internal static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TouchCenter");
    private static readonly string FilePath = Path.Combine(Dir, "app.log");

    public static string LogPath => FilePath;

    public static void Info(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 512 * 1024)
                {
                    try { File.Delete(FilePath + ".old"); } catch { }
                    try { File.Move(FilePath, FilePath + ".old"); } catch { }
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
