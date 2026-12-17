using System.Text.Json;
using SavePop.Core;

internal static class StorageChecks
{
    public static async Task Run(DirectoryInfo root, Action<bool, string> check)
    {
        // Never inherit the interactive user's test locations.
        string[] names = ["SAVEPOP_DATA_DIR", "SAVEPOP_DOWNLOADS_DIR", "LUODIAN_DATA_DIR", "LUODIAN_DOWNLOADS_DIR"];
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (string name in names) Environment.SetEnvironmentVariable(name, null);
            await CheckMigration(root.CreateSubdirectory("profile").FullName, check);
            CheckConflicts(root.CreateSubdirectory("conflicts").FullName, check);
            CheckRecovery(root.CreateSubdirectory("recovery").FullName, check);
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static async Task CheckMigration(string folder, Action<bool, string> check)
    {
        string local = Path.Combine(folder, "Local"), downloads = Path.Combine(folder, "Downloads");
        string data = Directory.CreateDirectory(Path.Combine(local, "LuoDian")).FullName;
        string files = Directory.CreateDirectory(Path.Combine(downloads, "LuoDian")).FullName;
        string custom = Path.Combine(downloads, "LuoDian-custom");
        string title = "LuoDian 01 落点";
        Guid id = Guid.NewGuid();
        string cache = Directory.CreateDirectory(Path.Combine(files, ".luodian-work", id.ToString("N"), "direct")).FullName;
        File.WriteAllText(Path.Combine(cache, ".savepop-resume.part"), "partial");
        File.WriteAllText(Path.Combine(files, title + ".mp4"), "video");
        var first = new DownloadState(id, "https://example.org/file.mp4", title, DownloadStatus.Completed,
            100, null, Path.Combine(files, title + ".mp4"), DateTimeOffset.UtcNow, Preferences: new(files, 1080, 2));
        var second = first with { Id = Guid.NewGuid(), FilePath = Path.Combine(custom, "other.mp4"), Preferences = new(custom) };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string history = JsonSerializer.Serialize(new[] { first, second }, json);
        foreach (string file in new[] { "downloads.json", "downloads.json.bak" })
            File.WriteAllText(Path.Combine(data, file), history);
        File.WriteAllText(Path.Combine(data, "settings.json"),
            JsonSerializer.Serialize(new { downloadsDirectory = files, maximumConcurrentDownloads = 2, futureOption = 17 }));

        Environment.SetEnvironmentVariable("LUODIAN_DATA_DIR", Path.Combine(folder, "isolated"));
        check(SavePopStorage.Open(local, downloads).Data == Path.Combine(folder, "isolated"), "old test overrides still isolate data");
        Environment.SetEnvironmentVariable("SAVEPOP_DATA_DIR", Path.Combine(folder, "other"));
        check(SavePopStorage.Open(local, downloads).Data == Path.Combine(folder, "other") && Directory.Exists(data),
            "new override wins without touching the profile");
        Environment.SetEnvironmentVariable("SAVEPOP_DATA_DIR", null);
        Environment.SetEnvironmentVariable("LUODIAN_DATA_DIR", null);

        var paths = SavePopStorage.Open(local, downloads);
        check(paths.Data == Path.Combine(local, "SavePop") && paths.Downloads == Path.Combine(downloads, "SavePop") &&
            !Directory.Exists(files) && !Directory.Exists(data), "old default folders renamed");
        await using var queue = new DownloadQueue(paths.Data, paths.Downloads, folder);
        var rows = queue.Snapshot();
        var migrated = rows.Single(row => row.Id == id);
        check(rows.Count == 2 && queue.HistoryWarning is null && migrated.Title == title &&
            File.ReadAllText(migrated.FilePath!) == "video" && migrated.Preferences == new DownloadPreferences(paths.Downloads, 1080, 2),
            "saved file opens after migration and retry options survive");
        check(rows.Single(r => r.Id == second.Id).FilePath == second.FilePath, "similarly named custom locations are not rewritten");
        using var settings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(paths.Data, "settings.json")));
        check(settings.RootElement.GetProperty("downloadsDirectory").GetString() == paths.Downloads &&
            settings.RootElement.GetProperty("futureOption").GetInt32() == 17, "only the directory setting changes");
        check(File.ReadAllText(Path.Combine(paths.Downloads, ".savepop-work", id.ToString("N"), "direct", ".savepop-resume.part"))
            == "partial", "resume cache preserved");
        string backup = Path.Combine(paths.Data, "downloads.json.bak");
        check(JsonSerializer.Deserialize<DownloadState[]>(File.ReadAllBytes(backup), json)![0].FilePath == migrated.FilePath,
            "recovery copy follows renamed files");
        check(SavePopStorage.Open(local, downloads) == paths &&
            File.ReadAllText(Directory.GetFiles(paths.Data, "downloads.json.pre-savepop-*").Single()) == history,
            "repeat startup keeps one untouched original");
    }

    private static void CheckConflicts(string folder, Action<bool, string> check)
    {
        string local = Path.Combine(folder, "Local"), downloads = Path.Combine(folder, "Downloads");
        string data = Directory.CreateDirectory(Path.Combine(local, "LuoDian")).FullName;
        string current = Directory.CreateDirectory(Path.Combine(local, "SavePop")).FullName;
        string files = Directory.CreateDirectory(Path.Combine(downloads, "LuoDian")).FullName;
        string target = Directory.CreateDirectory(Path.Combine(downloads, "SavePop")).FullName;
        File.WriteAllText(Path.Combine(data, "downloads.json"), "[]");
        File.WriteAllText(Path.Combine(current, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(files, "same.mp4"), "old");
        File.WriteAllText(Path.Combine(target, "same.mp4"), "new");
        var paths = SavePopStorage.Open(local, downloads);
        check(File.ReadAllText(Path.Combine(paths.Data, "downloads.json")) == "[]" &&
            File.ReadAllText(Path.Combine(paths.Data, "settings.json")) == "{}" &&
            File.ReadAllText(Path.Combine(files, "same.mp4")) == "old" &&
            File.ReadAllText(Path.Combine(target, "same.mp4")) == "new", "no overwrites when both folders exist");
        File.WriteAllText(Path.Combine(current, "downloads.json"), "[ ]");
        SavePopStorage.Open(local, downloads);
        check(File.ReadAllText(Path.Combine(current, "downloads.json")) == "[ ]", "existing history always wins");
    }

    private static void CheckRecovery(string folder, Action<bool, string> check)
    {
        string local = Path.Combine(folder, "Local"), downloads = Path.Combine(folder, "Downloads");
        string data = Directory.CreateDirectory(Path.Combine(local, "LuoDian")).FullName;
        string files = Directory.CreateDirectory(Path.Combine(downloads, "LuoDian")).FullName;
        File.WriteAllText(Path.Combine(data, "downloads.json"), "[{");
        var blocked = SavePopStorage.Open(local, downloads);
        check(blocked.Downloads == files && File.ReadAllText(Path.Combine(blocked.Data, "downloads.json")) == "[{",
            "damaged history remains recoverable at original media paths");
        string movie = Path.Combine(files, "test.mp4");
        File.WriteAllText(movie, "movie");
        string history = Path.Combine(blocked.Data, "downloads.json");
        File.WriteAllText(history, JsonSerializer.Serialize(new[] { new { filePath = movie } }));
        Directory.Move(files, Path.Combine(downloads, "SavePop"));
        var resumed = SavePopStorage.Open(local, downloads);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(history));
        check(doc.RootElement[0].GetProperty("filePath").GetString() == Path.Combine(resumed.Downloads, "test.mp4"),
            "migration resumes after a stop between folder and metadata changes");
    }
}
