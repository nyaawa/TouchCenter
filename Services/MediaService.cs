using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace TouchCenter.Services;

internal sealed class MediaSnapshot
{
    public bool HasSession { get; set; }
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string SourceApp { get; set; } = "";
    public bool IsPlaying { get; set; }
    public bool CanPrevious { get; set; }
    public bool CanPlayPause { get; set; }
    public bool CanNext { get; set; }
    public byte[]? Thumbnail { get; set; }
}

/// <summary>Reads and controls the current system media session through GSMTC (Windows.Media.Control).</summary>
internal sealed class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    private async Task<GlobalSystemMediaTransportControlsSessionManager?> EnsureManagerAsync()
    {
        if (_manager != null) return _manager;
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch (Exception ex)
        {
            AppLog.Info("Media manager failed: " + ex.Message);
            _manager = null;
        }
        return _manager;
    }

    public async Task<MediaSnapshot> RefreshAsync()
    {
        var snap = new MediaSnapshot();
        try
        {
            var manager = await EnsureManagerAsync();
            if (manager == null) return snap;

            var session = manager.GetCurrentSession();
            _session = session;
            if (session == null) return snap;

            var info = session.GetPlaybackInfo();
            var controls = info?.Controls;
            snap.HasSession = true;
            snap.IsPlaying = info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            snap.CanPrevious = controls?.IsPreviousEnabled ?? false;
            snap.CanPlayPause = controls?.IsPlayPauseToggleEnabled ?? false;
            snap.CanNext = controls?.IsNextEnabled ?? false;
            snap.SourceApp = session.SourceAppUserModelId ?? "";

            var props = await session.TryGetMediaPropertiesAsync();
            if (props != null)
            {
                snap.Title = props.Title ?? "";
                snap.Artist = props.Artist ?? "";
                snap.AlbumArtist = props.AlbumArtist ?? "";
                try
                {
                    var thumbRef = props.Thumbnail;
                    if (thumbRef != null)
                    {
                        using var stream = await thumbRef.OpenReadAsync();
                        if (stream != null && stream.Size > 0 && stream.Size < 8 * 1024 * 1024)
                        {
                            using var ms = new MemoryStream();
                            using (var read = stream.AsStreamForRead())
                            {
                                await read.CopyToAsync(ms);
                            }
                            snap.Thumbnail = ms.ToArray();
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Info("Media thumbnail failed: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("Media refresh failed: " + ex.Message);
        }
        return snap;
    }

    public async Task<bool> TogglePlayPauseAsync()
    {
        try
        {
            var s = _manager?.GetCurrentSession() ?? _session;
            return s != null && await s.TryTogglePlayPauseAsync();
        }
        catch (Exception ex) { AppLog.Info("Media play/pause failed: " + ex.Message); return false; }
    }

    public async Task<bool> NextAsync()
    {
        try
        {
            var s = _manager?.GetCurrentSession() ?? _session;
            return s != null && await s.TrySkipNextAsync();
        }
        catch (Exception ex) { AppLog.Info("Media next failed: " + ex.Message); return false; }
    }

    public async Task<bool> PreviousAsync()
    {
        try
        {
            var s = _manager?.GetCurrentSession() ?? _session;
            return s != null && await s.TrySkipPreviousAsync();
        }
        catch (Exception ex) { AppLog.Info("Media previous failed: " + ex.Message); return false; }
    }
}
