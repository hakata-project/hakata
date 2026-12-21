using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hakata.Controls;
using Hakata.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Hakata.Models;
using Hakata.Services;
using Hakata.ViewModels;
using Hakata.Views;
using Hakata.Views.Main;
using Material.Icons;
using Xunit;

namespace Hakata;

/// <summary>Dependency-free checks for the parts that break silently: endpoints, SSE, prompts, JSON parsing, history.</summary>
public partial class SelfTest
{
    [Fact]
    public void HistorySidebar()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        history.Add(new HistoryEntry { From = "en", To = "de", Source = "hello world", Output = "hallo welt" });
        history.Add(new HistoryEntry { From = "auto", To = "fr", Source = "good morning", Output = "bonjour", Cost = 0.25 });

        var messages = new List<string>();
        var vm = new HistoryViewModel(history, messages.Add, _ => { });
        Assert.True(vm.Entries.Count == 2, "sidebar: lists every entry");
        vm.SearchText = "bonjour";
        Assert.True(vm.Entries.Count == 1 && vm.Entries[0].Source == "good morning", "sidebar: search matches the output");
        vm.SearchText = "";
        Assert.True(vm.Entries.Count == 2, "sidebar: clearing the search restores the list");

        // the stored extras are searchable: "casual" and "slang" appear nowhere in source/output/route
        vm.Entries[1].Alternatives = [new Alternative { Text = "hey", Explanation = "casual greeting" }];
        vm.Entries[1].Insights = [new WordInsight { Word = "hello", Kind = "slang" }];
        vm.SearchText = "casual";
        Assert.True(vm.Entries.Count == 1 && vm.Entries[0].Source == "hello world",
            "sidebar: search matches a stored alternative's rationale");
        vm.SearchText = "slang";
        Assert.True(vm.Entries.Count == 1 && vm.Entries[0].Source == "hello world",
            "sidebar: search matches a stored insight's kind");
        vm.SearchText = "";

        Assert.True(vm.HasSpend && vm.SpendLabel == "~$0.2500 spent", "sidebar: shows the running spend of the stored entries");

        // clear and delete must drop the selection too, or CanAct stays true on ghost rows
        using (var h2 = new History(Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"))))
        {
            h2.Add(new HistoryEntry { From = "en", To = "de", Source = "a", Output = "b" });
            h2.Add(new HistoryEntry { From = "en", To = "de", Source = "c", Output = "d" });
            var vm2 = new HistoryViewModel(h2, _ => { }, _ => { });
            vm2.SetSelection(vm2.Entries.ToList());
            Assert.True(vm2.CanAct, "sidebar: a selection makes the actions available");
            vm2.DeleteSelectedCommand.Execute(null); // arms
            Assert.True(h2.Entries.Count == 2 && vm2.DeleteArmed && vm2.DeleteButtonText == "Confirm delete?",
                "sidebar: delete asks before removing anything");
            vm2.DeleteSelectedCommand.Execute(null); // deletes
            Assert.True(vm2.Selection.Count == 0 && !vm2.CanAct, "sidebar: delete drops the selection and CanAct follows");
            h2.Add(new HistoryEntry { From = "en", To = "de", Source = "e", Output = "f" });
            vm2.Refresh();
            vm2.SetSelection(vm2.Entries.ToList());
            vm2.ClearCommand.Execute(null); // arms
            vm2.ClearCommand.Execute(null); // clears
            Assert.True(vm2.Selection.Count == 0 && !vm2.CanAct && h2.Entries.Count == 0,
                "sidebar: clear drops the selection and CanAct follows");
        }

        var entry = vm.Entries[0];
        vm.ToggleFavoriteForCommand.Execute(entry);
        Assert.True(entry.Favorite && vm.Entries[0].Favorite, "sidebar: row star toggles the entry");

        // Shift+click range: the list hands the model the whole picked set, and the buttons act on it.
        var batch = vm.Entries.ToList();
        vm.SetSelection(batch);
        Assert.True(vm.Selection.Count == 2, "sidebar: the picked rows reach the model");
        vm.ToggleFavoriteCommand.Execute(null);
        Assert.True(batch.All(e => e.Favorite) && messages[^1] == "Added 2 entries to favorites",
            "sidebar: favorite stars the whole selection, mixed set included");
        vm.ToggleFavoriteCommand.Execute(null);
        Assert.True(batch.All(e => !e.Favorite) && messages[^1] == "Removed 2 entries from favorites",
            "sidebar: a fully starred selection unstars as one");

        vm.SelectedEntry = entry;
        vm.SetSelection([]);
        vm.DeleteSelectedCommand.Execute(null); // arms
        vm.DeleteSelectedCommand.Execute(null); // deletes
        Assert.True(!history.Entries.Contains(entry), "sidebar: delete removes the selected entry");
        Assert.True(history.Entries.Count == 1, "sidebar: a one-row selection deletes only that row");

        var second = vm.Entries[0];
        history.Add(new HistoryEntry { From = "en", To = "de", Source = "later", Output = "spaeter" });
        vm.Refresh();
        vm.SetSelection([second, vm.Entries[0]]);
        vm.DeleteSelectedCommand.Execute(null); // arms
        vm.DeleteSelectedCommand.Execute(null); // deletes
        Assert.True(history.Entries.Count == 0 && vm.Selection.Count == 0 && vm.IsEmpty,
            "sidebar: delete removes every picked row and drops the selection");

        history.Add(new HistoryEntry { From = "en", To = "de", Source = "again", Output = "wieder" });
        vm.Refresh();
        Assert.True(vm.Entries.Count == 1 && vm.Entries[0].Source == "again", "sidebar: refresh after delete shows the remaining row");
        // Refresh must update the list in place: a Reset would null the bound ListBox selection (#0049 class)
        var resets = 0;
        vm.Entries.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };
        var picked = vm.Entries[0];
        vm.SelectedEntry = picked;
        vm.Refresh();
        history.Add(new HistoryEntry { From = "en", To = "de", Source = "more", Output = "mehr" });
        vm.Refresh();
        Assert.True(resets == 0, "sidebar: Refresh never fires a Reset on the entries list");
        Assert.True(ReferenceEquals(vm.SelectedEntry, picked), "sidebar: the picked entry survives a refresh that adds rows");

        vm.ClearCommand.Execute(null);
        Assert.True(history.Entries.Count == 2 && vm.ClearButtonText == "Clear all (2)?", "sidebar: clear asks before deleting");
        vm.ClearCommand.Execute(null);
        Assert.True(history.Entries.Count == 0 && vm.IsEmpty, "sidebar: the second clear wipes the history");
        Assert.True(vm.FavoriteText.Contains("Favorite"), "sidebar: the star button still labels itself");
        try { Directory.Delete(dir, true); } catch (Exception) { }

        StartBusySaveProbe(); // runs in the background; checked at the end of HistoryPasswordProtection
    }

    // #9: SQLITE_BUSY / SQLITE_LOCKED must set a save notice instead of being swallowed. A real lock
    // on the shared-cache in-memory database is only reported after the connection's 30-second busy
    // timeout, longer than one test method may run, so the locked save runs as a background probe
    // here and its notice is asserted once the probe finishes (CheckBusySaveProbe).
    static History? busyStore;
    static SqliteConnection? busyLocker;
    static Task? busySave;
    static string? busyDir;

    static void StartBusySaveProbe()
    {
        // the [Fact]s run in any order: never restart a probe that is already running (or already checked)
        if (busySave is not null) return;
        busyDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        busyStore = new History(busyDir);
        busyStore.Add(new HistoryEntry { From = "en", To = "de", Source = "busy one", Output = "busy eins" });
        var memoryUri = (string)typeof(History).GetField("memoryUri",
            BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(busyStore)!;
        busyLocker = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = memoryUri, Pooling = false }.ToString());
        busyLocker.Open();
        using var begin = busyLocker.CreateCommand();
        begin.CommandText = "BEGIN";
        begin.ExecuteNonQuery();
        using var read = busyLocker.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM Entries";
        read.ExecuteScalar(); // the open transaction holds the table lock for the whole probe
        busySave = Task.Run(() =>
            busyStore.Add(new HistoryEntry { From = "en", To = "de", Source = "busy two", Output = "busy zwei" }));
    }

    static void CheckBusySaveProbe()
    {
        // the [Fact]s run in any order, so the probe may not have started yet: start it here if needed
        if (busySave is null) StartBusySaveProbe();
        var save = busySave!;
        var store = busyStore!;
        var waited = Stopwatch.StartNew();
        // a probe started here has no head start, so the wait must cover the connection's full
        // 30-second busy timeout before the lock is reported (the assertion itself is unchanged)
        while (!save.IsCompleted && waited.ElapsedMilliseconds < 45000) Thread.Sleep(250);
        Assert.True(save.IsCompleted && store.SaveNotice is { Length: > 0 } && store.SaveNotice.Contains("busy"),
            "history #9: a locked store sets a save notice instead of failing silently");
        busyLocker?.Dispose();
        if (busyDir is not null) { try { Directory.Delete(busyDir, true); } catch (Exception) { } }
    }

    /// <summary>#0067 shape: a cost added to an entry already on screen must raise the row's cost
    /// bindings - Refresh syncs rows in place, so nothing else re-reads the entry.</summary>
    [Fact]
    public void CostRowFollows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var history = new History(dir);
        var entry = new HistoryEntry { From = "en", To = "de", Source = "hello", Output = "hallo" };
        history.Add(entry);

        var messages = new List<string>();
        var vm = new HistoryViewModel(history, messages.Add, _ => { });
        vm.Refresh();

        var raised = new List<string>();
        entry.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);

        Assert.True(vm.AddCost(entry, 0.5), "cost row: AddCost on a listed entry succeeds");
        Assert.True(entry.Cost == 0.5, "cost row: the added cost lands on the entry");
        Assert.True(raised.Contains(nameof(HistoryEntry.CostShort)),
            "#0067: a cost added to a listed entry raises CostShort for the row's chip");
        Assert.True(raised.Contains(nameof(HistoryEntry.HasCost)),
            "#0067: a cost added to a listed entry raises HasCost for the chip's visibility");

        try { Directory.Delete(dir, true); } catch (Exception) { }
    }

    /// <summary>The store on disk is an AES-GCM snapshot: no plaintext, tamper-evident, key-bound.</summary>
    [Fact]
    public void HistoryEncryption()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var h = new History(dir);
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "hello secret", Output = "hallo geheim" });
            var dbPath = Path.Combine(dir, "history.db");
            var bytes = File.ReadAllBytes(dbPath);
            Assert.True(bytes.AsSpan().StartsWith("OTENC2"u8), "encryption: the store carries the encrypted header");
            Assert.True(!Encoding.UTF8.GetString(bytes).Contains("hello secret"),
                "encryption: no source text sits in the file plaintext");
            Assert.True(File.Exists(Path.Combine(dir, "history.key")), "encryption: the key file exists");
            if (!OperatingSystem.IsWindows())
                Assert.True((File.GetUnixFileMode(Path.Combine(dir, "history.key")) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                    "encryption: history.key is owner-only off Windows");

            var reloaded = new History(dir);
            reloaded.Load();
            Assert.True(reloaded.Entries.Count == 1 && reloaded.Entries[0].Source == "hello secret"
                && reloaded.RecoveryNotice is null, "encryption: the encrypted store reloads with its key");

            // a flipped byte must fail the GCM tag: the store is kept in place and never overwritten
            // (a replaced history.key lands here too - a swapped key must not clobber the store)
            bytes[^3] ^= 0xFF;
            File.WriteAllBytes(dbPath, bytes);
            var tamperedBytes = File.ReadAllBytes(dbPath);
            var tampered = new History(dir);
            tampered.Load();
            Assert.True(tampered.Entries.Count == 0 && tampered.RecoveryNotice is { Length: > 0 }
                && !File.Exists(dbPath + ".unreadable"), "encryption: a tampered store is not read and not moved aside");
            tampered.Add(new HistoryEntry { Source = "x", Output = "y" });
            Assert.True(File.ReadAllBytes(dbPath).SequenceEqual(tamperedBytes),
                "encryption: a failed-auth store is never overwritten (swapped-key protection)");

            // a missing key on an encrypted store disables writing instead of overwriting the ciphertext
            var dir2 = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            var h2 = new History(dir2);
            h2.Add(new HistoryEntry { Source = "a", Output = "b" });
            File.Delete(Path.Combine(dir2, "history.key"));
            var keyless = new History(dir2);
            keyless.Load();
            Assert.True(keyless.RecoveryNotice is { Length: > 0 } && keyless.RecoveryNotice.Contains("not saved"),
                "encryption: a missing key reports that writing is disabled");
            keyless.Add(new HistoryEntry { Source = "c", Output = "d" });
            Assert.True(File.ReadAllBytes(Path.Combine(dir2, "history.db")).AsSpan().StartsWith("OTENC2"u8),
                "encryption: a keyless store is not overwritten");
            try { Directory.Delete(dir2, true); } catch (Exception) { }

            // a planted plaintext store is refused like any unreadable one: not loaded, kept
            // aside under .unreadable, never re-encrypted in place
            var dir3 = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(dir3);
            var plainPath = Path.Combine(dir3, "history.db");
            File.WriteAllBytes(plainPath, "SQLite format 3\0plaintext, not a store this build reads"u8.ToArray());
            var refused = new History(dir3);
            refused.Load();
            Assert.True(refused.Entries.Count == 0 && refused.RecoveryNotice is { Length: > 0 }
                && File.Exists(plainPath + ".unreadable") && !File.Exists(plainPath),
                "encryption: a plaintext store is refused and kept aside, not loaded or re-encrypted");
            try { Directory.Delete(dir3, true); } catch (Exception) { }

            // #12: a store truncated below magic+nonce+tag still starts with the magic but must
            // throw CryptographicException (Load reports "locked or denied" on anything else)
            var cryptoDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(cryptoDir);
            var cryptoKey = HistoryCrypto.LoadOrCreateKey(cryptoDir);
            var cipher = HistoryCrypto.Encrypt(cryptoKey!, Encoding.UTF8.GetBytes("SQLite format 3\0payload"));
            var truncated = cipher.AsSpan(0, 10).ToArray(); // magic present, far short of magic+nonce+tag
            Assert.True(HistoryCrypto.IsEncrypted(truncated), "crypto: a truncated file still carries the magic");
            Assert.Throws<CryptographicException>(() => HistoryCrypto.Decrypt(cryptoKey!, truncated));

            // #12: a DPAPI blob whose unwrapped plaintext is not base64 reads as Unreadable, not as
            // a thrown FormatException (on Windows Protect really wraps, off Windows the plain
            // string is not 32 bytes and the length check already yields Unreadable)
            File.WriteAllBytes(HistoryCrypto.KeyPath(cryptoDir, "dpapi.key"),
                Encoding.UTF8.GetBytes(KeyProtector.Protect("not base64!")));
            Assert.True(HistoryCrypto.ReadKey(cryptoDir, "dpapi.key").Kind == HistoryCrypto.KeyKind.Unreadable,
                "crypto: a non-base64 DPAPI blob reads as unreadable");
            try { Directory.Delete(cryptoDir, true); } catch (Exception) { }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Store-file reads are size-capped before any buffer is sized from the file: an
    /// over-cap file is refused without being read, an at-cap file still reads, an over-cap
    /// encrypted store keeps the tampered-store posture (reported, kept in place, never
    /// overwritten), and no buffer sized by unauthenticated bytes is allocated before the
    /// authentication tag verifies.</summary>
    [Fact]
    public async Task HistoryStoreSizeCaps()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            // the capped read helpers: small and at-cap files pass, cap+1 is refused
            const int cap = 4096;
            var small = Path.Combine(dir, "small.bin");
            File.WriteAllBytes(small, "hello store"u8.ToArray());
            Assert.True(StoreFile.ReadAllBytesCapped(small, cap).SequenceEqual("hello store"u8.ToArray()),
                "store caps: a small file reads through the capped helper");
            var atCap = Path.Combine(dir, "atcap.bin");
            File.WriteAllBytes(atCap, new byte[cap]);
            Assert.True(StoreFile.ReadAllBytesCapped(atCap, cap).Length == cap,
                "store caps: a file exactly at the cap still reads");
            var overCap = Path.Combine(dir, "overcap.bin");
            File.WriteAllBytes(overCap, new byte[cap + 1]);
            Assert.Throws<InvalidDataException>(() => StoreFile.ReadAllBytesCapped(overCap, cap));
            var textFile = Path.Combine(dir, "store.json");
            File.WriteAllText(textFile, "{\"a\":1}");
            Assert.True(StoreFile.ReadAllTextCapped(textFile, cap) == "{\"a\":1}",
                "store caps: a small text file reads through the capped helper");
            Assert.True(await StoreFile.ReadAllTextCappedAsync(textFile, cap) == "{\"a\":1}",
                "store caps: the async capped helper passes a small text file");
            File.WriteAllText(textFile, new string('x', cap + 1));
            Assert.Throws<InvalidDataException>(() => StoreFile.ReadAllTextCapped(textFile, cap));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await StoreFile.ReadAllTextCappedAsync(textFile, cap));

            // an over-cap encrypted store: reported, kept in place, never read whole, never overwritten
            var key = HistoryCrypto.LoadOrCreateKey(dir);
            var dbPath = Path.Combine(dir, "history.db");
            var over = new byte[StoreFile.MaxStoreBytes + 1];
            "OTENC1"u8.CopyTo(over); // magic only - the rest is unauthenticated garbage
            File.WriteAllBytes(dbPath, over);
            var big = new History(dir);
            big.Load();
            Assert.True(big.Entries.Count == 0 && big.RecoveryNotice is { Length: > 0 }
                && File.Exists(dbPath) && new FileInfo(dbPath).Length == over.Length
                && !File.Exists(dbPath + ".unreadable"),
                "store caps: an over-cap encrypted store is reported and kept in place, not moved aside");
            big.Add(new HistoryEntry { From = "en", To = "de", Source = "x", Output = "y" });
            Assert.True(new FileInfo(dbPath).Length == over.Length,
                "store caps: an over-cap store is not overwritten by a save");
            // Decrypt called directly on over-cap bytes refuses at the cap, before any tag work
            Assert.Throws<CryptographicException>(() => HistoryCrypto.Decrypt(key!, over));

            // an over-cap plaintext store is still moved aside like any unreadable one
            var dir2 = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(dir2);
            try
            {
                var plainPath = Path.Combine(dir2, "history.db");
                File.WriteAllBytes(plainPath, new byte[StoreFile.MaxStoreBytes + 1]); // no magic
                var plain = new History(dir2);
                plain.Load();
                Assert.True(plain.RecoveryNotice is { Length: > 0 } && File.Exists(plainPath + ".unreadable") && !File.Exists(plainPath),
                    "store caps: an over-cap plaintext store is moved aside without being read");
            }
            finally { try { Directory.Delete(dir2, true); } catch (Exception) { } }

            // an under-cap well-formed store still reads, decrypts and reloads
            var dir3 = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            try
            {
                var h = new History(dir3);
                h.Add(new HistoryEntry { From = "en", To = "de", Source = "round trip", Output = "Rundreise" });
                var stored = StoreFile.ReadAllBytesCapped(Path.Combine(dir3, "history.db"), StoreFile.MaxStoreBytes);
                var plainBytes = HistoryCrypto.Decrypt(HistoryCrypto.LoadKey(dir3)!, stored, HistoryCrypto.HistoryAad);
                Assert.True(HistoryCrypto.IsEncrypted(stored) && plainBytes.Length > 0,
                    "store caps: an under-cap store reads through the capped helper and decrypts");
                var reloaded = new History(dir3);
                reloaded.Load();
                Assert.True(reloaded.Entries.Count == 1 && reloaded.Entries[0].Source == "round trip" && reloaded.RecoveryNotice is null,
                    "store caps: an under-cap store reloads normally");
            }
            finally { try { Directory.Delete(dir3, true); } catch (Exception) { } }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Clips are ciphertext at rest under a cache-owned key, the file name hides the content
    /// hash, and a keyless cache is a miss.</summary>
    [Fact]
    public void SoundCacheEncryption()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var folder = Path.Combine(dir, "sound-cache");
        try
        {
            var cache = new SoundCache(folder);
            var contentKey = SoundCache.Key("https://p/v1", "https://p/audio/speech", "m", "v", "secret text");
            var audio = Encoding.ASCII.GetBytes("FAKE-MP3-DATA-0123456789");
            cache.Put("entry1", contentKey, audio, "audio/mpeg");
            var files = Directory.GetFiles(folder, "*.audio");
            Assert.True(files.Length == 1, "cache encryption: one clip file");
            Assert.True(Path.GetFileNameWithoutExtension(files[0]) != "entry1-" + contentKey,
                "cache encryption: the file name is a keyed MAC, not the content hash");
            var raw = File.ReadAllBytes(files[0]);
            Assert.True(raw.AsSpan().StartsWith("OTENC2"u8) && !Encoding.ASCII.GetString(raw).Contains("FAKE-MP3-DATA"),
                "cache encryption: the clip on disk is ciphertext");
            Assert.True(cache.Get("entry1", contentKey) is { } hit && hit.Audio.SequenceEqual(audio) && hit.MimeType == "audio/mpeg",
                "cache encryption: the clip decrypts back for playback");
            Assert.True(File.Exists(Path.Combine(folder, "cache.key")), "cache encryption: the cache key exists");
            if (!OperatingSystem.IsWindows())
                Assert.True((File.GetUnixFileMode(Path.Combine(folder, "cache.key")) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0
                    && (File.GetUnixFileMode(files[0]) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                    "cache encryption: key and clip are owner-only off Windows");

            // without the key a stored clip is a miss, never plaintext
            File.Delete(Path.Combine(folder, "cache.key"));
            Assert.True(new SoundCache(folder).Get("entry1", contentKey) is null,
                "cache encryption: a keyless cache is a miss");

            // a clip that is not ciphertext is a miss, never served as plaintext
            new SoundCache(folder).Put("entry2", contentKey, [9], "audio/mpeg"); // recreates cache.key
            var fresh = Directory.GetFiles(folder, "*.audio").Single(f => Path.GetFileName(f).StartsWith("entry2-"));
            File.WriteAllBytes(fresh, Encoding.ASCII.GetBytes("audio/mpeg\nPLAINTEXT"));
            Assert.True(new SoundCache(folder).Get("entry2", contentKey) is null,
                "cache encryption: a plaintext clip is a miss, not served");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Password protection wraps the data key, not the database: a locked store asks for the
    /// password, a wrong one is rejected, and a folder copied to a "new machine" unlocks with it.</summary>
    [Fact]
    public void HistoryPasswordProtection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var h = new History(dir);
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "secret one", Output = "geheim eins" });
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "secret two", Output = "geheim zwei" });

            // "set a password": wrap the existing data key, replace the key file
            var dek = HistoryCrypto.LoadKey(dir);
            Assert.True(dek is { Length: 32 }, "password: the machine key loads before protection");
            File.WriteAllText(HistoryCrypto.KeyPath(dir), HistoryCrypto.WrapPassword(dek!, "hunter2"));
            Assert.True(HistoryCrypto.IsPasswordHeader(File.ReadAllText(HistoryCrypto.KeyPath(dir))),
                "password: the key file is now password-wrapped");

            // "change password": re-wrap the same data key, the old password stops working
            var headerOne = HistoryCrypto.WrapPassword(dek!, "pw-one");
            var rewrapped = HistoryCrypto.UnwrapPassword(headerOne, "pw-one");
            var headerTwo = HistoryCrypto.WrapPassword(rewrapped!, "pw-two");
            Assert.True(HistoryCrypto.IsPasswordHeader(headerTwo),
                "password: the changed key file is still password-wrapped");
            Assert.True(HistoryCrypto.UnwrapPassword(headerTwo, "pw-two") is { } changed && changed.SequenceEqual(dek!),
                "password: changing re-wraps the same data key, the new password unwraps it");
            Assert.True(HistoryCrypto.UnwrapPassword(headerTwo, "pw-one") is null,
                "password: the old password no longer unwraps after a change");

            // the settings dialog replaces the key file tmp+rename: nothing left behind, owner-only
            // off Windows, and the wrap still reads back (the dialog's private helper does exactly
            // this WriteRestrictedBytes + Move + RestrictFile sequence)
            var tmpKey = Path.Combine(dir, "keycheck.key");
            var wrap = HistoryCrypto.WrapPassword(dek!, "keyfile");
            StoreFile.WriteRestrictedBytes(tmpKey + ".tmp", Encoding.UTF8.GetBytes(wrap));
            File.Move(tmpKey + ".tmp", tmpKey, overwrite: true);
            StoreFile.RestrictFile(tmpKey);
            Assert.True(!File.Exists(tmpKey + ".tmp"), "password: an atomic key write leaves no temp file");
            if (!OperatingSystem.IsWindows())
                Assert.True((File.GetUnixFileMode(tmpKey) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                    "password: the rewritten key file is owner-only off Windows");
            Assert.True(HistoryCrypto.UnwrapPassword(File.ReadAllText(tmpKey), "keyfile") is { } fromKey
                  && fromKey.SequenceEqual(dek!),
                "password: the atomically written key file unwraps with its password");

            var locked = new History(dir);
            locked.Load();
            Assert.True(locked.NeedsPassword && locked.Entries.Count == 0 && locked.RecoveryNotice is { Length: > 0 },
                "password: a password-protected store asks for the password and loads empty");
            Assert.True(!locked.LoadWithPassword("wrong"), "password: a wrong password is rejected");
            Assert.True(locked.LoadWithPassword("hunter2"), "password: the right password unlocks");
            Assert.True(locked.Entries.Count == 2 && locked.Entries[0].Source == "secret two",
                "password: the unlocked store reads its entries");

            // saving while unlocked must keep the password wrap, not clobber the key file
            locked.Add(new HistoryEntry { From = "en", To = "de", Source = "secret three", Output = "geheim drei" });
            Assert.True(File.ReadAllText(HistoryCrypto.KeyPath(dir)).StartsWith("pwd:v2:"),
                "password: saving keeps the password-wrapped key file");

            // "new machine": copy the folder, the machine key is useless there, the password unlocks
            var moved = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(moved);
            File.Copy(Path.Combine(dir, "history.db"), Path.Combine(moved, "history.db"));
            File.Copy(HistoryCrypto.KeyPath(dir), HistoryCrypto.KeyPath(moved));
            var newMachine = new History(moved);
            newMachine.Load();
            Assert.True(newMachine.NeedsPassword, "password: a copied folder on a new machine asks for the password");
            Assert.True(newMachine.LoadWithPassword("hunter2") && newMachine.Entries.Count == 3
                && newMachine.Entries[0].Source == "secret three",
                "password: the copied store unlocks on the new machine");
            Assert.True(!File.ReadAllText(Path.Combine(moved, "history.db")).Contains("secret"),
                "password: the store on disk stays ciphertext");
            try { Directory.Delete(moved, true); } catch (Exception) { }

            // #8: a key file that wraps a DIFFERENT data key unwraps fine with the password but
            // fails the store's GCM tag - the unlock must report failure, not open an empty,
            // non-saving store as unlocked
            var wrongDek = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(HistoryCrypto.KeyPath(dir), HistoryCrypto.WrapPassword(wrongDek, "hunter2"));
            var storeBytes = File.ReadAllBytes(Path.Combine(dir, "history.db"));
            var mismatched = new History(dir);
            mismatched.Load();
            Assert.True(mismatched.NeedsPassword, "password #8: the replaced key file still asks for the password");
            Assert.True(!mismatched.LoadWithPassword("hunter2"),
                "password #8: an unlocked key that fails the store tag is not a successful unlock");
            Assert.True(mismatched.RecoveryNotice is { Length: > 0 } && mismatched.Entries.Count == 0,
                "password #8: the failed unlock sets a recovery notice and loads nothing");
            mismatched.Add(new HistoryEntry { From = "en", To = "de", Source = "sneaky", Output = "schleich" });
            Assert.True(File.ReadAllBytes(Path.Combine(dir, "history.db")).SequenceEqual(storeBytes),
                "password #8: the failed unlock does not overwrite the store");

            CheckBusySaveProbe(); // the background locked save from HistorySidebar finishes by now
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>The wrap header's iteration count is metadata, not a work factor: the KDF always
    /// runs at the build's own constant, so a header claiming millions of iterations is refused
    /// without a measurable KDF run, and past a cap of failed attempts unlock locks out until the
    /// process restarts.</summary>
    [Fact]
    public void HistoryUnlockWorkFactor()
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var pbkdf2 = (int)typeof(HistoryCrypto).GetField("Pbkdf2Iterations", flags)!.GetValue(null)!;
        var maxAttempts = (int)typeof(HistoryCrypto).GetField("MaxUnlockAttempts", flags)!.GetValue(null)!;
        static void ResetAttempts() => HistoryCrypto.ResetUnlockAttempts();

        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            var h = new History(dir);
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "locked one", Output = "gesperrt eins" });
            var dek = HistoryCrypto.LoadKey(dir);
            Assert.True(dek is { Length: 32 }, "work factor: the machine key loads before protection");
            var wrap = HistoryCrypto.WrapPassword(dek!, "hunter2");
            var parts = wrap.Split(':');
            Assert.True(parts[3] == pbkdf2.ToString(),
                "work factor: the written header carries the build's own constant count");
            ResetAttempts();
            Assert.True(HistoryCrypto.UnwrapPassword(wrap, "hunter2") is { } ok && ok.SequenceEqual(dek!),
                "work factor: a wrap written by this build still unwraps with its password");
            Assert.True(HistoryCrypto.UnwrapPassword(wrap, "nope") is null,
                "work factor: a wrong password is still rejected");

            // any other count in the header is refused before any KDF work runs: null, fast
            ResetAttempts();
            var worst = 0L;
            foreach (var bad in new[] { "10000000", "9999999", "600001", "599999", "1", "0", "0600000", "2147483648", "-1", "abc", "" })
            {
                var p = (string[])parts.Clone();
                p[3] = bad;
                var sw = Stopwatch.StartNew();
                var r = HistoryCrypto.UnwrapPassword(string.Join(':', p), "hunter2");
                sw.Stop();
                worst = Math.Max(worst, sw.ElapsedMilliseconds);
                Assert.True(r is null, $"work factor: header count '{bad}' does not unwrap");
            }
            Assert.True(worst < 1000, $"work factor: every rejected count returned fast (worst {worst} ms)");

            // structural variants: wrong part count, wrong magic/version, broken or huge base64 salt
            ResetAttempts();
            var hugeSalt = (string[])parts.Clone();
            hugeSalt[2] = Convert.ToBase64String(new byte[1_000_000]);
            hugeSalt[3] = "10000000";
            var badB64 = (string[])parts.Clone();
            badB64[2] = "!!!not-base64!!!";
            var variants = new List<string>
            {
                wrap + ":extra",
                string.Join(':', parts.Take(6)),
                string.Join(':', new[] { "pwd", "v3", parts[2], parts[3], parts[4], parts[5], parts[6] }),
                string.Join(':', new[] { "pw", "v1", parts[2], parts[3], parts[4], parts[5], parts[6] }),
                string.Join(':', hugeSalt),
                string.Join(':', badB64),
                "",
            };
            var worstVar = 0L;
            foreach (var v in variants)
            {
                var sw = Stopwatch.StartNew();
                var r = HistoryCrypto.UnwrapPassword(v, "hunter2");
                sw.Stop();
                worstVar = Math.Max(worstVar, sw.ElapsedMilliseconds);
                Assert.True(r is null, $"work factor: malformed header ({v.Length} chars) does not unwrap");
            }
            Assert.True(worstVar < 1000, $"work factor: every malformed header returned fast (worst {worstVar} ms)");

            // lockout: past the cap of consecutive failed attempts even the correct password is
            // refused, on the store-level unlock path too, until the process restarts
            File.WriteAllText(HistoryCrypto.KeyPath(dir), wrap);
            var locked = new History(dir);
            locked.Load();
            Assert.True(locked.NeedsPassword, "work factor: the password-wrapped store asks for the password");
            ResetAttempts();
            for (var i = 0; i < maxAttempts; i++)
                Assert.True(!locked.LoadWithPassword("wrong"),
                    $"work factor: failed unlock attempt {i + 1}/{maxAttempts} is rejected");
            Assert.True(!locked.LoadWithPassword("hunter2"),
                "work factor: past the attempt cap even the correct password is refused (lockout)");
            ResetAttempts();
            Assert.True(locked.LoadWithPassword("hunter2") && locked.Entries.Count == 1
                && locked.Entries[0].Source == "locked one",
                "work factor: once the counter is cleared the correct password unlocks again");
            ResetAttempts();
        }
        finally
        {
            ResetAttempts();
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void HistoryUnlockLockoutIsScopedPerProfileDirectory()
    {
        HistoryCrypto.ResetUnlockAttempts();
        try
        {
            var dek = new byte[32];
            Array.Fill(dek, (byte)0x42);
            var header = HistoryCrypto.WrapPassword(dek, "correct");

            var dirA = Path.Combine(Path.GetTempPath(), "hakata-lockout-a-" + Guid.NewGuid().ToString("n"));
            var dirB = Path.Combine(Path.GetTempPath(), "hakata-lockout-b-" + Guid.NewGuid().ToString("n"));

            for (var i = 0; i < 10; i++)
                Assert.Null(HistoryCrypto.UnwrapPassword(header, "wrong", scope: dirA));

            Assert.True(HistoryCrypto.IsUnlockLockedOutFor(dirA));
            Assert.Equal(0, HistoryCrypto.RemainingUnlockAttempts(dirA));

            // Profile B must remain completely unaffected by Profile A's lockout.
            Assert.False(HistoryCrypto.IsUnlockLockedOutFor(dirB));
            Assert.Equal(10, HistoryCrypto.RemainingUnlockAttempts(dirB));
            var unlockedB = HistoryCrypto.UnwrapPassword(header, "correct", scope: dirB);
            Assert.NotNull(unlockedB);
            Assert.Equal(dek, unlockedB);
        }
        finally
        {
            HistoryCrypto.ResetUnlockAttempts();
        }
    }

    [Fact]
    public void HistoryRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var h = new History(dir);
        h.Add(new HistoryEntry { From = "en", To = "de", Source = "hello", Output = "hallo" });
        h.Add(new HistoryEntry { From = "auto", To = "fr", Source = "world", Output = "monde" });
        Assert.True(h.Entries.Count == 2 && h.Entries[0].Source == "world", "history: newest first");
        h.Entries[1].Favorite = true;
        h.Entries[1].TranslitSource = "haro";
        h.Entries[1].TranslitTarget = "hallo";
        h.Entries[1].AlternativesDescription = "plain";
        h.Entries[1].Alternatives = [new Alternative { Text = "Hi", Explanation = "shorter" }];
        h.Entries[1].Insights = [new WordInsight { Word = "hallo", Kind = "greeting",
            Alternatives = [new Alternative { Text = "Guten Tag", Explanation = "formal" }] }];
        h.Save();
        var reloaded = new History(dir);
        reloaded.Load();
        Assert.True(reloaded.Entries.Count == 2, "history: persisted");
        Assert.True(reloaded.Entries.Any(e => e.Favorite), "history: favorite persisted");
        Assert.True(reloaded.Entries[1].TranslitSource == "haro" && reloaded.Entries[1].TranslitTarget == "hallo",
            "history: transliteration persisted with its entry");
        Assert.True(reloaded.Entries[1].AlternativesDescription == "plain"
            && reloaded.Entries[1].Alternatives is [{ Text: "Hi", Explanation: "shorter" }],
            "history: alternatives persisted with their entry");
        Assert.True(reloaded.Entries[1].Insights is [{ Word: "hallo", Kind: "greeting", Alternatives: [{ Text: "Guten Tag" }] }],
            "history: word insights persisted with their entry");
        Assert.True(new HistoryEntry().Alternatives.Count == 0 && new HistoryEntry().Insights.Count == 0
            && new HistoryEntry { AlternativesJson = "{corrupt" }.Insights.Count == 0,
            "history: missing or corrupt extras read back as empty");
        Assert.True(reloaded.Entries[0].Route == "Detect Language → French", "history: route renders");
        Assert.True(reloaded.Entries[1].Route == "English → German", "history: route renders known pair");
        reloaded.Clear();
        Assert.True(reloaded.Entries.Count == 0, "history: clear");
        try { Directory.Delete(dir, true); } catch (Exception) { }

        var customDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var custom = new History(customDir); // directory does not exist yet
        custom.Add(new HistoryEntry { From = "en", To = "de", Source = "x", Output = "y" });
        Assert.True(File.Exists(Path.Combine(customDir, "history.db")), "history: custom dir is created on save");
        if (!OperatingSystem.IsWindows())
            Assert.True((File.GetUnixFileMode(Path.Combine(customDir, "history.db")) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                "history: history.db is owner-only off Windows");
        if (!OperatingSystem.IsWindows())
        {
            // read after the bytes landed: the dir must already be 0700 when the temp files exist
            const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            const UnixFileMode SessionPermissions = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.True(File.GetUnixFileMode(customDir) == SessionPermissions,
                "history: the data dir is 0700 before the snapshot temp file lands");
            Assert.True(File.GetUnixFileMode(Path.Combine(customDir, "history.db")) == OwnerOnly,
                "history: history.db is 0600 off Windows");
            new History(customDir).Load(); // exercises the decrypted load temp file too
            Assert.True(Directory.GetFiles(customDir, "history.db.tmp-*").Length == 0
                  && Directory.GetFiles(customDir, "*.check").Length == 0
                  && Directory.GetFiles(customDir, "*.load-*").Length == 0,
                "history: save and load leave no plaintext temp, check or load files behind");
            Assert.True(!Directory.Exists(Path.Combine(customDir, ".tmp"))
                  || Directory.GetFiles(Path.Combine(customDir, ".tmp")).Length == 0,
                "history: the .tmp scratch subdir is empty after save and load");
        }
        try { Directory.Delete(customDir, true); } catch (Exception) { }

        // env-home dir mode (#0055): the profile dir keeps the user's 0755, so the plaintext
        // snapshot temp must live in the 0700 .tmp subdir, never in the dir itself
        if (!OperatingSystem.IsWindows())
        {
            var homeDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
            var previousHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
            try
            {
                Environment.SetEnvironmentVariable("HAKATA_HOME", homeDir);
                Directory.CreateDirectory(homeDir);
                const UnixFileMode Wide = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // 0755
                File.SetUnixFileMode(homeDir, Wide);
                var envHome = new History(homeDir);
                envHome.Add(new HistoryEntry { From = "en", To = "de", Source = "secret temp", Output = "geheim temp" });
                var tmpSub = Path.Combine(homeDir, ".tmp");
                Assert.True(File.GetUnixFileMode(homeDir) == Wide,
                    "history: env-home dir mode keeps the user's 0755 on the profile dir");
                Assert.True(Directory.Exists(tmpSub)
                      && File.GetUnixFileMode(tmpSub) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute),
                    "history: the .tmp scratch subdir is 0700 even in env-home dir mode");
                Assert.True(Directory.GetFiles(homeDir, "history.db.tmp-*").Length == 0
                      && Directory.GetFiles(homeDir, "history.db.load-*").Length == 0
                      && Directory.GetFiles(homeDir, "*.enc").Length == 0
                      && Directory.GetFiles(homeDir, "*.check").Length == 0,
                    "history: no plaintext temp sits in the 0755 profile dir after a save");
                // a killed save leaves its temp in .tmp; the next Load sweeps it once it is old -
                // a fresh temp may belong to an in-flight save and must be left alone
                File.WriteAllBytes(Path.Combine(tmpSub, "history.db.tmp-stale"), new byte[] { 1, 2, 3 });
                File.WriteAllBytes(Path.Combine(tmpSub, "history.db.tmp-stale.enc"), new byte[] { 4, 5, 6 });
                File.WriteAllBytes(Path.Combine(tmpSub, "history.db.load-stale"), new byte[] { 7, 8, 9 });
                File.WriteAllBytes(Path.Combine(tmpSub, "history.db.tmp-live"), new byte[] { 10, 11 });
                var hourAgo = DateTime.UtcNow - TimeSpan.FromHours(1);
                File.SetLastWriteTimeUtc(Path.Combine(tmpSub, "history.db.tmp-stale"), hourAgo);
                File.SetLastWriteTimeUtc(Path.Combine(tmpSub, "history.db.tmp-stale.enc"), hourAgo);
                File.SetLastWriteTimeUtc(Path.Combine(tmpSub, "history.db.load-stale"), hourAgo);
                new History(homeDir).Load();
                Assert.True(!File.Exists(Path.Combine(tmpSub, "history.db.tmp-stale"))
                      && !File.Exists(Path.Combine(tmpSub, "history.db.tmp-stale.enc"))
                      && !File.Exists(Path.Combine(tmpSub, "history.db.load-stale")),
                    "history: Load sweeps stale snapshot temp files from .tmp");
                Assert.True(File.Exists(Path.Combine(tmpSub, "history.db.tmp-live")),
                    "history: Load leaves a fresh (in-flight save) temp file alone");
            }
            finally
            {
                Environment.SetEnvironmentVariable("HAKATA_HOME", previousHome);
                try { Directory.Delete(homeDir, true); } catch (Exception) { }
            }
        }

        // #0061: a plaintext store is refused wherever it sits - never loaded, never re-encrypted
        // in place; like any unreadable store it is kept aside under history.db.unreadable*
        if (!OperatingSystem.IsWindows())
        {
            var prevHome = Environment.GetEnvironmentVariable("HAKATA_HOME");
            try
            {
                // a valid plaintext store with a canary row, built from a scratch profile's snapshot
                var scratch = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
                using (var hs = new History(scratch))
                {
                    hs.Load();
                    hs.Add(new HistoryEntry { From = "en", To = "de", Source = "canary-plain-0061", Output = "x" });
                }
                var plain = HistoryCrypto.Decrypt(HistoryCrypto.LoadKey(scratch)!, File.ReadAllBytes(Path.Combine(scratch, "history.db")), HistoryCrypto.HistoryAad);
                Directory.Delete(scratch, true);

                foreach (var wideMode in new[] { true, false })
                {
                    var planted = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
                    Directory.CreateDirectory(planted);
                    File.SetUnixFileMode(planted, wideMode
                        ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                          | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite // 0777
                        : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); // 0700
                    File.WriteAllBytes(Path.Combine(planted, "history.db"), plain);
                    Environment.SetEnvironmentVariable("HAKATA_HOME", planted);
                    using (var hp = new History(planted))
                    {
                        hp.Load();
                        Assert.True(!hp.Entries.Any(e => e.Source.Contains("canary-plain-0061"))
                              && hp.RecoveryNotice is { Length: > 0 },
                            "history #0061: a plaintext store is refused, not loaded");
                        Assert.True(File.Exists(Path.Combine(planted, "history.db.unreadable"))
                              && File.ReadAllText(Path.Combine(planted, "history.db.unreadable")).Contains("canary-plain-0061")
                              && !File.Exists(Path.Combine(planted, "history.db")),
                            "history #0061: the planted plaintext store is kept aside, neither loaded nor re-encrypted");
                        Assert.True((File.GetUnixFileMode(Path.Combine(planted, "history.db.unreadable"))
                               & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0,
                            "history #0061: the moved-aside plaintext copy is owner-only, not world-readable");
                    }
                    Directory.Delete(planted, true);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("HAKATA_HOME", prevHome);
            }
        }

        // a store that cannot be written says so instead of failing silently
        var blockedDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(blockedDir);
        Directory.CreateDirectory(Path.Combine(blockedDir, "history.db")); // a directory where the database must go
        var blocked = new History(blockedDir);
        blocked.Add(new HistoryEntry { From = "en", To = "de", Source = "x", Output = "y" });
        Assert.True(blocked.SaveNotice is { Length: > 0 } && blocked.SaveNotice.Contains("could not be saved"),
            "history: a failed save is reported, not swallowed");
        try { Directory.Delete(blockedDir, true); } catch (Exception) { }

        // #10: a mutation on a store that cannot be written still raises Changed (retention follows it)
        var roDir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        var seed = new History(roDir);
        seed.Add(new HistoryEntry { From = "en", To = "de", Source = "a", Output = "b" });
        File.Delete(HistoryCrypto.KeyPath(roDir)); // an encrypted store without its key is not writable
        var ro = new History(roDir);
        ro.Load();
        Assert.True(ro.RecoveryNotice is { Length: > 0 }, "history #10: the keyless store loads as not writable");
        var raised = 0;
        ro.Changed += () => raised++;
        ro.Add(new HistoryEntry { From = "en", To = "de", Source = "c", Output = "d" });
        Assert.True(raised == 1 && ro.Entries.Count == 1,
            "history #10: Add on a non-writable store still raises Changed");
        try { Directory.Delete(roDir, true); } catch (Exception) { }

        // a cut at the limit never splits a surrogate pair
        var astral = new HistoryEntry { Source = new string('a', 89) + "😀" + new string('b', 10) };
        Assert.True(!char.IsSurrogate(astral.Preview[^2]), "history: the preview cut never splits a surrogate pair");

    }

    /// <summary>The save's temp-snapshot read-back is capped on the open handle: a snapshot over
    /// the store cap aborts the save safely (previous history.db kept byte-identical, temps
    /// cleaned, failure reported) instead of sizing buffers from the temp file, and a normal
    /// save/load round-trip is unchanged.</summary>
    [Fact]
    public void SaveSnapshotReadCap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(dir);
            // a normal save writes the store and reloads (round trip unchanged)
            var h = new History(dir);
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "hello", Output = "hallo" });
            var dbPath = Path.Combine(dir, "history.db");
            Assert.True(h.SaveNotice is null && File.Exists(dbPath), "save temp cap: a normal save writes history.db with no notice");
            var reloaded = new History(dir);
            reloaded.Load();
            Assert.True(reloaded.Entries.Count == 1 && reloaded.Entries[0].Source == "hello" && reloaded.RecoveryNotice is null,
                "save temp cap: a normal save reloads");
            var before = File.ReadAllBytes(dbPath);

            // 200 huge entries push the VACUUM temp past the store cap: the read-back is refused,
            // the save aborts, and the previous store survives untouched
            for (var i = 0; i < 200; i++)
                h.Entries.Insert(0, new HistoryEntry { From = "en", To = "de", Source = "s", Output = new string('x', 350_000) });
            h.Save();
            Assert.True(h.SaveNotice is { Length: > 0 } && h.SaveNotice.Contains("could not be saved"),
                "save temp cap: an over-cap snapshot aborts the save with a notice");
            Assert.True(File.Exists(dbPath) && File.ReadAllBytes(dbPath).SequenceEqual(before),
                "save temp cap: the previous history.db is kept byte-identical after an aborted save");
            var tmpDir = Path.Combine(dir, ".tmp");
            Assert.True(!Directory.Exists(tmpDir) || Directory.GetFiles(tmpDir).Length == 0,
                "save temp cap: an aborted save leaves no temp files behind");

            // the store still saves and reloads afterwards
            h.Entries.Clear();
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "after", Output = "danach" });
            var again = new History(dir);
            again.Load();
            Assert.True(again.Entries.Count == 1 && again.Entries[0].Source == "after" && again.RecoveryNotice is null,
                "save temp cap: a small save after the aborted one persists and reloads");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>IsPasswordKeyFile must treat oversized or unreadable key files as non-password instead of throwing.</summary>
    [Fact]
    public void IsPasswordKeyFileHandlesOversizedAndLocked()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var keyPath = HistoryCrypto.KeyPath(dir);
            using (var fs = new FileStream(keyPath, FileMode.Create, FileAccess.Write, FileShare.None))
                fs.SetLength(StoreFile.MaxStoreBytes + 1024);
            Assert.False(HistoryCrypto.IsPasswordKeyFile(dir), "oversized history.key returns false");

            File.WriteAllText(keyPath, "pwd:v1:abc");
            using (var locked = new FileStream(keyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.False(HistoryCrypto.IsPasswordKeyFile(dir), "locked history.key returns false");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>Concurrent Add and Save calls on History must not throw collection-modified or SQLite anchor races.</summary>
    [Fact]
    public async Task HistoryConcurrentAddAndSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using var h = new History(dir);
            h.Load();
            var workers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
            {
                for (var i = 0; i < 10; i++)
                {
                    h.Add(new HistoryEntry { From = "en", To = "de", Source = $"s-{w}-{i}", Output = $"o-{w}-{i}" });
                    h.Save();
                }
            })).ToArray();
            await Task.WhenAll(workers);
            Assert.Equal(40, h.Entries.Count);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void HistoryEntryPreviewsRouteAndToolTip()
    {
        var multiline = new HistoryEntry
        {
            From = "en",
            To = "zh_tw",
            Source = "  first line\r\n\tsecond\t\tline  ",
            Output = "  erste\nZeile\t\tzweite  ",
            PromptTokens = 10,
            CompletionTokens = 20,
            Cost = 0.0042,
        };
        Assert.Equal("first line second line", multiline.Preview);
        Assert.Equal("erste Zeile zweite", multiline.OutputPreview);
        Assert.True(multiline.HasOutputPreview);
        Assert.Equal("EN → ZH-TW", multiline.RouteShort);
        Assert.Equal("English → Chinese (Traditional)", multiline.Route);
        Assert.Contains("English → Chinese (Traditional)", multiline.RowToolTip);
        Assert.Contains("first line", multiline.RowToolTip);
        Assert.Contains("second", multiline.RowToolTip);
        Assert.Contains("→", multiline.RowToolTip);
        Assert.Contains("↑10 ↓20 tokens", multiline.RowToolTip);
        Assert.Contains("~$0.0042", multiline.RowToolTip);

        var emptyOut = new HistoryEntry { From = "auto", To = "de", Source = "hello", Output = "   " };
        Assert.Equal("", emptyOut.OutputPreview);
        Assert.False(emptyOut.HasOutputPreview);
        Assert.Equal("Auto → DE", emptyOut.RouteShort);

        var raised = new List<string>();
        emptyOut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? "");
        emptyOut.Output = "hallo";
        Assert.Contains(nameof(HistoryEntry.OutputPreview), raised);
        Assert.Contains(nameof(HistoryEntry.HasOutputPreview), raised);
        Assert.Contains(nameof(HistoryEntry.RowToolTip), raised);
    }

    [Fact]
    public void HistoryViewModelUxAndGuards()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        try
        {
            using var history = new History(dir);
            var copied = new List<string>();
            var vm = new HistoryViewModel(history, _ => { }, _ => { }, text =>
            {
                copied.Add(text);
                return Task.CompletedTask;
            });

            // Clear on empty history must stay disabled and never arm Confirm?
            Assert.False(vm.HasEntries);
            Assert.False(vm.ClearCommand.CanExecute(null));
            vm.ClearCommand.Execute(null);
            Assert.False(vm.ClearArmed);
            Assert.Equal("Clear", vm.ClearButtonText);
            Assert.Equal("All", vm.AllTabLabel);
            Assert.Equal("Favorites", vm.FavTabLabel);
            Assert.Equal(MaterialIconKind.History, vm.EmptyIcon);

            var e1 = new HistoryEntry { From = "en", To = "de", Source = "one", Output = "eins", Favorite = true, Cost = 0.01 };
            var e2 = new HistoryEntry { From = "en", To = "fr", Source = "two", Output = "deux", Favorite = false };
            history.Add(e1);
            history.Add(e2);
            vm.Refresh();

            Assert.True(vm.HasEntries);
            Assert.True(vm.ClearCommand.CanExecute(null));
            Assert.Equal("All (2)", vm.AllTabLabel);
            Assert.Equal("Favorites (1)", vm.FavTabLabel);
            Assert.Equal("2 entries · ~$0.0100 spent", vm.SummaryLabel);
            Assert.Equal("~$0.0100 spent", vm.SpendLabel);

            // Search match count and empty icon states
            vm.SearchText = "eins";
            Assert.Equal("1 of 2", vm.SearchMatchLabel);
            vm.SearchText = "no-such-match";
            Assert.Equal("0 of 2", vm.SearchMatchLabel);
            Assert.Equal(MaterialIconKind.Magnify, vm.EmptyIcon);
            vm.SearchText = "";

            // Multi-select FavoriteText/FavoriteIcon reflects batch action (star if any unstarred), even when Current is starred
            vm.Current = e1;
            vm.SetSelection([e1]);
            Assert.False(vm.HasMultiSelection);
            Assert.False(vm.ShowDeleteInFooter);
            Assert.Equal("Unfavorite", vm.FavoriteText);
            Assert.Equal(MaterialIconKind.Star, vm.FavoriteIcon);

            vm.SetSelection([e1, e2]);
            Assert.True(vm.HasMultiSelection);
            Assert.True(vm.ShowDeleteInFooter);
            Assert.Equal("Favorite", vm.FavoriteText);
            Assert.Equal(MaterialIconKind.StarOutline, vm.FavoriteIcon);
            vm.ToggleFavoriteCommand.Execute(null);
            Assert.True(e1.Favorite && e2.Favorite);
            Assert.Equal("Unfavorite", vm.FavoriteText);
            Assert.Equal(MaterialIconKind.Star, vm.FavoriteIcon);

            // Copy commands route selected entry text without touching workspace
            vm.SetSelection([e2]);
            vm.CopyOutputForCommand.Execute(e1);
            vm.CopyTranslationCommand.Execute(null);
            vm.CopySourceCommand.Execute(null);
            Assert.Equal(["eins", "deux", "two"], copied);

            var clearedEvents = 0;
            vm.SelectionCleared += () => clearedEvents++;
            vm.ClearSelectionCommand.Execute(null);
            Assert.Equal(1, clearedEvents);
            Assert.Empty(vm.Selection);
            Assert.Null(vm.SelectedEntry);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    [AvaloniaFact]
    public void HistorySidebarUiKeyboardAndCopyTest()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        var history = services.GetRequiredService<History>();
        history.Clear();
        var e1 = new HistoryEntry { From = "en", To = "de", Source = "alpha\nline", Output = "alfa\nlinie" };
        var e2 = new HistoryEntry { From = "en", To = "fr", Source = "beta", Output = "bêta" };
        history.Add(e1);
        history.Add(e2);
        window.ViewModel.History.Refresh();

        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var sidebar = window.FindControl<HistorySidebar>("SidebarView")!;
        var allTab = sidebar.FindControl<ToggleButton>("AllTab")!;
        var searchBox = sidebar.FindControl<TextBox>("HistorySearch")!;
        var historyList = sidebar.FindControl<ListBox>("HistoryList")!;
        var emptyLabel = sidebar.FindControl<TextBlock>("HistoryEmpty")!;
        var selectionLabel = sidebar.FindControl<TextBlock>("SelectionCountLabel")!;
        var deleteBtn = sidebar.FindControl<IconButton>("DeleteSelectedButton")!;
        var clearBtn = sidebar.FindControl<IconButton>("ClearHistoryButton")!;

        Assert.Equal("All (2)", (allTab.Content as TextBlock)?.Text);
        Assert.NotNull(searchBox.InnerLeftContent);

        // Esc inside HistorySearch clears SearchText
        searchBox.Text = "no-match-xyz";
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(emptyLabel.IsVisible);
        searchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = searchBox });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal("", window.ViewModel.History.SearchText);
        Assert.False(emptyLabel.IsVisible);

        // Selecting one item shows accent left stripe and keeps Clear visible (no "1 selected" banner)
        historyList.SelectedItem = e2;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(selectionLabel.IsVisible);
        Assert.True(clearBtn.IsVisible);
        Assert.False(deleteBtn.IsVisible);

        var selectedItem = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
            .OfType<ListBoxItem>()
            .FirstOrDefault(i => ReferenceEquals(i.DataContext, e2) && i.IsSelected);
        Assert.NotNull(selectedItem);
        var rowBorder = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(selectedItem!)
            .OfType<Border>()
            .FirstOrDefault(b => b.Name == "Row");
        Assert.NotNull(rowBorder);
        Assert.Equal(new Thickness(3, 0, 0, 0), rowBorder!.BorderThickness);

        // Copy from history sets Status = "Copied" without overwriting current workspace source/output
        window.ViewModel.InputText = "workspace source";
        window.ViewModel.OutputText = "workspace output";
        var contextMenuHeaders = historyList.ContextMenu!.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToList();
        Assert.Contains("Copy translation", contextMenuHeaders);
        Assert.Contains("Copy source", contextMenuHeaders);
        window.ViewModel.History.CopyOutputForCommand.Execute(e1);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal("Copied", window.ViewModel.Status);
        Assert.Equal("workspace source", window.ViewModel.InputText);
        Assert.Equal("workspace output", window.ViewModel.OutputText);

        // Multi-selection shows SelectionCountLabel + Delete button; Esc clears selection
        historyList.SelectedItems!.Add(e1);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(selectionLabel.IsVisible);
        Assert.True(deleteBtn.IsVisible);
        Assert.False(clearBtn.IsVisible);
        historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = historyList });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Empty(window.ViewModel.History.Selection);
        Assert.Empty(historyList.SelectedItems!);

        // Delete key arms then Esc disarms; Delete twice removes selected item
        historyList.SelectedItem = e2;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete, Source = historyList });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(window.ViewModel.History.DeleteArmed);
        Assert.True(deleteBtn.IsVisible);
        historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = historyList });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(window.ViewModel.History.DeleteArmed);
        Assert.Equal(2, history.Entries.Count);

        historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete, Source = historyList });
        historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete, Source = historyList });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Single(history.Entries);

        // Clear remaining entry, then ClearHistoryButton must be disabled
        clearBtn.Command!.Execute(null);
        clearBtn.Command!.Execute(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Empty(history.Entries);
        Assert.False(clearBtn.IsEnabled);

        window.Close();
    }

    [Fact]
    public void HistorySearchMultiTokenAndJsonNoiseTest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-hist-search-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using var history = new History(dir);
            var e1 = new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "good morning",
                Output = "bonjour",
                Alternatives = [new Alternative { Text = "salut", Explanation = "casual greeting" }],
                Insights = [new WordInsight { Word = "morning", Kind = "noun" }],
            };
            var e2 = new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "hello world",
                Output = "hallo welt",
            };
            history.Add(e2);
            history.Add(e1);

            var vm = new HistoryViewModel(history, _ => { }, _ => { });

            // Multi-word AND search across fields (source + route, reversed order)
            vm.SearchText = "french morning";
            Assert.Single(vm.Entries);
            Assert.Same(e1, vm.Entries[0]);

            vm.SearchText = "world hello";
            Assert.Single(vm.Entries);
            Assert.Same(e2, vm.Entries[0]);

            // JSON keys ("Explanation", "Kind") must not cause false matches; values still match
            vm.SearchText = "Explanation";
            Assert.Empty(vm.Entries);

            vm.SearchText = "casual";
            Assert.Single(vm.Entries);
            Assert.Same(e1, vm.Entries[0]);

            // Updating Alternatives invalidates the cached extras search text
            e1.Alternatives = [new Alternative { Text = "coucou", Explanation = "playful" }];
            vm.SearchText = "playful";
            Assert.Single(vm.Entries);
            Assert.Same(e1, vm.Entries[0]);

            // Record value equality is unaffected by the side-table search cache
            var clone = e2 with { };
            _ = e2.CachedRoute;
            Assert.Equal(e2, clone);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HistoryViewModelPreservesSaveNoticeOnMutation()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var e1 = new HistoryEntry { From = "en", To = "de", Source = "one", Output = "eins" };
            using var history = new History(dir);
            history.Add(e1);
            // Block subsequent saves by replacing history.db with a directory.
            File.Delete(Path.Combine(dir, "history.db"));
            Directory.CreateDirectory(Path.Combine(dir, "history.db"));

            var reported = new List<string>();
            var vm = new HistoryViewModel(history, msg => reported.Add(msg), _ => { });
            vm.Refresh();
            vm.SetSelection([e1]);
            reported.Clear();

            vm.ToggleFavoriteCommand.Execute(null);
            // The save-failure notice must be the final reported message, not overwritten by a routine status.
            Assert.NotEmpty(reported);
            Assert.Contains("could not be saved", reported[^1], StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HistoryContextMenuArmedDeleteDoesNotLeakIntoFooter()
    {
        using var history = new History();
        var entry = new HistoryEntry { From = "en", To = "fr", Source = "one", Output = "un" };
        history.Add(entry);
        var vm = new HistoryViewModel(history, _ => { }, _ => { });
        vm.SelectedEntry = entry;

        vm.IsContextMenuOpen = true;
        vm.DeleteSelectedCommand.Execute(null); // arm from context menu
        Assert.True(vm.DeleteArmed);
        Assert.False(vm.ShowDeleteInFooter);

        // Dismissing context menu disarms and keeps footer on Clear.
        vm.IsContextMenuOpen = false;
        vm.Disarm();
        Assert.False(vm.DeleteArmed);
        Assert.False(vm.ShowDeleteInFooter);
    }

    [Fact]
    public void HistoryCryptoDecryptRejectsOversizedPayloadBeforeAllocating()
    {
        var key = new byte[32];
        var oversized = new byte[StoreFile.MaxStoreBytes + 1];
        Assert.Throws<CryptographicException>(() => HistoryCrypto.Decrypt(key, oversized));
    }

    [Fact]
    public async Task ConcurrentHistoryRemoveAndMutationsPersistAtomically()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-conc-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            using var history = new History(dir);
            var seeded = Enumerable.Range(0, 12)
                .Select(i => new HistoryEntry { From = "en", To = "de", Source = $"src-{i}", Output = $"out-{i}" })
                .ToList();
            foreach (var e in seeded)
                history.Add(e);

            var toRemove = seeded.Where((_, idx) => idx % 2 == 0).ToList();
            var toKeep = seeded.Where((_, idx) => idx % 2 == 1).ToList();

            var mutateTask = Task.Run(() =>
            {
                for (var round = 0; round < 5; round++)
                {
                    foreach (var entry in seeded)
                    {
                        history.AddCost(entry, 0.01);
                        history.SaveTransliteration(entry, "s", $"t-{round}");
                    }
                }
            }, TestContext.Current.CancellationToken);

            var removeTask = Task.Run(() =>
            {
                foreach (var entry in toRemove)
                    history.Remove([entry]);
            }, TestContext.Current.CancellationToken);

            await Task.WhenAll(mutateTask, removeTask);

            Assert.Equal(toKeep.Count, history.Entries.Count);
            foreach (var kept in toKeep)
                Assert.Contains(kept, history.Entries);

            using var reloaded = new History(dir);
            reloaded.Load();
            Assert.Null(reloaded.RecoveryNotice);
            Assert.Equal(toKeep.Count, reloaded.Entries.Count);
            Assert.All(reloaded.Entries, e => Assert.StartsWith("t-", e.TranslitTarget, StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public void HistoryEntryLocalizationChangedUpdatesRowBindings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-loc-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var previous = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            using var history = new History(dir);
            var entry = new HistoryEntry { From = "auto", To = "en", Source = "hello", Output = "hallo" };
            history.Add(entry);
            var vm = new HistoryViewModel(history, _ => { }, _ => { });
            vm.Refresh();

            var initialRouteShort = entry.RouteShort;
            Assert.Equal("Auto → EN", initialRouteShort);

            var raised = new List<string>();
            entry.PropertyChanged += (_, e) => { if (e.PropertyName is not null) raised.Add(e.PropertyName); };

            Loc.Instance.Apply("ru");

            Assert.Contains(nameof(HistoryEntry.RouteShort), raised);
            Assert.Contains(nameof(HistoryEntry.AgoShort), raised);
            Assert.Contains(nameof(HistoryEntry.RowToolTip), raised);
            Assert.Contains(nameof(HistoryEntry.Route), raised);
            Assert.Equal($"{Loc.T("Models_History_Auto")} → EN", entry.RouteShort);
            Assert.NotEqual(initialRouteShort, entry.RouteShort);
        }
        finally
        {
            Loc.Instance.Apply(previous);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HistoryViewModelSelectWithoutRestoreAndDisarmClearsConfirmStatus()
    {
        using var history = new History();
        var e1 = new HistoryEntry { From = "en", To = "de", Source = "one", Output = "eins" };
        var e2 = new HistoryEntry { From = "en", To = "fr", Source = "two", Output = "deux" };
        history.Add(e1);
        history.Add(e2);

        var restored = new List<HistoryEntry>();
        var vm = new HistoryViewModel(history, _ => { }, restored.Add);

        vm.SelectWithoutRestore(e1);
        Assert.Same(e1, vm.SelectedEntry);
        Assert.Empty(restored);

        vm.RestoreEntry(e1);
        Assert.Single(restored);
        Assert.Same(e1, restored[0]);

        // UX-02: Disarm clears confirmation prompt from TranslateViewModel.Status while preserving unrelated status.
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-ux02-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { PersistenceDisabled = true };
            using var h2 = new History(dir);
            h2.Add(e1);
            using var http = new System.Net.Http.HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var mainVm = new TranslateViewModel(new SettingsService(settings), h2,
                new TranslationCoordinator(provider, settings, h2), provider, new FakeRecorder(), new FakePlayer());

            mainVm.History.SelectedEntry = e1;
            mainVm.History.DeleteSelectedCommand.Execute(null);
            Assert.True(mainVm.History.DeleteArmed);
            Assert.Equal(Loc.T("VM_History_DeleteConfirmOne"), mainVm.Status);

            mainVm.History.Disarm();
            Assert.False(mainVm.History.DeleteArmed);
            Assert.Equal("", mainVm.Status);

            // Unrelated status must remain intact when Disarm runs.
            mainVm.History.ClearCommand.Execute(null);
            Assert.True(mainVm.History.ClearArmed);
            mainVm.Status = "Custom unrelated status";
            mainVm.History.Disarm();
            Assert.Equal("Custom unrelated status", mainVm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HistorySetSelectionDisarmsDeleteAndClearsConfirmStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-chal02-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { PersistenceDisabled = true };
            using var history = new History(dir);
            var e1 = new HistoryEntry { From = "en", To = "de", Source = "one", Output = "eins" };
            var e2 = new HistoryEntry { From = "en", To = "fr", Source = "two", Output = "deux" };
            var e3 = new HistoryEntry { From = "en", To = "es", Source = "three", Output = "tres" };
            history.Add(e1);
            history.Add(e2);
            history.Add(e3);

            using var http = new System.Net.Http.HttpClient();
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var mainVm = new TranslateViewModel(new SettingsService(settings), history,
                new TranslationCoordinator(provider, settings, history), provider, new FakeRecorder(), new FakePlayer());

            mainVm.History.SetSelection([e1, e2]);
            mainVm.History.DeleteSelectedCommand.Execute(null);
            Assert.True(mainVm.History.DeleteArmed);
            Assert.Equal(Loc.T("VM_History_DeleteConfirmMany", 2), mainVm.Status);

            // Adding a 3rd item via Ctrl+Click (SetSelection without SelectedEntry change) must disarm and clear stale confirm status.
            mainVm.History.SetSelection([e1, e2, e3]);
            Assert.False(mainVm.History.DeleteArmed);
            Assert.Equal("", mainVm.Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    sealed class NonSeekableUtf8Stream(byte[] data, int chunkSize = 3) : Stream
    {
        int pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (pos >= data.Length) return 0;
            var take = Math.Min(Math.Min(count, chunkSize), data.Length - pos);
            Array.Copy(data, pos, buffer, offset, take);
            pos += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    class DropStorageFileProxy : DispatchProxy
    {
        public string FileName { get; set; } = "drop.txt";
        public string? LocalPath { get; set; }
        public Func<Task<Stream>>? OpenStream { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => FileName,
            "get_Path" => LocalPath is not null ? new Uri(LocalPath) : new Uri($"content://virtual/{FileName}"),
            "TryGetLocalPath" => LocalPath,
            "OpenReadAsync" => OpenStream is not null ? OpenStream() : Task.FromResult<Stream>(new MemoryStream()),
            "Dispose" => null,
            _ => null,
        };
    }

    static IStorageFile FakeDropFile(string name, string? localPath = null, Func<Task<Stream>>? openStream = null)
    {
        var proxy = DispatchProxy.Create<IStorageFile, DropStorageFileProxy>();
        var handler = (DropStorageFileProxy)(object)proxy;
        handler.FileName = name;
        handler.LocalPath = localPath;
        handler.OpenStream = openStream;
        return proxy;
    }

    [Fact]
    public async Task StoreFileAndDropFileLoaderRespectShareAndByteCapAndVirtualExceptions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-test-drop-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Open file held with FileShare.ReadWrite fails default StoreFile.OpenReadCapped (strict store posture)
            //    but succeeds through DropFileLoader (allowReadWriteShare: true).
            var sharedPath = Path.Combine(dir, "open-in-editor.txt");
            using (var writer = new FileStream(sharedPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                var bytes = Encoding.UTF8.GetBytes("hello shared drop");
                writer.Write(bytes, 0, bytes.Length);
                writer.Flush();

                // On Unix .NET takes the same shared advisory lock for every mode but FileShare.None, so these never conflict.
                if (OperatingSystem.IsWindows())
                    Assert.Throws<IOException>(() => StoreFile.OpenReadCapped(sharedPath, 1024));

                var dropShared = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("open-in-editor.txt", localPath: sharedPath));
                Assert.NotNull(dropShared);
                Assert.False(dropShared!.Value.IsError);
                Assert.Equal("hello shared drop", dropShared.Value.Text);
            }

            // 2. Non-seekable UTF-8 stream enforces exact byte cap (6 chars = 12 UTF-8 bytes > 10-byte cap).
            var utf8Bytes = Encoding.UTF8.GetBytes("éééééé");
            Assert.Equal(12, utf8Bytes.Length);
            using (var stream = new NonSeekableUtf8Stream(utf8Bytes))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => StoreFile.ReadAllTextCappedAsync(stream, 10));
            }

            // Exact-at-cap succeeds.
            using (var exactStream = new NonSeekableUtf8Stream(utf8Bytes))
            {
                var exactText = await StoreFile.ReadAllTextCappedAsync(exactStream, 12);
                Assert.Equal("éééééé", exactText);
            }

            // Virtual IStorageFile over DropFileLoader exceeding MaxDropBytes reports Main_DropTooLargeError.
            var tooBigBytes = new byte[DropFileLoader.MaxDropBytes + 1];
            Array.Fill(tooBigBytes, (byte)'a');
            var tooBigResult = await DropFileLoader.LoadDroppedFileAsync(
                FakeDropFile("huge.txt", openStream: () => Task.FromResult<Stream>(new NonSeekableUtf8Stream(tooBigBytes, 8192))));
            Assert.NotNull(tooBigResult);
            Assert.True(tooBigResult!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropTooLargeError", "huge.txt"), tooBigResult.Value.StatusMessage);

            // 3. Virtual IStorageFile throwing NotSupportedException / InvalidOperationException maps to Main_DropReadError.
            var notSup = await DropFileLoader.LoadDroppedFileAsync(
                FakeDropFile("virtual.txt", openStream: () => Task.FromException<Stream>(new NotSupportedException("virtual"))));
            Assert.NotNull(notSup);
            Assert.True(notSup!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropReadError", "virtual.txt"), notSup.Value.StatusMessage);

            var invOp = await DropFileLoader.LoadDroppedFileAsync(
                FakeDropFile("virtual2.txt", openStream: () => Task.FromException<Stream>(new InvalidOperationException("unavailable"))));
            Assert.NotNull(invOp);
            Assert.True(invOp!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropReadError", "virtual2.txt"), invOp.Value.StatusMessage);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    class DropStorageFolderProxy : DispatchProxy
    {
        public string FolderName { get; set; } = "";
        public string? LocalPath { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Name" => FolderName,
            "get_Path" => LocalPath is not null ? new Uri(LocalPath) : new Uri($"file:///virtual/{FolderName}"),
            "TryGetLocalPath" => LocalPath,
            "Dispose" => null,
            _ => null,
        };
    }

    static IStorageFolder FakeDropFolder(string name, string? localPath = null)
    {
        var proxy = DispatchProxy.Create<IStorageFolder, DropStorageFolderProxy>();
        var handler = (DropStorageFolderProxy)(object)proxy;
        handler.FolderName = name;
        handler.LocalPath = localPath;
        return proxy;
    }

    [Fact]
    public async Task DropFileLoaderHandlesEncodingBomCapAndErrorBoundaries()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "hakata-drop-bounds-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. 0-byte file
            var emptyPath = Path.Combine(dir, "zero.txt");
            await File.WriteAllBytesAsync(emptyPath, [], ct);
            var rZero = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("zero.txt", localPath: emptyPath));
            Assert.NotNull(rZero);
            Assert.Null(rZero!.Value.Text);
            Assert.False(rZero.Value.IsError);
            Assert.Equal(Loc.T("Main_DropEmptyError", "zero.txt"), rZero.Value.StatusMessage);

            // 2. UTF-8 BOM only
            var bomOnlyPath = Path.Combine(dir, "bom.txt");
            await File.WriteAllBytesAsync(bomOnlyPath, [0xEF, 0xBB, 0xBF], ct);
            var rBomOnly = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("bom.txt", localPath: bomOnlyPath));
            Assert.NotNull(rBomOnly);
            Assert.Null(rBomOnly!.Value.Text);
            Assert.False(rBomOnly.Value.IsError);

            // 3. UTF-16 LE with BOM (contains 0x00 high bytes in raw file, must decode cleanly)
            var utf16BomPath = Path.Combine(dir, "utf16bom.txt");
            await File.WriteAllBytesAsync(utf16BomPath, [0xFF, 0xFE, (byte)'H', 0x00, (byte)'i', 0x00], ct);
            var rUtf16Bom = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("utf16bom.txt", localPath: utf16BomPath));
            Assert.Equal("Hi", rUtf16Bom!.Value.Text);
            Assert.False(rUtf16Bom.Value.IsError);

            // 4. UTF-16 LE without BOM (NUL bytes detected as binary)
            var utf16NoBomPath = Path.Combine(dir, "utf16nobom.bin");
            await File.WriteAllBytesAsync(utf16NoBomPath, [(byte)'H', 0x00, (byte)'i', 0x00], ct);
            var rUtf16NoBom = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("utf16nobom.bin", localPath: utf16NoBomPath));
            Assert.True(rUtf16NoBom!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropBinaryError", "utf16nobom.bin"), rUtf16NoBom.Value.StatusMessage);

            // 5. Invalid UTF-8 bytes survive via replacement char without throwing
            var invalidUtf8Path = Path.Combine(dir, "invalid.txt");
            await File.WriteAllBytesAsync(invalidUtf8Path, [(byte)'A', 0x80, 0xE2, (byte)'B'], ct);
            var rInvalidUtf8 = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("invalid.txt", localPath: invalidUtf8Path));
            Assert.False(rInvalidUtf8!.Value.IsError);
            Assert.Contains("A", rInvalidUtf8.Value.Text);
            Assert.Contains("B", rInvalidUtf8.Value.Text);

            // 6. Binary NUL byte at MaxDropBytes - 1
            var nulNearEnd = new byte[DropFileLoader.MaxDropBytes];
            Array.Fill(nulNearEnd, (byte)'a');
            nulNearEnd[^1] = 0x00;
            var nulEndPath = Path.Combine(dir, "nulend.bin");
            await File.WriteAllBytesAsync(nulEndPath, nulNearEnd, ct);
            var rNulEnd = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("nulend.bin", localPath: nulEndPath));
            Assert.True(rNulEnd!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropBinaryError", "nulend.bin"), rNulEnd.Value.StatusMessage);

            // 7. Exact MaxDropBytes (1 MiB) loads cleanly; MaxDropBytes + 1 is rejected
            var exactCap = new byte[DropFileLoader.MaxDropBytes];
            Array.Fill(exactCap, (byte)'x');
            var exactPath = Path.Combine(dir, "exact.txt");
            await File.WriteAllBytesAsync(exactPath, exactCap, ct);
            var rExact = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("exact.txt", localPath: exactPath));
            Assert.False(rExact!.Value.IsError);
            Assert.Equal(DropFileLoader.MaxDropBytes, rExact.Value.Text!.Length);

            var overCap = new byte[DropFileLoader.MaxDropBytes + 1];
            Array.Fill(overCap, (byte)'x');
            var overPath = Path.Combine(dir, "over.txt");
            await File.WriteAllBytesAsync(overPath, overCap, ct);
            var rOver = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("over.txt", localPath: overPath));
            Assert.True(rOver!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropTooLargeError", "over.txt"), rOver.Value.StatusMessage);

            // 8. Non-existent local file -> Main_DropReadError
            var missingPath = Path.Combine(dir, "does-not-exist.txt");
            var rMissing = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("does-not-exist.txt", localPath: missingPath));
            Assert.True(rMissing!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropReadError", "does-not-exist.txt"), rMissing.Value.StatusMessage);

            // 9. Read-only file loads cleanly
            var roPath = Path.Combine(dir, "readonly.txt");
            await File.WriteAllTextAsync(roPath, "readonly content", ct);
            File.SetAttributes(roPath, FileAttributes.ReadOnly);
            try
            {
                var rRo = await DropFileLoader.LoadDroppedFileAsync(FakeDropFile("readonly.txt", localPath: roPath));
                Assert.False(rRo!.Value.IsError);
                Assert.Equal("readonly content", rRo.Value.Text);
            }
            finally
            {
                File.SetAttributes(roPath, FileAttributes.Normal);
            }

            // 10. Directory drop -> Main_DropFolderError
            var subDir = Path.Combine(dir, "sub");
            Directory.CreateDirectory(subDir);
            var rFolder = await DropFileLoader.LoadDroppedFileAsync(FakeDropFolder("sub", subDir));
            Assert.True(rFolder!.Value.IsError);
            Assert.Equal(Loc.T("Main_DropFolderError", "sub"), rFolder.Value.StatusMessage);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---- end to end against a local mock endpoint ------------------------
}
