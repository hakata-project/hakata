using System;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hakata.Models;

namespace Hakata.Infrastructure;

/// <summary>File permissions and quarantine moves for the private files this app keeps beside settings.json.</summary>
internal static class StoreFile
{
    /// <summary>
    /// Owner-only file mode (0600) off Windows, for stores this app creates beside settings.json: the history database, the sound cache and the logs carry private content too.
    /// </summary>
    internal static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception) { /* a mode that cannot be narrowed is not worth failing the caller */ }
    }

    /// <summary>
    /// Narrows an app-owned directory to owner-only (0700) off Windows when any wider bit is set.
    /// The user's own HAKATA_HOME root keeps its mode; directories the app creates under
    /// it (profiles/, a profile dir) are still narrowed. No-op on Windows.
    /// </summary>
    internal static void RestrictDir(string dir)
    {
        if (OperatingSystem.IsWindows()) return;
        // the user's own HAKATA_HOME root keeps its mode; directories the app creates under
        // it (profiles/, a profile dir) are still narrowed
        if (Environment.GetEnvironmentVariable(AppSettings.HomeEnvVar) is { Length: > 0 } home
            && Profiles.SameDir(dir, home)) return;
        try
        {
            var current = File.GetUnixFileMode(dir);
            var wanted = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if ((current & ~wanted) != 0) File.SetUnixFileMode(dir, wanted);
        }
        catch (Exception) { /* a mode that cannot be narrowed is not worth failing the caller */ }
    }

    internal static void EnsurePrivateDir(string dir)
    {
        Directory.CreateDirectory(dir);
        RestrictDir(dir);
    }

    /// <summary>True when an existing directory is not writable by the running user off Windows -
    /// the victim-observable half of "owned by someone else": a foreign-owned data root at
    /// 0700/0755 passes the mode-bits check yet fails this probe, because the kernel grants
    /// write only to the owner. A root the process cannot write is never a trusted root for
    /// settings/history. False on Windows and for a directory that does not exist yet (the app
    /// creates it as its own). Probed by creating and deleting one file - no libc call needed.</summary>
    internal static bool DirNotWritableByCurrentUser(string dir)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(dir)) return false;
        if (IsSymlinkOrHasSymlinkParent(dir)) return true;
        var probe = Path.Combine(dir, $".hakata-write-probe-{Guid.NewGuid():n}");
        try
        {
            using (var fs = new FileStream(probe, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
            }
            File.Delete(probe);
            return false;
        }
        catch (Exception)
        {
            try { if (File.Exists(probe) && !IsSymlink(probe)) File.Delete(probe); } catch (Exception) { /* best effort */ }
            return true;
        }
    }

    internal static bool IsSymlink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
                return info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.Exists)
                return dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0;
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool IsSymlinkOrHasSymlinkParent(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (IsSymlink(full)) return true;
            var dir = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(dir))
            {
                if (OperatingSystem.IsMacOS() && (dir == "/var" || dir == "/tmp"))
                {
                    dir = Path.GetDirectoryName(dir);
                    continue;
                }
                if (IsSymlink(dir)) return true;
                var parent = Path.GetDirectoryName(dir);
                if (string.Equals(parent, dir, StringComparison.Ordinal)) break;
                dir = parent;
            }
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Upper bound for one store-file read (history.db, settings.json, a key file, a cache clip,
    /// an imported preset). The history holds at most 200 entries and cache clips are capped at
    /// write time, so 64 MB is generous for every store this app writes; a bigger file is not one
    /// of ours and must never size a buffer.
    /// </summary>
    internal const long MaxStoreBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Opens a store file for reading only when its size is within the cap: the length is checked
    /// on the open handle before anything is allocated, so an oversized file is refused without
    /// being read (a later swap of the file cannot enlarge the allocation either, because the
    /// buffer is sized from this handle's length). Throws <see cref="InvalidDataException"/> when
    /// the file is over <paramref name="max"/>.
    /// </summary>
    internal static FileStream OpenReadCapped(string path, long max, bool rejectSymlinks = false, bool allowReadWriteShare = false)
    {
        if (rejectSymlinks && IsSymlinkOrHasSymlinkParent(path))
            throw new IOException($"Refusing to open symbolic link: {Path.GetFileName(path)}");
        var share = allowReadWriteShare ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, share, 4096, FileOptions.None);
        try
        {
            if (rejectSymlinks && IsSymlinkOrHasSymlinkParent(path))
                throw new IOException($"Refusing to open symbolic link: {Path.GetFileName(path)}");
            if (fs.Length > max || fs.Length > int.MaxValue)
                throw new InvalidDataException($"{Path.GetFileName(path)} is {fs.Length} bytes, over the {max}-byte cap");
            return fs;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>Reads a whole store file, refusing an over-cap file before allocating (see <see cref="OpenReadCapped"/>).</summary>
    internal static byte[] ReadAllBytesCapped(string path, long max)
    {
        using var fs = OpenReadCapped(path, max);
        // one length capture: a file grown between the open-time check and the allocation (a local
        // writer can swap the file inside that window) is refused here instead of sizing the buffer
        var len = fs.Length;
        if (len > max || len > int.MaxValue)
            throw new InvalidDataException($"{Path.GetFileName(path)} is {len} bytes, over the {max}-byte cap");
        var bytes = new byte[(int)len];
        fs.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Reads a whole text store file, refusing an over-cap file before allocating (see
    /// <see cref="OpenReadCapped"/>). The capped bytes are decoded in memory, so a file grown after
    /// the open-time check still cannot grow the decoded string past the cap.</summary>
    internal static string ReadAllTextCapped(string path, long max)
    {
        var bytes = ReadAllBytesCapped(path, max);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Async twin of <see cref="ReadAllTextCapped"/> for a path; the cap is also enforced
    /// while reading (see <see cref="ReadAllTextCappedAsync(Stream, long)"/>), so a file grown after
    /// the open-time check cannot grow the result past the cap.</summary>
    internal static async Task<string> ReadAllTextCappedAsync(string path, long max, bool rejectSymlinks = false, bool allowReadWriteShare = false)
    {
        using var fs = OpenReadCapped(path, max, rejectSymlinks, allowReadWriteShare);
        return await ReadAllTextCappedAsync(fs, max);
    }

    /// <summary>
    /// Reads text from an already-open stream under the byte cap. The stream may not be seekable, so
    /// its length cannot be checked up front - the byte cap is enforced while reading instead, so a
    /// huge stream still never drives an allocation past it.
    /// </summary>
    internal static async Task<string> ReadAllTextCappedAsync(Stream stream, long max)
    {
        if (max < 0)
            throw new InvalidDataException($"store text is over the {max}-byte cap");
        using var capped = new ByteCappedStream(stream, max);
        using var reader = new StreamReader(capped, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    sealed class ByteCappedStream(Stream inner, long maxBytes) : Stream
    {
        long totalRead;

        void RecordRead(int count)
        {
            if (count <= 0) return;
            totalRead += count;
            if (totalRead > maxBytes)
                throw new InvalidDataException($"store text is over the {maxBytes}-byte cap");
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            RecordRead(n);
            return n;
        }
        public override int Read(Span<byte> buffer)
        {
            var n = inner.Read(buffer);
            RecordRead(n);
            return n;
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            RecordRead(n);
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            RecordRead(n);
            return n;
        }
        public override int ReadByte()
        {
            var b = inner.ReadByte();
            if (b >= 0) RecordRead(1);
            return b;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Opens a file with 0600 mode set on the handle before any bytes land (off Windows),
    /// so the file is never readable by anyone else even in the window before a later RestrictFile.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    static FileStream OpenRestrictedUnix(string path, FileMode mode)
    {
        if (IsSymlinkOrHasSymlinkParent(path))
            throw new IOException($"Refusing to follow symbolic link when writing {Path.GetFileName(path)}");
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(path, new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            // someone may be reading the log: an exclusive lock would fail then, and the entry would be lost
            Share = mode == FileMode.Append ? FileShare.Read : FileShare.None,
            UnixCreateMode = Mode, // applies at creation; the handle call below covers an existing file
        });
        try
        {
            if (IsSymlinkOrHasSymlinkParent(path))
                throw new IOException($"Refusing to follow symbolic link when writing {Path.GetFileName(path)}");
            try { File.SetUnixFileMode(file.SafeFileHandle, Mode); } // set before the bytes land
            catch (Exception) { /* non-POSIX filesystems (FAT32/exFAT/SMB/FUSE) reject fchmod; keep writing without leaking the handle */ }
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes bytes with the 0600 mode set on the handle before the first byte lands (off Windows),
    /// so the file is never readable by anyone else even in the window before a later RestrictFile.
    /// </summary>
    internal static void WriteRestrictedBytes(string path, byte[] bytes)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(path, bytes);
            return;
        }
        using var file = OpenRestrictedUnix(path, FileMode.Create);
        file.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Writes text with the 0600 mode set on the handle before the first byte lands (off Windows).
    /// </summary>
    internal static void WriteRestrictedText(string path, string contents)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, contents);
            return;
        }
        using var file = OpenRestrictedUnix(path, FileMode.Create);
        using var writer = new StreamWriter(file);
        writer.Write(contents);
    }

    /// <summary>Appends text with the 0600 mode set on the handle before the first byte lands (off Windows),
    /// so a log carrying stack traces or URLs is never readable by anyone else; an existing wider file is
    /// narrowed the same way. On Windows a plain append. Callers keep their own try/catch: a log that cannot
    /// be written must not throw.</summary>
    internal static void AppendRestricted(string path, string text)
    {
        // half of an emoji becomes U+FFFD here, while File.AppendAllText would throw and lose the entry
        var bytes = Encoding.UTF8.GetBytes(text);
        if (OperatingSystem.IsWindows())
        {
            File.AppendAllBytes(path, bytes);
            return;
        }
        using var file = OpenRestrictedUnix(path, FileMode.Append);
        file.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Replaces <paramref name="path"/> atomically: <paramref name="writeTmp"/> writes a unique temp file
    /// beside it (Guid-named, so concurrent writers cannot race on one fixed temp), the temp is renamed
    /// over the target, and on any failure the temp is deleted quietly and the exception rethrown.
    /// </summary>
    internal static void WriteAtomic(string path, Action<string> writeTmp)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            writeTmp(tmp);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception)
        {
            DeleteQuietly(tmp);
            throw;
        }
    }

    internal static void WriteAtomicRestrictedBytes(string path, byte[] bytes)
    {
        WriteAtomic(path, tmp => WriteRestrictedBytes(tmp, bytes));
        RestrictFile(path);
    }

    internal static void WriteAtomicRestrictedText(string path, string contents)
    {
        WriteAtomic(path, tmp => WriteRestrictedText(tmp, contents));
        RestrictFile(path);
    }

    /// <summary>Deletes each path, ignoring every failure - cleanup must never mask the real error.</summary>
    internal static void DeleteQuietly(params string[] paths)
    {
        foreach (var path in paths)
        {
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    /// <summary>An exclusive lock file (app.lock): FileShare.None, created 0600 off Windows
    /// before the handle is handed out; an existing wider file is narrowed after open.</summary>
    internal static FileStream OpenLockFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // the lock names private data, like the stores beside it
        var file = new FileStream(path, options);
        RestrictFile(path); // OpenOrCreate keeps an existing wider lock file's mode
        return file;
    }

    /// <summary>Moves a file aside under the first free name (name, name-2, …); null when even that fails.</summary>
    internal static string? MoveAside(string path, string suffix)
    {
        try
        {
            for (var i = 0; ; i++)
            {
                var candidate = i == 0 ? path + suffix : $"{path}{suffix}-{i + 1}";
                if (File.Exists(candidate)) continue;
                File.Move(path, candidate, overwrite: false);
                // a moved-aside plaintext store keeps its 0644 mode otherwise - the copy is private history
                RestrictFile(candidate);
                return Path.GetFileName(candidate);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }
}
