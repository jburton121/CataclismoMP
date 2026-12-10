using BepInEx.Logging;

namespace CataclismoMP;

internal sealed class GuestCrashCheckpoint : IDisposable
{
    internal sealed class Report(string path, string match, byte[] bytes)
    {
        internal string Path { get; } = path;
        internal string Match { get; } = match;
        internal byte[] Bytes { get; } = bytes;
    }

    private static readonly object Files = new();
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    internal static readonly string DirectoryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CataclismoMP", "GuestDiagnostics");
    private readonly GuestDiagnostics capture;
    private readonly ManualLogSource log;
    private readonly string path;
    private readonly Timer timer;
    private int writing;
    private int lastVersion = -1;
    private bool discarded, warned;

    internal GuestCrashCheckpoint(GuestDiagnostics capture, ManualLogSource log, string path)
    {
        this.capture = capture;
        this.log = log;
        this.path = path;
        timer = new Timer(Save, null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    internal static string PathFor(string directory, ulong guest, ulong host) =>
        Path.Combine(directory, FormattableString.Invariant($"cataclismomp-crash-{guest}-{host}.pending"));

    private void Save(object state)
    {
        if (Interlocked.Exchange(ref writing, 1) != 0)
            return;
        try
        {
            var bytes = capture.Snapshot(lastVersion, out var version);
            if (bytes == null || bytes.Length > GuestDiagnostics.MaxPacketBytes)
                return;
            lock (Files)
            {
                if (discarded)
                    return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var temporary = path + ".tmp";
                try
                {
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, path, overwrite: true);
                    lastVersion = version;
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
        }
        catch (Exception error)
        {
            if (!warned)
                log.LogWarning($"Co-op crash checkpoint could not be saved: {error.Message}");
            warned = true;
        }
        finally
        {
            Volatile.Write(ref writing, 0);
        }
    }

    internal static Report Read(string path)
    {
        lock (Files)
        {
            if (File.Exists(path + ".tmp"))
                File.Delete(path + ".tmp");
            if (!File.Exists(path))
                return null;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge)
            {
                File.Delete(path);
                return null;
            }
            return ReadFile(path);
        }
    }

    private static Report ReadFile(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 33 or > GuestDiagnostics.MaxPacketBytes)
            return null;
        using var reader = new BinaryReader(file);
        var bytes = reader.ReadBytes((int)file.Length);
        return GuestDiagnostics.ReadMatch(bytes) is { } match ? new(path, match, bytes) : null;
    }

    internal static void Discard(string path, string match)
    {
        lock (Files)
        {
            if (File.Exists(path) && ReadFile(path)?.Match == match)
                File.Delete(path);
        }
    }

    public void Dispose()
    {
        timer.Dispose();
        lock (Files)
        {
            if (discarded)
                return;
            discarded = true;
            try
            {
                Discard(path, capture.Match);
            }
            catch (Exception error)
            {
                log.LogWarning($"Co-op crash checkpoint could not be cleared: {error.Message}");
            }
        }
    }
}
