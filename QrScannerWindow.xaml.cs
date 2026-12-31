using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using TouchCenter.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace TouchCenter;

/// <summary>
/// Self-contained QR scanner: decode a QR code from the screen, an image file, or the webcam.
/// Nothing leaves the machine. The camera only runs after the user presses "打开摄像头".
/// </summary>
public partial class QrScannerWindow : Window
{
    private readonly DispatcherTimer _frameTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private bool _cameraBusy;
    private bool _frameBusy;
    private bool _decodeBusy;
    private bool _closed;
    private long _lastDecodeTick;

    public QrScannerWindow()
    {
        InitializeComponent();
        TouchFeedbackGuard.Apply(this);
        _frameTimer.Tick += async (_, _) => await GrabFrameAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _frameTimer.Stop();
            _ = StopCameraCoreAsync();
        };
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void SetStatus(string text) => StatusText.Text = text;

    private void Display(string? text)
    {
        ResultBox.Text = text ?? "";
        if (text == null)
            SetStatus(global::TouchCenter.Services.Loc.T("没有找到二维码，请调整距离或选择更清晰的图片。"));
        else
            SetStatus(global::TouchCenter.Services.Loc.T("识别成功。可以复制内容，或打开 http/https 链接。"));
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        string text = ResultBox.Text;
        if (text.Length == 0)
        {
            SetStatus(global::TouchCenter.Services.Loc.T("还没有可复制的内容。"));
            return;
        }
        try
        {
            Clipboard.SetText(text);
            SetStatus(global::TouchCenter.Services.Loc.T("已复制到剪贴板。"));
        }
        catch (Exception ex)
        {
            SetStatus(global::TouchCenter.Services.Loc.T("复制失败：") + ex.Message);
        }
    }

    private void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        string text = ResultBox.Text.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            SystemActions.OpenUri(uri.AbsoluteUri);
            SetStatus(global::TouchCenter.Services.Loc.T("已在默认浏览器打开链接。"));
        }
        else
        {
            SetStatus(global::TouchCenter.Services.Loc.T("识别内容不是 http / https 链接。"));
        }
    }

    // ------------------------------------------------------------------ screen

    private async void Screen_Click(object sender, RoutedEventArgs e)
    {
        if (_cameraBusy || _closed) return;
        await StopCameraAsync();
        try
        {
            Hide();
            await Task.Delay(280);
            string? text = await Task.Run(() => QrDecoder.DecodeScreen());
            if (_closed) return;
            Show();
            Activate();
            Display(text);
        }
        catch (Exception ex)
        {
            AppLog.Info("QrScanner screen decode failed: " + ex.Message);
            if (!_closed && !IsVisible) Show();
            SetStatus(global::TouchCenter.Services.Loc.T("无法读取屏幕：") + ex.Message);
        }
    }

    // ------------------------------------------------------------------ image file

    private async void Image_Click(object sender, RoutedEventArgs e)
    {
        if (_cameraBusy || _closed) return;
        await StopCameraAsync();
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = global::TouchCenter.Services.Loc.T("选择二维码图片"),
                Filter = global::TouchCenter.Services.Loc.T("图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|所有文件|*.*"),
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true || _closed) return;
            SetStatus(global::TouchCenter.Services.Loc.T("正在识别图片…"));
            string path = dialog.FileName;
            string? text = await Task.Run(() =>
            {
                try { return QrDecoder.DecodeFile(path); }
                catch (Exception ex) { AppLog.Info("QrScanner image read failed: " + ex.Message); return null; }
            });
            if (_closed) return;
            Display(text);
        }
        catch (Exception ex)
        {
            AppLog.Info("QrScanner image failed: " + ex.Message);
            SetStatus(global::TouchCenter.Services.Loc.T("无法识别图片：") + ex.Message);
        }
    }

    // ------------------------------------------------------------------ camera

    private async void Camera_Click(object sender, RoutedEventArgs e)
    {
        if (_cameraBusy || _closed) return;
        _cameraBusy = true;
        CameraButton.IsEnabled = false;
        try
        {
            if (_capture != null)
            {
                await StopCameraCoreAsync();
                SetStatus(global::TouchCenter.Services.Loc.T("摄像头已关闭。"));
                return;
            }

            SetStatus(global::TouchCenter.Services.Loc.T("正在打开摄像头…"));
            var capture = new MediaCapture();
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            });

            var source = capture.FrameSources.Values.FirstOrDefault(x =>
                x.Info.SourceKind == MediaFrameSourceKind.Color &&
                x.Info.MediaStreamType is MediaStreamType.VideoPreview or MediaStreamType.VideoRecord);
            if (source == null)
            {
                capture.Dispose();
                SetStatus(global::TouchCenter.Services.Loc.T("未找到彩色摄像头视频源。"));
                return;
            }

            try
            {
                var format = source.SupportedFormats
                    .Where(f => f.VideoFormat.Width <= 1280 && f.VideoFormat.Height <= 720)
                    .OrderBy(f => Math.Abs((long)f.VideoFormat.Width - 640))
                    .ThenBy(f => Math.Abs(f.FrameRate.Numerator / (double)Math.Max(1, f.FrameRate.Denominator) - 30))
                    .FirstOrDefault();
                if (format != null) await source.SetFormatAsync(format);
            }
            catch (Exception ex)
            {
                AppLog.Info("QrScanner format selection skipped: " + ex.Message);
            }

            var video = source.CurrentFormat.VideoFormat;
            double ratio = Math.Min(640d / Math.Max(1, video.Width), 480d / Math.Max(1, video.Height));
            if (ratio > 1) ratio = 1;
            var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8, new BitmapSize
            {
                Width = (uint)Math.Max(1, Math.Round(video.Width * ratio)),
                Height = (uint)Math.Max(1, Math.Round(video.Height * ratio))
            });
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            var startStatus = await reader.StartAsync();
            if (startStatus != MediaFrameReaderStartStatus.Success)
            {
                reader.Dispose();
                capture.Dispose();
                SetStatus(global::TouchCenter.Services.Loc.T("摄像头视频流启动失败。"));
                return;
            }

            if (_closed)
            {
                try { await reader.StopAsync(); } catch { }
                reader.Dispose();
                capture.Dispose();
                return;
            }

            _capture = capture;
            _reader = reader;
            _lastDecodeTick = 0;
            PreviewHint.Visibility = Visibility.Collapsed;
            CameraButtonText.Text = global::TouchCenter.Services.Loc.T("关闭摄像头");
            SetStatus(global::TouchCenter.Services.Loc.T("摄像头识别中，请将二维码放入画面。"));
            _frameTimer.Start();
        }
        catch (Exception ex)
        {
            AppLog.Info("QrScanner camera failed: " + ex.Message);
            SetStatus(global::TouchCenter.Services.Loc.T("摄像头不可用：") + ex.Message);
        }
        finally
        {
            _cameraBusy = false;
            if (!_closed) CameraButton.IsEnabled = true;
        }
    }

    private Task StopCameraAsync()
    {
        return StopCameraCoreAsync();
    }

    private async Task StopCameraCoreAsync()
    {
        _frameTimer.Stop();
        var reader = _reader;
        var capture = _capture;
        _reader = null;
        _capture = null;
        if (reader != null)
        {
            try { await reader.StopAsync(); } catch { }
            try { reader.Dispose(); } catch { }
        }
        if (capture != null)
        {
            try { capture.Dispose(); } catch { }
        }
        if (!_closed)
        {
            if (CameraButtonText != null) CameraButtonText.Text = global::TouchCenter.Services.Loc.T("打开摄像头");
            if (PreviewImage != null) PreviewImage.Source = null;
            if (PreviewHint != null) PreviewHint.Visibility = Visibility.Visible;
        }
    }

    private async Task GrabFrameAsync()
    {
        if (_frameBusy || _reader == null || _closed) return;
        _frameBusy = true;
        try
        {
            using var frame = _reader.TryAcquireLatestFrame();
            using var raw = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (raw == null) return;

            using var converted = raw.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && raw.BitmapAlphaMode == BitmapAlphaMode.Premultiplied
                ? null
                : SoftwareBitmap.Convert(raw, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var bitmap = converted ?? raw;
            int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
            if (w <= 0 || h <= 0) return;

            var pixels = new byte[w * h * 4];
            bitmap.CopyToBuffer(pixels.AsBuffer());
            var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            source.Freeze();
            PreviewImage.Source = source;

            long now = Environment.TickCount64;
            if (!_decodeBusy && now - _lastDecodeTick >= 300)
            {
                _lastDecodeTick = now;
                _decodeBusy = true;
                try
                {
                    string? text = await Task.Run(() => QrDecoder.Decode(pixels, w, h));
                    if (!_closed && text != null)
                    {
                        Display(text);
                        await StopCameraCoreAsync();
                    }
                }
                finally
                {
                    _decodeBusy = false;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Info("QrScanner frame failed: " + ex.Message);
            if (!_closed)
            {
                await StopCameraCoreAsync();
                SetStatus(global::TouchCenter.Services.Loc.T("无法读取摄像头：") + ex.Message);
            }
        }
        finally
        {
            _frameBusy = false;
        }
    }
}
