using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TouchCenter.Services;

internal enum UpdateCheckStatus
{
    UpToDate,
    Newer,
    Failed
}

internal sealed class UpdateCheckResult
{
    public UpdateCheckStatus Status { get; init; }
    public string CurrentTag { get; init; } = "";
    public string LatestTag { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string Message { get; init; } = "";
}

/// <summary>
/// Tiny "check for updates" helper. No embedded browser, no background polling, no extra packages:
/// only when the user clicks 检查更新 it sends one HTTPS GET to GitHub's public releases API, reads
/// the latest tag_name / html_url with System.Text.Json, and disposes the HttpClient right away.
/// Links (repository, download page) are handed to the system default browser via ShellExecute.
/// </summary>
internal static class UpdateChecker
{
    public const string RepoUrl = "https://github.com/nyaawa/TouchCenter";
    public const string ReleasesPageUrl = RepoUrl + "/releases/latest";
    private const string LatestReleaseApi = "https://api.github.com/repos/nyaawa/TouchCenter/releases/latest";

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "0.5.0" : v.ToString(3);
        }
    }

    public static string CurrentTag => "v" + CurrentVersion;

    /// <summary>Open an http(s) link in the user's default browser (external process, nothing stays in our process memory).</summary>
    public static void OpenUrl(string url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            AppLog.Info("OpenUrl: " + url);
        }
        catch (Exception ex)
        {
            AppLog.Info("OpenUrl failed: " + ex.Message);
        }
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        string currentTag = CurrentTag;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(6) };
            using var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.TryAddWithoutValidation("User-Agent", "TouchCenter/" + CurrentVersion);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return Fail(currentTag, global::TouchCenter.Services.Loc.T("还没有已发布的版本"));
            if ((int)resp.StatusCode == 403 || (int)resp.StatusCode == 429)
                return Fail(currentTag, global::TouchCenter.Services.Loc.T("GitHub 暂时限制了查询次数，请稍后再试，或打开仓库手动查看"));
            if (!resp.IsSuccessStatusCode)
                return Fail(currentTag, global::TouchCenter.Services.Loc.F("GitHub 返回 HTTP {0}",(int)resp.StatusCode));

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
            var root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? (tagEl.GetString() ?? "").Trim()
                : "";
            if (tag.Length == 0) return Fail(currentTag, global::TouchCenter.Services.Loc.T("GitHub 返回的数据里没有版本号"));

            string url = root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? (urlEl.GetString() ?? "").Trim()
                : "";
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) url = ReleasesPageUrl;

            string latestTag = tag[0] is 'v' or 'V' ? tag : "v" + tag;
            var current = ParseVersion(currentTag);
            var latest = ParseVersion(tag);
            bool newer = current != null && latest != null
                ? latest > current
                : !string.Equals(tag.TrimStart('v', 'V'), currentTag.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);

            AppLog.Info($"Update check: current={currentTag} latest={tag} result={(newer ? "newer" : "up-to-date")}");
            return newer
                ? new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Newer,
                    CurrentTag = currentTag,
                    LatestTag = latestTag,
                    DownloadUrl = url,
                    Message = global::TouchCenter.Services.Loc.F("发现新版本 {0}（当前 {1}），可点「打开下载页」查看。",latestTag,currentTag)
                }
                : new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    CurrentTag = currentTag,
                    LatestTag = latestTag,
                    DownloadUrl = url,
                    Message = global::TouchCenter.Services.Loc.F("当前已是最新版本（{0}）。",currentTag)
                };
        }
        catch (OperationCanceledException)
        {
            return Fail(currentTag, ct.IsCancellationRequested ? global::TouchCenter.Services.Loc.T("已取消") : global::TouchCenter.Services.Loc.T("连接超时，请检查网络后重试"));
        }
        catch (HttpRequestException ex)
        {
            return Fail(currentTag, global::TouchCenter.Services.Loc.T("无法连接 GitHub，请检查网络后重试（") + Shorten(ex.Message) + "）");
        }
        catch (Exception ex)
        {
            return Fail(currentTag, Shorten(ex.Message));
        }
    }

    private static UpdateCheckResult Fail(string currentTag, string detail)
    {
        string message = global::TouchCenter.Services.Loc.T("检查失败：") + detail;
        AppLog.Info("Update check: " + message);
        return new UpdateCheckResult
        {
            Status = UpdateCheckStatus.Failed,
            CurrentTag = currentTag,
            Message = message
        };
    }

    private static string Shorten(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return global::TouchCenter.Services.Loc.T("未知错误");
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 72 ? s : s.Substring(0, 72) + "…";
    }

    private static Version? ParseVersion(string tag)
    {
        string s = (tag ?? "").Trim().TrimStart('v', 'V');
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) s = s.Substring(0, cut);
        if (!Version.TryParse(s, out var v)) return null;
        return new Version(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }
}

/// <summary>
/// Wires a 检查更新 button, a status TextBlock and an optional 打开下载页 button in any window.
/// Kept tiny on purpose: the network request only exists between click and answer.
/// </summary>
internal sealed class UpdateCheckPresenter
{
    private static readonly Brush NormalBrush = Freeze(0xE6, 0xE6, 0xE6);
    private static readonly Brush NewerBrush = Freeze(0x7C, 0xE3, 0x9C);
    private static readonly Brush FailedBrush = Freeze(0xFF, 0xA6, 0xA6);

    private readonly Button _check;
    private readonly TextBlock _status;
    private readonly Button? _open;
    private bool _busy;
    private string _downloadUrl = "";

    public UpdateCheckPresenter(Button check, TextBlock status, Button? openDownload)
    {
        _check = check;
        _status = status;
        _open = openDownload;
        _check.Click += Check_Click;
        if (_open != null)
        {
            _open.Visibility = Visibility.Collapsed;
            _open.Click += (_, _) =>
            {
                if (_downloadUrl.Length > 0) UpdateChecker.OpenUrl(_downloadUrl);
            };
        }
    }

    public void ShowInfo(string text)
    {
        _status.Text = text;
        _status.Foreground = NormalBrush;
        _status.Visibility = Visibility.Visible;
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        _check.IsEnabled = false;
        _check.Content = global::TouchCenter.Services.Loc.T("正在检查…");
        _downloadUrl = "";
        if (_open != null) _open.Visibility = Visibility.Collapsed;
        ShowInfo(global::TouchCenter.Services.Loc.T("正在查询 GitHub 上的最新版本…"));
        try
        {
            var result = await UpdateChecker.CheckAsync();
            if (!_check.IsLoaded) return; // window closed while the request was in flight
            _status.Text = result.Message;
            _status.Foreground = result.Status switch
            {
                UpdateCheckStatus.Newer => NewerBrush,
                UpdateCheckStatus.Failed => FailedBrush,
                _ => NormalBrush
            };
            _status.Visibility = Visibility.Visible;
            if (result.Status == UpdateCheckStatus.Newer && result.DownloadUrl.Length > 0)
            {
                _downloadUrl = result.DownloadUrl;
                if (_open != null) _open.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _busy = false;
            _check.IsEnabled = true;
            _check.Content = global::TouchCenter.Services.Loc.T("检查更新");
        }
    }

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
