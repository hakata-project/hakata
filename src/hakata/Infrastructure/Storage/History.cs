using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Hakata.Models;

namespace Hakata.Infrastructure;

/// <summary>The money that no history entry shows. The only row of its table.</summary>
public sealed class SpendTotals
{
    public int Id { get; set; } = 1;
    /// <summary>Paid for entries that have left the history and for translations that were never saved to it.</summary>
    public double UnlistedCost { get; set; }
    // see PendingUsageLedger
    public double PendingCost { get; set; }
    public int PendingPromptTokens { get; set; }
    public int PendingCompletionTokens { get; set; }
    public bool PendingEstimated { get; set; }
}

/// <summary>SQLite context over a history connection string: the shared-cache in-memory store, or a temp snapshot file while loading.</summary>
public sealed class HistoryDbContext(string connectionString) : DbContext
{
    public DbSet<HistoryEntry> Entries => Set<HistoryEntry>();
    public DbSet<HistoryDraft> Drafts => Set<HistoryDraft>();
    public DbSet<SpendTotals> SpendTotals => Set<SpendTotals>();

    internal static string ConnectionString(string dataSource) =>
        // the builder, not interpolation: a value carrying ";" must stay one keyword's value
        new SqliteConnectionStringBuilder
        {
            DataSource = dataSource,
            Pooling = false,
        }.ToString();

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseSqlite(ConnectionString(connectionString));

    // The entry and draft models carry no ordering field; the store needs one, so it lives as a shadow column.
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<HistoryEntry>().Property<int>("Position");
        model.Entity<HistoryDraft>().Property<int>("Position");
    }
}

/// <summary>Translation history, capped. The database lives in memory; history.db on disk is an
/// AES-256-GCM encrypted snapshot rewritten atomically on every mutation (see <see cref="HistoryCrypto"/>),
/// so there are no plaintext WAL/SHM sidecars and a crash mid-save keeps the previous snapshot.</summary>
public sealed class History : IDisposable
{
    public const int MaxGroups = 200;
    public const int MaxVersionsPerGroup = 15;
    public const int MaxTotalEntries = 600;
    public const int MaxDrafts = 20;
    readonly string dir;
    // a named shared-cache in-memory database, unique per instance so two stores in one process
    // never share tables; the anchor connection keeps it alive for the lifetime of this object
    readonly string memoryUri;
    readonly SqliteConnection anchor;
    readonly Lock gate = new();
    bool writable = true;
    bool disposed;
    // set when the store was unlocked with a password (or a key was adopted from Settings)
    byte[]? dataKey;

    /// <summary>When true, mutations stay in memory without writing history.db (used by fast property tests).</summary>
    internal bool PersistenceDisabled { get; set; }

    /// <summary>True when the key file is password-wrapped and no password has been entered yet.</summary>
    public bool NeedsPassword { get; private set; }

    /// <summary>The unlocked data key, for stores that share it (none yet - the sound cache keeps its own).</summary>
    internal byte[]? DataKey => dataKey;

    internal void AdoptKey(byte[] dek)
    {
        lock (gate)
        {
            if (disposed) return;
            var copy = (byte[])dek.Clone();
            if (dataKey is not null)
                CryptographicOperations.ZeroMemory(dataKey);
            dataKey = copy;
        }
    }

    public History(string? dir = null)
    {
        this.dir = dir ?? AppSettings.Dir;
        memoryUri = $"file:hakata-history-{Guid.NewGuid():n}?mode=memory&cache=shared";
        anchor = new SqliteConnection(HistoryDbContext.ConnectionString(memoryUri));
        anchor.Open();
        using var db = Open();
        db.Database.EnsureCreated();
    }

    public List<HistoryEntry> Entries { get; private set; } = [];
    public List<HistoryDraft> Drafts { get; private set; } = [];

    /// <summary>What has been paid but belongs to no entry yet.</summary>
    public PendingUsageLedger Pending { get; } = new();

    double unlistedCost;

    /// <summary>How often the user has cleared the entire history.</summary>
    public int Clears { get; private set; }

    /// <summary>Everything that has been paid, also for entries that were deleted or pushed out of the list.</summary>
    public double TotalSpent
    {
        get { lock (gate) return unlistedCost + Pending.Cost + CostOf(Entries); }
    }

    static double CostOf(IEnumerable<HistoryEntry> entries) => entries.Sum(e => e.Cost);

    /// <summary>Set by the main window: an entry it shows or runs a request for is not replaced by a finished translation.</summary>
    internal Func<HistoryEntry, bool>? IsInUse { get; set; }

    /// <summary>Raised after every mutation (add, delete, favorite, clear) has been attempted, a failed save included: retention follows it.</summary>
    public event Action? Changed;

    /// <summary>What happened while loading, for the status line: null when the store read fine.</summary>
    public string? RecoveryNotice { get; private set; }

    public void Load()
    {
        lock (gate) LoadCore();
    }

    void LoadCore()
    {
        if (disposed) return;
        var path = Path.Combine(dir, "history.db");
        // a root this user cannot write may be owned by another local user: read nothing from it
        // and touch nothing in it (Program.Main refuses such a root at startup; this guards direct loads)
        if (StoreFile.DirNotWritableByCurrentUser(dir))
        {
            UnreadableNoWrite($"the data directory {dir} is not writable by this user (owned by someone else?); history is not read or saved this run");
            return;
        }
        SweepStaleTemp(); // a killed save/load leaves its temp in .tmp; clear it before reading
        try
        {
            if (!File.Exists(path))
            {
                Entries = [];
                Drafts = [];
                writable = true;
                return;
            }
            byte[] bytes;
            try { bytes = StoreFile.ReadAllBytesCapped(path, StoreFile.MaxStoreBytes); }
            catch (InvalidDataException)
            {
                // over the cap: the store is refused without reading its bytes. An oversized
                // encrypted store keeps the tampered-store posture (kept in place, never
                // overwritten); a plaintext one is still moved aside like any unreadable store
                if (HistoryCrypto.IsEncryptedAt(path))
                    UnreadableNoWrite("history.db is over the supported store size; history is not saved this run");
                else
                    UnreadableMoveAside(path);
                return;
            }
            if (!HistoryCrypto.IsEncrypted(bytes))
            {
                // a plaintext store is not a format this build reads: keep it aside like any
                // unreadable store - never loaded, never overwritten in place
                UnreadableMoveAside(path);
                return;
            }
            if (KeyFileIsPassword() && dataKey is null)
            {
                // the store is intact, it just needs the password; never overwrite it
                NeedsPassword = true;
                UnreadableNoWrite("history is password-protected - unlock it to load it");
                return;
            }
            // a missing or un-unwrappable key means the snapshot is intact but unreadable:
            // never overwrite it with a fresh empty store
            var ownsKey = dataKey is null;
            if (ResolveKey() is not { } key)
            {
                UnreadableNoWrite("history.db is encrypted but history.key could not be read (another user or machine); history is not saved this run");
                return;
            }
            try { bytes = HistoryCrypto.Decrypt(key, bytes, HistoryCrypto.HistoryAad); }
            // a store that fails its GCM tag (replaced key file, moved store, tampering) is kept
            // in place and never overwritten - same posture as an unreadable key above
            catch (CryptographicException ex)
            {
                UnreadableNoWrite("history.db does not match history.key (replaced key file or moved store); history is not saved this run", ex);
                return;
            }
            finally
            {
                if (ownsKey) CryptographicOperations.ZeroMemory(key);
            }
            LoadSnapshot(bytes);
        }
        catch (Exception ex) when (IsCorruption(ex))
        {
            UnreadableMoveAside(path, ex);
        }
        catch (Exception ex)
        {
            // busy, locked or denied: the rows are the user's, so nothing is moved and nothing is
            // written this run - defaults must never land on a store that could not be read
            UnreadableNoWrite("history.db could not be read (locked or denied); history is not saved this run", ex);
        }
    }

    /// <summary>Unlocks a password-wrapped key file: false on a wrong password, true when the store
    /// loads with the unlocked key. The data key itself never changes, so nothing is re-encrypted.</summary>
    public bool LoadWithPassword(string password)
    {
        lock (gate)
        {
            if (disposed || !KeyFileIsPassword()) return false;
            var dek = HistoryCrypto.TryUnwrapPasswordFile(dir, password);
            if (dek is null) return false;
            dataKey = dek;
            NeedsPassword = false;
            RecoveryNotice = null;
            LoadCore();
            // Load reports its own outcome: an unlocked key that fails the store's GCM tag (a key
            // file from another profile) leaves a RecoveryNotice and must not read as success
            return RecoveryNotice is null && !NeedsPassword;
        }
    }

    bool KeyFileIsPassword() =>
        HistoryCrypto.ReadKey(dir).Kind == HistoryCrypto.KeyKind.Password;

    byte[]? ResolveKey() => dataKey ?? HistoryCrypto.LoadKey(dir);

    /// <summary>Creates the owner-only .tmp scratch subdir and returns it. In env-home dir mode the
    /// profile dir itself keeps the user's mode (RestrictDir skips the env root), so the plaintext
    /// snapshot temp files sit one level deeper, shielded by a 0700 directory.</summary>
    string EnsureTempDir()
    {
        var tmpDir = Path.Combine(dir, ".tmp");
        Directory.CreateDirectory(tmpDir);
        StoreFile.RestrictDir(tmpDir); // skips only the exact env root, so .tmp under it IS narrowed
        return tmpDir;
    }

    /// <summary>Best-effort sweep of the .tmp scratch files a killed save/load left behind. The patterns
    /// also match an in-flight Save's temp files, so only files old enough that no live save can still be
    /// writing them are stale - deleting a live one makes that Save fail.</summary>
    void SweepStaleTemp()
    {
        var tmpDir = Path.Combine(dir, ".tmp");
        if (!Directory.Exists(tmpDir)) return;
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(10);
            foreach (var pattern in new[] { "history.db.tmp-*", "history.db.load-*" })
                foreach (var file in Directory.GetFiles(tmpDir, pattern))
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) > cutoff) continue; // maybe a live save's temp
                        File.Delete(file);
                    }
                    catch (Exception) { }
        }
        catch (Exception) { }
    }

    /// <summary>Loads a decrypted database image into memory.</summary>
    void LoadSnapshot(byte[] bytes)
    {
        // the decrypted image lands in the 0700 .tmp subdir (env-home dir mode keeps the profile
        // dir itself at the user's mode); EnsureTempDir throwing is caught by Load's caller-side try
        var tmp = Path.Combine(EnsureTempDir(), "history.db.load-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            // narrow the directory before the decrypted image lands, so the temp file is never
            // reachable through a still-wide directory even for the moment before its own 0600
            StoreFile.RestrictDir(dir);
            StoreFile.WriteRestrictedBytes(tmp, bytes);
            List<HistoryEntry> loaded;
            List<HistoryDraft> loadedDrafts;
            SpendTotals spend;
            using (var db = new HistoryDbContext(tmp)) // the context takes the data source, not a built connection string
            {
                var conn = db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open) conn.Open();
                foreach (var tableName in new[] { "Entries", "Drafts" })
                {
                    using var checkTable = conn.CreateCommand();
                    checkTable.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{tableName}'";
                    var tableCount = (long)(checkTable.ExecuteScalar() ?? 0L);
                    if (tableCount == 0)
                    {
                        using var hasObj = conn.CreateCommand();
                        hasObj.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE name = '{tableName}'";
                        if ((long)(hasObj.ExecuteScalar() ?? 0L) > 0)
                            throw new InvalidDataException($"{tableName} in history.db is not a real table");
                    }
                }
                db.Database.EnsureCreated();
                EnsureColumns(db);
                loaded = [.. db.Entries.OrderBy(e => EF.Property<int>(e, "Position")).Take(MaxTotalEntries)];
                loadedDrafts = [.. db.Drafts.OrderBy(d => EF.Property<int>(d, "Position")).Take(MaxDrafts)];
                spend = db.SpendTotals.FirstOrDefault() ?? new SpendTotals();
            }
            using (var db = Open())
            {
                ReplaceEntries(db, loaded);
                ReplaceDrafts(db, loadedDrafts);
            }
            Entries = loaded;
            Drafts = loadedDrafts;
            unlistedCost = spend.UnlistedCost;
            Pending.Restore(
                spend.PendingPromptTokens > 0 || spend.PendingCompletionTokens > 0
                    ? new TokenUsage(spend.PendingPromptTokens, spend.PendingCompletionTokens, spend.PendingEstimated)
                    : null,
                spend.PendingCost);
            writable = true;
        }
        finally
        {
            StoreFile.DeleteQuietly(tmp);
        }
    }

    static void ReplaceEntries(HistoryDbContext db, IReadOnlyList<HistoryEntry> entries)
    {
        db.Entries.ExecuteDelete();
        for (var i = 0; i < entries.Count; i++)
        {
            db.Add(entries[i]);
            db.Entry(entries[i]).Property("Position").CurrentValue = i;
        }
        db.SaveChanges();
    }

    static void ReplaceDrafts(HistoryDbContext db, IReadOnlyList<HistoryDraft> drafts)
    {
        db.Drafts.ExecuteDelete();
        for (var i = 0; i < drafts.Count; i++)
        {
            db.Add(drafts[i]);
            db.Entry(drafts[i]).Property("Position").CurrentValue = i;
        }
        db.SaveChanges();
    }

    void ReplaceSpendTotals(HistoryDbContext db)
    {
        var (usage, cost) = Pending.TakeForSave();
        db.SpendTotals.ExecuteDelete();
        db.Add(new SpendTotals
        {
            UnlistedCost = unlistedCost,
            PendingCost = cost,
            PendingPromptTokens = usage?.PromptTokens ?? 0,
            PendingCompletionTokens = usage?.CompletionTokens ?? 0,
            PendingEstimated = usage?.Estimated ?? false,
        });
        db.SaveChanges();
    }

    /// <summary>Brings the database of an older version up to date.</summary>
    internal static void EnsureColumns(HistoryDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) conn.Open();
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(\"Entries\");";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) existing.Add(reader.GetString(1));
        }
        foreach (var column in new[]
        {
            nameof(HistoryEntry.OriginalOutput),
            nameof(HistoryEntry.InsightVersionsJson),
            nameof(HistoryEntry.PartsJson),
            nameof(HistoryEntry.GroupId),
            nameof(HistoryEntry.Model),
            nameof(HistoryEntry.PresetName),
            nameof(HistoryEntry.Formality),
            nameof(HistoryEntry.Style),
            nameof(HistoryEntry.Complexity),
            nameof(HistoryEntry.Context),
        })
        {
            if (existing.Contains(column)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE \"Entries\" ADD COLUMN \"{column}\" TEXT NOT NULL DEFAULT '';";
            alter.ExecuteNonQuery();
        }
        using var create = conn.CreateCommand();
        create.CommandText = """
            CREATE TABLE IF NOT EXISTS "SpendTotals" (
                "Id" INTEGER NOT NULL PRIMARY KEY,
                "UnlistedCost" REAL NOT NULL,
                "PendingCost" REAL NOT NULL,
                "PendingPromptTokens" INTEGER NOT NULL,
                "PendingCompletionTokens" INTEGER NOT NULL,
                "PendingEstimated" INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS "Drafts" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "From" TEXT NOT NULL,
                "To" TEXT NOT NULL,
                "Source" TEXT NOT NULL,
                "LineageEntryId" TEXT NOT NULL DEFAULT '',
                "At" TEXT NOT NULL,
                "Position" INTEGER NOT NULL);
            """;
        create.ExecuteNonQuery();
    }

    void UnreadableMoveAside(string path, Exception? ex = null)
    {
        Entries = [];
        Drafts = [];
        // only a store that is not a database at all is moved aside, under the first free name,
        // so an earlier recovery candidate survives
        RecoveryNotice = StoreFile.MoveAside(path, ".unreadable") is { } name
            ? $"history.db was not a readable database and was kept as {name}"
            : "history.db is not a readable database and could not be kept; history is not saved this run";
        Log.Warn(RecoveryNotice, ex);
        if (RecoveryNotice.Contains("not saved")) writable = false;
        else { MoveSidecars(path); writable = true; }
    }

    void UnreadableNoWrite(string notice, Exception? ex = null)
    {
        Log.Warn(notice, ex);
        Entries = [];
        Drafts = [];
        writable = false;
        RecoveryNotice = notice;
    }

    /// <summary>Corruption means the file is not a database: SQLITE_CORRUPT / SQLITE_NOTADB.</summary>
    static bool IsCorruption(Exception ex) =>
        ex is SqliteException { SqliteErrorCode: 11 or 26 }; // SQLITE_CORRUPT, SQLITE_NOTADB

    /// <summary>WAL/SHM sidecars of a moved-aside unreadable database go beside it, so nothing is stranded.</summary>
    static void MoveSidecars(string path)
    {
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var side = path + suffix;
            if (!File.Exists(side)) continue;
            try { StoreFile.MoveAside(side, ".unreadable" + suffix); } catch (Exception) { }
        }
    }

    /// <summary>What the last Save could not do, for the status line: null when it wrote fine.</summary>
    public string? SaveNotice { get; private set; }

    /// <summary>The one report the save failure earns; the next save replaces it.</summary>
    internal void ClearSaveNotice() => SaveNotice = null;

    /// <param name="continued">The unfinished translation that <paramref name="entry"/> goes on from: it leaves the list and
    /// its cost joins the new entry. It stays when the user has worked with it.</param>
    /// <param name="lineage">The entry the user edited or re-ran from, if any.</param>
    public HistoryEntry Add(HistoryEntry entry, HistoryEntry? continued = null, HistoryEntry? lineage = null)
    {
        bool saved;
        HistoryEntry resultEntry;
        lock (gate)
        {
            var continuedGroupKey = continued?.GroupKey;
            var continuedRemoved = false;
            if (continued is { Favorite: false, AlternativesJson: "", InsightsJson: "" } &&
                continued.Output == continued.OriginalOutput && IsInUse?.Invoke(continued) != true && Entries.Remove(continued))
            {
                AddUsageTo(entry, continued.Usage, continued.Cost);
                continuedRemoved = true;
            }

            string targetGroup;
            if (lineage is not null &&
                (Entries.Contains(lineage) || (continuedRemoved && ReferenceEquals(lineage, continued))) &&
                HistoryGrouping.AreSimilar(lineage.Source, entry.Source))
            {
                targetGroup = lineage.GroupKey;
                if (lineage.GroupId.Length == 0) lineage.GroupId = targetGroup;
            }
            else if (!string.IsNullOrEmpty(continuedGroupKey) &&
                     Entries.Exists(e => string.Equals(e.GroupKey, continuedGroupKey, StringComparison.Ordinal)))
            {
                targetGroup = continuedGroupKey;
                if (continued is not null && continued.GroupId.Length == 0 && Entries.Contains(continued))
                    continued.GroupId = targetGroup;
            }
            else
            {
                var trimmedSource = entry.Source.Trim();
                var match = trimmedSource.Length > 0
                    ? Entries.Find(e => string.Equals(e.Source.Trim(), trimmedSource, StringComparison.Ordinal))
                    : null;
                if (match is not null)
                {
                    targetGroup = match.GroupKey;
                    if (match.GroupId.Length == 0) match.GroupId = targetGroup;
                }
                else
                {
                    targetGroup = entry.Id;
                }
            }
            entry.GroupId = targetGroup;

            var dupIndex = Entries.FindIndex(e =>
                string.Equals(e.GroupKey, targetGroup, StringComparison.Ordinal) &&
                HistoryGrouping.IsExactDuplicate(e, entry));
            if (dupIndex >= 0)
            {
                var dup = Entries[dupIndex];
                if (dup.GroupId.Length == 0) dup.GroupId = targetGroup;
                if (dup.Parts is null && entry.Parts is not null &&
                    string.Equals(dup.Source, entry.Source, StringComparison.Ordinal) &&
                    (string.Equals(dup.OriginalOutput, entry.OriginalOutput, StringComparison.Ordinal) ||
                     (dup.OriginalOutput.Length == 0 && entry.OriginalOutput.Length > 0 &&
                      string.Equals(dup.Output, entry.OriginalOutput, StringComparison.Ordinal))))
                {
                    if (dup.OriginalOutput.Length == 0)
                        dup.OriginalOutput = entry.OriginalOutput;
                    dup.PartsJson = entry.PartsJson;
                }
                AddUsageTo(dup, entry.Usage, entry.Cost);
                dup.At = entry.At;
                if (dupIndex > 0)
                {
                    Entries.RemoveAt(dupIndex);
                    Entries.Insert(0, dup);
                }
                resultEntry = dup;
            }
            else
            {
                Entries.Insert(0, entry);
                resultEntry = entry;
            }

            EvictOverLimits(targetGroup);
            saved = SaveCore();
        }
        if (saved) Changed?.Invoke();
        return resultEntry;
    }

    void EvictOverLimits(string targetGroup)
    {
        // 1. Per-group version cap: evict oldest unstarred first, never evicting index 0.
        while (CountInGroup(targetGroup) > MaxVersionsPerGroup)
        {
            var victim = FindOldestInGroup(targetGroup, unstarredOnly: true);
            if (victim < 0) victim = FindOldestInGroup(targetGroup, unstarredOnly: false);
            if (victim <= 0) break;
            EvictAt(victim);
        }

        // 2. Group count cap: evict the entire oldest group (the group whose head has the largest index).
        while (true)
        {
            var headByGroup = GroupHeadIndices();
            if (headByGroup.Count <= MaxGroups) break;
            string? oldestGroup = null;
            var maxHead = -1;
            foreach (var (groupKey, headIndex) in headByGroup)
            {
                if (headIndex > maxHead)
                {
                    maxHead = headIndex;
                    oldestGroup = groupKey;
                }
            }
            if (oldestGroup is null) break;
            for (var i = Entries.Count - 1; i >= 0; i--)
            {
                if (string.Equals(Entries[i].GroupKey, oldestGroup, StringComparison.Ordinal))
                    EvictAt(i);
            }
        }

        // 3. Total entry cap: trim oldest unstarred non-head version from the largest group, then any non-head, else oldest.
        while (Entries.Count > MaxTotalEntries)
        {
            var victim = FindOverflowVictim(unstarredOnly: true);
            if (victim < 0) victim = FindOverflowVictim(unstarredOnly: false);
            if (victim < 0) victim = Entries.Count - 1;
            EvictAt(victim);
        }
    }

    int CountInGroup(string groupKey)
    {
        var count = 0;
        for (var i = 0; i < Entries.Count; i++)
            if (string.Equals(Entries[i].GroupKey, groupKey, StringComparison.Ordinal)) count++;
        return count;
    }

    int FindOldestInGroup(string groupKey, bool unstarredOnly)
    {
        for (var i = Entries.Count - 1; i > 0; i--)
        {
            var e = Entries[i];
            if (!string.Equals(e.GroupKey, groupKey, StringComparison.Ordinal)) continue;
            if (unstarredOnly && e.Favorite) continue;
            return i;
        }
        return -1;
    }

    Dictionary<string, int> GroupHeadIndices()
    {
        var heads = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < Entries.Count; i++)
            heads.TryAdd(Entries[i].GroupKey, i);
        return heads;
    }

    int FindOverflowVictim(bool unstarredOnly)
    {
        var stats = new Dictionary<string, (int Count, int Head, int OldestNonHead)>(StringComparer.Ordinal);
        for (var i = 0; i < Entries.Count; i++)
        {
            var e = Entries[i];
            var key = e.GroupKey;
            if (!stats.TryGetValue(key, out var s))
            {
                stats[key] = (1, i, -1);
            }
            else
            {
                var oldest = s.OldestNonHead;
                if (!unstarredOnly || !e.Favorite) oldest = i;
                stats[key] = (s.Count + 1, s.Head, oldest);
            }
        }

        var bestCount = 0;
        var bestHead = -1;
        var bestVictim = -1;
        foreach (var s in stats.Values)
        {
            if (s.OldestNonHead <= 0) continue;
            if (s.Count > bestCount || (s.Count == bestCount && s.Head > bestHead))
            {
                bestCount = s.Count;
                bestHead = s.Head;
                bestVictim = s.OldestNonHead;
            }
        }
        return bestVictim;
    }

    void EvictAt(int index)
    {
        unlistedCost += Entries[index].Cost;
        Entries.RemoveAt(index);
    }

    public void Clear()
    {
        bool saved;
        lock (gate)
        {
            unlistedCost += CostOf(Entries);
            Entries.Clear();
            Clears++;
            saved = SaveCore();
        }
        if (saved) Changed?.Invoke();
    }

    public void Remove(IEnumerable<HistoryEntry> entries)
    {
        if (entries is null) return;
        bool saved;
        lock (gate)
        {
            var removed = false;
            foreach (var entry in entries)
            {
                if (!Entries.Remove(entry)) continue;
                unlistedCost += entry.Cost;
                removed = true;
            }
            if (!removed) return;
            saved = SaveCore();
        }
        if (saved) Changed?.Invoke();
    }

    internal HistoryEntry[] SnapshotEntries()
    {
        lock (gate) return [.. Entries];
    }

    internal bool Contains(HistoryEntry entry)
    {
        lock (gate) return Entries.Contains(entry);
    }

    internal HistoryDraft[] SnapshotDrafts()
    {
        lock (gate) return [.. Drafts];
    }

    internal bool ContainsDraft(HistoryDraft draft)
    {
        lock (gate) return Drafts.Contains(draft);
    }

    internal HistoryEntry? FindEntryById(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (gate)
        {
            for (var i = 0; i < Entries.Count; i++)
                if (string.Equals(Entries[i].Id, id, StringComparison.Ordinal))
                    return Entries[i];
            return null;
        }
    }

    public HistoryDraft? SaveDraft(string source, string from, string to, string? lineageEntryId = null, HistoryDraft? editing = null, HistoryDraft? preserve = null, HistoryDraft? preserveAlso = null)
    {
        var trimmed = source?.Trim() ?? "";
        var normFrom = string.IsNullOrWhiteSpace(from) ? "auto" : from.Trim();
        var normTo = string.IsNullOrWhiteSpace(to) ? "en" : to.Trim();
        var normLineage = lineageEntryId ?? "";

        HistoryDraft? result = null;
        var saved = false;
        lock (gate)
        {
            if (trimmed.Length == 0)
            {
                if (editing is null || !Drafts.Remove(editing))
                    return null;
                saved = SaveCore();
            }
            else
            {
                var editingIndex = editing is not null ? Drafts.IndexOf(editing) : -1;
                var dupIndex = Drafts.FindIndex(d => string.Equals(d.Source.Trim(), trimmed, StringComparison.Ordinal));
                HistoryDraft target;
                int targetIndex;
                var removedEditing = false;

                if (editingIndex >= 0 && dupIndex >= 0 && dupIndex != editingIndex)
                {
                    target = Drafts[dupIndex];
                    Drafts.RemoveAt(editingIndex);
                    targetIndex = Drafts.IndexOf(target);
                    removedEditing = true;
                }
                else if (editingIndex >= 0)
                {
                    target = Drafts[editingIndex];
                    targetIndex = editingIndex;
                }
                else if (dupIndex >= 0)
                {
                    target = Drafts[dupIndex];
                    targetIndex = dupIndex;
                }
                else
                {
                    target = new HistoryDraft
                    {
                        Source = source!,
                        From = normFrom,
                        To = normTo,
                        LineageEntryId = normLineage,
                        At = DateTime.UtcNow,
                    };
                    Drafts.Insert(0, target);
                    targetIndex = -1;
                }

                if (targetIndex >= 0)
                {
                    var unchanged = !removedEditing &&
                                    targetIndex == 0 &&
                                    string.Equals(target.Source, source, StringComparison.Ordinal) &&
                                    string.Equals(target.From, normFrom, StringComparison.Ordinal) &&
                                    string.Equals(target.To, normTo, StringComparison.Ordinal) &&
                                    string.Equals(target.LineageEntryId, normLineage, StringComparison.Ordinal);
                    if (unchanged)
                        return target;

                    target.Source = source!;
                    target.From = normFrom;
                    target.To = normTo;
                    target.LineageEntryId = normLineage;
                    target.At = DateTime.UtcNow;
                    if (targetIndex > 0)
                    {
                        Drafts.RemoveAt(targetIndex);
                        Drafts.Insert(0, target);
                    }
                }

                while (Drafts.Count > MaxDrafts)
                {
                    var victim = Drafts.Count - 1;
                    if (preserve is not null || preserveAlso is not null)
                    {
                        for (var i = Drafts.Count - 1; i >= 0; i--)
                        {
                            if (!ReferenceEquals(Drafts[i], preserve) && !ReferenceEquals(Drafts[i], preserveAlso))
                            {
                                victim = i;
                                break;
                            }
                        }
                    }
                    Drafts.RemoveAt(victim);
                }

                result = target;
                saved = SaveCore();
            }
        }
        if (saved) Changed?.Invoke();
        return result;
    }

    public bool RemoveDraft(HistoryDraft? draft)
    {
        if (draft is null) return false;
        bool saved;
        lock (gate)
        {
            if (!Drafts.Remove(draft)) return false;
            saved = SaveCore();
        }
        if (saved) Changed?.Invoke();
        return true;
    }

    public void ClearDrafts()
    {
        bool saved;
        lock (gate)
        {
            if (Drafts.Count == 0) return;
            Drafts.Clear();
            saved = SaveCore();
        }
        if (saved) Changed?.Invoke();
    }

    /// <summary>
    /// Rewrites the in-memory store, snapshots it to a temp file, encrypts the snapshot, verifies the
    /// ciphertext decrypts to the same rows, and only then atomically replaces history.db. At most 600
    /// rows, and every mutation (add, delete, favorite, clear) already funnels through here.
    /// </summary>
    public void Save()
    {
        bool saved;
        lock (gate) saved = SaveCore();
        if (saved) Changed?.Invoke();
    }

    /// <summary>Saves <see cref="Pending"/> when it has changed since the last save.</summary>
    public void SavePending()
    {
        if (Pending.IsUnsaved) Save();
    }

    /// <summary>Counts the cost of a translation that is not saved to the history.</summary>
    public void AddUnlistedCost(double cost)
    {
        if (cost <= 0) return;
        lock (gate) unlistedCost += cost;
        Save();
    }

    /// <summary>Adds <paramref name="cost"/> to <paramref name="entry"/> and saves; returns false if
    /// <paramref name="cost"/> &lt;= 0 or the entry is no longer in history.</summary>
    public bool AddCost(HistoryEntry? entry, double cost) =>
        cost > 0 && MutateEntry(entry, e => e.Cost += cost);

    /// <summary>Adds token usage and optional <paramref name="cost"/> to <paramref name="entry"/> and saves;
    /// returns false if the entry is no longer in history.</summary>
    public bool AddUsage(HistoryEntry? entry, TokenUsage usage, double cost) =>
        MutateEntry(entry, e => AddUsageTo(e, usage, cost));

    static void AddUsageTo(HistoryEntry entry, TokenUsage usage, double cost)
    {
        entry.PromptTokens += usage.PromptTokens;
        entry.CompletionTokens += usage.CompletionTokens;
        if (usage.Estimated) entry.UsageEstimated = true;
        entry.Cost += cost;
    }

    /// <summary>Stores romanisation on <paramref name="entry"/> and saves when still in history.</summary>
    public void SaveTransliteration(HistoryEntry? entry, string? source, string target) =>
        MutateEntry(entry, e =>
        {
            if (source is not null) e.TranslitSource = source;
            e.TranslitTarget = target;
        });

    /// <summary>Stores alternatives on <paramref name="entry"/> and saves when still in history.</summary>
    public void SaveAlternatives(HistoryEntry? entry, string description, List<Alternative> items) =>
        MutateEntry(entry, e =>
        {
            e.AlternativesDescription = description;
            e.Alternatives = items;
        });

    /// <summary>Stores word insights on <paramref name="entry"/> and saves when still in history.</summary>
    public void SaveInsights(HistoryEntry? entry, List<WordInsight> insights) =>
        MutateEntry(entry, e => e.Insights = insights);

    /// <summary>Stores the insights on screen together with those of the other wordings of the translation.</summary>
    public void SaveInsightVersions(HistoryEntry? entry, List<WordInsight> insights, List<InsightVersion> versions) =>
        MutateEntry(entry, e =>
        {
            e.Insights = insights;
            e.InsightVersions = versions;
        });

    /// <summary>Persists a post-edited or variant-substituted translation onto <paramref name="entry"/>.</summary>
    public void SaveOutput(HistoryEntry? entry, string output) =>
        MutateEntry(entry, e =>
        {
            if (e.OriginalOutput.Length == 0 && e.Output.Length > 0)
                e.OriginalOutput = e.Output;
            e.Output = output;
        });

    bool MutateEntry(HistoryEntry? entry, Action<HistoryEntry> mutate)
    {
        if (entry is null) return false;
        bool saved;
        lock (gate)
        {
            if (!Entries.Contains(entry)) return false;
            mutate(entry);
            saved = SaveCore();
        }
        if (saved) Changed?.Invoke();
        return true;
    }

    bool SaveCore()
    {
        if (disposed) return false;
        if (!writable || PersistenceDisabled)
        {
            // a store that could not be read is not overwritten, but the mutation was still
            // attempted and Changed promises to fire after a failed save included
            return true;
        }
        var path = Path.Combine(dir, "history.db");
        var tmpDir = Path.Combine(dir, ".tmp");
        var tmpPlain = Path.Combine(tmpDir, "history.db.tmp-" + Guid.NewGuid().ToString("n"));
        var tmpEnc = tmpPlain + ".enc";
        byte[]? tempKey = null;
        try
        {
            Directory.CreateDirectory(dir);
            // 0700 before SQLite creates the plaintext VACUUM target with the umask's 0644:
            // VACUUM INTO refuses an existing file, so the directory is what shields it -
            // in env-home dir mode the profile dir keeps the user's mode, so the temp goes
            // into the 0700 .tmp subdir instead
            StoreFile.RestrictDir(dir);
            EnsureTempDir();
            // an unlocked password key wins; a locked (password-wrapped, no password) file yields null
            // and the save reports failure instead of clobbering the key file
            byte[]? key;
            if (dataKey is not null)
            {
                key = dataKey;
            }
            else
            {
                tempKey = HistoryCrypto.LoadOrCreateKey(dir);
                key = tempKey;
            }
            if (key is null) throw new InvalidDataException("the history key is locked");
            using (var db = Open())
            {
                using var tx = db.Database.BeginTransaction();
                ReplaceEntries(db, Entries);
                ReplaceDrafts(db, Drafts);
                ReplaceSpendTotals(db);
                tx.Commit();
            }
            // serialize the in-memory database (VACUUM INTO copies it out whole)
            using (var raw = new SqliteConnection(HistoryDbContext.ConnectionString(memoryUri)))
            {
                raw.Open();
                using var vacuum = raw.CreateCommand();
                // VACUUM INTO takes the filename as a SQL literal (no bound parameter exists); the path is
                // app-generated and its quotes are doubled, so this formatted string is not injectable
                vacuum.CommandText = $"VACUUM INTO '{tmpPlain.Replace("'", "''")}'"; // nosemgrep: csharp.lang.security.sqli.csharp-sqli.csharp-sqli
                vacuum.ExecuteNonQuery();
            }
            StoreFile.RestrictFile(tmpPlain);
            long count;
            long draftCount;
            using (var raw = new SqliteConnection(HistoryDbContext.ConnectionString(tmpPlain)))
            {
                raw.Open();
                using var cmd = raw.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Entries";
                count = (long)(cmd.ExecuteScalar() ?? 0L);
                using var draftCmd = raw.CreateCommand();
                draftCmd.CommandText = "SELECT COUNT(*) FROM Drafts";
                draftCount = (long)(draftCmd.ExecuteScalar() ?? 0L);
            }
            if (count != Entries.Count)
                throw new InvalidDataException($"snapshot holds {count} of {Entries.Count} rows");
            if (draftCount != Drafts.Count)
                throw new InvalidDataException($"snapshot holds {draftCount} of {Drafts.Count} draft rows");
            // capped on the open handle: a same-user writer can swap the temp between the VACUUM
            // write and this read, and the buffer must never be sized by the swapped length - an
            // over-cap temp aborts the save (previous history.db kept, temps cleaned in finally)
            var plainBytes = StoreFile.ReadAllBytesCapped(tmpPlain, StoreFile.MaxStoreBytes);
            var enc = HistoryCrypto.Encrypt(key, plainBytes, HistoryCrypto.HistoryAad);
            StoreFile.WriteRestrictedBytes(tmpEnc, enc);
            // flush the ciphertext to disk before the rename: a power loss between write and
            // flush could otherwise leave a zero-length history.db and lose the whole history
            using (var encStream = new FileStream(tmpEnc, FileMode.Open, FileAccess.Write, FileShare.None))
                encStream.Flush(flushToDisk: true);
            // never replace the store with ciphertext that does not decrypt back identically in memory
            var check = HistoryCrypto.Decrypt(key, enc, HistoryCrypto.HistoryAad);
            if (!check.AsSpan().SequenceEqual(plainBytes))
                throw new InvalidDataException("encrypted snapshot verification failed");
            File.Move(tmpEnc, path, overwrite: true);
            // the snapshot is the user's private text: the file and its key stay owner-only
            StoreFile.RestrictFile(path);
            SaveNotice = null;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            // SQLITE_BUSY / SQLITE_LOCKED: a concurrent writer holds the store; the next save
            // retries, but this failure is reported once instead of swallowed
            Pending.MarkUnsaved();
            SaveNotice = "history is busy; entries stay on screen and save on the next change";
            Log.Warn(SaveNotice, ex);
        }
        catch (Exception ex)
        {
            // a store that cannot be written must not fail silently: say so once, keep the screen text
            Pending.MarkUnsaved();
            SaveNotice = "history could not be saved (disk full or denied); entries stay on screen but are not stored";
            Log.Warn(SaveNotice, ex);
        }
        finally
        {
            if (tempKey is not null) CryptographicOperations.ZeroMemory(tempKey);
            StoreFile.DeleteQuietly(tmpPlain, tmpEnc);
        }
        return true;
    }

    HistoryDbContext Open() => new(memoryUri);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (dataKey is not null)
            {
                CryptographicOperations.ZeroMemory(dataKey);
                dataKey = null;
            }
            anchor.Dispose();
        }
    }
}
