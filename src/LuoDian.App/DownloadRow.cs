using System.ComponentModel;
using System.Windows.Media;
using LuoDian.Core;

namespace LuoDian.App;

public sealed class DownloadRow : INotifyPropertyChanged
{
    private static readonly Brush Quiet = Brush(0x65, 0x6D, 0x79);
    private static readonly Brush Working = Brush(0x25, 0x55, 0xBE);
    private static readonly Brush Success = Brush(0x2E, 0x6B, 0x58);
    private static readonly Brush Failure = Brush(0x9A, 0x35, 0x35);
    private DownloadState state;

    public DownloadRow(DownloadState state) => this.state = state;

    public Guid Id => state.Id;
    public string Title => state.Title;
    public DownloadStatus Status => state.Status;
    public double Percent => Math.Clamp(state.Percent ?? 0, 0, 100);
    public bool HasProgress => Status == DownloadStatus.Downloading && state.Percent.HasValue;
    public string Error => HasError ? state.Detail ?? "请重试该视频" : "";
    public bool HasError => Status == DownloadStatus.Failed;
    public string? FilePath => state.FilePath;
    public bool CanShowFile => Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(FilePath);
    public bool IsActive => IsWaitingOrRunning(Status);
    public DateTimeOffset SortTime => state.CompletedAt ?? state.CreatedAt;
    public string AccessibleName => $"{Title}，{StatusLabel}";
    public string Summary
    {
        get
        {
            if (IsActive && !string.IsNullOrWhiteSpace(state.Detail))
            {
                return state.Detail;
            }

            var time = SortTime.ToLocalTime();
            var label = time.Date == DateTime.Today ? time.ToString("HH:mm") : time.ToString("M月d日 HH:mm");
            return Uri.TryCreate(state.Url, UriKind.Absolute, out var uri) ? $"{uri.Host}  ·  {label}" : label;
        }
    }

    public string StatusLabel => Status switch
    {
        DownloadStatus.Queued => "等待下载",
        DownloadStatus.Preparing => "正在解析",
        DownloadStatus.Downloading when HasProgress => $"{Percent:0}%",
        DownloadStatus.Downloading => "下载中",
        DownloadStatus.Completed => "已完成",
        DownloadStatus.Failed => "下载失败",
        _ => ""
    };

    public Brush StatusColor => Status switch
    {
        DownloadStatus.Downloading => Working,
        DownloadStatus.Completed => Success,
        DownloadStatus.Failed => Failure,
        _ => Quiet
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool Update(DownloadState updated)
    {
        if (state == updated)
        {
            return false;
        }

        var sortTime = SortTime;
        var status = Status;
        state = updated;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        return SortTime != sortTime || Status != status;
    }

    internal static bool IsWaitingOrRunning(DownloadStatus status) =>
        status is DownloadStatus.Queued or DownloadStatus.Preparing or DownloadStatus.Downloading;

    private static Brush Brush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
