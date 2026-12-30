using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MyPrivateWatchlist.Desktop;

/// <summary>
/// Key/value storage. The web version keeps this in IndexedDB; here every key is a file in the data folder.
/// Values and the export format are the same as the web version's, so backups move freely between the two.
/// File access is synchronous on purpose: a save is on disk before the app can be closed.
/// </summary>
public class LocalStorageService
{
    private const string Extension = ".dat";
    private static readonly object Gate = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> Preloaded = new();

    private static string PathFor(string key) => Path.Combine(AppPaths.Data, Uri.EscapeDataString(key) + Extension);

    private static string? Read(string key)
    {
        lock (Gate)
        {
            var path = PathFor(key);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
    }

    private static void Write(string key, string value)
    {
        lock (Gate)
        {
            // Write next to the target, then swap, so a crash can't leave a half-written library
            var path = PathFor(key);
            var temp = path + ".tmp";
            Directory.CreateDirectory(AppPaths.Data);
            File.WriteAllText(temp, value);
            File.Move(temp, path, overwrite: true);
            Preloaded.TryRemove(key, out _);
        }
    }

    private static List<string> Keys()
    {
        lock (Gate)
        {
            return new DirectoryInfo(AppPaths.Data).EnumerateFiles("*" + Extension)
                .Select(f => Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(f.Name))).ToList();
        }
    }

    public Task<string> ExportAllAsync()
    {
        var all = Keys().Where(k => !IsThisPcOnly(k)).ToDictionary(k => k, k => Read(k) ?? "");
        return Task.FromResult(JsonSerializer.Serialize(all));
    }

    public Task ImportAllAsync(string json)
    {
        var items = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        if (items != null)
        {
            foreach (var (key, value) in items)
                if (!IsThisPcOnly(key)) Write(key, value);
            foreach (var key in Keys())
                if (!items.ContainsKey(key) && !IsThisPcOnly(key)) RemoveAsync(key);
        }
        return Task.CompletedTask;
    }

    // Folder paths and file matches mean nothing on another device, so backups leave them alone
    private static bool IsThisPcOnly(string key) => key.StartsWith("ready_", StringComparison.Ordinal);

    public Task SaveAsync<T>(string key, T data)
    {
        Write(key, JsonSerializer.Serialize(data));
        return Task.CompletedTask;
    }

    public Task<T?> GetAsync<T>(string key)
    {
        var json = Read(key);
        if (string.IsNullOrEmpty(json)) return Task.FromResult<T?>(default);
        try { return Task.FromResult(JsonSerializer.Deserialize<T>(json)); }
        catch (JsonException) { return Task.FromResult<T?>(default); }
    }

    public async Task SaveListAsync<T>(string key, List<T> list) => await SaveAsync(key, list);
    public async Task<List<T>> GetListAsync<T>(string key) => await GetAsync<List<T>>(key) ?? new List<T>();

    // ── Compressed helpers (Deflate → Base64) ────────────────────────────────

    public Task SaveCompressedAsync<T>(string key, T data)
    {
        Write(key, Compress(JsonSerializer.Serialize(data)));
        return Task.CompletedTask;
    }

    /// <summary>Starts reading a value on another thread, for the first <see cref="GetCompressedAsync"/> of that key.</summary>
    public static void PreloadCompressed<T>(string key) => Preloaded[key] = Task.Run(() => ReadCompressed<T>(key));

    public Task<T?> GetCompressedAsync<T>(string key)
        => Preloaded.TryRemove(key, out var task) && task is Task<T?> preloaded ? preloaded : Task.FromResult(ReadCompressed<T>(key));

    private static T? ReadCompressed<T>(string key)
    {
        var compressed = Read(key);
        if (string.IsNullOrEmpty(compressed)) return default;
        try { return JsonSerializer.Deserialize<T>(Decompress(compressed)); }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException) { return default; }
    }

    public async Task<List<T>> GetCompressedListAsync<T>(string key)
        => await GetCompressedAsync<List<T>>(key) ?? new List<T>();

    public async Task SaveCompressedListAsync<T>(string key, List<T> list)
        => await SaveCompressedAsync(key, list);

    public Task RemoveAsync(string key)
    {
        lock (Gate)
        {
            File.Delete(PathFor(key));
            Preloaded.TryRemove(key, out _);
        }
        return Task.CompletedTask;
    }

    private static string Compress(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal))
            deflate.Write(bytes, 0, bytes.Length);
        return Convert.ToBase64String(output.ToArray());
    }

    private static string Decompress(string base64)
    {
        using var input = new MemoryStream(Convert.FromBase64String(base64));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }
}
