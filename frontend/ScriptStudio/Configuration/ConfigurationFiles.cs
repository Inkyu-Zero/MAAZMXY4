using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.Converters;
using MFAAvalonia.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MFAAvalonia.Configuration;

internal static class ConfigurationFiles
{
    internal static byte[]? ReadExisting(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
    }

    internal static Dictionary<string, object> Parse(byte[]? bytes)
    {
        if (bytes == null) return new();
        using var stream = new MemoryStream(bytes, writable: false);
        using var text = new StreamReader(stream, new UTF8Encoding(false, true), true);
        using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
        var json = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        while (reader.Read())
            if (reader.TokenType != JsonToken.Comment) throw new JsonReaderException("Unexpected trailing content");
        return json.ToObject<Dictionary<string, object>>() ?? throw new JsonReaderException("Invalid instance");
    }

    internal static byte[]? Revision(byte[]? content) => content == null ? null : SHA256.HashData(content);
    internal static bool Same(byte[]? a, byte[]? b) => a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);
    internal static bool BadFormat(Exception error) => error is JsonException or InvalidDataException or DecoderFallbackException;
    internal static bool StorageFailure(Exception error) => BadFormat(error)
        || error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException;

    internal static JsonSerializer Serializer() => JsonSerializer.Create(new JsonSerializerSettings
    {
        NullValueHandling = NullValueHandling.Ignore,
        DefaultValueHandling = DefaultValueHandling.Ignore,
        Converters = { new MaaInterfaceSelectAdvancedConverter(false), new MaaInterfaceSelectOptionConverter(false) }
    });

    // Materialize deferred LINQ queries once and detach task objects from the mutable UI.
    internal static object Freeze(object? value, JsonSerializer serializer)
    {
        if (value == null) return null!;
        var token = JToken.FromObject(value, serializer);
        if (token is not JValue scalar) return token;
        // Normalize integer widths so a JSON long and the equivalent CLR int compare equally.
        return scalar.Type == JTokenType.Integer && scalar.Value is int number ? (long)number : scalar.Value!;
    }

    internal static bool Equal(object? a, object? b) => a is JToken left && b is JToken right
        ? JToken.DeepEquals(left, right) : Equals(a, b);

    internal static bool SameEntry(Dictionary<string, object> left, Dictionary<string, object> right, string key) =>
        left.TryGetValue(key, out var a) == right.TryGetValue(key, out var b) && Equal(a, b);

    // The mutex also protects two different configuration objects or helper processes
    // editing the same file. It never spans a dispatcher callback or an await.
    internal static T WithWriter<T>(string path, Func<T> action)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, "MAAZMXY4.Instance." + identity);
        bool owner = false;
        try
        {
            try { owner = mutex.WaitOne(500); }
            catch (AbandonedMutexException) { owner = true; }
            if (!owner) throw new IOException("Instance busy");
            return action();
        }
        finally { if (owner) mutex.ReleaseMutex(); }
    }

    internal static void Publish(string path, byte[] bytes, byte[]? revision)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool ownsTemp = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (revision == null) File.Move(temp, path);
            else
            {
                // One bounded recovery slot per document, separate from user/manual backups.
                var slot = PersonalTransfer.Safe(Path.GetDirectoryName(path)!, ".maazmxy4-rollback/" + Path.GetFileName(path) + ".previous");
                Directory.CreateDirectory(Path.GetDirectoryName(slot)!);
                if (!Same(revision, Revision(ReadExisting(path)))) throw new IOException("Concurrent change");
                File.Replace(temp, path, slot);
            }
            ownsTemp = false;
        }
        finally
        {
            try { if (ownsTemp) File.Delete(temp); }
            catch (Exception error) when (StorageFailure(error)) { LoggerHelper.Warning("无法移除配置临时文件。"); }
        }
    }

    internal static string LocalFile(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '/', '\\' }) >= 0)
            throw new InvalidDataException("配置文件名无效。");
        return PersonalTransfer.Safe(AppPaths.ConfigDirectory, name + ".json");
    }

    // Keep failed reads distinct from absent files. Never serialize a fallback dictionary over a bad file.
    internal static void Update(string path, Func<Dictionary<string, object>, bool> edit, bool requireExisting = false)
    {
        WithWriter(path, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var raw = ReadExisting(path);
            if (requireExisting && raw == null) throw new IOException("配置文件已移除，未重建。");
            var current = Parse(raw);
            if (!edit(current)) return false;
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(current, Formatting.Indented));
            Publish(path, bytes, Revision(raw));
            return true;
        });
    }

    internal static void EnsureEmptyFile(string path)
    {
        if (File.Exists(path)) return;
        try { Create(path, new()); }
        catch (IOException) when (File.Exists(path)) { /* Another writer initialized it first. */ }
    }

    internal static void Create(string path, Dictionary<string, object> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WithWriter(path, () =>
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(data, Formatting.Indented));
            Publish(path, bytes, null);
            return true;
        });
    }

    // A completed migration retires the source from the host's *.json scan without deleting it.
    internal static void ArchiveLegacy(string path, byte[] expected)
    {
        WithWriter(path, () =>
        {
            var archive = PersonalTransfer.Safe(AppPaths.ConfigDirectory,
                ".maazmxy4-rollback/" + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".legacy");
            Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
            if (!Same(Revision(expected), Revision(ReadExisting(path))))
                throw new IOException("迁移期间原配置发生变化，已保留。");
            File.Move(path, archive);
            return true;
        });
    }
}
