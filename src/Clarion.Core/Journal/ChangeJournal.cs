using System.Text.Json;
using System.Text.Json.Serialization;
using Clarion.Core.Model;

namespace Clarion.Core.Journal;

/// <summary>Release ends tracking of a tweak without changing Windows, for when the user accepts a change that was made outside Clarion.</summary>
public enum JournalAction { Apply, Revert, Release }

/// <summary>
/// One executed step. Undo is the operation that puts the prior state back. UserSid is the Windows account an
/// entry belongs to when its step only affects one account, such as a value under the current user's registry
/// hive. It is empty for machine wide steps and for entries written before this was recorded.
/// </summary>
public sealed record JournalEntry(
    Guid BatchId,
    string TweakId,
    JournalAction Action,
    DateTimeOffset Time,
    Operation Operation,
    Operation Undo,
    string? UserSid = null);

/// <summary>Append-only JSON lines file recording every change with the operation that reverses it.</summary>
public sealed class ChangeJournal
{
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowOutOfOrderMetadataProperties = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly string? _userSid;
    private readonly object _gate = new();

    /// <summary>True for steps that only affect the account that ran them. Everything else is machine wide.</summary>
    public static bool IsPerUser(Operation op) => op switch
    {
        SetRegistryValue s => s.Target.Hive == RegistryHive.CurrentUser,
        DeleteRegistryValue d => d.Target.Hive == RegistryHive.CurrentUser,
        SetRegistryListEntry l => l.Target.Hive == RegistryHive.CurrentUser,
        RemoveRegistryListEntry r => r.Target.Hive == RegistryHive.CurrentUser,
        SetStartupEnabled s => s.Origin is Startup.StartupOrigin.UserRun or Startup.StartupOrigin.UserFolder,
        RemoveAppxPackage r => !r.AllUsers,
        RestoreAppxPackage => true,
        // An app installed for one account is in that account's profile, so another administrator must not see it as theirs or revert it.
        InstallWingetPackage { Scope: "user" } or UninstallWingetPackage { Scope: "user" } => true,
        _ => false,
    };

    // What this account may see: its own per account entries, every machine wide entry, and older entries that
    // carry no owner. Without this, a second administrator opening Clarion would read the first one's settings as
    // changes made back, and a revert would touch the wrong account.
    private bool Visible(JournalEntry e) =>
        _userSid is null || e.UserSid is null || !IsPerUser(e.Operation) || e.UserSid == _userSid;

    private List<JournalEntry> ReadVisible() => ReadAll().Where(Visible).ToList();

    public ChangeJournal(string path, string? currentUserSid = null)
    {
        _path = path;
        _userSid = currentUserSid;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public void Append(JournalEntry entry)
    {
        if (entry.UserSid is null && _userSid is not null && IsPerUser(entry.Operation)) entry = entry with { UserSid = _userSid };
        var line = JsonSerializer.Serialize(entry, Options) + Environment.NewLine;
        lock (_gate)
        {
            // Another Clarion process, such as the monthly check or a command line run, may have the file open for an instant.
            // The change is already made by now, so a short wait is better than losing the record of it.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    using var w = new StreamWriter(fs);
                    if (EndsWithPartialLine()) w.Write(Environment.NewLine);
                    w.Write(line);
                    w.Flush();
                    fs.Flush(true);
                    _cache = null;
                    return;
                }
                catch (IOException) when (attempt < 40)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    /// <summary>How many damaged lines the last read skipped, for example after a power cut mid write.</summary>
    public int SkippedLines { get; private set; }

    private bool EndsWithPartialLine()
    {
        if (!File.Exists(_path)) return false;
        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length == 0) return false;
        fs.Seek(-1, SeekOrigin.End);
        return fs.ReadByte() != (int)'\n';
    }

    // The last read, kept while the file keeps the size and time it had. A refresh asks several questions of the history
    // (what is on, what drifted, what was released), and each one used to read and parse the whole file again.
    private IReadOnlyList<JournalEntry>? _cache;
    private (long Length, long Ticks) _cacheStamp;
    private int _cacheSkipped;

    public IReadOnlyList<JournalEntry> ReadAll()
    {
        lock (_gate)
        {
            var info = new FileInfo(_path);
            if (!info.Exists) { _cache = null; SkippedLines = 0; return []; }
            // The stamp is taken before the read, so a write that lands in between only makes the next call read again.
            var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
            if (_cache is not null && _cacheStamp == stamp)
            {
                SkippedLines = _cacheSkipped;
                return _cache;
            }

            var list = new List<JournalEntry>();
            SkippedLines = 0;
            // Shared with writers, so a read in one process does not fail while another is appending.
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var e = JsonSerializer.Deserialize<JournalEntry>(line, Options);
                    // A line such as {"Operation":null} parses but cannot be used, and would fail later where it is read.
                    if (e is { TweakId: not null, Operation: not null, Undo: not null }) list.Add(e);
                    else SkippedLines++;
                }
                catch (JsonException)
                {
                    SkippedLines++;
                }
            }
            _cache = list.AsReadOnly();
            _cacheStamp = stamp;
            _cacheSkipped = SkippedLines;
            return _cache;
        }
    }

    /// <summary>Where the latest apply of each tweak sits in the journal, so which of two was applied later can be told exactly.</summary>
    public IReadOnlyDictionary<string, int> LastApplyOrder()
    {
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var all = ReadVisible();
        for (var i = 0; i < all.Count; i++)
            if (all[i].Action == JournalAction.Apply) order[all[i].TweakId] = i;
        return order;
    }

    /// <summary>The recorded steps of every tweak that is still on, keyed by tweak id. Reads the file once.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<JournalEntry>> OutstandingByTweak()
    {
        var result = new Dictionary<string, IReadOnlyList<JournalEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in ReadVisible().GroupBy(e => e.TweakId))
        {
            var list = group.ToList();
            var lastApply = list.FindLastIndex(e => e.Action == JournalAction.Apply);
            if (lastApply < 0 || list.Skip(lastApply + 1).Any(e => e.Action != JournalAction.Apply)) continue;
            var batch = list[lastApply].BatchId;
            result[group.Key] = list.Where(e => e.Action == JournalAction.Apply && e.BatchId == batch).ToList();
        }
        return result;
    }

    /// <summary>
    /// The steps that settings other than this one made and that are still on. Revert leaves these in place, so undoing one setting cannot
    /// undo part of another that made the same change. Reads the file once.
    /// </summary>
    public IReadOnlySet<Operation> HeldByOthers(string tweakId) =>
        OutstandingByTweak()
            .Where(p => !string.Equals(p.Key, tweakId, StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.Value.Select(e => e.Operation))
            .ToHashSet();

    /// <summary>
    /// The recorded steps of every tweak the person told Clarion to stop checking, as long as nothing has been applied or
    /// reverted since. Keyed by tweak id.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<JournalEntry>> ReleasedByTweak()
    {
        var result = new Dictionary<string, IReadOnlyList<JournalEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in ReadVisible().GroupBy(e => e.TweakId))
        {
            var list = group.ToList();
            var lastApply = list.FindLastIndex(e => e.Action == JournalAction.Apply);
            if (lastApply < 0) continue;
            var after = list.Skip(lastApply + 1).Where(e => e.Action != JournalAction.Apply).ToList();
            if (after.Count == 0 || after[^1].Action != JournalAction.Release) continue;
            var batch = list[lastApply].BatchId;
            result[group.Key] = list.Where(e => e.Action == JournalAction.Apply && e.BatchId == batch).ToList();
        }
        return result;
    }

    /// <summary>Ids of every tweak that has applied changes not yet reverted. Reads the file once.</summary>
    public IReadOnlySet<string> TweakIdsWithOutstanding()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in ReadVisible().GroupBy(e => e.TweakId))
        {
            var list = group.ToList();
            var lastApply = list.FindLastIndex(e => e.Action == JournalAction.Apply);
            if (lastApply >= 0 && !list.Skip(lastApply + 1).Any(e => e.Action != JournalAction.Apply)) result.Add(group.Key);
        }
        return result;
    }

    /// <summary>
    /// Entries of the latest apply batch for a tweak that has not been reverted since,
    /// in the order they were applied. Empty when nothing is outstanding.
    /// </summary>
    public IReadOnlyList<JournalEntry> OutstandingFor(string tweakId)
    {
        var mine = ReadVisible().Where(e => e.TweakId == tweakId).ToList();
        var lastApplyIndex = mine.FindLastIndex(e => e.Action == JournalAction.Apply);
        if (lastApplyIndex < 0) return [];
        var batch = mine[lastApplyIndex].BatchId;
        var revertedAfter = mine.Skip(lastApplyIndex + 1).Any(e => e.Action != JournalAction.Apply);
        if (revertedAfter) return [];
        return mine.Where(e => e.Action == JournalAction.Apply && e.BatchId == batch).ToList();
    }
}
