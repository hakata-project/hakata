using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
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
            Assert.True(h2.Entries.Count == 2 && vm2.DeleteArmed && vm2.DeleteButtonText == "Delete (2)?",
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
            using var vm = new HistoryViewModel(h, _ => { }, _ => { });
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
            Assert.Equal(40, vm.TotalVersionsCount);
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
        var row1 = window.ViewModel.History.Rows.First(r => ReferenceEquals(r.Entry, e1));
        var row2 = window.ViewModel.History.Rows.First(r => ReferenceEquals(r.Entry, e2));
        historyList.SelectedItem = row2;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(selectionLabel.IsVisible);
        Assert.True(clearBtn.IsVisible);
        Assert.False(deleteBtn.IsVisible);

        var selectedItem = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
            .OfType<ListBoxItem>()
            .FirstOrDefault(i => ReferenceEquals(i.DataContext, row2) && i.IsSelected);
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
        historyList.SelectedItems!.Add(row1);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(selectionLabel.IsVisible);
        Assert.True(deleteBtn.IsVisible);
        Assert.False(clearBtn.IsVisible);
        historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = historyList });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Empty(window.ViewModel.History.Selection);
        Assert.Empty(historyList.SelectedItems!);

        // Delete key arms then Esc disarms; Delete twice removes selected item
        historyList.SelectedItem = row2;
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

    // ---- history grouping, deduplication and limits ----------------------

    [Fact]
    public void HistoryGrouping_AreSimilar_HandlesEditsScriptsAndBoundaries()
    {
        // Typo fix and small wording edits stay in the same group
        Assert.True(HistoryGrouping.AreSimilar("Please send the quarterly report by Friday.", "Please send the quarterly report by Monday."));
        Assert.True(HistoryGrouping.AreSimilar("Good morning", "Good evening"));
        // Extending or trimming a draft from active lineage
        Assert.True(HistoryGrouping.AreSimilar("Привет", "Привет, подскажи когда созвон?"));
        Assert.True(HistoryGrouping.AreSimilar("Привет, подскажи когда созвон?", "Привет"));
        // Complete replacement starts a new group
        Assert.False(HistoryGrouping.AreSimilar("Please send the quarterly report by Friday.", "The weather in Tokyo looks clear tomorrow."));
        // Two unrelated emails sharing only a 34% signature stay separate
        var signature = "\nBest regards,\nAlex Johnson\nSenior Product Manager";
        var emailA = "We need to finalize the database migration schedule and review all rollback scripts before Thursday afternoon." + signature;
        var emailB = "Could you share the design assets for the onboarding campaign along with the updated typography guide today?" + signature;
        Assert.False(HistoryGrouping.AreSimilar(emailA, emailB));

        // Short strings (1..5 chars), empty, whitespace-only
        Assert.False(HistoryGrouping.AreSimilar("", ""));
        Assert.False(HistoryGrouping.AreSimilar("   \r\n\t ", "   "));
        Assert.False(HistoryGrouping.AreSimilar("", "hello"));
        Assert.False(HistoryGrouping.AreSimilar("a", "b"));
        Assert.True(HistoryGrouping.AreSimilar("a", "a"));
        Assert.True(HistoryGrouping.AreSimilar("cat", "cats"));
        Assert.False(HistoryGrouping.AreSimilar("cat", "dog"));
        Assert.True(HistoryGrouping.AreSimilar("hi", "hi!"));
        Assert.False(HistoryGrouping.AreSimilar("hi", "high level architecture"));
        Assert.False(HistoryGrouping.AreSimilar("ok", "no"));
        Assert.False(HistoryGrouping.AreSimilar("да", "на"));
        Assert.True(HistoryGrouping.AreSimilar("ok", "ok!"));

        // NFC vs NFD (macOS decomposed characters) normalize identically
        Assert.True(HistoryGrouping.AreSimilar("caf\u00E9 au lait", "cafe\u0301 au lait"));
        Assert.True(HistoryGrouping.AreSimilar("й привет мир", "и\u0306 привет мир"));

        // CRLF, case, extra whitespace, and invisible characters normalize identically
        Assert.True(HistoryGrouping.AreSimilar("Hello\r\nworld\t!", "  hello   world !\u200B\uFEFF"));
        Assert.False(HistoryGrouping.AreSimilar("\u200B\uFEFF\u200E", "\u200B\uFEFF\u200E"));

        // Emoji, RTL (Arabic/Hebrew), and CJK without spaces
        Assert.True(HistoryGrouping.AreSimilar("Hello 😀 world", "Hello 😎 world"));
        Assert.False(HistoryGrouping.AreSimilar("😀🎉🚀", "🐱🍕📚"));
        Assert.False(HistoryGrouping.AreSimilar("😀", "😎"));
        Assert.False(HistoryGrouping.AreSimilar("🎉", "🍕"));
        Assert.False(HistoryGrouping.AreSimilar("🔥", "😭"));
        Assert.True(HistoryGrouping.AreSimilar("مرحبا بالعالم", "مرحبا بالعالم الجميل"));
        Assert.False(HistoryGrouping.AreSimilar("مرحبا بالعالم", "وداعا يا صديقي العزيز"));
        Assert.True(HistoryGrouping.AreSimilar("今日はいい天気ですね", "今日はとてもいい天気ですね"));
        Assert.False(HistoryGrouping.AreSimilar("今日はいい天気ですね", "明日は会議があります"));

        // Large texts (> 20,000 chars): shift by 1 char at start must still match fast
        var sb = new StringBuilder(26_000);
        for (var i = 0; i < 650; i++)
            sb.Append($"Sentence number {i:D4} with distinct tokens alpha{i} beta{i * 3}. ");
        var largeA = sb.ToString();
        var largeB = "X" + largeA.Replace("Sentence number 0320", "Paragraph number 0320");
        var sw = Stopwatch.StartNew();
        Assert.True(HistoryGrouping.AreSimilar(largeA, largeB));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 250, $"Large AreSimilar took {sw.ElapsedMilliseconds} ms");

        var sbOther = new StringBuilder(26_000);
        for (var i = 0; i < 650; i++)
            sbOther.Append($"Completely different content item {i:D4} gamma{i * 7} delta{i * 11}. ");
        Assert.False(HistoryGrouping.AreSimilar(largeA, sbOther.ToString()));

        // Short phrase inside middle of > 20,000-char doc matches; unrelated short phrase sharing only a few grams stays false
        Assert.True(HistoryGrouping.AreSimilar("Sentence number 0320 with distinct tokens", largeA));
        Assert.False(HistoryGrouping.AreSimilar("sentence qqqq zzzz yyyy xxxx", largeA));

        // Extreme repetition over 20,000 chars with a tiny differing prefix still matches via head+tail fallback
        Assert.True(HistoryGrouping.AreSimilar("XYZ" + new string('a', 25_000), "QRS" + new string('a', 25_000)));
    }

    [AvaloniaFact]
    public void HistoryGrouping_DuplicateDetectionAndDiffLabels()
    {
        var previous = Loc.Instance.CurrentCode;
        try
        {
            Loc.Instance.Apply("en");
            var baseEntry = new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "  Hello world  ",
                Output = "Hallo Welt",
                OriginalOutput = "Hallo Welt",
                Model = "openai/gpt-4o",
                PresetName = "",
                Formality = "",
                Style = "",
                Complexity = "",
                Context = "friendly email",
            };
            var identical = new HistoryEntry
            {
                From = "EN",
                To = "DE",
                Source = "Hello world",
                Output = "Hallo Welt",
                OriginalOutput = "Hallo Welt",
                Model = "openai/gpt-4o",
                PresetName = "",
                Formality = "",
                Style = "",
                Complexity = "",
                Context = "friendly email",
            };
            Assert.True(HistoryGrouping.IsExactDuplicate(baseEntry, identical));

            // Changing context, model, options, language, preset, or output breaks exact duplicate
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { Context = "formal memo" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { Model = "anthropic/claude-sonnet" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { From = "fr" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { To = "fr" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { PresetName = "Formal" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { Formality = "formal" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { Style = "literal" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { Complexity = "simple" }));
            Assert.False(HistoryGrouping.IsExactDuplicate(baseEntry, identical with { Output = "Guten Tag Welt" }));

            // Manual post-edit protection: user edited existing.Output != existing.OriginalOutput
            var editedExisting = baseEntry with { Output = "Hallo liebe Welt", OriginalOutput = "Hallo Welt" };
            Assert.False(HistoryGrouping.IsExactDuplicate(editedExisting, identical));

            // Child diff label compares against head
            var head = new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Hello",
                Output = "Guten Tag",
                Model = "openai/gpt-4o",
                PresetName = "",
                Formality = "formal",
                Style = "",
                Complexity = "",
                Context = "",
            };
            var sameMetaChild = head with { Output = "Hallo" };
            Assert.Equal("", HistoryGrouping.BuildChildDiffLabel(sameMetaChild, head));

            var diffChild = new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "Hello",
                Output = "Salut",
                Model = "anthropic/claude-sonnet",
                PresetName = "Legal",
                Formality = "informal",
                Style = "creative",
                Complexity = "simple",
                Context = "short chat reply for mobile users",
            };
            var label = HistoryGrouping.BuildChildDiffLabel(diffChild, head);
            Assert.Contains("EN → FR", label);
            Assert.Contains("Legal", label);
            Assert.Contains("Informal", label);
            Assert.Contains("Creative", label);
            Assert.Contains("Simple", label);
            Assert.Contains("claude-sonnet", label);
            Assert.DoesNotContain("anthropic/", label);

            // Default formality shown when head is formal and child was default
            var defaultChild = head with { Formality = "", Output = "Hallo" };
            Assert.Equal("Default", HistoryGrouping.BuildChildDiffLabel(defaultChild, head));

            // Tooltip meta summary includes model, preset or context, and non-default options
            var summary = HistoryGrouping.FormatMetaSummary(new HistoryEntry
            {
                Model = "openai/gpt-4o",
                Formality = "formal",
                Style = "literal",
                Complexity = "complex",
                Context = "keep terms",
            });
            Assert.Contains("gpt-4o", summary);
            Assert.Contains("keep terms", summary);
            Assert.Contains("Formal", summary);
            Assert.Contains("Literal", summary);
            Assert.Contains("Complex", summary);

            // Built-in Quick Translate Formal preset does not duplicate "Formal · Formal" / "Официально · Официальный"
            var defaultHead = new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Hello",
                Output = "Hallo",
                Model = "openai/gpt-4o",
            };
            var quickFormalEn = defaultHead with
            {
                Output = "Guten Tag",
                PresetName = Loc.T("Quick_Preset_Formal"),
                Formality = "formal",
            };
            var quickFormalEnDiff = HistoryGrouping.BuildChildDiffLabel(quickFormalEn, defaultHead);
            Assert.Equal("Formal", quickFormalEnDiff);
            Assert.DoesNotContain("Formal · Formal", quickFormalEnDiff);
            var quickFormalEnSummary = HistoryGrouping.FormatMetaSummary(quickFormalEn);
            Assert.Equal("openai/gpt-4o · Formal", quickFormalEnSummary);

            Loc.Instance.Apply("ru");
            var quickFormalRu = defaultHead with
            {
                Output = "Guten Tag",
                PresetName = Loc.T("Quick_Preset_Formal"),
                Formality = "formal",
            };
            var quickFormalRuDiff = HistoryGrouping.BuildChildDiffLabel(quickFormalRu, defaultHead);
            Assert.Equal(Loc.T("Quick_Preset_Formal"), quickFormalRuDiff);
            Assert.DoesNotContain(Loc.T("VM_Option_Formality_Formal"), quickFormalRuDiff);
            var quickFormalRuSummary = HistoryGrouping.FormatMetaSummary(quickFormalRu);
            Assert.Contains(Loc.T("Quick_Preset_Formal"), quickFormalRuSummary);
            Assert.DoesNotContain(Loc.T("VM_Option_Formality_Formal"), quickFormalRuSummary);

            var quickCasualRu = defaultHead with
            {
                Output = "Hi",
                PresetName = Loc.T("Quick_Preset_Casual"),
                Formality = "informal",
            };
            Assert.Equal(Loc.T("Quick_Preset_Casual"), HistoryGrouping.BuildChildDiffLabel(quickCasualRu, defaultHead));
            Assert.DoesNotContain(Loc.T("VM_Option_Formality_Informal"), HistoryGrouping.FormatMetaSummary(quickCasualRu));
            Loc.Instance.Apply("en");

            var quickCasualEn = defaultHead with
            {
                Output = "Hi",
                PresetName = Loc.T("Quick_Preset_Casual"),
                Formality = "informal",
            };
            Assert.Equal("Casual", HistoryGrouping.BuildChildDiffLabel(quickCasualEn, defaultHead));
            Assert.Equal("openai/gpt-4o · Casual", HistoryGrouping.FormatMetaSummary(quickCasualEn));

            // When head has a PresetName or Context and child has none (and nothing else differs), show neutral Default
            var presetHead = defaultHead with { PresetName = "Legal" };
            Assert.Equal(Loc.T("Quick_Preset_Default"), HistoryGrouping.BuildChildDiffLabel(defaultHead, presetHead));
            var contextHead = defaultHead with { Context = "board memo" };
            Assert.Equal(Loc.T("Quick_Preset_Default"), HistoryGrouping.BuildChildDiffLabel(defaultHead, contextHead));
        }
        finally
        {
            Loc.Instance.Apply(previous);
        }
    }

    [Fact]
    public void HistoryGrouping_StorageLineageDeduplicationMigrationAndLimits()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-group-store-" + Guid.NewGuid().ToString("n"));
        try
        {
            using var h = new History(dir);

            // 1. Lineage + similar edit joins the same group; unrelated replacement starts a new group
            var v1 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Good morning team",
                Output = "Guten Morgen Team",
                OriginalOutput = "Guten Morgen Team",
                Model = "openai/gpt-4o",
                Cost = 0.01,
                PromptTokens = 10,
                CompletionTokens = 12,
                At = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            });
            Assert.Equal(v1.Id, v1.GroupId);

            var v2 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Good morning everyone",
                Output = "Guten Morgen alle",
                OriginalOutput = "Guten Morgen alle",
                Model = "openai/gpt-4o",
                Formality = "formal",
                Cost = 0.02,
                At = new DateTime(2026, 1, 1, 10, 1, 0, DateTimeKind.Utc),
            }, lineage: v1);
            Assert.Equal(v1.GroupKey, v2.GroupKey);
            Assert.Equal(2, h.Entries.Count);

            var unrelated = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "The train arrives at platform nine.",
                Output = "Der Zug kommt an Gleis neun an.",
                OriginalOutput = "Der Zug kommt an Gleis neun an.",
                Cost = 0.03,
            }, lineage: v2);
            Assert.NotEqual(v1.GroupKey, unrelated.GroupKey);

            // 2. Exact Source.Trim() match later (no lineage, e.g. Quick Translate) rejoins and raises the group
            var v3 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "  Good morning team  ",
                Output = "Bonjour l'équipe",
                OriginalOutput = "Bonjour l'équipe",
                Model = "openai/gpt-4o",
                Cost = 0.04,
            });
            Assert.Equal(v1.GroupKey, v3.GroupKey);
            Assert.Same(v3, h.Entries[0]);

            // 3. Exact duplicate promotes existing entry without cloning, preserves extras/favorite, merges cost/usage, updates At
            v1.Favorite = true;
            v1.Alternatives = [new Alternative { Text = "Morgen Team", Explanation = "short" }];
            v1.Insights = [new WordInsight { Word = "Team", Kind = "noun" }];
            var dupTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var promoted = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Good morning team",
                Output = "Guten Morgen Team",
                OriginalOutput = "Guten Morgen Team",
                Model = "openai/gpt-4o",
                Cost = 0.005,
                PromptTokens = 5,
                CompletionTokens = 6,
                At = dupTime,
            }, lineage: v3);
            Assert.Same(v1, promoted);
            Assert.Same(v1, h.Entries[0]);
            Assert.Equal(4, h.Entries.Count); // no duplicate row created
            Assert.True(v1.Favorite);
            Assert.Single(v1.Alternatives);
            Assert.Single(v1.Insights);
            Assert.Equal(dupTime, v1.At);
            Assert.Equal(0.015, v1.Cost, 9);
            Assert.Equal(15, v1.PromptTokens);
            Assert.Equal(18, v1.CompletionTokens);
            Assert.Equal(0.105, h.TotalSpent, 9);

            // Exact duplicate promotion backfills PartsJson when existing entry had no Parts
            var partsTarget = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Paragraph one.\n\nParagraph two.",
                Output = "Absatz eins.\n\nAbsatz zwei.",
                OriginalOutput = "Absatz eins.\n\nAbsatz zwei.",
                Model = "openai/gpt-4o",
            });
            Assert.Null(partsTarget.Parts);
            var incomingParts = new TranslationParts("k1", true, [new TranslationPart(0, 14, 0, 12, false)]);
            var promotedWithParts = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Paragraph one.\n\nParagraph two.",
                Output = "Absatz eins.\n\nAbsatz zwei.",
                OriginalOutput = "Absatz eins.\n\nAbsatz zwei.",
                Model = "openai/gpt-4o",
                Parts = incomingParts,
            }, lineage: partsTarget);
            Assert.Same(partsTarget, promotedWithParts);
            Assert.NotNull(partsTarget.Parts);
            Assert.Equal("k1", partsTarget.Parts!.KeyHash);

            // Exact duplicate promotion must NOT attach PartsJson when existing entry had a different non-empty OriginalOutput
            var postEditedTarget = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Edited original source.\n\nSecond paragraph.",
                Output = "Manually expanded translation text here.",
                OriginalOutput = "Short",
                Model = "openai/gpt-4o",
            });
            var mismatchedParts = new TranslationParts("k2", true, [new TranslationPart(0, 23, 0, 40, false)]);
            var promotedPostEdited = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Edited original source.\n\nSecond paragraph.",
                Output = "Manually expanded translation text here.",
                OriginalOutput = "Manually expanded translation text here.",
                Model = "openai/gpt-4o",
                Parts = mismatchedParts,
            }, lineage: postEditedTarget);
            Assert.Same(postEditedTarget, promotedPostEdited);
            Assert.Equal("", postEditedTarget.PartsJson);
            Assert.Null(postEditedTarget.Parts);

            // 4. Continued unfinished entry: untouched replaces it; worked-on (starred) stays as a version in the same group
            var unfinished = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Long text block for continuation",
                Output = "Partial",
                OriginalOutput = "Partial",
                Cost = 0.02,
            });
            var completed = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Long text block for continuation",
                Output = "Full translation",
                OriginalOutput = "Full translation",
                Cost = 0.03,
            }, continued: unfinished);
            Assert.DoesNotContain(unfinished, h.Entries);
            Assert.Equal(0.05, completed.Cost, 9);

            var workedUnfinished = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Worked unfinished text",
                Output = "Partial worked",
                OriginalOutput = "Partial worked",
                Favorite = true,
                Cost = 0.02,
            });
            var workedCompleted = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Worked unfinished text",
                Output = "Full worked",
                OriginalOutput = "Full worked",
                Cost = 0.03,
            }, continued: workedUnfinished);
            Assert.Contains(workedUnfinished, h.Entries);
            Assert.Equal(workedUnfinished.GroupKey, workedCompleted.GroupKey);

            // 5. Round-trip preserves GroupId and all metadata including Context
            var withMeta = h.Add(new HistoryEntry
            {
                From = "en",
                To = "ja",
                Source = "Metadata check",
                Output = "メタデータ確認",
                OriginalOutput = "メタデータ確認",
                Model = "openai/gpt-4o",
                PresetName = "",
                Formality = "formal",
                Style = "literal",
                Complexity = "complex",
                Context = "keep technical terms",
                Cost = 0.01,
            });
            using (var reloaded = new History(dir))
            {
                reloaded.Load();
                Assert.Null(reloaded.RecoveryNotice);
                var loadedMeta = reloaded.Entries.Single(e => e.Id == withMeta.Id);
                Assert.Equal(withMeta.GroupId, loadedMeta.GroupId);
                Assert.Equal("openai/gpt-4o", loadedMeta.Model);
                Assert.Equal("formal", loadedMeta.Formality);
                Assert.Equal("literal", loadedMeta.Style);
                Assert.Equal("complex", loadedMeta.Complexity);
                Assert.Equal("keep technical terms", loadedMeta.Context);
                Assert.Equal(h.TotalSpent, reloaded.TotalSpent, 9);
                var loadedPartsTarget = reloaded.Entries.Single(e => e.Id == partsTarget.Id);
                Assert.NotNull(loadedPartsTarget.Parts);
                Assert.Equal("k1", loadedPartsTarget.Parts!.KeyHash);
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void HistoryGrouping_OldDbMigrationAndEvictionBoundaries()
    {
        // 1. Old DB without GroupId/Model/PresetName/Formality/Style/Complexity/Context migrates cleanly
        var migDir = Path.Combine(Path.GetTempPath(), "hakata-old-db-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(migDir);
        try
        {
            var plainDb = Path.Combine(migDir, "legacy.sqlite");
            using (var conn = new SqliteConnection(HistoryDbContext.ConnectionString(plainDb)))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE "Entries" (
                        "Id" TEXT NOT NULL PRIMARY KEY,
                        "From" TEXT NOT NULL,
                        "To" TEXT NOT NULL,
                        "Source" TEXT NOT NULL,
                        "Output" TEXT NOT NULL,
                        "At" TEXT NOT NULL,
                        "Favorite" INTEGER NOT NULL,
                        "TranslitSource" TEXT NOT NULL,
                        "TranslitTarget" TEXT NOT NULL,
                        "AlternativesDescription" TEXT NOT NULL,
                        "AlternativesJson" TEXT NOT NULL,
                        "InsightsJson" TEXT NOT NULL,
                        "PromptTokens" INTEGER NOT NULL,
                        "CompletionTokens" INTEGER NOT NULL,
                        "Cost" REAL NOT NULL,
                        "InputPricePerMTok" REAL NOT NULL,
                        "OutputPricePerMTok" REAL NOT NULL,
                        "UsageEstimated" INTEGER NOT NULL,
                        "Position" INTEGER NOT NULL
                    );
                    INSERT INTO "Entries" VALUES (
                        'legacy-1', 'en', 'de', 'legacy phrase', 'alte Phrase',
                        '2026-01-01 10:00:00', 0, '', '', '', '', '', 10, 10, 0.05, 0, 0, 0, 0);
                    """;
                cmd.ExecuteNonQuery();
            }
            var key = HistoryCrypto.LoadOrCreateKey(migDir)!;
            var enc = HistoryCrypto.Encrypt(key, File.ReadAllBytes(plainDb), HistoryCrypto.HistoryAad);
            File.WriteAllBytes(Path.Combine(migDir, "history.db"), enc);
            File.Delete(plainDb);

            using var migrated = new History(migDir);
            migrated.Load();
            Assert.Null(migrated.RecoveryNotice);
            var legacy = Assert.Single(migrated.Entries);
            Assert.Equal("", legacy.GroupId);
            Assert.Equal("legacy-1", legacy.GroupKey);

            // Re-translating the legacy phrase joins its group
            var newer = migrated.Add(new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "legacy phrase",
                Output = "vieille phrase",
                OriginalOutput = "vieille phrase",
            });
            Assert.Equal("legacy-1", legacy.GroupId);
            Assert.Equal("legacy-1", newer.GroupId);
        }
        finally
        {
            try { Directory.Delete(migDir, true); } catch { }
        }

        // 2. Per-group version limit: 14 / 15 / 16 (evicts oldest unstarred first, preserves TotalSpent)
        var verDir = Path.Combine(Path.GetTempPath(), "hakata-ver-cap-" + Guid.NewGuid().ToString("n"));
        try
        {
            using var h = new History(verDir);
            HistoryEntry? first = null;
            HistoryEntry? second = null;
            for (var i = 1; i <= 14; i++)
            {
                var added = h.Add(new HistoryEntry
                {
                    From = "en",
                    To = "de",
                    Source = "versioned text",
                    Output = $"out-{i}",
                    OriginalOutput = $"out-{i}",
                    Favorite = i == 1, // oldest version is starred!
                    Cost = 0.01,
                });
                if (i == 1) first = added;
                if (i == 2) second = added;
            }
            Assert.Equal(14, h.Entries.Count);

            h.Add(new HistoryEntry { From = "en", To = "de", Source = "versioned text", Output = "out-15", OriginalOutput = "out-15", Cost = 0.01 });
            Assert.Equal(15, h.Entries.Count);

            // 16th version evicts oldest UNSTARRED (#2), keeping starred #1
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "versioned text", Output = "out-16", OriginalOutput = "out-16", Cost = 0.01 });
            Assert.Equal(15, h.Entries.Count);
            Assert.Contains(first!, h.Entries);
            Assert.DoesNotContain(second!, h.Entries);
            Assert.Equal(0.16, h.TotalSpent, 9);

            // When all older versions are starred, oldest starred is evicted so cap holds
            foreach (var e in h.Entries) e.Favorite = true;
            h.Add(new HistoryEntry { From = "en", To = "de", Source = "versioned text", Output = "out-17", OriginalOutput = "out-17", Cost = 0.01 });
            Assert.Equal(15, h.Entries.Count);
            Assert.DoesNotContain(first!, h.Entries);
            Assert.Equal(0.17, h.TotalSpent, 9);
        }
        finally
        {
            try { Directory.Delete(verDir, true); } catch { }
        }

        // 3. Group limit (199 / 200 / 201) and total entry limit (> 200 up to 600, persists across reload)
        var capDir = Path.Combine(Path.GetTempPath(), "hakata-group-cap-" + Guid.NewGuid().ToString("n"));
        try
        {
            using var h = new History(capDir);
            double expectedSpent = 0;
            // Create 50 groups with 12 versions each = 600 entries (exact MaxTotalEntries)
            for (var g = 0; g < 50; g++)
            {
                for (var v = 0; v < 12; v++)
                {
                    h.Add(new HistoryEntry
                    {
                        From = "en",
                        To = "de",
                        Source = $"unique-group-{g:D3}",
                        Output = $"out-{g}-{v}",
                        OriginalOutput = $"out-{g}-{v}",
                        Cost = 0.001,
                    });
                    expectedSpent += 0.001;
                }
            }
            Assert.Equal(History.MaxTotalEntries, h.Entries.Count);
            Assert.Equal(expectedSpent, h.TotalSpent, 9);

            // Reload preserves > 200 entries (all 600) and TotalSpent
            using (var reloaded = new History(capDir))
            {
                reloaded.Load();
                Assert.Equal(History.MaxTotalEntries, reloaded.Entries.Count);
                Assert.Equal(expectedSpent, reloaded.TotalSpent, 9);
            }

            // Adding 151 more distinct groups reaches 200 groups and evicts the oldest group at 201 while staying <= 600 total
            for (var g = 50; g < 201; g++)
            {
                h.Add(new HistoryEntry
                {
                    From = "en",
                    To = "de",
                    Source = $"unique-group-{g:D3}",
                    Output = $"out-{g}-0",
                    OriginalOutput = $"out-{g}-0",
                    Cost = 0.001,
                });
                expectedSpent += 0.001;
            }
            var distinctGroups = h.Entries.Select(e => e.GroupKey).Distinct(StringComparer.Ordinal).Count();
            Assert.Equal(History.MaxGroups, distinctGroups);
            Assert.True(h.Entries.Count <= History.MaxTotalEntries);
            Assert.DoesNotContain(h.Entries, e => e.Source == "unique-group-000");
            Assert.Equal(expectedSpent, h.TotalSpent, 9);
        }
        finally
        {
            try { Directory.Delete(capDir, true); } catch { }
        }

        // 4. Global 600-entry overflow prefers evicting oldest UNSTARRED non-head before starred non-heads
        var overflowDir = Path.Combine(Path.GetTempPath(), "hakata-overflow-star-" + Guid.NewGuid().ToString("n"));
        try
        {
            using var h = new History(overflowDir) { PersistenceDisabled = true };
            double expectedSpent = 0;
            HistoryEntry? oldestStarred = null;
            HistoryEntry? oldestUnstarred = null;
            for (var g = 0; g < 50; g++)
            {
                for (var v = 0; v < 12; v++)
                {
                    var starred = g == 0 && v < 4; // oldest 4 versions in group 0 are starred
                    var added = h.Add(new HistoryEntry
                    {
                        From = "en",
                        To = "de",
                        Source = $"overflow-group-{g:D3}",
                        Output = $"out-{g}-{v}",
                        OriginalOutput = $"out-{g}-{v}",
                        Favorite = starred,
                        Cost = 0.002,
                    });
                    expectedSpent += 0.002;
                    if (g == 0 && v == 0) oldestStarred = added;
                    if (g == 0 && v == 4) oldestUnstarred = added;
                }
            }
            Assert.Equal(History.MaxTotalEntries, h.Entries.Count);

            // Adding a 51st group triggers global 600-entry overflow; group 0 is the oldest largest group (12 versions)
            h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "overflow-group-050",
                Output = "out-50-0",
                OriginalOutput = "out-50-0",
                Cost = 0.002,
            });
            expectedSpent += 0.002;

            Assert.Equal(History.MaxTotalEntries, h.Entries.Count);
            Assert.Contains(oldestStarred!, h.Entries);
            Assert.DoesNotContain(oldestUnstarred!, h.Entries);
            Assert.Equal(expectedSpent, h.TotalSpent, 9);
        }
        finally
        {
            try { Directory.Delete(overflowDir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void HistoryGrouping_ViewModelFilteringSearchFavoritesAndDelete()
    {
        var previousLang = Loc.Instance.CurrentCode;
        var dir = Path.Combine(Path.GetTempPath(), "hakata-group-vm-" + Guid.NewGuid().ToString("n"));
        try
        {
            Loc.Instance.Apply("en");
            using var h = new History(dir);
            var v1 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Good morning team",
                Output = "Guten Morgen Team",
                OriginalOutput = "Guten Morgen Team",
                Model = "openai/gpt-4o",
                Context = "slack standup",
                Cost = 0.01,
            });
            var v2 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Good morning team",
                Output = "Sehr geehrtes Team",
                OriginalOutput = "Sehr geehrtes Team",
                Model = "anthropic/claude-sonnet",
                PresetName = "Executive",
                Formality = "formal",
                Cost = 0.02,
            }, lineage: v1);
            var v3 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "Good morning everyone",
                Output = "Bonjour tout le monde",
                OriginalOutput = "Bonjour tout le monde",
                Model = "openai/gpt-4o",
                Cost = 0.03,
            }, lineage: v2);
            var solo = h.Add(new HistoryEntry
            {
                From = "en",
                To = "es",
                Source = "Weather forecast for Madrid",
                Output = "Pronóstico del tiempo para Madrid",
                OriginalOutput = "Pronóstico del tiempo para Madrid",
                Cost = 0.05,
            });

            var messages = new List<string>();
            var restored = new List<HistoryEntry>();
            using var vm = new HistoryViewModel(h, messages.Add, restored.Add);

            // TotalCount counts groups (2), TotalVersionsCount counts all rows (4)
            Assert.Equal(2, vm.TotalCount);
            Assert.Equal(4, vm.TotalVersionsCount);
            Assert.Equal(2, vm.Rows.Count);
            Assert.Equal("All (2)", vm.AllTabLabel);

            var groupHead = vm.Rows.Single(r => ReferenceEquals(r.Entry, v3));
            Assert.True(groupHead.HasVersions);
            Assert.True(groupHead.IsGroupHead);
            Assert.True(groupHead.IsCollapsedGroup);
            Assert.Equal(3, groupHead.GroupVersionCount);
            Assert.Equal("3", groupHead.VersionBadgeText);
            Assert.Equal(0.06, groupHead.DisplayCost, 9);
            Assert.Contains("3 versions", groupHead.ToolTip);

            // Expand group: head shows its own run cost, children show diff label and conditional source preview
            vm.ToggleGroupExpandedCommand.Execute(groupHead);
            Assert.Equal(4, vm.Rows.Count);
            Assert.True(groupHead.IsExpanded);
            Assert.Equal(0.03, groupHead.DisplayCost, 9);

            var rowV2 = vm.Rows.Single(r => ReferenceEquals(r.Entry, v2));
            var rowV1 = vm.Rows.Single(r => ReferenceEquals(r.Entry, v1));
            Assert.True(rowV2.IsChild);
            Assert.False(rowV2.IsGroupHead);
            Assert.True(rowV2.ShowSourcePreview); // source "Good morning team" differs from head "Good morning everyone"
            Assert.Contains("EN → DE", rowV2.DiffLabel);
            Assert.Contains("Executive", rowV2.DiffLabel);
            Assert.Contains("Formal", rowV2.DiffLabel);
            Assert.Contains("claude-sonnet", rowV2.DiffLabel);
            Assert.Equal(0.02, rowV2.DisplayCost, 9);

            // If a child has the exact same source as the head, ShowSourcePreview is false and IsChildPrimaryOutput is true
            var v4SameSource = h.Add(new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "Good morning everyone",
                Output = "Salut tout le monde",
                OriginalOutput = "Salut tout le monde",
                Model = "openai/gpt-4o",
                Formality = "informal",
                Cost = 0.01,
            }, lineage: v3);
            vm.Refresh();
            var headV4 = vm.Rows.Single(r => ReferenceEquals(r.Entry, v4SameSource));
            var childV3 = vm.Rows.Single(r => ReferenceEquals(r.Entry, v3));
            Assert.False(childV3.ShowSourcePreview);
            Assert.True(childV3.IsChildPrimaryOutput);
            Assert.Equal("Default", childV3.DiffLabel);

            // Star an inner child and collapse: head shows muted HasStarredChild indicator
            vm.ToggleFavoriteForCommand.Execute(v2);
            vm.ToggleGroupExpandedCommand.Execute(headV4);
            Assert.True(headV4.IsCollapsedGroup);
            Assert.True(headV4.HasStarredChild);

            // Favorites tab: 1 starred version in the group renders as a flat standalone row
            vm.ShowFavoritesCommand.Execute(null);
            var favRow = Assert.Single(vm.Rows);
            Assert.Same(v2, favRow.Entry);
            Assert.Equal(1, favRow.GroupVersionCount);
            Assert.False(favRow.IsChild);
            Assert.True(favRow.ShowSourcePreview);
            Assert.Equal("Favorites (1)", vm.FavTabLabel);

            // Star a 2nd version in the same group -> Favorites tab groups those 2 starred versions
            vm.ToggleFavoriteForCommand.Execute(v1);
            Assert.Equal(2, vm.FavoritesCount);
            var favGroupHead = Assert.Single(vm.Rows);
            Assert.Same(v2, favGroupHead.Entry);
            Assert.Equal(2, favGroupHead.GroupVersionCount);
            Assert.True(favGroupHead.IsCollapsedGroup);

            // Deleting a collapsed 2+-version group on Favorites tab confirms Delete (2)?
            // and deletes only those 2 starred versions, leaving unstarred versions in the group intact
            vm.SelectWithoutRestore(favGroupHead);
            vm.SetRowSelection([favGroupHead]);
            Assert.Equal(2, vm.DeleteTargets().Count);
            vm.DeleteSelectedCommand.Execute(null); // arm
            Assert.Equal("Delete (2)?", vm.DeleteButtonText);
            vm.Disarm();

            // Back to All tab and test search behavior
            vm.ShowAllCommand.Execute(null);
            Assert.True(headV4.IsCollapsedGroup);

            // Match only in head -> stays collapsed
            vm.SearchText = "Salut tout le monde";
            Assert.Single(vm.Rows);
            Assert.True(headV4.IsCollapsedGroup);
            Assert.Equal(1, vm.MatchedCount);
            Assert.Equal("1 of 2", vm.SearchMatchLabel);

            // Match in inner version (by Context, Model, PresetName) -> auto-expands without mutating manual expanded set
            vm.SearchText = "slack standup";
            Assert.Equal(2, vm.Rows.Count); // head + matched v1
            Assert.True(headV4.IsExpanded);
            Assert.Same(v1, vm.Rows[1].Entry);
            Assert.Equal(1, vm.MatchedCount);
            Assert.Equal("1 of 2", vm.SearchMatchLabel);

            // Manually collapsing an auto-expanded search group keeps it collapsed until search changes
            vm.CollapseGroup(headV4);
            Assert.False(headV4.IsExpanded);
            Assert.Single(vm.Rows);
            vm.Refresh();
            Assert.False(headV4.IsExpanded);
            Assert.Single(vm.Rows);

            vm.SearchText = "claude-sonnet";
            Assert.Equal(2, vm.Rows.Count);
            Assert.Same(v2, vm.Rows[1].Entry);

            vm.SearchText = "Executive";
            Assert.Equal(2, vm.Rows.Count);
            Assert.Same(v2, vm.Rows[1].Entry);

            // Clearing search collapses it back because it was not manually expanded
            vm.SearchText = "";
            Assert.Equal(2, vm.Rows.Count);
            Assert.True(headV4.IsCollapsedGroup);

            // Verify actual execution of Favorites-tab collapsed 2+-version delete on a dedicated group
            var favDelUnstarred = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Fav delete test",
                Output = "Unstarred v1",
                OriginalOutput = "Unstarred v1",
                Favorite = false,
            });
            var favDelStar1 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Fav delete test",
                Output = "Starred v2",
                OriginalOutput = "Starred v2",
                Favorite = true,
            }, lineage: favDelUnstarred);
            var favDelStar2 = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Fav delete test",
                Output = "Starred v3",
                OriginalOutput = "Starred v3",
                Favorite = true,
            }, lineage: favDelStar1);
            vm.Refresh();
            vm.ShowFavoritesCommand.Execute(null);
            var favDelRow = vm.Rows.Single(r => ReferenceEquals(r.Entry, favDelStar2));
            Assert.Equal(2, favDelRow.GroupVersionCount);
            Assert.True(favDelRow.IsCollapsedGroup);
            vm.SelectWithoutRestore(favDelRow);
            vm.SetRowSelection([favDelRow]);
            vm.DeleteSelectedCommand.Execute(null); // arm
            Assert.Equal("Delete (2)?", vm.DeleteButtonText);
            vm.DeleteSelectedCommand.Execute(null); // delete only the 2 starred versions
            Assert.DoesNotContain(favDelStar1, h.Entries);
            Assert.DoesNotContain(favDelStar2, h.Entries);
            Assert.Contains(favDelUnstarred, h.Entries);
            h.Remove([favDelUnstarred]);
            vm.ShowAllCommand.Execute(null);
            vm.Refresh();

            // UI language switch refreshes DiffLabel, ToggleVersionsTip, ToggleVersionsName, and ToolTip
            vm.ExpandGroup(headV4);
            var enTip = headV4.ToggleVersionsTip;
            var enDiff = vm.Rows.Single(r => ReferenceEquals(r.Entry, v3)).DiffLabel;
            var rowRaised = new List<string>();
            headV4.PropertyChanged += (_, e) => { if (e.PropertyName is not null) rowRaised.Add(e.PropertyName); };
            Loc.Instance.Apply("ru");
            Assert.NotEqual(enTip, headV4.ToggleVersionsTip);
            Assert.NotEqual(enDiff, vm.Rows.Single(r => ReferenceEquals(r.Entry, v3)).DiffLabel);
            Assert.Contains(nameof(HistoryRow.ToggleVersionsTip), rowRaised);
            Assert.Contains(nameof(HistoryRow.ToolTip), rowRaised);
            Loc.Instance.Apply("en");

            // Expanded delete: deleting the head removes ONLY the head and promotes v3 to head
            vm.SelectWithoutRestore(headV4);
            vm.SetRowSelection([headV4]);
            vm.DeleteSelectedCommand.Execute(null); // arm
            Assert.Equal("Confirm delete?", vm.DeleteButtonText);
            vm.DeleteSelectedCommand.Execute(null); // delete single expanded head
            Assert.DoesNotContain(v4SameSource, h.Entries);
            Assert.Contains(v3, h.Entries);
            var newHead = vm.Rows.Single(r => ReferenceEquals(r.Entry, v3));
            Assert.True(newHead.IsGroupHead);
            Assert.Equal(3, newHead.GroupVersionCount);

            // Collapsed delete: removes the whole group and shows version count in confirm text
            vm.CollapseGroup(newHead);
            Assert.True(newHead.IsCollapsedGroup);
            vm.SelectWithoutRestore(newHead);
            vm.SetRowSelection([newHead]);
            vm.DeleteSelectedCommand.Execute(null); // arm
            Assert.True(vm.DeleteArmed);
            Assert.Equal("Delete (3)?", vm.DeleteButtonText);
            Assert.Equal("Delete (3)?", vm.DeleteRailText);
            vm.DeleteSelectedCommand.Execute(null); // delete entire collapsed group
            var remaining = Assert.Single(h.Entries);
            Assert.Same(solo, remaining);

            // Tooltip refreshes on in-place $0 duplicate promotion (updated At/tokens) and SaveOutput
            var freeOld = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Free model check",
                Output = "Kostenloser Test",
                OriginalOutput = "Kostenloser Test",
                Model = "local/qwen3",
                Cost = 0,
                PromptTokens = 10,
                CompletionTokens = 5,
                At = DateTime.UtcNow.AddHours(-3),
            });
            vm.Refresh();
            var freeRow = vm.Rows.Single(r => ReferenceEquals(r.Entry, freeOld));
            var freeTips = new List<string>();
            freeRow.PropertyChanged += (_, e) => { if (e.PropertyName is not null) freeTips.Add(e.PropertyName); };
            var oldTip = freeRow.ToolTip;

            h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Free model check",
                Output = "Kostenloser Test",
                OriginalOutput = "Kostenloser Test",
                Model = "local/qwen3",
                Cost = 0,
                PromptTokens = 40,
                CompletionTokens = 20,
                At = DateTime.UtcNow,
            });
            vm.Refresh();
            Assert.Contains(nameof(HistoryRow.ToolTip), freeTips);
            Assert.NotEqual(oldTip, freeRow.ToolTip);
            Assert.Contains("50", freeRow.ToolTip);

            freeTips.Clear();
            vm.SaveOutput(freeOld, "Bearbeiteter Test");
            Assert.Contains(nameof(HistoryRow.ToolTip), freeTips);
            Assert.Contains("Bearbeiteter Test", freeRow.ToolTip);

            // Child with empty output and matching source keeps ShowSourcePreview so the row is never blank
            var emptyOutChild = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Blank child check",
                Output = "",
                OriginalOutput = "",
                Model = "local/qwen3",
            });
            var nonEmptyHead = h.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Blank child check",
                Output = "Vollständig",
                OriginalOutput = "Vollständig",
                Model = "local/qwen3",
            }, lineage: emptyOutChild);
            vm.Refresh();
            var blankHeadRow = vm.Rows.Single(r => ReferenceEquals(r.Entry, nonEmptyHead));
            vm.ExpandGroup(blankHeadRow);
            var blankChildRow = vm.Rows.Single(r => ReferenceEquals(r.Entry, emptyOutChild));
            Assert.True(blankChildRow.ShowSourcePreview);

            // SaveOutput on an expanded same-source child recalculates ShowSourcePreview when output is cleared/restored
            vm.SaveOutput(emptyOutChild, "Jetzt gefüllt");
            Assert.False(blankChildRow.ShowSourcePreview);
            Assert.True(blankChildRow.IsChildPrimaryOutput);
            var childProps = new List<string>();
            blankChildRow.PropertyChanged += (_, e) => { if (e.PropertyName is not null) childProps.Add(e.PropertyName); };
            vm.SaveOutput(emptyOutChild, "");
            Assert.True(blankChildRow.ShowSourcePreview);
            Assert.False(blankChildRow.IsChildPrimaryOutput);
            Assert.Contains(nameof(HistoryRow.ShowSourcePreview), childProps);
            Assert.Contains(nameof(HistoryRow.IsChildPrimaryOutput), childProps);

            // Collapsing a group prunes hidden child rows from SelectedRow and SelectedRows
            vm.SelectWithoutRestore(blankChildRow);
            vm.SetRowSelection([blankChildRow]);
            vm.CollapseGroup(blankHeadRow);
            Assert.Null(vm.SelectedRow);
            Assert.Empty(vm.SelectedRows);
        }
        finally
        {
            Loc.Instance.Apply(previousLang);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void HistoryGrouping_RandomProperty10000Seeds()
    {
        const int seeds = 10_000;
        var basePhrases = new[]
        {
            "Please review the quarterly financial summary before Monday morning.",
            "Can you pick up milk and fresh bread on your way home tonight?",
            "こんにちは、明日の会議の資料を送っていただけますか？",
            "مرحبا، هل يمكنك إرسال التقرير النهائي قبل نهاية اليوم؟",
            "The server deployment succeeded after rolling back the cache change.",
            "Happy birthday! Wishing you a fantastic year ahead 😀🎉",
            "Short",
            "Good morning",
        };
        var langs = new[] { "en", "de", "fr", "es", "ja", "ru" };
        var models = new[] { "openai/gpt-4o", "anthropic/claude-sonnet", "ollama/qwen3", "" };
        var formalities = new[] { "", "formal", "informal" };
        var styles = new[] { "", "literal", "creative" };
        var complexities = new[] { "", "simple", "complex" };
        var contexts = new[] { "", "email", "chat reply", "legal note" };

        var tempRoot = Path.Combine(Path.GetTempPath(), "hakata-prop10k-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            for (var seed = 0; seed < seeds; seed++)
            {
                var rng = new Random(seed * 7919 + 17);
                var doRoundTrip = seed % 500 == 0;
                var dir = doRoundTrip ? Path.Combine(tempRoot, $"s-{seed}") : tempRoot;
                using var h = new History(dir) { PersistenceDisabled = !doRoundTrip };
                using var vm = new HistoryViewModel(h, _ => { }, _ => { });

                double expectedTotalSpent = 0;
                var ops = 12 + rng.Next(20);
                HistoryEntry? lastReturned = null;
                var ts = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

                for (var step = 0; step < ops; step++)
                {
                    ts = ts.AddSeconds(1);
                    var action = rng.Next(100);
                    if (action < 68)
                    {
                        // Add a new entry (brand new, slight edit with lineage, exact repeat, or option change)
                        var mode = rng.Next(4);
                        string src;
                        HistoryEntry? lineage = null;
                        if (mode == 0 || lastReturned is null)
                        {
                            src = basePhrases[rng.Next(basePhrases.Length)] + (rng.Next(3) == 0 ? $" #{rng.Next(5)}" : "");
                        }
                        else if (mode == 1)
                        {
                            // Slight edit from lineage
                            lineage = lastReturned;
                            src = lineage.Source + "!";
                        }
                        else if (mode == 2)
                        {
                            // Exact repeat
                            lineage = rng.Next(2) == 0 ? lastReturned : null;
                            src = lastReturned.Source;
                        }
                        else
                        {
                            // Unrelated text while holding lineage
                            lineage = lastReturned;
                            src = $"Unrelated sentence {seed}-{step} alpha beta gamma delta";
                        }

                        var cost = rng.Next(4) == 0 ? 0.0 : Math.Round(rng.Next(1, 50) * 0.0001, 6);
                        var outText = mode == 2 && rng.Next(2) == 0 && lastReturned is not null
                            ? lastReturned.Output
                            : $"out-{rng.Next(4)}-{src.Length}";
                        var entry = new HistoryEntry
                        {
                            From = langs[rng.Next(langs.Length)],
                            To = langs[rng.Next(langs.Length)],
                            Source = src,
                            Output = outText,
                            OriginalOutput = outText,
                            Model = models[rng.Next(models.Length)],
                            PresetName = rng.Next(4) == 0 ? "PresetA" : "",
                            Formality = formalities[rng.Next(formalities.Length)],
                            Style = styles[rng.Next(styles.Length)],
                            Complexity = complexities[rng.Next(complexities.Length)],
                            Context = contexts[rng.Next(contexts.Length)],
                            Cost = cost,
                            PromptTokens = rng.Next(1, 100),
                            CompletionTokens = rng.Next(1, 100),
                            At = ts,
                        };
                        var stored = h.Add(entry, lineage: lineage);
                        expectedTotalSpent += cost;
                        lastReturned = stored;
                        Assert.Same(stored, h.Entries[0]);
                    }
                    else if (action < 78 && h.Entries.Count > 0)
                    {
                        var pick = h.Entries[rng.Next(h.Entries.Count)];
                        pick.Favorite = !pick.Favorite;
                        h.Save();
                    }
                    else if (action < 88 && h.Entries.Count > 0)
                    {
                        var pick = h.Entries[rng.Next(h.Entries.Count)];
                        h.Remove([pick]);
                        if (ReferenceEquals(lastReturned, pick)) lastReturned = null;
                    }
                    else if (action < 95)
                    {
                        vm.FavoritesOnly = rng.Next(2) == 0;
                        vm.SearchText = rng.Next(3) switch
                        {
                            0 => "",
                            1 => "out",
                            _ => "gpt",
                        };
                        if (vm.Rows.Count > 0)
                        {
                            var r = vm.Rows[rng.Next(vm.Rows.Count)];
                            if (r.HasVersions) vm.ToggleGroupExpandedCommand.Execute(r);
                        }
                    }
                    else
                    {
                        h.Clear();
                        lastReturned = null;
                    }

                    // Check core storage invariants after every mutation
                    Assert.True(h.Entries.Count <= History.MaxTotalEntries, $"seed {seed}: total entries <= 600");
                    Assert.Equal(expectedTotalSpent, h.TotalSpent, 6);

                    var groups = h.Entries.GroupBy(e => e.GroupKey, StringComparer.Ordinal).ToList();
                    Assert.True(groups.Count <= History.MaxGroups, $"seed {seed}: group count <= 200");
                    foreach (var g in groups)
                    {
                        var members = g.ToList();
                        Assert.True(members.Count <= History.MaxVersionsPerGroup, $"seed {seed}: versions/group <= 15");
                        // No exact duplicates inside any group
                        for (var i = 0; i < members.Count; i++)
                        {
                            for (var j = i + 1; j < members.Count; j++)
                                Assert.False(HistoryGrouping.IsExactDuplicate(members[i], members[j]),
                                    $"seed {seed}: exact duplicate found in group {g.Key}");
                        }
                    }
                }

                // ViewModel invariants on final state across All, Favorites, and Search
                vm.SearchText = "";
                vm.FavoritesOnly = false;
                vm.Refresh();
                AssertVmInvariants(vm, seed);
                vm.SearchText = "out";
                AssertVmInvariants(vm, seed);
                vm.FavoritesOnly = true;
                AssertVmInvariants(vm, seed);
                vm.SearchText = "";
                AssertVmInvariants(vm, seed);

                if (doRoundTrip && h.Entries.Count > 0)
                {
                    using var reloaded = new History(dir);
                    reloaded.Load();
                    Assert.Null(reloaded.RecoveryNotice);
                    Assert.Equal(h.Entries.Count, reloaded.Entries.Count);
                    Assert.Equal(h.TotalSpent, reloaded.TotalSpent, 6);
                    for (var i = 0; i < h.Entries.Count; i++)
                    {
                        Assert.Equal(h.Entries[i].Id, reloaded.Entries[i].Id);
                        Assert.Equal(h.Entries[i].GroupId, reloaded.Entries[i].GroupId);
                        Assert.Equal(h.Entries[i].Context, reloaded.Entries[i].Context);
                    }
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }

        static void AssertVmInvariants(HistoryViewModel vm, int seed)
        {
            var denom = vm.FavoritesOnly ? vm.FavoritesCount : vm.TotalCount;
            Assert.True(vm.MatchedCount <= denom, $"seed {seed}: MatchedCount {vm.MatchedCount} > denominator {denom}");
            var uniqueRows = new HashSet<HistoryRow>(vm.Rows, ReferenceEqualityComparer.Instance);
            Assert.Equal(vm.Rows.Count, uniqueRows.Count);
            Assert.Equal(vm.Rows.Count, vm.Entries.Count);
        }
    }

    [AvaloniaFact]
    public void HistoryGrouping_SidebarAccordionBadgeClickKeyboardContextMenuAndNarrowLayout()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        var history = services.GetRequiredService<History>();
        history.Clear();

        var v1 = history.Add(new HistoryEntry
        {
            From = "en",
            To = "de",
            Source = "Hello team, please check the updated build notes",
            Output = "Hallo Team, bitte prüft die aktualisierten Build-Hinweise",
            OriginalOutput = "Hallo Team, bitte prüft die aktualisierten Build-Hinweise",
            Model = "openai/gpt-4o",
            Cost = 0.0123,
        });
        var v2 = history.Add(new HistoryEntry
        {
            From = "en",
            To = "zh_tw",
            Source = "Hello team, please check the updated build notes",
            Output = "大家好，請查看更新後的版本說明",
            OriginalOutput = "大家好，請查看更新後的版本說明",
            Model = "anthropic/claude-sonnet",
            Formality = "formal",
            Cost = 0.0234,
        }, lineage: v1);
        var solo = history.Add(new HistoryEntry
        {
            From = "en",
            To = "fr",
            Source = "Standalone unrelated sentence",
            Output = "Phrase indépendante sans rapport",
            OriginalOutput = "Phrase indépendante sans rapport",
            Cost = 0.0050,
        });
        window.ViewModel.History.Refresh();

        window.Width = 1000;
        window.Height = 700;
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        try
        {
            var sidebar = window.FindControl<HistorySidebar>("SidebarView")!;
            var historyList = sidebar.FindControl<ListBox>("HistoryList")!;
            var soloRow = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, solo));
            var groupRow = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v2));

            // Select soloRow, then put custom workspace text that must NOT be overwritten by badge click
            historyList.SelectedItem = soloRow;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.ViewModel.InputText = "unsaved workspace draft";
            window.ViewModel.OutputText = "unsaved workspace result";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // Context menu toggle item is hidden on soloRow (open menu to evaluate live bindings)
            var toggleMenu = historyList.ContextMenu!.Items.OfType<MenuItem>().First();
            Assert.False(window.ViewModel.History.CanToggleSelectedGroup);
            historyList.ContextMenu.Open(historyList);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(toggleMenu.IsVisible);
            sidebar.CloseContextMenu();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // Real mouse click on groupRow's versionBadge expands without changing selection or overwriting workspace
            var badgeBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                .OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("versionBadge") && ReferenceEquals(b.DataContext, groupRow));
            Assert.NotNull(badgeBtn);
            var badgePt = badgeBtn!.TranslatePoint(new Point(badgeBtn.Bounds.Width / 2, badgeBtn.Bounds.Height / 2), window)!.Value;
            window.MouseDown(badgePt, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(badgePt, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.True(groupRow.IsExpanded);
            Assert.Equal(3, window.ViewModel.History.Rows.Count);
            Assert.Same(soloRow, window.ViewModel.History.SelectedRow);
            Assert.Equal("unsaved workspace draft", window.ViewModel.InputText);
            Assert.Equal("unsaved workspace result", window.ViewModel.OutputText);

            // Click badge again to collapse without overwriting workspace
            var badgePt2 = badgeBtn.TranslatePoint(new Point(badgeBtn.Bounds.Width / 2, badgeBtn.Bounds.Height / 2), window)!.Value;
            window.MouseDown(badgePt2, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(badgePt2, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.False(groupRow.IsExpanded);
            Assert.Equal(2, window.ViewModel.History.Rows.Count);
            Assert.Same(soloRow, window.ViewModel.History.SelectedRow);
            Assert.Equal("unsaved workspace draft", window.ViewModel.InputText);

            // Select groupRow -> context menu shows "Expand versions (2)"
            historyList.SelectedItem = groupRow;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(window.ViewModel.History.CanToggleSelectedGroup);

            // Clicking the badge on an ALREADY-selected groupRow must also not trigger re-click RestoreEntry
            window.ViewModel.InputText = "unsaved edit on selected group";
            var badgePtSelected = badgeBtn.TranslatePoint(new Point(badgeBtn.Bounds.Width / 2, badgeBtn.Bounds.Height / 2), window)!.Value;
            window.MouseDown(badgePtSelected, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(badgePtSelected, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(groupRow.IsExpanded);
            Assert.Equal("unsaved edit on selected group", window.ViewModel.InputText);
            // Collapse back via badge click
            var badgePtSelected2 = badgeBtn.TranslatePoint(new Point(badgeBtn.Bounds.Width / 2, badgeBtn.Bounds.Height / 2), window)!.Value;
            window.MouseDown(badgePtSelected2, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(badgePtSelected2, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(groupRow.IsExpanded);
            Assert.Equal("unsaved edit on selected group", window.ViewModel.InputText);

            historyList.ContextMenu.Open(historyList);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(toggleMenu.IsVisible);
            Assert.Equal("Expand versions (2)", toggleMenu.Header?.ToString());
            sidebar.CloseContextMenu();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // Keyboard Right expands; context menu now says "Collapse versions"
            historyList.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, Source = historyList });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(groupRow.IsExpanded);
            historyList.ContextMenu.Open(historyList);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("Collapse versions", toggleMenu.Header?.ToString());
            sidebar.CloseContextMenu();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // Select child row, focus it, then press Left: collapses group, moves selection to head,
            // keeps keyboard focus inside HistoryList on headRow, without overwriting workspace
            var childRow = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v1));
            historyList.SelectedItem = childRow;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            historyList.UpdateLayout();
            var childItem = historyList.ContainerFromItem(childRow) as ListBoxItem;
            Assert.NotNull(childItem);
            childItem!.Focus();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.ViewModel.InputText = "edited child draft";
            childItem.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left, Source = childItem });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(groupRow.IsExpanded);
            Assert.Same(groupRow, historyList.SelectedItem);
            Assert.Same(groupRow, window.ViewModel.History.SelectedRow);
            Assert.Equal("edited child draft", window.ViewModel.InputText);
            var headItemAfterLeft = historyList.ContainerFromItem(groupRow) as ListBoxItem;
            Assert.NotNull(headItemAfterLeft);
            var focusedAfterLeft = window.FocusManager?.GetFocusedElement();
            Assert.True(ReferenceEquals(focusedAfterLeft, headItemAfterLeft) || ReferenceEquals(focusedAfterLeft, historyList),
                $"Expected focus on head ListBoxItem or HistoryList after Key.Left collapse, got {focusedAfterLeft}");

            // Context menu ToggleSelectedGroup on selected child (with real open ContextMenu) collapses to head and preserves focus without overwriting workspace
            window.ViewModel.History.ExpandGroup(groupRow);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var childRowForMenu = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v1));
            historyList.SelectedItem = childRowForMenu;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            historyList.UpdateLayout();
            var childItemForMenu = historyList.ContainerFromItem(childRowForMenu) as ListBoxItem;
            Assert.NotNull(childItemForMenu);
            childItemForMenu!.Focus();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.ViewModel.InputText = "edited child before menu collapse";
            historyList.ContextMenu.Open(historyList);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(toggleMenu.IsVisible);
            Assert.Equal("Collapse versions", toggleMenu.Header?.ToString());
            toggleMenu.Command!.Execute(toggleMenu.CommandParameter);
            sidebar.CloseContextMenu();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(groupRow.IsExpanded);
            Assert.Same(groupRow, window.ViewModel.History.SelectedRow);
            Assert.Equal("edited child before menu collapse", window.ViewModel.InputText);
            var headItemAfterMenu = historyList.ContainerFromItem(groupRow) as ListBoxItem;
            Assert.NotNull(headItemAfterMenu);
            var focusedAfterMenu = window.FocusManager?.GetFocusedElement();
            Assert.True(ReferenceEquals(focusedAfterMenu, headItemAfterMenu) || ReferenceEquals(focusedAfterMenu, historyList),
                $"Expected focus on head ListBoxItem or HistoryList after context-menu collapse, got {focusedAfterMenu}");

            // Context menu ToggleSelectedGroup invoked on expanded HEAD row while child held focus restores focus to headRow
            window.ViewModel.History.ExpandGroup(groupRow);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var childRowFocused = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v1));
            historyList.SelectedItem = childRowFocused;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            historyList.UpdateLayout();
            var childItemFocused = historyList.ContainerFromItem(childRowFocused) as ListBoxItem;
            Assert.NotNull(childItemFocused);
            childItemFocused!.Focus();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            // Right-click headRow (selects headRow without moving keyboard focus off childItemFocused)
            window.ViewModel.History.SelectWithoutRestore(groupRow);
            historyList.SelectedItem = groupRow;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            childItemFocused.Focus();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            historyList.ContextMenu.Open(historyList);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(toggleMenu.IsVisible);
            Assert.Equal("Collapse versions", toggleMenu.Header?.ToString());
            toggleMenu.Command!.Execute(toggleMenu.CommandParameter);
            sidebar.CloseContextMenu();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(groupRow.IsExpanded);
            var headItemAfterHeadMenu = historyList.ContainerFromItem(groupRow) as ListBoxItem;
            Assert.NotNull(headItemAfterHeadMenu);
            var focusedAfterHeadMenu = window.FocusManager?.GetFocusedElement();
            Assert.True(ReferenceEquals(focusedAfterHeadMenu, headItemAfterHeadMenu) || ReferenceEquals(focusedAfterHeadMenu, historyList),
                $"Expected focus on head ListBoxItem after head-row context-menu collapse, got {focusedAfterHeadMenu}");

            // Multi-select [childRow, soloRow] + unsaved workspace + badge click on groupRow must NOT overwrite workspace with soloRow
            window.ViewModel.History.ExpandGroup(groupRow);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var childRowMulti = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v1));
            historyList.SelectedItems!.Clear();
            historyList.SelectedItem = childRowMulti;
            historyList.SelectedItems.Add(soloRow);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.ViewModel.InputText = "unsaved multi-select draft";
            window.ViewModel.OutputText = "unsaved multi-select output";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var badgeBtnMulti = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                .OfType<Button>()
                .First(b => b.Classes.Contains("versionBadge") && ReferenceEquals(b.DataContext, groupRow));
            var badgePtMulti = badgeBtnMulti.TranslatePoint(new Point(badgeBtnMulti.Bounds.Width / 2, badgeBtnMulti.Bounds.Height / 2), window)!.Value;
            window.MouseDown(badgePtMulti, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(badgePtMulti, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(groupRow.IsExpanded);
            Assert.Equal("unsaved multi-select draft", window.ViewModel.InputText);
            Assert.Equal("unsaved multi-select output", window.ViewModel.OutputText);

            // Narrow sidebar layout check at 210px and 150px (real Chrome.SidebarWidth resize):
            // no overlap, no right-edge clipping, and Column 0 stays visible on both collapsed head and expanded child rows.
            foreach (var sidebarWidth in new[] { 210.0, 150.0 })
            {
                window.ViewModel.History.CollapseGroup(groupRow);
                window.ViewModel.Chrome.SidebarWidth = sidebarWidth;
                sidebar.InvalidateMeasure();
                window.UpdateLayout();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(Math.Abs(sidebar.Bounds.Width - sidebarWidth) <= 1.0,
                    $"Expected sidebar width {sidebarWidth}, got {sidebar.Bounds.Width:0.#}");

                var item = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                    .OfType<ListBoxItem>()
                    .First(i => ReferenceEquals(i.DataContext, groupRow));
                var descendants = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(item).ToList();
                var badge = descendants.OfType<Button>().First(b => b.Classes.Contains("versionBadge"));
                var preview = descendants.OfType<TextBlock>().First(t => t.Text == v2.Preview);
                var cost = descendants.OfType<TextBlock>().First(t => t.Text == groupRow.DisplayCostShort);
                var copy = descendants.OfType<IconButton>().First(b => b.IsVisible && b.Icon == MaterialIconKind.ContentCopy);
                var star = descendants.OfType<IconButton>().First(b => b.IsVisible && b.Icon is MaterialIconKind.Star or MaterialIconKind.StarOutline);
                var headMeta = descendants.OfType<TextBlock>().First(t => t.IsVisible && t.Classes.Contains("field") && t.Inlines is { Count: > 0 });

                var itemRight = item.TranslatePoint(new Point(item.Bounds.Width, 0), window)!.Value.X;
                var previewRight = preview.TranslatePoint(new Point(preview.Bounds.Width, 0), window)!.Value.X;
                var badgeLeft = badge.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var costRight = cost.TranslatePoint(new Point(cost.Bounds.Width, 0), window)!.Value.X;
                var copyLeft = copy.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var copyRight = copy.TranslatePoint(new Point(copy.Bounds.Width, 0), window)!.Value.X;
                var starLeft = star.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var starRight = star.TranslatePoint(new Point(star.Bounds.Width, 0), window)!.Value.X;

                Assert.True(headMeta.Bounds.Width > 8, $"width {sidebarWidth} head: Column 0 metadata crushed to {headMeta.Bounds.Width:0.#}px");
                Assert.True(previewRight <= badgeLeft + 0.5, $"width {sidebarWidth} head: preview ({previewRight:0.#}) overlaps badge ({badgeLeft:0.#})");
                Assert.True(costRight <= copyLeft + 0.5, $"width {sidebarWidth} head: cost ({costRight:0.#}) overlaps copy button ({copyLeft:0.#})");
                Assert.True(copyRight <= starLeft + 0.5, $"width {sidebarWidth} head: copy ({copyRight:0.#}) overlaps star button ({starLeft:0.#})");
                Assert.True(costRight <= starLeft + 0.5, $"width {sidebarWidth} head: cost ({costRight:0.#}) overlaps star button ({starLeft:0.#})");
                Assert.True(starRight <= itemRight + 0.5, $"width {sidebarWidth} head: star ({starRight:0.#}) clips past ListBoxItem right ({itemRight:0.#})");

                // Expanded child row check at same narrow width
                window.ViewModel.History.ExpandGroup(groupRow);
                sidebar.InvalidateMeasure();
                window.UpdateLayout();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();

                var expandedChildRow = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v1));
                var childListItem = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                    .OfType<ListBoxItem>()
                    .First(i => ReferenceEquals(i.DataContext, expandedChildRow));
                var childDescendants = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(childListItem).ToList();
                var childCost = childDescendants.OfType<TextBlock>().First(t => t.Text == expandedChildRow.DisplayCostShort);
                var childCopy = childDescendants.OfType<IconButton>().First(b => b.IsVisible && b.Icon == MaterialIconKind.ContentCopy);
                var childStar = childDescendants.OfType<IconButton>().First(b => b.IsVisible && b.Icon is MaterialIconKind.Star or MaterialIconKind.StarOutline);
                var childMeta = childDescendants.OfType<TextBlock>().First(t => t.IsVisible && t.Classes.Contains("field") && t.Inlines is { Count: > 0 });

                var childItemRight = childListItem.TranslatePoint(new Point(childListItem.Bounds.Width, 0), window)!.Value.X;
                var childCostRight = childCost.TranslatePoint(new Point(childCost.Bounds.Width, 0), window)!.Value.X;
                var childCopyLeft = childCopy.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var childCopyRight = childCopy.TranslatePoint(new Point(childCopy.Bounds.Width, 0), window)!.Value.X;
                var childStarLeft = childStar.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var childStarRight = childStar.TranslatePoint(new Point(childStar.Bounds.Width, 0), window)!.Value.X;

                Assert.True(childMeta.Bounds.Width > 8, $"width {sidebarWidth} child: Column 0 metadata crushed to {childMeta.Bounds.Width:0.#}px");
                Assert.True(childCostRight <= childCopyLeft + 0.5, $"width {sidebarWidth} child: cost ({childCostRight:0.#}) overlaps copy button ({childCopyLeft:0.#})");
                Assert.True(childCopyRight <= childStarLeft + 0.5, $"width {sidebarWidth} child: copy ({childCopyRight:0.#}) overlaps star button ({childStarLeft:0.#})");
                Assert.True(childCostRight <= childStarLeft + 0.5, $"width {sidebarWidth} child: cost ({childCostRight:0.#}) overlaps star button ({childStarLeft:0.#})");
                Assert.True(childStarRight <= childItemRight + 0.5, $"width {sidebarWidth} child: star ({childStarRight:0.#}) clips past ListBoxItem right ({childItemRight:0.#})");
            }

            // Narrow 150px check WITH vertical scrollbar active (20 filler rows pushing list past viewport height)
            for (var i = 0; i < 20; i++)
            {
                history.Add(new HistoryEntry
                {
                    From = "en",
                    To = "es",
                    Source = $"Scroll filler sentence number {i}",
                    Output = $"Oración de relleno número {i}",
                    OriginalOutput = $"Oración de relleno número {i}",
                    Cost = 0.0042,
                });
            }
            // Keep our multi-version group at top so its head and child are realized in the viewport
            var v3Top = history.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Hello team, please check the updated build notes",
                Output = "Hallo Team, bitte prüft die neuen Build-Hinweise",
                OriginalOutput = "Hallo Team, bitte prüft die neuen Build-Hinweise",
                Model = "openai/gpt-4o",
                Cost = 0.0155,
            }, lineage: v2);
            window.ViewModel.History.Refresh();
            var scrollHeadRow = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v3Top));
            window.ViewModel.History.ExpandGroup(scrollHeadRow);
            window.ViewModel.Chrome.SidebarWidth = 150.0;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var scrollViewer = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                .OfType<ScrollViewer>().First();
            scrollViewer.Offset = default;
            sidebar.InvalidateMeasure();
            historyList.UpdateLayout();
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var scrollChildRow = window.ViewModel.History.Rows.Single(r => ReferenceEquals(r.Entry, v2));
            var scrollChildItem = historyList.ContainerFromItem(scrollChildRow) as ListBoxItem
                ?? Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                    .OfType<ListBoxItem>()
                    .First(i => ReferenceEquals(i.DataContext, scrollChildRow));
            var scrollChildDesc = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(scrollChildItem).ToList();
            var scrollChildCost = scrollChildDesc.OfType<TextBlock>().First(t => t.Text == scrollChildRow.DisplayCostShort);
            var scrollChildCopy = scrollChildDesc.OfType<IconButton>().First(b => b.IsVisible && b.Icon == MaterialIconKind.ContentCopy);
            var scrollChildStar = scrollChildDesc.OfType<IconButton>().First(b => b.IsVisible && b.Icon is MaterialIconKind.Star or MaterialIconKind.StarOutline);
            var scrollChildMeta = scrollChildDesc.OfType<TextBlock>().First(t => t.IsVisible && t.Classes.Contains("field") && t.Inlines is { Count: > 0 });
            var scrollItemRight = scrollChildItem.TranslatePoint(new Point(scrollChildItem.Bounds.Width, 0), window)!.Value.X;
            var scrollCostRight = scrollChildCost.TranslatePoint(new Point(scrollChildCost.Bounds.Width, 0), window)!.Value.X;
            var scrollCopyLeft = scrollChildCopy.TranslatePoint(new Point(0, 0), window)!.Value.X;
            var scrollStarRight = scrollChildStar.TranslatePoint(new Point(scrollChildStar.Bounds.Width, 0), window)!.Value.X;
            Assert.True(scrollChildMeta.Bounds.Width > 8, $"width 150 scrolled child: Column 0 metadata crushed to {scrollChildMeta.Bounds.Width:0.#}px");
            Assert.True(scrollCostRight <= scrollCopyLeft + 0.5, $"width 150 scrolled child: cost ({scrollCostRight:0.#}) overlaps copy ({scrollCopyLeft:0.#})");
            Assert.True(scrollStarRight <= scrollItemRight + 0.5, $"width 150 scrolled child: star ({scrollStarRight:0.#}) clips past ListBoxItem right ({scrollItemRight:0.#})");
        }
        finally
        {
            window.ForceClose();
        }
    }

    [AvaloniaFact]
    public void HistoryGrouping_BadgeClickDoesNotJumpScrollToBottom()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        var history = services.GetRequiredService<History>();
        history.Clear();

        // Populate 30 groups so the sidebar has plenty of scroll extent; several groups have 6 versions,
        // plus one 12-version group to test collapsing from an off-screen head.
        for (var g = 0; g < 30; g++)
        {
            var e1 = history.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = $"Group {g:D2} source sentence for scroll stability test",
                Output = $"Gruppe {g:D2} Zieltext Ausgabe eins",
                OriginalOutput = $"Gruppe {g:D2} Zieltext Ausgabe eins",
                Cost = 0.005,
            });
            if (g % 3 == 0)
            {
                var versionCount = g == 27 ? 12 : 6;
                var prev = e1;
                for (var v = 2; v <= versionCount; v++)
                {
                    prev = history.Add(new HistoryEntry
                    {
                        From = "en",
                        To = "de",
                        Source = v % 3 == 0
                            ? $"Group {g:D2} edited source sentence v{v} for scroll stability test"
                            : $"Group {g:D2} source sentence for scroll stability test",
                        Output = $"Gruppe {g:D2} Zieltext Ausgabe {v}",
                        OriginalOutput = $"Gruppe {g:D2} Zieltext Ausgabe {v}",
                        Formality = v % 2 == 0 ? "formal" : "informal",
                        Cost = 0.005,
                    }, lineage: prev);
                }
            }
        }
        window.ViewModel.History.Refresh();
        window.Width = 1000;
        window.Height = 520;
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        try
        {
            var sidebar = window.FindControl<HistorySidebar>("SidebarView")!;
            var historyList = sidebar.FindControl<ListBox>("HistoryList")!;
            var scroll = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                .OfType<ScrollViewer>().First();

            double MaxOffset() => Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            void PumpLayout(int steps = 8)
            {
                for (var i = 0; i < steps; i++)
                {
                    window.UpdateLayout();
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                }
            }

            void ClickBadge(HistoryRow targetRow)
            {
                var badge = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                    .OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains("versionBadge") && ReferenceEquals(b.DataContext, targetRow));
                Assert.NotNull(badge);
                var pt = badge!.TranslatePoint(new Point(badge.Bounds.Width / 2, badge.Bounds.Height / 2), window)!.Value;
                window.MouseDown(pt, MouseButton.Left, RawInputModifiers.None);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.MouseUp(pt, MouseButton.Left, RawInputModifiers.None);
                PumpLayout(10);
            }

            Assert.True(MaxOffset() > 300, $"Expected scrollable list, got Extent={scroll.Extent.Height:0.#} Viewport={scroll.Viewport.Height:0.#}");

            // 1. Bottom row is selected, user scrolls back to top and clicks versionBadge on a top group:
            // expanding (inserting children above SelectedIndex) must NOT jump scroll down to the selected bottom row.
            var bottomRow = window.ViewModel.History.Rows[^1];
            historyList.SelectedItem = bottomRow;
            PumpLayout(5);
            scroll.Offset = new Vector(0, 0);
            PumpLayout(5);
            var topMulti = window.ViewModel.History.Rows.First(r => r.IsGroupHead);
            ClickBadge(topMulti);
            Assert.True(topMulti.IsExpanded);
            Assert.True(scroll.Offset.Y < 50,
                $"Expanding top group with bottom row selected jumped scroll to {scroll.Offset.Y:0.#} (max {MaxOffset():0.#})");

            // 2. Collapsing that top group (removing children above SelectedIndex) must ALSO stay at top.
            ClickBadge(topMulti);
            Assert.False(topMulti.IsExpanded);
            Assert.True(scroll.Offset.Y < 50,
                $"Collapsing top group with bottom row selected jumped scroll to {scroll.Offset.Y:0.#} (max {MaxOffset():0.#})");

            // 3. Mid-scroll (offset=200) with near-bottom row selected: badge click keeps scroll near 200.
            historyList.SelectedItem = window.ViewModel.History.Rows[^2];
            PumpLayout(5);
            scroll.Offset = new Vector(0, 200);
            PumpLayout(5);
            var midMulti = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(historyList)
                .OfType<Button>()
                .Where(b => b.Classes.Contains("versionBadge") && b.IsVisible && b.Bounds.Height > 0)
                .Where(b =>
                {
                    var p = b.TranslatePoint(new Point(0, b.Bounds.Height / 2), historyList);
                    return p is { Y: >= 10 } && p.Value.Y <= historyList.Bounds.Height - 10;
                })
                .Select(b => b.DataContext as HistoryRow)
                .First(r => r is { IsGroupHead: true, IsExpanded: false });
            ClickBadge(midMulti!);
            Assert.True(midMulti!.IsExpanded);
            Assert.True(Math.Abs(scroll.Offset.Y - 200) < 60,
                $"Expanding mid-list group with bottom row selected jumped scroll from 200 to {scroll.Offset.Y:0.#} (max {MaxOffset():0.#})");
            ClickBadge(midMulti);
            Assert.False(midMulti.IsExpanded);
            Assert.True(Math.Abs(scroll.Offset.Y - 200) < 60,
                $"Collapsing mid-list group with bottom row selected jumped scroll from 200 to {scroll.Offset.Y:0.#} (max {MaxOffset():0.#})");

            // 4. Adding a new translation at index 0 while an older bottom row is selected must NOT yank scroll to bottom.
            historyList.SelectedItem = bottomRow;
            PumpLayout(5);
            scroll.Offset = new Vector(0, 0);
            PumpLayout(5);
            history.Add(new HistoryEntry
            {
                From = "en",
                To = "fr",
                Source = "Brand new unrelated sentence arriving at top",
                Output = "Toute nouvelle phrase sans rapport",
                OriginalOutput = "Toute nouvelle phrase sans rapport",
            });
            PumpLayout(8);
            Assert.True(scroll.Offset.Y < 50,
                $"Adding a new top entry while bottom row was selected jumped scroll to {scroll.Offset.Y:0.#} (max {MaxOffset():0.#})");

            // 5. Keyboard Down navigation past the viewport still scrolls the focused item into view.
            var firstRow = window.ViewModel.History.Rows[0];
            historyList.SelectedItems!.Clear();
            historyList.SelectedItem = firstRow;
            scroll.Offset = new Vector(0, 0);
            PumpLayout(5);
            var firstContainer = historyList.ContainerFromItem(firstRow) as ListBoxItem;
            Assert.NotNull(firstContainer);
            firstContainer!.Focus();
            PumpLayout(3);
            for (var step = 0; step < 12; step++)
            {
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            }
            PumpLayout(5);
            Assert.True(scroll.Offset.Y > 50,
                $"Keyboard Down navigation should still scroll the list down, but Offset.Y stayed {scroll.Offset.Y:0.#}");

            // 6. Collapsing a tall 12-version group from its bottom child (when head is scrolled off-screen above)
            // brings the head row back into view and focuses it.
            var bigGroupHead = window.ViewModel.History.Rows.First(r => r.GroupVersionCount >= 12);
            window.ViewModel.History.ExpandGroup(bigGroupHead);
            PumpLayout(5);
            var bigHeadIdx = window.ViewModel.History.Rows.IndexOf(bigGroupHead);
            var deepChild = window.ViewModel.History.Rows[bigHeadIdx + 11];
            historyList.SelectedItems!.Clear();
            historyList.SelectedItem = deepChild;
            historyList.ScrollIntoView(deepChild);
            PumpLayout(5);
            var deepChildContainer = historyList.ContainerFromItem(deepChild) as ListBoxItem;
            Assert.NotNull(deepChildContainer);
            // Verify head is actually scrolled off-screen and unrealized before collapsing
            Assert.Null(historyList.ContainerFromItem(bigGroupHead));
            deepChildContainer!.Focus();
            PumpLayout(3);
            deepChildContainer.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left, Source = deepChildContainer });
            PumpLayout(8);
            Assert.False(bigGroupHead.IsExpanded);
            Assert.Same(bigGroupHead, historyList.SelectedItem);
            var bigHeadContainer = historyList.ContainerFromItem(bigGroupHead) as ListBoxItem;
            Assert.NotNull(bigHeadContainer);
            var headTopInList = bigHeadContainer!.TranslatePoint(new Point(0, 0), historyList);
            Assert.NotNull(headTopInList);
            Assert.True(headTopInList!.Value.Y >= -1 && headTopInList.Value.Y + bigHeadContainer.Bounds.Height <= historyList.Bounds.Height + 1,
                $"Expected collapsed head container inside HistoryList viewport (0..{historyList.Bounds.Height:0.#}), got {headTopInList.Value.Y:0.#}..{headTopInList.Value.Y + bigHeadContainer.Bounds.Height:0.#}");
            var focusedAfterCollapse = window.FocusManager?.GetFocusedElement();
            Assert.Same(bigHeadContainer, focusedAfterCollapse);
        }
        finally
        {
            window.ForceClose();
        }
    }

    sealed class SequencedSseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    static HttpResponseMessage SseTranslationResponse(string text, int promptTokens = 100, int completionTokens = 50)
    {
        var escaped = System.Text.Json.JsonSerializer.Serialize(text);
        var sse = $"data: {{\"choices\":[{{\"delta\":{{\"content\":{escaped}}},\"finish_reason\":null}}]}}\n\n" +
                  $"data: {{\"choices\":[{{\"delta\":{{}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":{promptTokens},\"completion_tokens\":{completionTokens}}}}}\n\n" +
                  "data: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
    }

    [Fact]
    public async Task HistoryGrouping_EndToEndTranslateAndQuickTranslateWorkflow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-e2e-group-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                InputPricePerMTok = 10.0,
                OutputPricePerMTok = 20.0,
                Providers =
                [
                    new ProviderConfig
                    {
                        Name = "mock",
                        BaseUrl = "http://mock.local/v1",
                        ApiKey = "test",
                        Model = "openai/gpt-4o",
                    }
                ],
                StandardProvider = "mock",
                BasicProvider = "mock",
                BestProvider = "mock",
                AutoInsights = false,
                Transliteration = false,
            };

            var callIndex = 0;
            var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new SequencedSseHandler(async (_, ct) =>
            {
                var n = Interlocked.Increment(ref callIndex);
                if (n == 7)
                {
                    // Stream one chunk then wait until cancelled
                    var stream = new SlowCancelSseStream("Teilantwort", cancelStarted, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(stream),
                    };
                }
                return n switch
                {
                    1 => SseTranslationResponse("Guten Morgen, bitte senden Sie den Bericht."),
                    2 => SseTranslationResponse("Guten Morgen, bitte senden Sie den aktualisierten Bericht."),
                    3 => SseTranslationResponse("Sehr geehrte Damen und Herren, bitte senden Sie den aktualisierten Bericht."),
                    4 => SseTranslationResponse("Guten Morgen, senden Sie bitte den Bericht formell."),
                    5 => SseTranslationResponse("Guten Morgen, senden Sie bitte den Bericht heute."),
                    6 => SseTranslationResponse("Guten Morgen, bitte senden Sie den Bericht."), // exact repeat of #1
                    _ => SseTranslationResponse("Das Wetter in Tokio ist morgen sonnig."),
                };
            }));

            var settingsService = new SettingsService(settings);
            using var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var coordinator = new TranslationCoordinator(provider, settings, history);
            using var mainVm = new TranslateViewModel(settingsService, history, coordinator, provider, new FakeRecorder(), new FakePlayer());
            using var quickVm = new QuickTranslateViewModel(settingsService, coordinator, history);
            quickVm.SkipTransliteration = true;

            // 1. First translation in MainWindow
            mainVm.InputText = "Good morning, please send the report.";
            await mainVm.TranslateAsync();
            var e1 = Assert.Single(history.Entries);
            Assert.Equal("openai/gpt-4o", e1.Model);
            Assert.Equal(1, mainVm.History.TotalCount);

            // 2. Minor edit in MainWindow -> joins same group via lineage
            mainVm.InputText = "Good morning, please send the updated report.";
            await mainVm.TranslateAsync();
            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(e1.GroupKey, history.Entries[0].GroupKey);
            Assert.Equal(1, mainVm.History.TotalCount);

            // 3. Change Formality + Context in MainWindow -> joins same group with metadata
            settings.Options.Formality = Formality.Formal;
            settings.Options.Context = "board email";
            await mainVm.TranslateAsync();
            Assert.Equal(3, history.Entries.Count);
            Assert.Equal("formal", history.Entries[0].Formality);
            Assert.Equal("board email", history.Entries[0].Context);
            Assert.Equal(e1.GroupKey, history.Entries[0].GroupKey);

            // 4. Quick Translate on exact same source as #1 with Formal preset -> joins same group with PresetName
            quickVm.SourceSelected = quickVm.SourceLanguages.Find(l => l.Iso == "en");
            quickVm.TargetSelected = quickVm.TargetLanguages.Find(l => l.Iso == "de");
            quickVm.SelectedPreset = quickVm.PresetChoices.First(p => p.Id == QuickTranslatePresets.FormalId);
            quickVm.SourceText = "Good morning, please send the report.";
            Assert.True(await quickVm.TranslateAsync());
            Assert.Equal(4, history.Entries.Count);
            Assert.Equal(e1.GroupKey, history.Entries[0].GroupKey);
            Assert.Equal(Loc.T("Quick_Preset_Formal"), history.Entries[0].PresetName);
            Assert.Equal("formal", history.Entries[0].Formality);

            // 5. Minor edit in Quick Translate -> joins same group via lastLineageEntry
            quickVm.SourceText = "Good morning, please send the report today.";
            Assert.True(await quickVm.TranslateAsync());
            Assert.Equal(5, history.Entries.Count);
            Assert.Equal(e1.GroupKey, history.Entries[0].GroupKey);

            // 6. Exact repeat of #1 in MainWindow (reset options) -> deduplicates and promotes e1, merging cost
            settings.Options.Formality = Formality.Default;
            settings.Options.Context = "";
            var e1CostBefore = e1.Cost;
            var totalSpentBefore = history.TotalSpent;
            mainVm.InputText = "Good morning, please send the report.";
            await mainVm.TranslateAsync();
            Assert.Equal(5, history.Entries.Count); // no 6th row created
            Assert.Same(e1, history.Entries[0]);
            Assert.Same(e1, mainVm.History.Current);
            Assert.True(e1.Cost > e1CostBefore);
            Assert.True(history.TotalSpent > totalSpentBefore);

            // 7. Cancelled run with partial output preserves runMeta and joins same group
            settings.Options.Formality = Formality.Informal;
            settings.Options.Context = "quick note";
            mainVm.InputText = "Good morning, please send the final report.";
            var outputArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mainVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TranslateViewModel.OutputText) && !string.IsNullOrWhiteSpace(mainVm.OutputText))
                    outputArrived.TrySetResult();
            };
            var cancelledTask = mainVm.TranslateAsync();
            await outputArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            mainVm.StopCommand.Execute(null);
            await cancelledTask;
            Assert.Equal(6, history.Entries.Count);
            Assert.Equal(e1.GroupKey, history.Entries[0].GroupKey);
            Assert.Equal("informal", history.Entries[0].Formality);
            Assert.Equal("quick note", history.Entries[0].Context);

            // 8. Clear breaks lineage -> unrelated text starts a new group
            mainVm.ClearInputCommand.Execute(null);
            Assert.Null(mainVm.History.Current);
            settings.Options.Formality = Formality.Default;
            settings.Options.Context = "";
            mainVm.InputText = "The weather in Tokyo is sunny tomorrow.";
            await mainVm.TranslateAsync();
            Assert.Equal(7, history.Entries.Count);
            Assert.NotEqual(e1.GroupKey, history.Entries[0].GroupKey);
            mainVm.History.Refresh();
            Assert.Equal(2, mainVm.History.TotalCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    sealed class SlowCancelSseStream(string chunk, TaskCompletionSource started, CancellationToken requestCt) : Stream
    {
        readonly byte[] payload1 = Encoding.UTF8.GetBytes($"data: {{\"choices\":[{{\"delta\":{{\"content\":{System.Text.Json.JsonSerializer.Serialize(chunk)}}},\"finish_reason\":null}}]}}\n\n");
        readonly byte[] payload2 = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"...\"},\"finish_reason\":null}]}\n\n");
        int step;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, requestCt);
            if (step == 0)
            {
                step = 1;
                payload1.CopyTo(buffer.Span);
                started.TrySetResult();
                return payload1.Length;
            }
            if (step == 1)
            {
                step = 2;
                await Task.Delay(80, linked.Token);
                payload2.CopyTo(buffer.Span);
                return payload2.Length;
            }
            await Task.Delay(TimeSpan.FromSeconds(10), linked.Token);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task HistoryGrouping_LineageRetentionOnRetryCancelSameLanguageLongDocAndLiveOutputClear()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-lineage-edges-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings
            {
                PersistenceDisabled = true,
                SourceLang = "en",
                TargetLang = "de",
                InputPricePerMTok = 10.0,
                OutputPricePerMTok = 20.0,
                Providers =
                [
                    new ProviderConfig
                    {
                        Name = "mock",
                        BaseUrl = "http://mock.local/v1",
                        ApiKey = "test",
                        Model = "openai/gpt-4o",
                    }
                ],
                StandardProvider = "mock",
                BasicProvider = "mock",
                BestProvider = "mock",
                AutoInsights = false,
                Transliteration = false,
            };

            var callIndex = 0;
            var preTokenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new SequencedSseHandler(async (req, ct) =>
            {
                var body = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "";
                if (body.Contains("\"iso\"", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"choices\":[{\"message\":{\"content\":\"{\\\"iso\\\":\\\"fr\\\"}\"}}]}",
                            Encoding.UTF8, "application/json"),
                    };
                }
                var n = Interlocked.Increment(ref callIndex);
                if (n == 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("{\"error\":{\"message\":\"rate limited\"}}", Encoding.UTF8, "application/json"),
                    };
                }
                if (n == 4)
                {
                    // Block before sending any tokens so Stop cancels pre-token
                    preTokenStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return SseTranslationResponse("never");
                }
                return n switch
                {
                    1 => SseTranslationResponse("Guten Morgen, bitte senden Sie den Bericht."),
                    3 => SseTranslationResponse("Guten Morgen, bitte senden Sie den neuen Bericht."),
                    5 => SseTranslationResponse("Guten Morgen, bitte senden Sie den finalen Bericht."),
                    6 => SseTranslationResponse("Bonjour, veuillez envoyer le rapport final."),
                    7 => SseTranslationResponse("Kora 42 alpha beta DE"),
                    8 => SseTranslationResponse("Kora 42 alpha gamma ES"),
                    9 => SseTranslationResponse("Guten Morgen, bitte senden Sie den anderen Bericht."),
                    _ => SseTranslationResponse("Andere Antwort."),
                };
            }));

            var settingsService = new SettingsService(settings);
            using var history = new History(dir);
            var provider = new OpenAiCompatibleProvider(http, settings);
            using var coordinator = new TranslationCoordinator(provider, settings, history);
            using var mainVm = new TranslateViewModel(settingsService, history, coordinator, provider, new FakeRecorder(), new FakePlayer());

            // 1. Initial run succeeds -> v1
            mainVm.InputText = "Good morning, please send the report.";
            await mainVm.TranslateAsync();
            var v1 = Assert.Single(history.Entries);
            Assert.Same(v1, mainVm.History.Current);

            // 2. Retry after HTTP 429 error preserves lineage (History.Current became null in BeginTranslationWorkspaceReset)
            mainVm.InputText = "Good morning, please send the new report.";
            await mainVm.TranslateAsync(); // call 2 fails with 429
            Assert.True(mainVm.IsError);
            Assert.Null(mainVm.History.Current);
            await mainVm.TranslateAsync(); // call 3 retries and succeeds
            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(v1.GroupKey, history.Entries[0].GroupKey);

            // 3. Pre-token Cancel preserves lineage
            mainVm.InputText = "Good morning, please send the final report.";
            var preTokenTask = mainVm.TranslateAsync(); // call 4 blocks before tokens
            await preTokenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            mainVm.StopCommand.Execute(null);
            await preTokenTask;
            Assert.Null(mainVm.History.Current);
            await mainVm.TranslateAsync(); // call 5 succeeds after pre-token cancel
            Assert.Equal(3, history.Entries.Count);
            Assert.Equal(v1.GroupKey, history.Entries[0].GroupKey);

            // 4a. SameLanguage preflight skip + target switch preserves lineage
            mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "auto");
            mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "en");
            await mainVm.TranslateAsync(); // preflight SameLanguage clears History.Current without calling provider
            Assert.Null(mainVm.History.Current);
            Assert.Equal(3, history.Entries.Count);
            mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "fr");
            await mainVm.TranslateAsync(); // call 6 translates to French
            Assert.Equal(4, history.Entries.Count);
            Assert.Equal(v1.GroupKey, history.Entries[0].GroupKey);

            // 4b. Async provider-thrown SameLanguageException (DetectAsync returns "fr" when target is "fr") + target switch preserves lineage
            mainVm.ClearInputCommand.Execute(null);
            mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "en");
            mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "de");
            mainVm.InputText = "Kora 42 alpha beta";
            await mainVm.TranslateAsync(); // call 7 starts a fresh group for undetectable-locally text
            var vAsync = history.Entries[0];
            Assert.Equal(5, history.Entries.Count);

            mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "auto");
            mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "fr");
            mainVm.InputText = "Kora 42 alpha gamma"; // local detector cannot identify -> DetectAsync returns "fr" -> SameLanguageException
            await mainVm.TranslateAsync();
            Assert.Null(mainVm.History.Current);
            Assert.Equal(5, history.Entries.Count);
            mainVm.SourceSelected = mainVm.SourceLanguages.Find(l => l.Iso == "en");
            mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "es");
            await mainVm.TranslateAsync(); // call 8 translates to Spanish and keeps vAsync's lineage
            Assert.Equal(6, history.Entries.Count);
            Assert.Equal(vAsync.GroupKey, history.Entries[0].GroupKey);

            // 5. ClearInput clears lineage so a subsequent similar edit (different Source.Trim()) starts a NEW group
            mainVm.ClearInputCommand.Execute(null);
            Assert.Null(mainVm.History.Current);
            mainVm.TargetSelected = mainVm.TargetLanguages.Find(l => l.Iso == "de");
            mainVm.InputText = "Good morning, please send the other report.";
            await mainVm.TranslateAsync(); // call 9
            Assert.Equal(7, history.Entries.Count);
            Assert.NotEqual(v1.GroupKey, history.Entries[0].GroupKey);
            Assert.NotEqual(vAsync.GroupKey, history.Entries[0].GroupKey);

            // 5b. History.ClearCommand (2-step arm + confirm) also clears lastLineageEntry
            mainVm.History.ClearCommand.Execute(null); // arm
            Assert.True(mainVm.History.ClearArmed);
            mainVm.History.ClearCommand.Execute(null); // confirm
            Assert.Empty(history.Entries);
            mainVm.InputText = "Good morning, please send the other report now.";
            await mainVm.TranslateAsync(); // call 10 starts cleanly with empty history
            Assert.Single(history.Entries);

            // 6. Live output clear (TranslateViewModel.OnOutputTextChanged) on expanded same-source child flips ShowSourcePreview to true
            var sameHead = history.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Same source live edit check",
                Output = "Head output",
                OriginalOutput = "Head output",
            });
            var sameChild = history.Add(new HistoryEntry
            {
                From = "en",
                To = "de",
                Source = "Same source live edit check",
                Output = "Child output",
                OriginalOutput = "Child output",
                Formality = "formal",
            }, lineage: sameHead);
            // Make sameHead newest so sameChild is the child, or vice versa: here sameChild is head, sameHead is child
            mainVm.History.Refresh();
            var groupHeadRow = mainVm.History.Rows.Single(r => ReferenceEquals(r.Entry, sameChild));
            mainVm.History.ExpandGroup(groupHeadRow);
            var childRow = mainVm.History.Rows.Single(r => ReferenceEquals(r.Entry, sameHead));
            Assert.True(childRow.IsChild);
            Assert.False(childRow.ShowSourcePreview);
            Assert.True(childRow.IsChildPrimaryOutput);

            mainVm.History.RestoreEntry(sameHead);
            Assert.Same(sameHead, mainVm.History.Current);
            Assert.True(mainVm.History.CopyTranslationCommand.CanExecute(null));
            mainVm.OutputText = ""; // live clear before CommitOutputEdit
            Assert.True(childRow.ShowSourcePreview);
            Assert.False(childRow.IsChildPrimaryOutput);
            Assert.False(mainVm.History.CopyTranslationCommand.CanExecute(null));
            mainVm.OutputText = "Restored live text";
            Assert.False(childRow.ShowSourcePreview);
            Assert.True(childRow.IsChildPrimaryOutput);
            Assert.True(mainVm.History.CopyTranslationCommand.CanExecute(null));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        // 7. Long-document edit reuse after Clear/restart falls back to newestRun.Entry for lineage
        await WithMarks(Echo(), async (vm, _, history, coordinator) =>
        {
            var docV1 = ManyParagraphs(12);
            var out1 = await coordinator.TranslateAsync(docV1, "en", "de", QualityTier.Standard, _ => { }, lineage: null);
            var e1 = out1.Entry;
            Assert.NotNull(e1.Parts);

            // Simulate Clear / app restart: lineage is null, edit 1 paragraph of the 12-paragraph doc
            var docV2 = docV1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");
            var out2 = await coordinator.TranslateAsync(docV2, "en", "de", QualityTier.Standard, _ => { }, lineage: null);
            var e2 = out2.Entry;

            Assert.Equal(2, history.Entries.Count);
            Assert.Equal(e1.GroupKey, e2.GroupKey);
        });
    }

    [Fact]
    public async Task HistoryGrouping_ResolveLineageCacheAndPartsBackfillEdgeCases()
    {
        // 1. Long-document edit reuse falls back to newestRun.Entry even when caller lineage is unrelated or deleted, and on post-token CommitCancelled
        await WithMarks(Echo(), async (_, _, history, coordinator) =>
        {
            var docV1 = ManyParagraphs(12);
            var out1 = await coordinator.TranslateAsync(docV1, "en", "de", QualityTier.Standard, _ => { }, lineage: null);
            var e1 = out1.Entry;
            Assert.NotNull(e1.Parts);

            // Unrelated translation becomes active lineage
            var unrelated = (await coordinator.TranslateAsync("Hello world", "en", "de", QualityTier.Standard, _ => { }, lineage: e1)).Entry;
            Assert.NotEqual(e1.GroupKey, unrelated.GroupKey);

            // (a) Caller passes unrelated lineage while docV2 edits 1 paragraph of docV1 -> must fall back to e1
            var docV2 = docV1.Replace("Paragraph 6. Some words", "Paragraph 6. Edited words");
            var e2 = (await coordinator.TranslateAsync(docV2, "en", "de", QualityTier.Standard, _ => { }, lineage: unrelated)).Entry;
            Assert.Equal(e1.GroupKey, e2.GroupKey);

            // (b) Caller passes a deleted lineage -> must fall back to newestRun (e2)
            history.Remove([unrelated]);
            var docV3 = docV2.Replace("Paragraph 7. Some words", "Paragraph 7. Also edited");
            var e3 = (await coordinator.TranslateAsync(docV3, "en", "de", QualityTier.Standard, _ => { }, lineage: unrelated)).Entry;
            Assert.Equal(e1.GroupKey, e3.GroupKey);
        });

        // (c) Post-token CommitCancelled when caller passes unrelated lineage must still inherit matchedRun.Lineage (docV1)
        {
            var dirCancel = Path.Combine(Path.GetTempPath(), "hakata-cancel-lineage-" + Guid.NewGuid().ToString("n"));
            try
            {
                Directory.CreateDirectory(dirCancel);
                var settings = new AppSettings
                {
                    PersistenceDisabled = true,
                    Transliteration = false,
                    ChunkThreshold = 60,
                    TranslateOnlyChangedCloud = true,
                    Providers =
                    [
                        new ProviderConfig
                        {
                            Name = "mock",
                            BaseUrl = "http://mock.local/v1",
                            ApiKey = "test",
                            Model = "openai/gpt-4o",
                        }
                    ],
                    StandardProvider = "mock",
                    BasicProvider = "mock",
                    BestProvider = "mock",
                };
                using var history = new History(dirCancel);
                var hangOnNext = false;
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var http = new HttpClient(new SequencedSseHandler(async (req, ct) =>
                {
                    if (hangOnNext)
                    {
                        gate.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
                    if (body.Contains("Hello world", StringComparison.Ordinal))
                        return SseTranslationResponse("Hallo Welt");
                    return SseTranslationResponse("Translated paragraph with enough words to stay valid.");
                }));
                var provider = new OpenAiCompatibleProvider(http, settings);
                using var coordinator = new TranslationCoordinator(provider, settings, history) { MaxChunkChars = 80, IsMidnight = true };

                var doc1 = "Paragraph one with enough words to chunk cleanly.\n\nParagraph two with enough words to chunk cleanly.\n\nParagraph three with enough words to chunk cleanly.";
                var e1 = (await coordinator.TranslateAsync(doc1, "en", "de", QualityTier.Standard, _ => { })).Entry;
                var unrelated = (await coordinator.TranslateAsync("Hello world", "en", "de", QualityTier.Standard, _ => { }, lineage: e1)).Entry;

                var doc2 = "Paragraph one with enough words to chunk cleanly.\n\nParagraph two with enough words to chunk cleanly.\n\nParagraph three edited with enough words to chunk cleanly.";
                var partial = "";
                hangOnNext = true;
                var run = coordinator.TranslateAsync(doc2, "en", "de", QualityTier.Standard, s => partial = s, lineage: unrelated);
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                coordinator.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

                var cancelled = coordinator.CommitCancelled(doc2, partial + "\n\nPartial third.", "en", "de", settings.Route(QualityTier.Standard), lineage: unrelated);
                Assert.NotNull(cancelled);
                Assert.Equal(e1.GroupKey, cancelled!.GroupKey);
            }
            finally
            {
                try { Directory.Delete(dirCancel, true); } catch { }
            }
        }

        // 2. HistoryViewModel.rowCache pruning, hidden GroupEntries detachment, and ResolveRowForEntry stale-group safety
        {
            var dirCache = Path.Combine(Path.GetTempPath(), "hakata-rowcache-" + Guid.NewGuid().ToString("n"));
            try
            {
                Directory.CreateDirectory(dirCache);
                using var h = new History(dirCache);
                // Create a 4-version collapsed group (1 cached head row, 4 alive entries -> rowCache.Count < aliveEntries.Count)
                var g1 = h.Add(new HistoryEntry { From = "en", To = "de", Source = "Group item alpha", Output = "out1", OriginalOutput = "out1" });
                var g2 = h.Add(new HistoryEntry { From = "en", To = "de", Source = "Group item alpha", Output = "out2", OriginalOutput = "out2", Formality = "formal" }, lineage: g1);
                var g3 = h.Add(new HistoryEntry { From = "en", To = "de", Source = "Group item alpha", Output = "out3", OriginalOutput = "out3", Style = "literal" }, lineage: g2);
                var g4 = h.Add(new HistoryEntry { From = "en", To = "de", Source = "Group item alpha", Output = "out4", OriginalOutput = "out4", Complexity = "simple" }, lineage: g3);
                var toDelete = h.Add(new HistoryEntry { From = "en", To = "fr", Source = "Temporary entry to delete", Output = "tmp", OriginalOutput = "tmp" });

                using var vm = new HistoryViewModel(h, _ => { }, _ => { });
                var rowCacheField = typeof(HistoryViewModel).GetField("rowCache", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var rowCache = (Dictionary<HistoryEntry, HistoryRow>)rowCacheField.GetValue(vm)!;
                Assert.True(rowCache.ContainsKey(toDelete));

                // (a) Delete toDelete while rowCache.Count (2) < aliveEntries.Count (4): must still prune toDelete from rowCache
                h.Remove([toDelete]);
                vm.Refresh();
                Assert.False(rowCache.ContainsKey(toDelete));

                // (b) Expand group so g1 is cached with GroupEntries=[g4,g3,g2,g1], collapse, delete g4 -> cached hidden row g1 must not retain g4
                var headRow = vm.Rows.Single(r => ReferenceEquals(r.Entry, g4));
                vm.ExpandGroup(headRow);
                Assert.True(rowCache.TryGetValue(g1, out var cachedG1));
                Assert.Contains(g4, cachedG1!.GroupEntries);
                vm.CollapseGroup(headRow);
                h.Remove([g4]);
                vm.Refresh();
                Assert.DoesNotContain(g4, cachedG1.GroupEntries);

                // (c) Former collapsed head g3 becomes a hidden child when g5 arrives (e.g. QuickTranslate) while Current stays g3:
                // DeleteTargets() must target ONLY g3, not g3's stale GroupEntries [g3,g2,g1]
                var headRowG3 = vm.Rows.Single(r => ReferenceEquals(r.Entry, g3));
                Assert.True(headRowG3.IsCollapsedGroup);
                vm.Current = g3;
                var g5 = h.Add(new HistoryEntry { From = "en", To = "de", Source = "Group item alpha", Output = "out5", OriginalOutput = "out5", Model = "other/m" });
                vm.Refresh();
                Assert.DoesNotContain(vm.Rows, r => ReferenceEquals(r.Entry, g3)); // g3 is now hidden under g5
                var targets = vm.DeleteTargets();
                var onlyTarget = Assert.Single(targets);
                Assert.Same(g3, onlyTarget);
            }
            finally
            {
                try { Directory.Delete(dirCache, true); } catch { }
            }
        }

        // 3. PartsJson backfill on exact-duplicate promotion must reject untrimmed Source mismatch and mismatched empty OriginalOutput
        {
            var dirParts = Path.Combine(Path.GetTempPath(), "hakata-parts-guard-" + Guid.NewGuid().ToString("n"));
            try
            {
                Directory.CreateDirectory(dirParts);
                using var h = new History(dirParts);

                // (a) Untrimmed dup.Source vs trimmed entry.Source: offsets would misalign -> must NOT backfill
                var untrimmedDup = h.Add(new HistoryEntry
                {
                    From = "en",
                    To = "de",
                    Source = "  Hello world  ",
                    Output = "Hallo Welt",
                    OriginalOutput = "Hallo Welt",
                    Model = "m1",
                });
                var validParts = new TranslationParts("hash1", true, [new TranslationPart(0, "Hello world".Length, 0, "Hallo Welt".Length, false)]);
                var promoted1 = h.Add(new HistoryEntry
                {
                    From = "en",
                    To = "de",
                    Source = "Hello world",
                    Output = "Hallo Welt",
                    OriginalOutput = "Hallo Welt",
                    Model = "m1",
                    Parts = validParts,
                });
                Assert.Same(untrimmedDup, promoted1);
                Assert.Equal("", untrimmedDup.PartsJson);

                // (b) Empty dup.OriginalOutput with Output != entry.OriginalOutput -> must NOT write dead/misaligned PartsJson
                var emptyOrigDup = h.Add(new HistoryEntry
                {
                    From = "en",
                    To = "de",
                    Source = "Second phrase",
                    Output = "Zweiter Satz",
                    OriginalOutput = "",
                    Model = "m1",
                });
                var mismatchedParts = new TranslationParts("hash2", true, [new TranslationPart(0, "Second phrase".Length, 0, "Different original".Length, false)]);
                var promoted2 = h.Add(new HistoryEntry
                {
                    From = "en",
                    To = "de",
                    Source = "Second phrase",
                    Output = "Zweiter Satz",
                    OriginalOutput = "Different original",
                    Model = "m1",
                    Parts = mismatchedParts,
                });
                Assert.Same(emptyOrigDup, promoted2);
                Assert.Equal("", emptyOrigDup.PartsJson);
            }
            finally
            {
                try { Directory.Delete(dirParts, true); } catch { }
            }
        }
    }

    [Fact]
    public void HistoryDrafts_StorageMigrationBoundariesAndBadCases()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-drafts-store-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Basic save, encrypted disk persistence, reload, independence from History.Clear() and ClearDrafts()
            using (var h = new History(dir))
            {
                var entry = h.Add(new HistoryEntry { From = "en", To = "de", Source = "saved entry", Output = "gespeichert", Cost = 0.42 });
                var d1 = h.SaveDraft("first draft text", "en", "fr", lineageEntryId: entry.Id);
                Assert.NotNull(d1);
                Assert.Single(h.Drafts);
                Assert.Equal("first draft text", d1!.Source);
                Assert.Equal("en", d1.From);
                Assert.Equal("fr", d1.To);
                Assert.Equal(entry.Id, d1.LineageEntryId);
                Assert.True(h.ContainsDraft(d1));
                Assert.Same(entry, h.FindEntryById(entry.Id));
                Assert.Null(h.FindEntryById("missing-id"));

                // Ciphertext on disk must not expose plaintext draft text
                var rawDisk = File.ReadAllText(Path.Combine(dir, "history.db"));
                Assert.DoesNotContain("first draft text", rawDisk, StringComparison.Ordinal);

                // History.Clear() clears Entries, preserves Drafts and TotalSpent
                h.Clear();
                Assert.Empty(h.Entries);
                Assert.Single(h.Drafts);
                Assert.Equal(0.42, h.TotalSpent, 9);
            }

            // Reload from encrypted history.db
            using (var reloaded = new History(dir))
            {
                reloaded.Load();
                Assert.Null(reloaded.RecoveryNotice);
                Assert.Empty(reloaded.Entries);
                var d = Assert.Single(reloaded.Drafts);
                Assert.Equal("first draft text", d.Source);
                Assert.Equal("en", d.From);
                Assert.Equal("fr", d.To);
                Assert.Equal(0.42, reloaded.TotalSpent, 9);

                // ClearDrafts() preserves Entries and TotalSpent
                var e2 = reloaded.Add(new HistoryEntry { From = "en", To = "es", Source = "hola", Output = "hola", Cost = 0.15 });
                reloaded.ClearDrafts();
                Assert.Empty(reloaded.Drafts);
                Assert.Same(e2, Assert.Single(reloaded.Entries));
                Assert.Equal(0.57, reloaded.TotalSpent, 9);
            }

            // 2. Old database migration without Drafts table (EnsureColumns creates Drafts)
            var migDir = Path.Combine(Path.GetTempPath(), "hakata-drafts-mig-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(migDir);
            try
            {
                var plainPath = Path.Combine(migDir, "legacy.sqlite");
                using (var raw = new SqliteConnection(HistoryDbContext.ConnectionString(plainPath)))
                {
                    raw.Open();
                    using var cmd = raw.CreateCommand();
                    cmd.CommandText = """
                        CREATE TABLE "Entries" (
                            "Id" TEXT NOT NULL PRIMARY KEY,
                            "From" TEXT NOT NULL,
                            "To" TEXT NOT NULL,
                            "Source" TEXT NOT NULL,
                            "Output" TEXT NOT NULL,
                            "At" TEXT NOT NULL,
                            "Favorite" INTEGER NOT NULL,
                            "TranslitSource" TEXT NOT NULL,
                            "TranslitTarget" TEXT NOT NULL,
                            "AlternativesDescription" TEXT NOT NULL,
                            "AlternativesJson" TEXT NOT NULL,
                            "InsightsJson" TEXT NOT NULL,
                            "PromptTokens" INTEGER NOT NULL,
                            "CompletionTokens" INTEGER NOT NULL,
                            "Cost" REAL NOT NULL,
                            "InputPricePerMTok" REAL NOT NULL,
                            "OutputPricePerMTok" REAL NOT NULL,
                            "UsageEstimated" INTEGER NOT NULL,
                            "Position" INTEGER NOT NULL);
                        INSERT INTO "Entries" VALUES ('e1','en','de','old src','old out','2026-01-01 00:00:00',0,'','','','','',1,2,0.1,0,0,0,0);
                        """;
                    cmd.ExecuteNonQuery();
                }
                var key = HistoryCrypto.LoadOrCreateKey(migDir)!;
                var enc = HistoryCrypto.Encrypt(key, File.ReadAllBytes(plainPath), HistoryCrypto.HistoryAad);
                File.WriteAllBytes(Path.Combine(migDir, "history.db"), enc);
                File.Delete(plainPath);

                using (var migrated = new History(migDir))
                {
                    migrated.Load();
                    Assert.Null(migrated.RecoveryNotice);
                    Assert.Single(migrated.Entries);
                    Assert.Empty(migrated.Drafts);
                    var created = migrated.SaveDraft("after migration", "auto", "de");
                    Assert.NotNull(created);
                    Assert.Single(migrated.Drafts);
                }
                using (var reopened = new History(migDir))
                {
                    reopened.Load();
                    Assert.Single(reopened.Entries);
                    Assert.Equal("after migration", Assert.Single(reopened.Drafts).Source);
                }
            }
            finally
            {
                try { Directory.Delete(migDir, true); } catch { }
            }

            // 3. Boundaries (19, 20, 21), deduplication by Source.Trim(), editing merge, idempotency, empty removal
            using (var h = new History(Path.Combine(dir, "bounds")))
            {
                h.PersistenceDisabled = true;

                // Empty/whitespace creates nothing
                Assert.Null(h.SaveDraft("", "auto", "en"));
                Assert.Null(h.SaveDraft("   \r\n\t  ", "auto", "en"));
                Assert.Empty(h.Drafts);

                // Fill to 19, then 20, then 21 -> oldest evicted
                for (var i = 1; i <= 19; i++)
                    Assert.NotNull(h.SaveDraft($"draft-{i}", "en", "de"));
                Assert.Equal(19, h.Drafts.Count);

                Assert.NotNull(h.SaveDraft("draft-20", "en", "de"));
                Assert.Equal(History.MaxDrafts, h.Drafts.Count);
                Assert.Equal("draft-20", h.Drafts[0].Source);
                Assert.Equal("draft-1", h.Drafts[^1].Source);

                Assert.NotNull(h.SaveDraft("draft-21", "en", "de"));
                Assert.Equal(History.MaxDrafts, h.Drafts.Count);
                Assert.Equal("draft-21", h.Drafts[0].Source);
                Assert.Equal("draft-2", h.Drafts[^1].Source);
                Assert.DoesNotContain(h.Drafts, d => d.Source == "draft-1");

                // Deduplication by exact trimmed text moves existing draft to index 0 and preserves Id
                var existing = h.Drafts.Single(d => d.Source == "draft-5");
                var existingId = existing.Id;
                var deduped = h.SaveDraft("  draft-5  ", "auto", "ja");
                Assert.Same(existing, deduped);
                Assert.Equal(existingId, deduped!.Id);
                Assert.Same(existing, h.Drafts[0]);
                Assert.Equal("  draft-5  ", existing.Source);
                Assert.Equal("ja", existing.To);
                Assert.Equal(History.MaxDrafts, h.Drafts.Count);

                // Idempotent repeat at index 0 does not fire Changed
                var changedFired = 0;
                h.Changed += () => changedFired++;
                var repeat = h.SaveDraft("  draft-5  ", "auto", "ja");
                Assert.Same(existing, repeat);
                Assert.Equal(0, changedFired);

                // In-place update when editing an existing draft
                var edited = h.Drafts.Single(d => d.Source == "draft-10");
                var editedId = edited.Id;
                var updated = h.SaveDraft("draft-10 updated", "en", "fr", editing: edited);
                Assert.Same(edited, updated);
                Assert.Equal(editedId, updated!.Id);
                Assert.Same(edited, h.Drafts[0]);
                Assert.Equal("draft-10 updated", edited.Source);

                // Editing draft A to match another existing draft B collapses A into B and promotes B
                var draftA = h.Drafts.Single(d => d.Source == "draft-12");
                var draftB = h.Drafts.Single(d => d.Source == "draft-15");
                var countBefore = h.Drafts.Count;
                var merged = h.SaveDraft("draft-15", "en", "es", editing: draftA);
                Assert.Same(draftB, merged);
                Assert.Same(draftB, h.Drafts[0]);
                Assert.DoesNotContain(draftA, h.Drafts);
                Assert.Equal(countBefore - 1, h.Drafts.Count);

                // Clearing edited draft to whitespace removes it
                var cleared = h.SaveDraft("   ", "en", "es", editing: draftB);
                Assert.Null(cleared);
                Assert.DoesNotContain(draftB, h.Drafts);
                Assert.Equal(countBefore - 2, h.Drafts.Count);

                // Unicode edge cases: CRLF, emoji (including surrogate pair at preview boundary), RTL, CJK, invisible chars
                var emojiTail = new string('x', 89) + "😀"; // index 89 is high surrogate
                var unicodeCases = new[]
                {
                    "line one\r\nline two\r\n\tline three",
                    emojiTail,
                    "مرحبا بالعالم שלום עולם",
                    "日本語と中文のテスト文字列",
                    "\u200B\uFEFFvisible\u200Dtext\u200B",
                };
                foreach (var text in unicodeCases)
                {
                    var d = h.SaveDraft(text, "auto", "en");
                    Assert.NotNull(d);
                    Assert.NotEmpty(d!.Preview);
                    Assert.DoesNotContain('\r', d.Preview);
                    Assert.DoesNotContain('\n', d.Preview);
                    Assert.NotEmpty(d.RowToolTip);
                    Assert.False(char.IsHighSurrogate(d.Preview[^1]));
                    if (text == emojiTail)
                    {
                        // Must not split surrogate pair right before ellipsis
                        var beforeEllipsis = d.Preview.TrimEnd('…');
                        Assert.False(char.IsHighSurrogate(beforeEllipsis[^1]));
                    }
                }
            }

            // 4. Corrupt / unreadable store leaves Drafts empty and does not crash
            var corruptDir = Path.Combine(Path.GetTempPath(), "hakata-drafts-corrupt-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(corruptDir);
            try
            {
                var corruptPath = Path.Combine(corruptDir, "history.db");
                File.WriteAllBytes(corruptPath, Encoding.UTF8.GetBytes("not a sqlite db"));
                using var corrupt = new History(corruptDir);
                corrupt.Load();
                Assert.NotNull(corrupt.RecoveryNotice);
                Assert.Empty(corrupt.Drafts);

                // Locked / tampered encrypted store (wrong key): read-only in memory, never overwrites disk
                var tamperedDir = Path.Combine(Path.GetTempPath(), "hakata-drafts-tampered-" + Guid.NewGuid().ToString("n"));
                Directory.CreateDirectory(tamperedDir);
                try
                {
                    using (var good = new History(tamperedDir))
                    {
                        good.SaveDraft("safe draft", "en", "de");
                    }
                    var originalBytes = File.ReadAllBytes(Path.Combine(tamperedDir, "history.db"));
                    var wrongKey = RandomNumberGenerator.GetBytes(32);
                    File.WriteAllText(HistoryCrypto.KeyPath(tamperedDir), HistoryCrypto.WrapPassword(wrongKey, "pw"));

                    using var locked = new History(tamperedDir);
                    locked.Load();
                    Assert.True(locked.NeedsPassword);
                    Assert.Empty(locked.Drafts);
                    locked.SaveDraft("should not overwrite", "en", "de");
                    Assert.True(File.ReadAllBytes(Path.Combine(tamperedDir, "history.db")).SequenceEqual(originalBytes));
                }
                finally
                {
                    try { Directory.Delete(tamperedDir, true); } catch { }
                }
            }
            finally
            {
                try { Directory.Delete(corruptDir, true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void HistoryDrafts_RandomProperty10000Seeds()
    {
        var langs = new[] { "auto", "en", "de", "fr", "ja", "zh_cn", "ar", "he" };
        var pool = new[]
        {
            "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta",
            "  alpha  ", "line1\r\nline2", "日本語テスト", "مرحبا", "hello 😀 world",
            "\u200Bzero width\u200D", "   ", "",
        };

        var diskDir = Path.Combine(Path.GetTempPath(), "hakata-drafts-prop-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(diskDir);
        try
        {
            for (var seed = 0; seed < 10_000; seed++)
            {
                var rng = new Random(seed);
                var doDiskCheck = seed < 25;
                var dir = doDiskCheck ? Path.Combine(diskDir, $"s{seed}") : diskDir;
                using var h = new History(dir) { PersistenceDisabled = !doDiskCheck };

                var steps = rng.Next(6, 28);
                for (var step = 0; step < steps; step++)
                {
                    var op = rng.Next(100);
                    if (op < 55)
                    {
                        var text = rng.Next(3) == 0 ? $"u-{rng.Next(40)}" : pool[rng.Next(pool.Length)];
                        var from = langs[rng.Next(langs.Length)];
                        var to = langs[1 + rng.Next(langs.Length - 1)];
                        HistoryDraft? editing = h.Drafts.Count > 0 && rng.Next(2) == 0
                            ? h.Drafts[rng.Next(h.Drafts.Count)]
                            : null;
                        HistoryDraft? preserve = h.Drafts.Count > 0 && rng.Next(2) == 0
                            ? h.Drafts[rng.Next(h.Drafts.Count)]
                            : null;
                        HistoryDraft? preserveAlso = h.Drafts.Count > 0 && rng.Next(2) == 0
                            ? h.Drafts[rng.Next(h.Drafts.Count)]
                            : null;
                        string? lineage = h.Entries.Count > 0 && rng.Next(2) == 0
                            ? h.Entries[rng.Next(h.Entries.Count)].Id
                            : null;
                        var prevCount = h.Drafts.Count;
                        var result = h.SaveDraft(text, from, to, lineage, editing, preserve, preserveAlso);
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            Assert.Null(result);
                            if (editing is not null)
                                Assert.DoesNotContain(editing, h.Drafts);
                        }
                        else
                        {
                            Assert.NotNull(result);
                            Assert.Same(result, h.Drafts[0]);
                            Assert.Equal(text, result!.Source);
                            Assert.True(h.Drafts.Count <= Math.Min(History.MaxDrafts, prevCount + 1));
                            if (preserve is not null && !ReferenceEquals(preserve, editing))
                                Assert.Contains(preserve, h.Drafts);
                            if (preserveAlso is not null && !ReferenceEquals(preserveAlso, editing))
                                Assert.Contains(preserveAlso, h.Drafts);
                        }
                    }
                    else if (op < 70)
                    {
                        HistoryDraft? victim = h.Drafts.Count > 0 ? h.Drafts[rng.Next(h.Drafts.Count)] : null;
                        var existed = victim is not null && h.ContainsDraft(victim);
                        var removed = h.RemoveDraft(victim);
                        Assert.Equal(existed, removed);
                        if (victim is not null)
                            Assert.DoesNotContain(victim, h.Drafts);
                    }
                    else if (op < 80)
                    {
                        var entriesBefore = h.SnapshotEntries();
                        var spentBefore = h.TotalSpent;
                        h.ClearDrafts();
                        Assert.Empty(h.Drafts);
                        Assert.Equal(entriesBefore.Length, h.Entries.Count);
                        Assert.Equal(spentBefore, h.TotalSpent, 9);
                    }
                    else if (op < 92)
                    {
                        var draftsBefore = h.SnapshotDrafts();
                        h.Add(new HistoryEntry
                        {
                            From = "en",
                            To = "de",
                            Source = $"entry-{rng.Next(10)}",
                            Output = $"out-{rng.Next(10)}",
                            Cost = 0.01,
                        });
                        Assert.Equal(draftsBefore.Length, h.Drafts.Count);
                    }
                    else
                    {
                        var draftsBefore = h.SnapshotDrafts().Select(d => (d.Id, d.Source, d.From, d.To, d.LineageEntryId)).ToArray();
                        var spentBefore = h.TotalSpent;
                        h.Clear();
                        Assert.Empty(h.Entries);
                        Assert.Equal(spentBefore, h.TotalSpent, 9);
                        Assert.Equal(draftsBefore, h.SnapshotDrafts().Select(d => (d.Id, d.Source, d.From, d.To, d.LineageEntryId)).ToArray());
                    }

                    // Core invariants after every single step
                    Assert.True(h.Drafts.Count <= History.MaxDrafts, $"seed={seed} step={step}: count {h.Drafts.Count} exceeded cap");
                    var trimmedSet = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var d in h.Drafts)
                    {
                        var t = d.Source.Trim();
                        Assert.True(t.Length > 0, $"seed={seed} step={step}: blank draft stored");
                        Assert.True(trimmedSet.Add(t), $"seed={seed} step={step}: duplicate trimmed draft '{t}'");
                    }
                }

                if (doDiskCheck && File.Exists(Path.Combine(dir, "history.db")))
                {
                    var expected = h.SnapshotDrafts().Select(d => (d.Id, d.Source, d.From, d.To, d.LineageEntryId)).ToArray();
                    using var reloaded = new History(dir);
                    reloaded.Load();
                    Assert.Null(reloaded.RecoveryNotice);
                    var actual = reloaded.SnapshotDrafts().Select(d => (d.Id, d.Source, d.From, d.To, d.LineageEntryId)).ToArray();
                    Assert.Equal(expected, actual);
                }
            }
        }
        finally
        {
            try { Directory.Delete(diskDir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void HistoryDrafts_SidebarUiSearchCollapseClearAndNarrowLayout()
    {
        using var services = AppServices.Create();
        var window = services.GetRequiredService<MainWindow>();
        var history = services.GetRequiredService<History>();
        history.Clear();
        history.ClearDrafts();

        var entry = history.Add(new HistoryEntry
        {
            From = "en",
            To = "de",
            Source = "Archived sentence in history",
            Output = "Archivierter Satz im Verlauf",
            OriginalOutput = "Archivierter Satz im Verlauf",
            Favorite = true,
        });
        window.ViewModel.History.Refresh();

        window.Width = 980;
        window.Height = 680;
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        try
        {
            var sidebar = window.FindControl<HistorySidebar>("SidebarView")!;
            var draftsSection = sidebar.FindControl<Border>("DraftsSection")!;
            var draftsList = sidebar.FindControl<ListBox>("DraftsList")!;
            var draftsHeaderBtn = sidebar.FindControl<Button>("DraftsHeaderButton")!;
            var clearDraftsBtn = sidebar.FindControl<IconButton>("ClearDraftsButton")!;
            var newBtn = sidebar.FindControl<IconButton>("NewTranslationButton")!;

            // 1. Hidden when 0 drafts
            Assert.False(window.ViewModel.History.ShowDraftsSection);
            Assert.False(draftsSection.IsVisible);

            // 2. Typing text and clicking sidebar '+' creates draft and clears workspace
            window.ViewModel.InputText = "Draft alpha note";
            newBtn.Command!.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Equal("", window.ViewModel.InputText);
            Assert.True(window.ViewModel.History.ShowDraftsSection);
            Assert.True(draftsSection.IsVisible);
            Assert.Single(window.ViewModel.History.DraftRows);
            Assert.Contains("1", window.ViewModel.History.DraftsHeaderLabel);

            // Add a second draft
            window.ViewModel.InputText = "Draft beta unique keyword";
            newBtn.Command.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, window.ViewModel.History.DraftRows.Count);

            // 3. Collapsing and expanding Drafts section
            draftsHeaderBtn.Command!.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(window.ViewModel.History.IsDraftsExpanded);
            Assert.False(draftsList.IsVisible);

            draftsHeaderBtn.Command.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(window.ViewModel.History.IsDraftsExpanded);
            Assert.True(draftsList.IsVisible);

            // 4. Hidden on Favorites tab
            window.ViewModel.History.ShowFavoritesCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(window.ViewModel.History.ShowDraftsSection);
            Assert.False(draftsSection.IsVisible);

            window.ViewModel.History.ShowAllCommand.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(window.ViewModel.History.ShowDraftsSection);

            // 5. Search filters drafts and suppresses IsEmpty when only a draft matches
            window.ViewModel.History.SearchText = "unique keyword";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.ViewModel.History.Rows);
            Assert.Single(window.ViewModel.History.DraftRows);
            Assert.False(window.ViewModel.History.IsEmpty);
            Assert.Contains("1/2", window.ViewModel.History.DraftsHeaderLabel);

            window.ViewModel.History.SearchText = "no-such-match-anywhere";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.ViewModel.History.DraftRows);
            Assert.True(window.ViewModel.History.IsEmpty);

            window.ViewModel.History.SearchText = "";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, window.ViewModel.History.DraftRows.Count);

            // 6. Real mouse pointer events:
            // (a) Right-click unselected draft while history row is selected: selects draft without overwriting workspace
            //     and clears history selection (no dual selection in sidebar).
            var historyList = sidebar.FindControl<ListBox>("HistoryList")!;
            var historyRow = Assert.Single(window.ViewModel.History.Rows);
            historyList.SelectedItem = historyRow;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Same(historyRow, window.ViewModel.History.SelectedRow);

            window.ViewModel.InputText = "live typing must stay";
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var betaDraft = window.ViewModel.History.DraftRows[0];
            var betaItem = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(draftsList)
                .OfType<ListBoxItem>()
                .First(i => ReferenceEquals(i.DataContext, betaDraft));
            var betaPt = betaItem.TranslatePoint(new Point(20, betaItem.Bounds.Height / 2), window)!.Value;

            window.MouseDown(betaPt, MouseButton.Right, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(betaPt, MouseButton.Right, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            sidebar.CloseContextMenu();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.Same(betaDraft, window.ViewModel.History.SelectedDraft);
            Assert.Null(window.ViewModel.History.SelectedRow);
            Assert.Null(window.ViewModel.History.SelectedEntry);
            Assert.Equal("live typing must stay", window.ViewModel.InputText);

            // (b) Real mouse click on per-row '×' delete button of an UNSELECTED draft deletes it
            //     WITHOUT restoring it or overwriting live workspace text.
            var alphaDraft = window.ViewModel.History.DraftRows[1];
            var alphaDeleteBtn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(draftsList)
                .OfType<IconButton>()
                .First(b => ReferenceEquals(b.CommandParameter, alphaDraft));
            var alphaDeletePt = alphaDeleteBtn.TranslatePoint(
                new Point(alphaDeleteBtn.Bounds.Width / 2, alphaDeleteBtn.Bounds.Height / 2), window)!.Value;
            window.MouseDown(alphaDeletePt, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(alphaDeletePt, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain(alphaDraft, window.ViewModel.History.DraftRows);
            Assert.Equal("live typing must stay", window.ViewModel.InputText);
            Assert.Single(window.ViewModel.History.DraftRows);

            // Re-add alphaDraft so subsequent steps have 2 drafts
            history.SaveDraft("Draft alpha note", "en", "de");
            window.ViewModel.History.Refresh();
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            // (c) Real left re-click on already-selected betaDraft restores it and saves live typing as a draft.
            window.ViewModel.History.SelectDraftWithoutRestore(betaDraft);
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            betaItem = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(draftsList)
                .OfType<ListBoxItem>()
                .First(i => ReferenceEquals(i.DataContext, betaDraft));
            betaPt = betaItem.TranslatePoint(new Point(20, betaItem.Bounds.Height / 2), window)!.Value;
            window.MouseDown(betaPt, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.MouseUp(betaPt, MouseButton.Left, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("Draft beta unique keyword", window.ViewModel.InputText);
            Assert.Same(betaDraft, window.ViewModel.History.CurrentDraft);
            Assert.Equal(3, window.ViewModel.History.DraftRows.Count); // "live typing must stay" saved as draft

            // (d) Right-clicking a history row while betaDraft is active, then left-clicking betaDraft again,
            //     clears history selection so both lists are never highlighted simultaneously.
            window.ViewModel.History.SelectWithoutRestore(historyRow);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Same(historyRow, window.ViewModel.History.SelectedRow);
            Assert.Null(window.ViewModel.History.SelectedDraft);

            window.ViewModel.History.SelectedDraft = betaDraft;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Same(betaDraft, window.ViewModel.History.SelectedDraft);
            Assert.Null(window.ViewModel.History.SelectedRow);
            Assert.Null(window.ViewModel.History.SelectedEntry);

            // 7. Per-row delete removes one draft; deleting active draft leaves editor text intact
            window.ViewModel.History.DeleteDraftCommand.Execute(betaDraft);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, window.ViewModel.History.DraftRows.Count);
            Assert.Equal("Draft beta unique keyword", window.ViewModel.InputText);
            Assert.Null(window.ViewModel.History.CurrentDraft);

            // 8. Two-click armed ClearDrafts + visible armed border + Esc disarm + second click confirms
            clearDraftsBtn.Command!.Execute(null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(window.ViewModel.History.ClearDraftsArmed);
            Assert.True(clearDraftsBtn.BorderThickness.Left > 0, "Armed quiet ClearDraftsButton must display a danger border");
            Assert.Equal(2, window.ViewModel.History.DraftRows.Count);

            sidebar.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = sidebar });
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(window.ViewModel.History.ClearDraftsArmed);
            Assert.Equal(2, window.ViewModel.History.DraftRows.Count);

            clearDraftsBtn.Command.Execute(null); // arm
            clearDraftsBtn.Command.Execute(null); // confirm
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.ViewModel.History.DraftRows);
            Assert.False(window.ViewModel.History.ShowDraftsSection);
            Assert.Same(entry, Assert.Single(history.Entries)); // History untouched

            // 9. Narrow sidebar (210px) with many drafts respects MaxHeight and header uses a truncating Grid
            for (var i = 0; i < 10; i++)
                history.SaveDraft($"Narrow layout draft number {i} with a longer preview line", "en", "de");
            window.ViewModel.History.Refresh();
            window.ViewModel.Chrome.SidebarWidth = 210;
            window.UpdateLayout();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(draftsList.Bounds.Height <= 160, $"Expected drafts list capped at MaxHeight, got {draftsList.Bounds.Height}");
            Assert.True(sidebar.Bounds.Width <= 215, $"Expected narrow sidebar, got {sidebar.Bounds.Width}");
            var headerGrid = Assert.IsType<Grid>(draftsHeaderBtn.Content);
            var headerLabel = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(headerGrid).OfType<TextBlock>().Single();
            Assert.True(headerLabel.Bounds.Width <= draftsHeaderBtn.Bounds.Width,
                $"Header label width {headerLabel.Bounds.Width} exceeded button width {draftsHeaderBtn.Bounds.Width}");

            // Check narrow layout under longer localized header label ("Черновики (10/10)")
            var prevLang = Loc.Instance.CurrentCode;
            try
            {
                Loc.Instance.Apply("ru");
                window.ViewModel.History.SearchText = "Narrow layout";
                window.UpdateLayout();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(headerLabel.Bounds.Width <= headerGrid.Bounds.Width + 0.5,
                    $"Russian header label width {headerLabel.Bounds.Width} exceeded grid width {headerGrid.Bounds.Width}");
                Assert.True(draftsHeaderBtn.Bounds.Right <= clearDraftsBtn.Bounds.Left + 1.0,
                    $"Header button right {draftsHeaderBtn.Bounds.Right} overlapped clear button left {clearDraftsBtn.Bounds.Left}");
                Assert.True(clearDraftsBtn.Bounds.Right <= sidebar.Bounds.Width,
                    $"Clear drafts button right {clearDraftsBtn.Bounds.Right} overflowed sidebar width {sidebar.Bounds.Width}");
            }
            finally
            {
                window.ViewModel.History.SearchText = "";
                Loc.Instance.Apply(prevLang);
            }
        }
        finally
        {
            window.ForceClose();
        }
    }

    [Fact]
    public void HistoryDraft_CachedRouteDoesNotAffectRecordEqualityOrHashCode()
    {
        var stamp = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        var d1 = new HistoryDraft { Id = "same-id", From = "en", To = "de", Source = "hello", LineageEntryId = "e1", At = stamp };
        var d2 = new HistoryDraft { Id = "same-id", From = "en", To = "de", Source = "hello", LineageEntryId = "e1", At = stamp };

        var hashBefore = d1.GetHashCode();
        Assert.Equal(d1, d2);

        var route = d1.CachedRoute;
        Assert.Contains("English", route, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(hashBefore, d1.GetHashCode());
        Assert.Equal(d1, d2);

        d1.To = "fr";
        Assert.NotEqual(route, d1.CachedRoute);
        Assert.Contains("French", d1.CachedRoute, StringComparison.OrdinalIgnoreCase);

        d1.From = "es";
        Assert.Contains("Spanish", d1.CachedRoute, StringComparison.OrdinalIgnoreCase);
        d1.RaiseLocalizationChanged();
        Assert.Equal(d1.Route, d1.CachedRoute);
    }

    [Fact]
    public void HistoryViewModel_ArmingDestructiveActionsMutuallyDisarmsOthers()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hakata-mutual-disarm-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { PersistenceDisabled = true, SourceLang = "en", TargetLang = "de" };
            using var history = new History(dir);
            var entry = history.Add(new HistoryEntry { From = "en", To = "de", Source = "hello", Output = "hallo" });
            history.SaveDraft("pending draft", "en", "de");

            using var coord = new TranslationCoordinator(new AuditTranslationProvider(), settings, history);
            using var vm = new TranslateViewModel(new SettingsService(settings), history, coord,
                new AuditSpeechProvider(), new StubCatalog(), new FakeRecorder(), new FakePlayer());
            vm.History.Refresh();
            vm.History.SelectWithoutRestore(vm.History.Rows[0]);

            // Clear -> ClearDrafts disarms Clear
            vm.History.ClearCommand.Execute(null);
            Assert.True(vm.History.ClearArmed);
            Assert.False(vm.History.DeleteArmed);
            Assert.False(vm.History.ClearDraftsArmed);

            vm.History.ClearDraftsCommand.Execute(null);
            Assert.False(vm.History.ClearArmed);
            Assert.False(vm.History.DeleteArmed);
            Assert.True(vm.History.ClearDraftsArmed);
            Assert.Equal(Loc.T("VM_History_ClearDraftsConfirmStatus"), vm.Status);

            // ClearDrafts -> DeleteSelected disarms ClearDrafts
            vm.History.DeleteSelectedCommand.Execute(null);
            Assert.False(vm.History.ClearArmed);
            Assert.True(vm.History.DeleteArmed);
            Assert.False(vm.History.ClearDraftsArmed);
            Assert.Equal(Loc.T("VM_History_DeleteConfirmOne"), vm.Status);

            // DeleteSelected -> Clear disarms DeleteSelected
            vm.History.ClearCommand.Execute(null);
            Assert.True(vm.History.ClearArmed);
            Assert.False(vm.History.DeleteArmed);
            Assert.False(vm.History.ClearDraftsArmed);
            Assert.Equal(Loc.T("VM_History_ClearConfirmStatus"), vm.Status);

            // Disarm clears the confirmation prompt from Status
            vm.History.Disarm();
            Assert.False(vm.History.ClearArmed);
            Assert.Equal("", vm.Status);
            Assert.Single(history.Entries);
            Assert.Single(history.Drafts);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---- end to end against a local mock endpoint ------------------------
}
