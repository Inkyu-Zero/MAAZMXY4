using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MFAAvalonia.Services;

// History is requested explicitly. Neither the log watcher nor the 64 MiB
// budget enters these directories. Screenshots and tables are read-only.
public sealed partial class LogCleanup
{
    public sealed record DiskUsage(long Rounds, long Management, long Images, long Strategy, int Skipped);
    internal sealed record HistoryEntry(Entry File, byte[] Digest);
    public sealed class HistoryPlan
    {
        internal LogCleanup Owner { get; }
        internal IReadOnlyList<HistoryEntry> Entries { get; }
        public int Files => Entries.Count;
        public long Bytes { get; }
        public int RetainDays { get; }
        public int Skipped { get; }
        internal HistoryPlan(LogCleanup owner, List<HistoryEntry> files, long bytes, int days, int skipped)
        { Owner = owner; Entries = files.AsReadOnly(); Bytes = bytes; RetainDays = days; Skipped = skipped; }
    }

    public DiskUsage MeasureStorage(CancellationToken token = default)
    {
        RequireSupported();
        int skipped = 0;
        long Measure(string folder, Func<string, bool> accept, bool descend = false)
        {
            long bytes = 0;
            var pending = new Stack<string>();
            if (Directory.Exists(folder)) pending.Push(folder);
            while (pending.TryPop(out var parent))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    RequireOrdinaryDirectories(parent);
                    foreach (var file in new DirectoryInfo(parent).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if (file is DirectoryInfo sub && descend && !ProtectedDirectories.Contains(sub.Name))
                            pending.Push(sub.FullName);
                        else if (file is System.IO.FileInfo info && accept(file.Name)) bytes += info.Length;
                    }
                }
                catch (Exception error) when (IsFileError(error)) { skipped++; }
            }
            return bytes;
        }
        bool IsImage(string file) => Path.GetExtension(file).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp";
        bool IsState(string file) => file.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        var rounds = Measure(_stateRoots[0], IsState);
        var management = Measure(_stateRoots[1], IsState);
        var images = Measure(Path.Combine(_logRoots[0], "screencap"), IsImage, true)
                     + Measure(Path.Combine(_logRoots[0], "on_error"), IsImage, true);
        var cache = Measure(Path.Combine(_logRoots[0], "exact_cache"), f => f.EndsWith(".pk.gz", StringComparison.OrdinalIgnoreCase));
        return new(rounds, management, images, cache, skipped);
    }

    public HistoryPlan InspectHistory(int retainDays, CancellationToken token = default)
    {
        RequireSupported();
        if (retainDays is not (7 or 30 or 90)) throw new ArgumentOutOfRangeException(nameof(retainDays));
        var cutoff = DateTime.UtcNow.AddDays(-retainDays);
        var entries = new List<HistoryEntry>();
        int skipped = 0;
        long bytes = 0;
        foreach (var folder in _stateRoots)
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                RequireOrdinaryDirectories(folder);
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.json"))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "D", out _)
                            || (file.Attributes & FileAttributes.ReparsePoint) != 0
                            || file.LastWriteTimeUtc >= cutoff || file.Length is <= 0 or > 65536) continue;
                        using var handle = Open(file.FullName, delete: false, read: true);
                        var identity = Identify(handle, file.FullName);
                        if (identity.Written >= cutoff.ToFileTimeUtc() || identity.Bytes is <= 0 or > 65536) continue;
                        var raw = ReadStatus(handle, (int)identity.Bytes);
                        if (!IsTerminal(raw, Path.GetFileNameWithoutExtension(file.Name), folder == _stateRoots[0], cutoff)) continue;
                        entries.Add(new(new(file.FullName, identity), SHA256.HashData(raw)));
                        bytes += identity.Bytes;
                    }
                    catch (Exception error) when (IsFileError(error) || error is JsonException) { skipped++; }
                }
            }
            catch (Exception error) when (IsFileError(error)) { skipped++; }
        }
        return new(this, entries, bytes, retainDays, skipped);
    }

    private static byte[] ReadStatus(SafeFileHandle handle, int size)
    {
        var bytes = new byte[size];
        if (RandomAccess.Read(handle, bytes, 0) != size) throw new IOException("状态文件正在变化。");
        return bytes;
    }

    private static bool IsTerminal(byte[] bytes, string run, bool round, DateTime cutoff)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        var value = document.RootElement;
        bool Text(string key, out string? result)
        {
            result = null;
            if (!value.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String) return false;
            result = field.GetString();
            return true;
        }
        bool Number(string key, out long result)
        {
            result = 0;
            return value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out result);
        }
        if (value.ValueKind != JsonValueKind.Object || !Number("version", out var version) || version != 1
            || !Text("run_id", out var id) || run != id || !Text("instance_id", out _) || !Text("status", out var status))
            return false;
        if (round)
            return status is "success" or "fatal" or "cancelled"
                   && value.TryGetProperty("updated_at", out var stamp) && stamp.ValueKind == JsonValueKind.Number
                   && stamp.TryGetDouble(out var updated) && updated > 0 && updated < new DateTimeOffset(cutoff).ToUnixTimeSeconds();
        return Text("task_id", out var task) && !string.IsNullOrWhiteSpace(task)
               && Number("completed", out var completed) && completed >= 0 && Number("total", out var total)
               && ((status == "stopped" && (total == -1 || total > completed))
                   || (status == "confirmed" && total > 0 && completed == total));
    }

    public Result ClearHistory(HistoryPlan plan, CancellationToken token = default)
    {
        RequireSupported();
        if (!ReferenceEquals(plan.Owner, this)) throw new ArgumentException("历史清理范围已改变，请重新统计。");
        if (!Monitor.TryEnter(_operation)) throw new InvalidOperationException("已有清理正在进行。");
        try
        {
            int deleted = 0, skipped = 0;
            long bytes = 0;
            foreach (var candidate in plan.Entries)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    var file = candidate.File;
                    var folder = Path.GetDirectoryName(file.Path)!;
                    if (Array.IndexOf(_stateRoots, folder) < 0 || file.Identity.Bytes is <= 0 or > 65536)
                    { skipped++; continue; }
                    RequireOrdinaryDirectories(folder);
                    using var handle = Open(file.Path, delete: true, read: true);
                    if (Identify(handle, file.Path) != file.Identity ||
                        !SHA256.HashData(ReadStatus(handle, (int)file.Identity.Bytes)).AsSpan().SequenceEqual(candidate.Digest)
                        || token.IsCancellationRequested) { skipped++; continue; }
                    DeleteByHandle(handle);
                    bytes += file.Identity.Bytes;
                    deleted++;
                }
                catch (Exception error) when (IsFileError(error)) { skipped++; }
            }
            return new(deleted, bytes, skipped, token.IsCancellationRequested);
        }
        finally { Monitor.Exit(_operation); }
    }
}
