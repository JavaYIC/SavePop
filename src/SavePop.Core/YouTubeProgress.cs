using System.Globalization;
using System.Text.Json;

namespace SavePop.Core;

// yt-dlp starts a new counter for each selected format. A fragment estimate is
// neither the length of that track nor the length of the complete download.
internal sealed class YouTubeProgress
{
    public const string PlanPrefix = "SAVEPOP_PLAN:";
    public const string PlanTemplate = "before_dl:" + PlanPrefix +
        "%(height)s:%(fps)s:%(protocol)s:%(requested_formats.:.{format_id,protocol,vcodec,filesize,filesize_approx})j";
    public const string Template = "%(info.format_id)s:%(progress.downloaded_bytes)s:%(progress.total_bytes)s:" +
        "%(progress.speed)s:%(progress.fragment_index)s:%(progress.fragment_count)s:%(progress.status)s:%(info.vcodec)s";

    private sealed class Track(double? size, bool fragmented, bool audio)
    {
        public double? Size { get; set; } = size;
        public double? InitialBytes { get; set; }
        public bool Fragmented { get; } = fragmented;
        public bool Audio { get; } = audio;
        public double Fraction { get; set; }
        public bool Finished { get; set; }
    }

    private readonly Dictionary<string, Track> tracks = new(StringComparer.Ordinal);
    private bool single;
    private bool fragmentedVideo;
    private double? displayed;
    public int? Height { get; private set; }
    public double? Fps { get; private set; }
    public bool UsesHls { get; private set; }
    public bool IncompleteVideo { get; private set; }

    private static double? Number(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
        double.IsFinite(n) && n >= 0 ? n : null;

    private static double? Size(JsonElement item, string name) =>
        item.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number &&
        field.TryGetDouble(out double bytes) && double.IsFinite(bytes) && bytes > 0 ? bytes : null;

    public void ReadPlan(string line)
    {
        string[] fields = line.Split(':', 4);
        if (fields.Length != 4) return;
        if (int.TryParse(fields[0], out int height) && height > 0) Height = height;
        Fps = Number(fields[1]);
        UsesHls = fields[2].Contains("m3u8", StringComparison.Ordinal);
        fragmentedVideo = UsesHls || fields[2].Contains("dash", StringComparison.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(fields[3]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            single = doc.RootElement.GetArrayLength() == 0 && !fields[2].Contains('+');
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("format_id", out var id) || id.ValueKind != JsonValueKind.String)
                    continue;
                string protocol = item.TryGetProperty("protocol", out var p) ? p.ToString() : "";
                bool audio = item.TryGetProperty("vcodec", out var v) && v.ToString() == "none";
                tracks[id.GetString()!] = new Track(Size(item, "filesize") ?? Size(item, "filesize_approx"),
                    protocol.Contains("m3u8") || protocol.Contains("dash"), audio);
            }
        }
        catch (JsonException) { /* Missing metadata leaves progress indeterminate. */ }
    }

    public DownloadProgress? Read(string line)
    {
        string[] fields = line.Split(':', 8);
        if (fields.Length != 8) return null;
        var received = Number(fields[1]);
        var total = Number(fields[2]);
        var speed = Number(fields[3]);
        var index = Number(fields[4]);
        var count = Number(fields[5]);
        bool audio = fields[7] == "none";
        bool finished = fields[6] == "finished";
        TimeSpan? remaining = null;
        if (single && tracks.Count == 0)
            tracks[fields[0]] = new Track(null, fragmentedVideo, audio);
        if (tracks.TryGetValue(fields[0], out var track))
        {
            if (track.Audio && tracks.Values.Any(t => !t.Audio && !t.Finished))
                IncompleteVideo = true;
            bool fragments = track.Fragmented || count > 0 || index > 0;
            if (!fragments && total > 0) track.Size = total;
            if (fragments && count > 1 && index == 0 && received > 0)
                track.InitialBytes ??= received;
            double? fraction = fragments
                ? count > 1 && index >= 0 && index <= count ? index / count : null
                : total > 0 && received <= total ? received / total : null;
            // The final HLS callback can omit both counters. An unchanged init segment isn't a track.
            if (finished && fragments && (index < count || received <= track.InitialBytes)) IncompleteVideo = true;
            if (finished && !fragments && received < total) IncompleteVideo = true;
            track.Finished |= finished;
            if (finished || fraction is not null)
            {
                track.Fraction = finished ? 1 : Math.Max(track.Fraction, fraction!.Value);
                double? combined = single ? track.Fraction : null;
                if (tracks.Values.All(t => t.Size > 0))
                {
                    double size = tracks.Values.Sum(t => t.Size!.Value);
                    double done = tracks.Values.Sum(t => t.Size!.Value * t.Fraction);
                    combined = done / size;
                    if (!finished && !IncompleteVideo && speed > 0 && (size - done) / speed.Value is > 0 and < 31536000)
                        remaining = TimeSpan.FromSeconds((size - done) / speed.Value);
                }
                if (combined is { } value && double.IsFinite(value) && !IncompleteVideo)
                    displayed = Math.Clamp(value * 100, 0, 99);
            }
        }
        string detail = audio ? "正在下载音频" : "正在下载视频";
        if (displayed is null && count > 1 && index >= 0 && index <= count)
            detail += $" · 分片 {index:0}/{count:0}";
        return new(DownloadStatus.Downloading, IncompleteVideo ? null : displayed,
            !finished && speed > 0 ? speed : null, remaining, detail);
    }
}
