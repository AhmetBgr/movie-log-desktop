using System.Diagnostics;
using System.Net.Http.Json;
using System.Windows.Threading;
using MyPrivateWatchlist.Models;
using MyPrivateWatchlist.Ready;

namespace MyPrivateWatchlist.Services;

public record ReadyFile(string Path, long Size, DateTime Added, int? Season, int? Episode)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// Which TMDB title a file name stands for. TmdbId 0 means TMDB had nothing for it; MediaType is then empty,
/// or the category the user chose.
/// </summary>
public class ReadyMatch
{
    public int TmdbId { get; set; }
    public string MediaType { get; set; } = "";
    public string Title { get; set; } = "";
    public string Year { get; set; } = "";
    public string? PosterPath { get; set; }
    /// <summary>Null until the details below were fetched.</summary>
    public string? Overview { get; set; }
    public int? Runtime { get; set; }
    /// <summary>Picked by the user, never replaced by automatic matching.</summary>
    public bool Manual { get; set; }
}

/// <summary>Unknown: looked up, but nothing on TMDB fits. Pending: not looked up yet.</summary>
public enum ReadyCategory { Movie, Tv, Unknown, Pending }

public class ReadyTitle
{
    public required string Id { get; init; }
    /// <summary>The file-name keys shown as this title; more than one when differently named files matched the same title.</summary>
    public required List<string> Keys { get; init; }
    public required string Title { get; init; }
    public required string Year { get; init; }
    public required bool IsTv { get; init; }
    public required ReadyCategory Category { get; init; }
    public required List<ReadyFile> Files { get; init; }
    public ReadyMatch? Match { get; init; }
    public DateTime Added => Files.Max(f => f.Added);
    public long Size => Files.Sum(f => f.Size);
}

/// <summary>Finds video files in the user's folders and matches them to TMDB titles.</summary>
public sealed class ReadyService : IDisposable
{
    private const string FoldersKey = "ready_folders";
    private const string MatchesKey = "ready_matches";
    private const string MatcherVersionKey = "ready_matcher_version";
    /// <summary>Raise when matching improves: failed lookups are then tried again.</summary>
    private const int MatcherVersion = 2;

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".mpg", ".mpeg", ".webm", ".flv", ".ts", ".iso", ".ogm", ".divx" };
    private readonly LocalStorageService _storage;
    private readonly WatchlistService _watchlist;
    private readonly HttpClient _http;
    private readonly PlaybackTracker _tracker;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _rescanTimer;
    private readonly List<FileSystemWatcher> _watchers = new();

    private Dictionary<string, List<ReadyFile>> _filesByKey = new();
    private Dictionary<string, ParsedMedia> _parsedByKey = new();
    private Dictionary<string, ReadyMatch> _matches = new();
    private bool _loaded, _rescanRequested, _disposed;

    public List<string> Folders { get; private set; } = new();
    public HashSet<string> UnavailableFolders { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ReadyTitle> Titles { get; private set; } = new();
    public bool IsScanning { get; private set; }
    public int MatchTotal { get; private set; }
    public int MatchDone { get; private set; }
    /// <summary>Set when TMDB could not be asked, as opposed to not knowing a title.</summary>
    public string? MatchError { get; private set; }

    /// <summary>Always raised on the UI thread.</summary>
    public event Action? OnChanged;

    public ReadyService(LocalStorageService storage, WatchlistService watchlist, HttpClient http, PlaybackTracker tracker)
    {
        _tracker = tracker;
        _tracker.OnChanged += Notify;
        _storage = storage;
        _watchlist = watchlist;
        _http = http;
        // Copying a season fires many events; wait until things settle
        _rescanTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _rescanTimer.Tick += (_, _) => { _rescanTimer.Stop(); _ = ScanAsync(); };
    }

    public async Task EnsureStartedAsync()
    {
        if (_loaded) return;
        _loaded = true;
        Folders = await _storage.GetListAsync<string>(FoldersKey);
        _matches = await _storage.GetAsync<Dictionary<string, ReadyMatch>>(MatchesKey) ?? new();
        if (await _storage.GetAsync<int>(MatcherVersionKey) != MatcherVersion)
        {
            ForgetFailedMatches();
            await _storage.SaveAsync(MatchesKey, _matches);
            await _storage.SaveAsync(MatcherVersionKey, MatcherVersion);
        }
        await ScanAsync();
    }

    // ── Folders ──────────────────────────────────────────────────────────

    public async Task AddFolderAsync(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
        Folders.Add(folder);
        await _storage.SaveListAsync(FoldersKey, Folders);
        await ScanAsync();
    }

    /// <summary>Stops showing a folder. Never touches the files in it.</summary>
    public async Task RemoveFolderAsync(string folder)
    {
        Folders.Remove(folder);
        await _storage.SaveListAsync(FoldersKey, Folders);
        await ScanAsync();
    }

    // ── Scanning ─────────────────────────────────────────────────────────

    public async Task ScanAsync()
    {
        if (IsScanning) { _rescanRequested = true; return; }
        IsScanning = true;
        MatchError = null;
        Notify();
        try
        {
            do
            {
                _rescanRequested = false;
                var folders = Folders.ToList();
                var (files, unavailable) = await Task.Run(() => FindFiles(folders));
                if (_disposed) return;

                UnavailableFolders = unavailable;
                _filesByKey = files.GroupBy(f => f.Parsed.Key).ToDictionary(g => g.Key, g => g.Select(f => f.File).ToList());
                _parsedByKey = files.GroupBy(f => f.Parsed.Key).ToDictionary(g => g.Key, g => g.First().Parsed);
                _tracker.SetKnownFiles(files.Select(f => f.File.Path));
                Watch(folders);
                BuildTitles();
                Notify();
                await MatchNewTitlesAsync();
                if (MatchError == null) await FetchDetailsAsync();
            } while (_rescanRequested && !_disposed);
        }
        finally
        {
            IsScanning = false;
            Notify();
        }
    }

    private static (List<(ReadyFile File, ParsedMedia Parsed)>, HashSet<string>) FindFiles(List<string> folders)
    {
        var found = new Dictionary<string, (ReadyFile, ParsedMedia)>(StringComparer.OrdinalIgnoreCase);
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Skips links, so a folder linking to its parent can't loop forever
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };

        foreach (var folder in folders)
        {
            var root = new DirectoryInfo(folder);
            if (!root.Exists) { unavailable.Add(folder); continue; }
            var here = new Dictionary<string, FileInfo>();
            try
            {
                foreach (var file in root.EnumerateFiles("*", options))
                {
                    if (!VideoExtensions.Contains(file.Extension) || found.ContainsKey(file.FullName)) continue;
                    var relative = Path.GetRelativePath(folder, file.FullName);
                    if (!MediaNameParser.IsExtra(relative)) here[relative] = file;
                }
            }
            catch (IOException) { unavailable.Add(folder); } // drive removed halfway
            catch (UnauthorizedAccessException) { unavailable.Add(folder); }

            foreach (var (relative, parsed) in MediaNameParser.ParseAll(here.Keys))
            {
                var file = here[relative];
                try
                {
                    // Copying keeps the old "modified" date, so creation time says when it arrived here
                    found[file.FullName] = (new ReadyFile(file.FullName, file.Length, file.CreationTime, parsed.Season, parsed.Episode), parsed);
                }
                catch (IOException) { } // deleted since
            }
        }
        return (found.Values.ToList(), unavailable);
    }

    private void Watch(List<string> folders)
    {
        foreach (var old in _watchers) old.Dispose();
        _watchers.Clear();
        foreach (var folder in folders.Where(f => !UnavailableFolders.Contains(f)))
        {
            try
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                };
                watcher.Created += (_, _) => ScanSoon();
                watcher.Deleted += (_, _) => ScanSoon();
                watcher.Renamed += (_, _) => ScanSoon();
                watcher.Error += (_, _) => ScanSoon();
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // Some network drives can't be watched; the Rescan button still works
            }
        }
    }

    private void ScanSoon() => _ui.InvokeAsync(() =>
    {
        if (_disposed) return;
        _rescanTimer.Stop();
        _rescanTimer.Start();
    });

    private void BuildTitles()
    {
        Titles = _filesByKey
            .GroupBy(kv => _matches.TryGetValue(kv.Key, out var m) && m.TmdbId > 0 ? $"{m.MediaType}:{m.TmdbId}" : kv.Key)
            .Select(group =>
            {
                var keys = group.Select(kv => kv.Key).ToList();
                var parsed = _parsedByKey[keys[0]];
                var lookup = _matches.GetValueOrDefault(keys[0]);
                var match = lookup is { TmdbId: > 0 } ? lookup : null;
                var category = lookup?.MediaType switch
                {
                    null => ReadyCategory.Pending,
                    "tv" => ReadyCategory.Tv,
                    "movie" => ReadyCategory.Movie,
                    _ => ReadyCategory.Unknown
                };
                return new ReadyTitle
                {
                    Id = group.Key,
                    Keys = keys,
                    Title = match?.Title ?? parsed.Title,
                    Year = match?.Year ?? parsed.Year?.ToString() ?? "",
                    IsTv = category switch { ReadyCategory.Tv => true, ReadyCategory.Movie => false, _ => parsed.IsTv },
                    Category = category,
                    Files = group.SelectMany(kv => kv.Value)
                        .OrderBy(f => f.Season ?? 0).ThenBy(f => f.Episode ?? 0)
                        .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(),
                    Match = match
                };
            }).ToList();
    }

    // ── Matching ─────────────────────────────────────────────────────────

    private async Task MatchNewTitlesAsync()
    {
        await _watchlist.InitializeAsync(); // loads the TMDB key
        var pending = _parsedByKey.Where(kv => !_matches.ContainsKey(kv.Key)).ToList();
        if (pending.Count == 0) return;
        if (string.IsNullOrWhiteSpace(_watchlist.TmdbApiKey))
        {
            MatchError = "Add a TMDB API key in Configure to get posters and details.";
            return;
        }

        MatchTotal = pending.Count;
        MatchDone = 0;
        try
        {
            foreach (var batch in pending.Chunk(5))
            {
                var results = await Task.WhenAll(batch.Select(async kv => (kv.Key, Match: await FindMatchAsync(kv.Value))));
                if (_disposed) return;
                foreach (var (key, match) in results) _matches.TryAdd(key, match);
                MatchDone += batch.Length;
                await _storage.SaveAsync(MatchesKey, _matches);
                BuildTitles();
                Notify();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            // Nothing is remembered for the titles left over, so the next scan tries them again
            MatchError = "Could not reach TMDB, so some titles have no poster yet. Press Rescan to try again.";
        }
        finally
        {
            MatchTotal = 0;
        }
    }

    /// <summary>Plot and length for the card view, once per title.</summary>
    private async Task FetchDetailsAsync()
    {
        var missing = _matches.Where(kv => _parsedByKey.ContainsKey(kv.Key) && kv.Value is { TmdbId: > 0, Overview: null })
            .Select(kv => kv.Value).GroupBy(m => (m.MediaType, m.TmdbId)).ToList();
        try
        {
            foreach (var batch in missing.Chunk(8))
            {
                await Task.WhenAll(batch.Select(async same =>
                {
                    var details = await GetDetailsAsync(same.Key.MediaType, same.Key.TmdbId);
                    foreach (var match in same)
                        (match.Overview, match.Runtime) = details;
                }));
                if (_disposed) return;
                await _storage.SaveAsync(MatchesKey, _matches);
                Notify();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            // Nice to have; the next scan tries again
        }
    }

    private async Task<(string Overview, int? Runtime)> GetDetailsAsync(string type, int id)
    {
        using var response = await _http.GetAsync($"https://api.themoviedb.org/3/{type}/{id}?api_key={_watchlist.TmdbApiKey}");
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return ("", null); // removed from TMDB
        response.EnsureSuccessStatusCode();
        if (type == "tv")
        {
            var tv = await response.Content.ReadFromJsonAsync<TmdbTvResult>() ?? new();
            return (tv.Overview ?? "", tv.EpisodeRunTime.Cast<int?>().FirstOrDefault());
        }
        var movie = await response.Content.ReadFromJsonAsync<TmdbMovie>() ?? new();
        return (movie.Overview ?? "", movie.Runtime is > 0 ? movie.Runtime : null);
    }

    private async Task<ReadyMatch> FindMatchAsync(ParsedMedia media)
    {
        var type = media.IsTv ? "tv" : "movie";
        var best = PickBest(await SearchAsync(type, media.Title, media.Year), media.Title, media.Year);
        // The "year" may be off by one, or part of the title ("Wonder Woman 1984")
        if (best == null && media.Year != null)
            best = PickBest(await SearchAsync(type, media.RawTitle, null), media.RawTitle, null)
                ?? PickBest(await SearchAsync(type, media.Title, null), media.Title, media.Year);
        // "I Origins - Sci-Fi 2014": the part after the dash may be a genre or subtitle, the year keeps this safe
        if (best == null && media.Year != null && media.Title.IndexOf(" - ", StringComparison.Ordinal) is > 0 and var dash)
            best = PickBest(await SearchAsync(type, media.Title[..dash], media.Year), media.Title[..dash], media.Year);
        if (best == null && media.AltTitle != null)
            best = PickBest(await SearchAsync(type, media.AltTitle, null), media.AltTitle, null);
        return best == null ? new ReadyMatch() : ToMatch(best, type, manual: false);
    }

    private async Task<List<TmdbSearchResultItem>> SearchAsync(string type, string query, int? year)
    {
        if (string.IsNullOrWhiteSpace(query)) return new();
        var url = $"https://api.themoviedb.org/3/search/{type}?api_key={_watchlist.TmdbApiKey}&query={Uri.EscapeDataString(query)}&include_adult=false";
        if (year != null) url += type == "tv" ? $"&first_air_date_year={year}" : $"&year={year}";
        return (await _http.GetFromJsonAsync<TmdbSearchResponse>(url))?.Results ?? new();
    }

    private static TmdbSearchResultItem? PickBest(List<TmdbSearchResultItem> results, string title, int? year)
    {
        var wanted = MediaNameParser.Normalize(title);
        return results.Take(10)
            .Select((r, i) => (Item: r, Score: Score(r, wanted, year) - i))
            .Where(x => x.Score >= (year == null ? 65 : 50))
            .OrderByDescending(x => x.Score)
            .Select(x => x.Item).FirstOrDefault();
    }

    private static int Score(TmdbSearchResultItem r, string wanted, int? year)
    {
        var similarity = new[] { r.Title ?? r.Name, r.OriginalTitle ?? r.OriginalName }.Max(t => Similarity(MediaNameParser.Normalize(t), wanted));
        if (year == null) return similarity;
        if (!int.TryParse(YearOf(r), out var actual)) return similarity - 20;
        return Math.Abs(actual - year.Value) switch
        {
            // TMDB also finds translated titles, which look nothing alike here; the same year is good evidence
            0 => Math.Max(similarity, 30) + 30,
            1 => similarity + 10,
            _ => similarity - 45
        };
    }

    private static int Similarity(string a, string b)
    {
        if (a == b) return 100;
        var x = a.Split(' ').ToHashSet();
        var y = b.Split(' ').ToHashSet();
        return 90 * x.Intersect(y).Count() / Math.Max(1, x.Union(y).Count());
    }

    private static string YearOf(TmdbSearchResultItem r) => (r.ReleaseDate ?? r.FirstAirDate) is { Length: >= 4 } d ? d[..4] : "";

    private static ReadyMatch ToMatch(TmdbSearchResultItem item, string type, bool manual) => new()
    {
        TmdbId = item.Id, MediaType = type, Title = item.DisplayTitle, Year = YearOf(item), PosterPath = item.PosterPath, Manual = manual
    };

    public async Task SetMatchAsync(ReadyTitle title, TmdbSearchResultItem item)
    {
        foreach (var key in title.Keys) _matches[key] = ToMatch(item, item.MediaType, manual: true);
        await _storage.SaveAsync(MatchesKey, _matches);
        BuildTitles();
        Notify();
        await FetchDetailsAsync();
    }

    /// <summary>For things TMDB doesn't have.</summary>
    public async Task SetCategoryAsync(ReadyTitle title, ReadyCategory category)
    {
        var type = category switch { ReadyCategory.Movie => "movie", ReadyCategory.Tv => "tv", _ => "" };
        foreach (var key in title.Keys) _matches[key] = new ReadyMatch { MediaType = type, Manual = true };
        await _storage.SaveAsync(MatchesKey, _matches);
        BuildTitles();
        Notify();
    }

    private void ForgetFailedMatches()
    {
        foreach (var key in _matches.Where(kv => kv.Value is { TmdbId: 0, Manual: false }).Select(kv => kv.Key).ToList())
            _matches.Remove(key);
    }

    /// <summary>Forgets failed automatic matches so the scan looks them up again.</summary>
    public async Task RescanAsync()
    {
        ForgetFailedMatches();
        await ScanAsync();
    }

    // ── Library ──────────────────────────────────────────────────────────

    public WatchlistItem? FindInLibrary(ReadyTitle title)
    {
        if (title.Match is not { } match) return null;
        return _watchlist.Items.FirstOrDefault(i => IsTv(i) == title.IsTv && (i.TmdbId is > 0
            ? i.TmdbId == match.TmdbId
            // Older items have no TMDB id yet
            : i.Year?.StartsWith(match.Year) == true && MediaNameParser.Normalize(i.Title) == MediaNameParser.Normalize(match.Title)));
    }

    private static bool IsTv(WatchlistItem item) => item.TitleType?.Contains("TV", StringComparison.OrdinalIgnoreCase) == true
        && !item.TitleType.Contains("Movie", StringComparison.OrdinalIgnoreCase);

    // ── Files ────────────────────────────────────────────────────────────

    public WatchProgress? ProgressOf(ReadyFile file) => _tracker.Get(file.Path);

    /// <summary>What the play button starts: the file being watched, else the one after the last finished, else the first.</summary>
    public ReadyFile NextUp(ReadyTitle title)
    {
        var last = title.Files.Where(f => ProgressOf(f) != null).MaxBy(f => ProgressOf(f)!.Updated);
        if (last == null || !title.IsTv) return last ?? title.Files[0];
        if (!ProgressOf(last)!.Finished) return last;
        return title.Files.SkipWhile(f => f != last).FirstOrDefault(f => (f.Season, f.Episode) != (last.Season, last.Episode)) ?? last;
    }

    /// <summary>Where screenshots come from: every episode in the first half of the ones on disk, or the film itself.</summary>
    public List<ReadyFile> ScreenshotFiles(ReadyTitle title)
    {
        if (!title.IsTv) return [NextUp(title)];
        // Files are in episode order; of two copies of an episode one is enough
        var episodes = title.Files.DistinctBy(f => f.Episode == null ? f.Path : $"{f.Season}x{f.Episode}").ToList();
        return episodes.Take((episodes.Count + 1) / 2).ToList();
    }

    /// <summary>0 to 1. For a show, how much of the episodes on disk has been watched.</summary>
    public double Watched(ReadyTitle title)
    {
        double Of(ReadyFile f) => ProgressOf(f) is { } p ? (p.Finished ? 1 : p.Fraction) : 0;
        // Two copies of an episode count once
        return title.IsTv
            ? title.Files.GroupBy(f => f.Episode == null ? f.Path : $"{f.Season}x{f.Episode}").Average(g => g.Max(Of))
            : Of(NextUp(title));
    }

    /// <summary>Finished and available episodes, counting two copies of one as one.</summary>
    public (int Done, int Total) Episodes(ReadyTitle title)
    {
        var episodes = title.Files.GroupBy(f => f.Episode == null ? f.Path : $"{f.Season}x{f.Episode}").ToList();
        return (episodes.Count(g => g.Any(f => ProgressOf(f)?.Finished == true)), episodes.Count);
    }

    public void ForgetProgress(ReadyFile file) => _tracker.Clear(file.Path);
    public void AnsweredWatched(ReadyFile file) => _tracker.MarkAsked(file.Path);

    /// <summary>Opens the file in the default player, where it was left unless fromStart. Returns an error to show, or null.</summary>
    public string? Play(ReadyFile file, bool fromStart = false)
    {
        if (!File.Exists(file.Path)) return "That file is no longer there.";
        try
        {
            if (fromStart) _tracker.Clear(file.Path);
            var progress = ProgressOf(file);
            PlaybackTracker.Open(file.Path, progress is { Finished: false } ? progress.PositionMs : 0);
            return PlaybackTracker.CanTrack(file.Path) ? null
                : $"Progress is only remembered when {Path.GetExtension(file.Path)} files open in PotPlayer.";
        }
        catch (System.ComponentModel.Win32Exception ex) { return $"Windows could not open the file: {ex.Message}"; }
    }

    public void ShowInFolder(ReadyFile file)
        => Process.Start("explorer.exe", $"/select,\"{file.Path}\"").Dispose();

    private void Notify() { if (!_disposed) OnChanged?.Invoke(); }

    public void Dispose()
    {
        _disposed = true;
        _tracker.OnChanged -= Notify;
        _rescanTimer.Stop();
        foreach (var watcher in _watchers) watcher.Dispose();
    }
}
