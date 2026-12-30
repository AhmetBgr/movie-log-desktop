using System.Text.RegularExpressions;

namespace MyPrivateWatchlist.Ready;

/// <summary>What a file name says about its contents. RawTitle is the title with the year still in it.</summary>
public record ParsedMedia(string Title, int? Year, bool IsTv, int? Season, int? Episode, string RawTitle)
{
    /// <summary>Second guess at the title, for when the folder and the file disagree.</summary>
    public string? AltTitle { get; init; }

    /// <summary>Files with the same key belong to the same title.</summary>
    public string Key => $"{(IsTv ? "tv" : "movie")}|{MediaNameParser.Normalize(Title)}|{Year}";
}

/// <summary>Reads titles out of names like "Dune.Part.Two.2024.1080p.WEB-DL.mkv" or "Show/Season 1/03 - Pilot.mkv".</summary>
public static partial class MediaNameParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Things that only appear after the title
    [GeneratedRegex(@"\b(\d{3,4}[pi]|\d{3,4} ?x ?\d{3,4}|4k|uhd|blu ?-?ray|b[dr] ?-?rip|web ?-?rip|web ?-?dl|hd ?-?rip|dvd ?-?rip|dvd ?-?scr|dvdr?|hdtv|hdcam|remux|[xh] ?26[45]|hevc|avc|xvid|divx|10bit|hdr(10)?|aac|ac3|dts|ddp?5|truehd|atmos|remastered|unrated|repack|proper)\b", Opt)]
    private static partial Regex TechToken();

    [GeneratedRegex(@"(?<!\d)(19|20)\d{2}(?!\d| ?x ?\d)", Opt)]
    private static partial Regex YearToken();

    [GeneratedRegex(@"\bS(\d{1,2}) ?-? ?E(?:P)?(\d{1,3})|\b(\d{1,2})x(\d{2,3})\b|\bSeason (\d{1,2}) ?-? ?Episode (\d{1,3})\b", Opt)]
    private static partial Regex EpisodeToken();

    // "Show - Ep. 01 - Name", "E01 - Name", "Bölüm 5"
    [GeneratedRegex(@"\b(?:(?:episode|ep|bölüm) ?#?(\d{1,3})|E(\d{2,3}))\b", Opt)]
    private static partial Regex LooseEpisodeToken();

    [GeneratedRegex(@"(?<!\d)\d{1,3}(?![\d\p{L}])", Opt)]
    private static partial Regex ShortNumber();

    // "05a. Bubblegum Crisis": somebody's own ordering
    [GeneratedRegex(@"^\d{1,3}[a-z]?\.\s+", Opt)]
    private static partial Regex OrderPrefix();

    [GeneratedRegex(@"\s\+\s(?:extras?|dc|ovas?|movies?|specials?|bonus)\b.*$", Opt)]
    private static partial Regex PlusExtras();

    [GeneratedRegex(@"([\(\[](?:19|20)\d{2}) ?[-–] ?(?:(?:19|20)\d{2}|present)?(?=[\)\]])", Opt)]
    private static partial Regex YearRange();

    // Folders that sort a collection rather than name a title
    private static readonly HashSet<string> GenericFolders =
    [
        "anime", "animes", "tv", "tv show", "tv shows", "tv series", "shows", "series", "movie", "movies", "film", "films", "video",
        "videos", "media", "download", "downloads", "torrent", "torrents", "completed", "new", "watched", "unwatched", "cartoons",
        "documentaries", "documentary", "kids", "dizi", "diziler", "filmler", "belgesel", "extra", "extras", "disc 1", "disc 2"
    ];

    // Words that count episodes without naming the show ("Layer 01", "Part 02")
    private static readonly HashSet<string> CounterWords =
        ["", "layer", "episode", "ep", "e", "part", "chapter", "act", "vol", "volume", "disc", "track", "lesson", "ders", "bölüm", "bolum", "kisim", "no"];

    private static readonly HashSet<string> ExtrasFolders =
    [
        "sample", "samples", "extra", "extras", "featurette", "featurettes", "trailer", "trailers", "behind the scenes",
        "deleted scenes", "bonus", "bonus features", "special features", "interviews", "ncop", "nced", "creditless"
    ];

    // "[Group] Show - 05 [1080p]"
    [GeneratedRegex(@"^\s*\[[^\]]+\]\s*(.+?) - (\d{2,4})(?:v\d)?(?= |$)", Opt)]
    private static partial Regex AnimeName();

    [GeneratedRegex(@"^(?:season|series|sezon|s) ?(\d{1,2})\b", Opt)]
    private static partial Regex SeasonFolder();

    // "Show Name S01 1080p" / "Show Name Season 1"
    [GeneratedRegex(@"\b(?:S(\d{1,2})|Season (\d{1,2}))\b(?! ?E\d)", Opt)]
    private static partial Regex SeasonInFolder();

    [GeneratedRegex(@"^(?:episode|ep|e|bölüm)? ?(\d{1,3})\b", Opt)]
    private static partial Regex LeadingEpisode();

    [GeneratedRegex(@"\b(?:cd|dis[ck]) ?\d\b", Opt)]
    private static partial Regex DiscToken();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();

    [GeneratedRegex(@"(?<!\d)(2160|1440|1080|720|576|480)[pi]|\b(4k|uhd)\b", Opt)]
    private static partial Regex ResolutionTag();

    [GeneratedRegex(@"\b(?:hdr(?:10)?|dv|dovi|dolby ?vision)\b", Opt)]
    private static partial Regex HdrTag();

    [GeneratedRegex(@"\b(?:(blu ?-?ray|b[dr] ?-?rip|bd(?=\d|\b))|(web ?-?dl|web ?-?rip|web)|(dvd ?-?rip|dvd(?=\d|\b))|(hdtv))", Opt)]
    private static partial Regex SourceTag();

    /// <summary>Short labels for the video quality a file or its folder mentions: "4K", "HDR", "BluRay".</summary>
    public static List<string> QualityTags(string path)
    {
        var file = Clean(Path.GetFileNameWithoutExtension(path));
        var folder = Clean(Path.GetFileName(Path.GetDirectoryName(path)) ?? "");
        Match Find(Regex regex) => regex.Match(file) is { Success: true } m ? m : regex.Match(folder);

        var tags = new List<string>();
        if (Find(ResolutionTag()) is { Success: true } resolution)
            tags.Add(resolution.Groups[2].Success || resolution.Groups[1].Value == "2160" ? "4K" : resolution.Groups[1].Value + "p");
        if (Find(HdrTag()).Success) tags.Add("HDR");
        // The title may contain "web" ("Madame Web"), so only look behind it
        var tail = (string s) => TechToken().Match(s) is { Success: true } t ? s[t.Index..] : "";
        var source = SourceTag().Match(tail(file));
        if (!source.Success) source = SourceTag().Match(tail(folder));
        if (source.Success)
            tags.Add(source.Groups[1].Success ? "BluRay" : source.Groups[2].Success ? "WEB" : source.Groups[3].Success ? "DVD" : "HDTV");
        return tags;
    }

    /// <summary>Samples, trailers and bonus material.</summary>
    public static bool IsExtra(string relativePath)
    {
        var parts = relativePath.Split('\\', '/');
        if (parts[..^1].Any(p => ExtrasFolders.Contains(Normalize(p)))) return true;
        var words = Normalize(Path.GetFileNameWithoutExtension(parts[^1])).Split(' ');
        return words[^1] is "sample" or "trailer" || (words.Length > 1 && words[0] == "sample");
    }

    /// <summary>
    /// Parses all files of a scanned folder. Names that say little by themselves are read together with their
    /// neighbours and parent folders: "01 - Roleplay", "02 - Guardian", ... in ".hack Sign" are episodes of it.
    /// </summary>
    /// <param name="relativePaths">Paths below the scanned folder, so outer folder names can't be mistaken for titles.</param>
    public static Dictionary<string, ParsedMedia> ParseAll(IEnumerable<string> relativePaths)
    {
        var result = relativePaths.Distinct().ToDictionary(p => p, Parse);
        foreach (var folder in result.Where(kv => !kv.Value.IsTv).Select(kv => kv.Key).GroupBy(p => Path.GetDirectoryName(p) ?? "").ToList())
            foreach (var (path, episode) in FindSequences(folder.ToList()))
                result[path] = episode;
        return result;
    }

    private static IEnumerable<(string Path, ParsedMedia Episode)> FindSequences(List<string> paths)
    {
        var candidates = new List<(string Path, string Prefix, string PrefixText, string Number)>();
        foreach (var path in paths)
        {
            var name = StripBracketPrefix(Clean(Path.GetFileNameWithoutExtension(path)));
            // Films carry their year, episodes rarely do: keeps "01 - Dr. No (1962)" a film
            if (SplitYear(name).Year != null) continue;
            var tech = TechToken().Match(name);
            var end = tech.Success && tech.Index > 0 ? tech.Index : name.Length;
            foreach (Match number in ShortNumber().Matches(name[..end]))
                candidates.Add((path, Normalize(name[..number.Index]), name[..number.Index].Trim(' ', '-', '#', '(', '['), number.Value));
        }

        var done = new HashSet<string>();
        foreach (var group in candidates.GroupBy(c => c.Prefix).OrderByDescending(g => g.Select(c => c.Path).Distinct().Count()))
        {
            var files = group.Where(c => !done.Contains(c.Path)).DistinctBy(c => c.Path).ToList();
            var numbers = files.Select(c => int.Parse(c.Number)).Distinct().Count();
            // "Rocky 2", "Rocky 3", "Rocky 4" are films; "01", "02", "03" or a long run are episodes
            var looksCounted = numbers >= 3 && files.Any(c => c.Number.Length > 1 && c.Number[0] == '0') || numbers >= 6;
            if (!looksCounted) continue;

            var folders = FoldersOf(files[0].Path);
            var folderTitle = FolderTitle(folders);
            var prefix = CounterWords.Contains(group.Key) ? "" : files[0].PrefixText;
            string title, alt;
            if (folderTitle.Length == 0 || prefix.Length == 0) (title, alt) = (folderTitle + prefix, "");
            else if (group.Key.Contains(' ') && !Normalize(folderTitle).Contains(group.Key)) (title, alt) = (prefix, folderTitle);
            else (title, alt) = (folderTitle, prefix);
            if (title.Length == 0) continue;

            var season = folders.Length > 0 ? FolderSeason(folders[^1]) ?? 1 : 1;
            foreach (var file in files)
            {
                done.Add(file.Path);
                if (Show(title, folders, season, int.Parse(file.Number)) is { } show)
                    yield return (file.Path, show with { AltTitle = alt.Length > 0 && Normalize(alt) != Normalize(show.Title) ? alt : null });
            }
        }
    }

    private static string[] FoldersOf(string relativePath) =>
        relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)[..^1].Select(CleanFolder).ToArray();

    private static string CleanFolder(string s) => PlusExtras().Replace(Clean(OrderPrefix().Replace(s, "")), "");

    public static ParsedMedia Parse(string relativePath)
    {
        var parts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var name = Clean(Path.GetFileNameWithoutExtension(parts[^1]));
        var folders = FoldersOf(relativePath);

        return ParseEpisode(name, folders) ?? ParseMovie(name, folders);
    }

    private static ParsedMedia? ParseEpisode(string name, string[] folders)
    {
        var match = EpisodeToken().Match(name);
        if (match.Success)
        {
            var numbers = match.Groups.Cast<Group>().Skip(1).Where(g => g.Success).Select(g => int.Parse(g.Value)).ToArray();
            var title = name[..match.Index].Trim(' ', '-', '(', '[');
            return Show(StripBracketPrefix(title), folders, numbers[0], numbers[1]);
        }

        var anime = AnimeName().Match(name);
        if (anime.Success) return Show(anime.Groups[1].Value, folders, 1, int.Parse(anime.Groups[2].Value));

        // Unpadded with a year is a film: "Star Wars Episode 3 2005"
        var loose = LooseEpisodeToken().Match(name);
        if (loose.Success)
        {
            var digits = loose.Groups[1].Success ? loose.Groups[1].Value : loose.Groups[2].Value;
            if (digits.Length > 1 || SplitYear(name).Year == null)
                return Show(StripBracketPrefix(name[..loose.Index].Trim(' ', '-', '(', '[')), folders,
                    folders.Length > 0 ? FolderSeason(folders[^1]) ?? 1 : 1, int.Parse(digits));
        }

        // "Season 2/05 - Title.mkv": only the folder says it is a show
        if (folders.Length > 0 && FolderSeason(folders[^1]) is { } season && LeadingEpisode().Match(name) is { Success: true } episode)
            return Show("", folders, season, int.Parse(episode.Groups[1].Value));

        return null;
    }

    private static int? FolderSeason(string folder)
    {
        var m = SeasonFolder().Match(folder);
        if (m.Success) return int.Parse(m.Groups[1].Value);
        m = SeasonInFolder().Match(folder);
        return m.Success ? int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
    }

    private static ParsedMedia? Show(string title, string[] folders, int season, int episode)
    {
        var folderTitle = FolderTitle(folders);
        if (title.Length == 0) title = folderTitle;
        if (title.Length == 0) return null;

        var (clean, year, raw) = SplitYear(title);
        // The folder often has the year the file leaves out, which tells remakes apart
        if (year == null && SplitYear(folderTitle) is { Year: { } folderYear } f && Normalize(f.Title) == Normalize(clean)) year = folderYear;
        return new ParsedMedia(clean, year, true, season, episode, raw);
    }

    /// <summary>The nearest folder that names a title, so not "Season 1" or "Anime".</summary>
    private static string FolderTitle(string[] folders)
    {
        foreach (var name in folders.Reverse().Select(StripBracketPrefix))
        {
            if (SeasonFolder().IsMatch(name) || GenericFolders.Contains(Normalize(name))) continue;
            var season = SeasonInFolder().Match(name);
            var (title, year, _) = SplitYear((season.Success ? name[..season.Index] : name).Trim(' ', '-', '(', '['));
            if (title.Length > 0) return year == null ? title : $"{title} ({year})";
        }
        return "";
    }

    private static ParsedMedia ParseMovie(string name, string[] folders)
    {
        var (title, year, raw) = SplitYear(StripBracketPrefix(DiscToken().Replace(name, " ")));

        // "Dune (2021)/dune.mkv" or "Dune (2021)/movie.mkv": the folder knows more than the file
        if (year == null && folders.Length > 0)
        {
            var folder = SplitYear(StripBracketPrefix(folders[^1]));
            var a = Normalize(folder.Title);
            var b = Normalize(title);
            var generic = b is "" or "movie" or "film" or "video" or "main" or "feature";
            if (a.Length > 0 && (generic || (folder.Year != null && (a.Contains(b) || b.Contains(a)))))
                (title, year, raw) = folder;
        }
        return new ParsedMedia(title, year, false, null, null, raw);
    }

    private static (string Title, int? Year, string Raw) SplitYear(string text)
    {
        text = YearRange().Replace(text, "$1"); // "(1987-1991)": the first year is the one TMDB uses
        var tech = TechToken().Match(text);
        var techIndex = tech.Success && tech.Index > 0 ? tech.Index : text.Length;
        // The last year wins ("2001 A Space Odyssey 1968"); one at the very start is the title itself ("1917")
        var years = YearToken().Matches(text)
            .Where(m => text[..m.Index].Trim(' ', '(', '[').Length > 0 && int.Parse(m.Value) <= DateTime.Now.Year + 1).ToList();
        var year = years.LastOrDefault(m => m.Index < techIndex) ?? years.LastOrDefault();

        var raw = Trim(text[..techIndex]);
        return year == null
            ? (raw, null, raw)
            : (Trim(text[..Math.Min(year.Index, techIndex)]), int.Parse(year.Value), raw);
    }

    private static string Trim(string s)
    {
        s = s.Trim(' ', '-', '(', '[', '{', ',');
        s = Regex.Replace(s, @"^(.+?)\s*[\(\[\{][^\)\]\}]*$", "$1"); // a bracket cut open: "Title (R1,"
        return Regex.Replace(s, @"\s*[\(\[][^\)\]]*[\)\]]\s*$", "") is { Length: > 0 } t ? t : s;
    }

    private static string StripBracketPrefix(string s) =>
        Regex.Replace(s, @"^\s*(?:\[[^\]]*\]\s*)+", "") is { Length: > 0 } t ? t.Trim(' ', '-') : s;

    private static string Clean(string s) => Regex.Replace(s.Replace('.', ' ').Replace('_', ' '), @"\s+", " ").Trim();

    /// <summary>Lower-case letters and digits only, for comparing titles.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var plain = new string(s.Replace("&", " and ").Replace("'", "").Replace("’", "")
            .Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
        return NonWord().Replace(plain, " ").Trim().ToLowerInvariant();
    }
}
