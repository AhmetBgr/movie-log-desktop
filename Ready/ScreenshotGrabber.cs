using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace MyPrivateWatchlist.Ready;

/// <summary>Takes random screenshots from the start of a video with ffmpeg.</summary>
public static partial class ScreenshotGrabber
{
    /// <summary>Only the first half of the video is used, to stay clear of the ending.</summary>
    private const double Portion = 0.5;
    private const int Parallel = 3;
    /// <summary>JPEG bytes per pixel. Black is about 0.012 and dark scenes start around 0.03.</summary>
    private const double BlankDensity = 0.022;

    // Full resolution and full colour detail. JPEG uses other colour maths (bt601) than HD video, so convert explicitly.
    private const string ToJpeg = ":out_color_matrix=bt601:out_range=full:flags=lanczos+accurate_rnd+full_chroma_int,setsar=1,format=yuvj444p";
    // HDR colours look grey and flat on a normal screen unless converted
    private const string HdrToSdr = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv444p10le,";

    [GeneratedRegex(@"Duration: (\d+):(\d\d):(\d\d(?:\.\d+)?)")]
    private static partial Regex DurationLine();

    [GeneratedRegex(@"Video: .*?, (\d{2,5})x(\d{2,5})[, ].*")]
    private static partial Regex VideoLine();

    /// <summary>Full path of ffmpeg.exe, or null when it isn't installed.</summary>
    public static string? FindFfmpeg()
    {
        // The registry values too: they include an ffmpeg installed while the app is running
        var folders = new[] { AppContext.BaseDirectory }.Concat(
            new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
                .SelectMany(t => (Environment.GetEnvironmentVariable("PATH", t) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        return folders.Select(f => Path.Combine(Environment.ExpandEnvironmentVariables(f.Trim('"')), "ffmpeg.exe")).FirstOrDefault(File.Exists);
    }

    private record VideoInfo(double Seconds, double BlankBytes, bool Hdr, string Scale);

    /// <summary>
    /// Yields full-size JPEG images in random order: at least <paramref name="count"/> in total,
    /// and the same number from every file.
    /// </summary>
    public static async IAsyncEnumerable<byte[]> GrabAsync(string ffmpeg, IReadOnlyList<string> files, int count, [EnumeratorCancellation] CancellationToken cancel)
    {
        var perFile = (count + files.Count - 1) / files.Count;
        using var gate = new SemaphoreSlim(Parallel);
        // One random moment in each slice of a file, so they are never all from the same scene
        var order = files.SelectMany(f =>
        {
            var info = new Lazy<Task<VideoInfo?>>(() => ReadInfoAsync(ffmpeg, f, cancel));
            return Enumerable.Range(0, perFile).Select(slice => (File: f, Info: info, Slice: slice));
        }).ToArray();
        Random.Shared.Shuffle(order);
        var shots = order.Select(o => GrabSliceAsync(o.File, o.Info, o.Slice)).ToList();
        try
        {
            foreach (var shot in shots)
                if (await shot is { } image) yield return image;
        }
        finally
        {
            // Stopped early: the others still use the gate until they notice
            try { await Task.WhenAll(shots); } catch (OperationCanceledException) { }
        }

        async Task<byte[]?> GrabSliceAsync(string file, Lazy<Task<VideoInfo?>> lazyInfo, int index)
        {
            await gate.WaitAsync(cancel);
            try
            {
                if (await lazyInfo.Value is not { } info) return null;
                var slice = info.Seconds * Portion / perFile;
                byte[]? image = null;
                for (var attempt = 0; attempt < 3 && (image == null || image.Length < info.BlankBytes); attempt++)
                {
                    var at = index * slice + Random.Shared.NextDouble() * slice;
                    var next = info.Hdr ? await FrameAsync(file, at, HdrToSdr + "scale=iw*sar:ih" + ToJpeg) : null;
                    next ??= await FrameAsync(file, at, info.Scale); // also when this ffmpeg can't convert HDR
                    if (next != null && next.Length > (image?.Length ?? 0)) image = next;
                }
                return image;
            }
            finally { gate.Release(); }
        }

        async Task<byte[]?> FrameAsync(string file, double at, string filter)
        {
            var output = (await RunAsync(ffmpeg,
            [
                "-v", "error", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", file, "-map", "0:v:0", "-an", "-sn",
                "-frames:v", "1", "-vf", filter, "-c:v", "mjpeg", "-q:v", "1", "-qmin", "1", "-f", "image2pipe", "-"
            ], cancel)).Output;
            return output.Length > 0 ? output : null;
        }
    }

    private static async Task<VideoInfo?> ReadInfoAsync(string ffmpeg, string file, CancellationToken cancel)
    {
        var log = (await RunAsync(ffmpeg, ["-hide_banner", "-i", file], cancel)).Log;
        var duration = DurationLine().Match(log);
        var video = VideoLine().Match(log);
        if (!duration.Success || !video.Success) return null;

        var seconds = int.Parse(duration.Groups[1].Value) * 3600 + int.Parse(duration.Groups[2].Value) * 60
            + double.Parse(duration.Groups[3].Value, CultureInfo.InvariantCulture);
        var height = int.Parse(video.Groups[2].Value);
        var pixels = int.Parse(video.Groups[1].Value) * (double)height;
        // HD files that don't name their colour standard use bt709; ffmpeg would guess the DVD one
        var untaggedHd = height >= 720 && !Regex.IsMatch(video.Value, "bt709|bt2020|bt470bg|smpte170m|gbr");
        return new VideoInfo(seconds, pixels * BlankDensity,
            video.Value.Contains("smpte2084") || video.Value.Contains("arib-std-b67"),
            "scale=iw*sar:ih" + (untaggedHd ? ":in_color_matrix=bt709" : "") + ToJpeg);
    }

    private static async Task<(byte[] Output, string Log)> RunAsync(string ffmpeg, string[] arguments, CancellationToken cancel)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(ffmpeg, new[] { "-nostdin" }.Concat(arguments))
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            }
        };
        // A damaged file or sleeping network drive must not hang the screenshots forever
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        process.Start();
        try
        {
            using var output = new MemoryStream();
            var log = process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardOutput.BaseStream.CopyToAsync(output, limit.Token);
            var text = await log;
            await process.WaitForExitAsync(limit.Token);
            return (output.ToArray(), text);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            cancel.ThrowIfCancellationRequested();
            return ([], "");
        }
    }
}
