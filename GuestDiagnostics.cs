using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx.Logging;

namespace CataclismoMP;

internal sealed class GuestDiagnostics : IDisposable
{
    internal const int MaxPacketBytes = 16 * 1024;
    private const int MatchIdLength = 32;
    private const int MaxTextLength = 120;
    private const int MaxEntriesPerSecond = 12;
    private static readonly Regex UserPath = new(@"\b[A-Z]:[\\/]Users[\\/][^\\/]+(?=[\\/])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly record struct Entry(int Sequence, LogLevel Level, string Source, string Text);

    private sealed class RecentEntries(int capacity)
    {
        internal readonly Queue<Entry> Lines = new(capacity);
        private long second = -1;
        private int captured;

        internal bool CanCapture(long now)
        {
            if (now != second)
            {
                second = now;
                captured = 0;
            }
            if (captured == MaxEntriesPerSecond)
                return false;
            captured++;
            return true;
        }

        internal bool Add(Entry entry)
        {
            var full = Lines.Count == capacity;
            if (full)
                Lines.Dequeue();
            Lines.Enqueue(entry);
            return full;
        }
    }

    private readonly object gate = new();
    private readonly RecentEntries activity = new(24);
    private readonly RecentEntries issues = new(16);
    private readonly ILogSource[] sources;
    private readonly ILogSource plugin;
    private bool capturing = true;
    private int sequence;
    private long omitted;

    internal string Match { get; }

    internal GuestDiagnostics(string match, ILogSource plugin)
    {
        Match = match;
        this.plugin = plugin;
        sources = Logger.Sources.Where(source => source.SourceName is "Unity" or "IL2CPP").Append(plugin)
            .Distinct().ToArray();
        foreach (var source in sources)
            source.LogEvent += Capture;
    }

    private void Capture(object sender, LogEventArgs args)
    {
        var isIssue = args.Level is LogLevel.Fatal or LogLevel.Error or LogLevel.Warning;
        if ((!isIssue && (!ReferenceEquals(args.Source, plugin) || args.Level is not (LogLevel.Info or LogLevel.Message)))
            || args.Data is not (string or Exception))
            return;

        // The game and other log producers never wait on diagnostics.
        if (!Monitor.TryEnter(gate))
        {
            Interlocked.Increment(ref omitted);
            return;
        }
        try
        {
            if (!capturing)
                return;
            var queue = isIssue ? issues : activity;
            if (!queue.CanCapture(Stopwatch.GetTimestamp() / Stopwatch.Frequency))
            {
                Interlocked.Increment(ref omitted);
                return;
            }
            var text = args.Data is string message ? message : ((Exception)args.Data).Message;
            var line = text.AsSpan(0, Math.Min(text.Length, MaxTextLength));
            var end = line.IndexOfAny('\r', '\n');
            if (end >= 0)
                line = line[..end];
            if (!line.IsEmpty && queue.Add(new Entry(++sequence, args.Level,
                ReferenceEquals(args.Source, plugin) ? "Mod" : args.Source.SourceName, line.ToString())))
                Interlocked.Increment(ref omitted);
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    internal byte[] Finish()
    {
        Dispose();
        return Snapshot(-1, out _);
    }

    internal byte[] Snapshot(int previous, out int version)
    {
        Entry[] entries;
        long skipped;
        lock (gate)
        {
            version = sequence;
            if (version == previous)
                return null;
            entries = activity.Lines.Concat(issues.Lines).ToArray();
            skipped = Interlocked.Read(ref omitted);
        }
        var report = new StringBuilder(Match);
        report.Append(CultureInfo.InvariantCulture, $"\n{entries.Length} lines kept, {skipped} omitted");
        foreach (var entry in entries.OrderBy(entry => entry.Sequence))
            report.Append(CultureInfo.InvariantCulture, $"\n[{entry.Level}/{entry.Source}] {CleanLine(UserPath.Replace(entry.Text, "%USERPROFILE%"))}");
        return Encoding.UTF8.GetBytes(report.ToString());
    }

    internal static string ReadMatch(byte[] bytes)
    {
        if (bytes.Length <= MatchIdLength + 1 || bytes.Length > MaxPacketBytes || bytes[MatchIdLength] != '\n')
            return null;
        var match = Encoding.ASCII.GetString(bytes, 0, MatchIdLength);
        return Guid.TryParseExact(match, "N", out _) ? match : null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (!capturing)
                return;
            capturing = false;
        }
        foreach (var source in sources)
            source.LogEvent -= Capture;
    }

    internal static string Decode(string match, byte[] bytes)
    {
        if (match.Length != MatchIdLength || bytes.Length <= MatchIdLength + 1 || bytes.Length > MaxPacketBytes)
            return null;
        var report = Encoding.UTF8.GetString(bytes);
        if (!report.StartsWith(match, StringComparison.Ordinal) || report[MatchIdLength] != '\n')
            return null;
        var lines = report.AsSpan(MatchIdLength + 1).ToString().Split('\n', 42);
        if (lines.Length > 41)
            return null;
        return string.Join("\n", lines.Select(line => "[Guest] " + CleanLine(line)));
    }

    private static string CleanLine(string line) =>
        new(line.Select(character => char.IsControl(character) ? ' ' : character).ToArray());
}
