// Copyright © 2017-2026 QL-Win Contributors
//
// This file is part of QuickLook program.
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using QuickLook.Common.Annotations;
using QuickLook.Common.Helpers;
using QuickLook.Common.Plugin;
using QuickLook.MediaInfo;
using QuickLook.MediaInfo.Core;
using QuickLook.Plugin.VideoViewer.AudioTrack;
using QuickLook.Plugin.VideoViewer.LyricTrack;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using UtfUnknown;

namespace QuickLook.Plugin.VideoViewer;

public partial class ViewerPanel : UserControl, IDisposable, INotifyPropertyChanged
{
    private const double TicksPerSecond = 10000000d;
    private static readonly double[] SpeedSteps = { 0.5, 1.0, 1.5, 2.0, 2.5, 3.0, 4.0 };

    private readonly ContextObject _context;
    private BitmapSource _coverArt;
    private DispatcherTimer _lyricTimer;
    private LrcLine[] _lyricLines;
    private MidiPlayer _midiPlayer;
    private MpvPlayer _mpv;

    private bool _hasVideo;
    private bool _isPlaying;
    private bool _wasPlaying;
    private double? _pendingSeekTicks;
    private Point _seekDownPoint;
    private bool _shouldLoop;
    private bool _useHardwareAcceleration;
    private double _linearVolume = 1d;
    private double _playbackSpeed = 1d;
    private string _speedText = "1.0x";
    private long _mediaPositionTicks;
    private long _mediaDurationTicks;
    private bool _disposed;
    private string _mediaPath;
    private HwndSource _hwndSource;
    private HwndSourceHook _hwndHook;

    public ViewerPanel(ContextObject context)
    {
        InitializeComponent();

        // No GlassLayer: it applies two blur passes over the video and was a
        // major source of "trailing" on 10-bit 50fps clips. mpv also owns a
        // Win32 child window, so WPF blur/airspace must not sit on top of it.

        _context = context;

        ShouldLoop = SettingHelper.Get("ShouldLoop", false, "QuickLook.Plugin.VideoViewer");
        _playbackSpeed = LoadSavedSpeed();
        SpeedText = FormatSpeed(_playbackSpeed);
        // Use a dedicated key: the old LAV backend key may be False from the
        // DXVA2 era and should not silently disable mpv's D3D11 decoding.
        UseHardwareAcceleration = SettingHelper.Get("UseHardwareAccelerationMpv", true, "QuickLook.Plugin.VideoViewer");

        var translationFile = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "Translations.config");
        // Force the Chinese strings the user expects; XAML already carries the same text as design-time fallback.
        var zhCN = CultureInfo.GetCultureInfo("zh-CN");
        buttonPlayPause.ToolTip = TranslationHelper.Get("BTN_PlayPause", translationFile, zhCN, "播放/暂停");
        buttonLoop.ToolTip = TranslationHelper.Get("BTN_Loop", translationFile, zhCN, "循环");
        buttonHardwareAcceleration.ToolTip = TranslationHelper.Get("BTN_HardwareAcceleration", translationFile, zhCN, "硬件/软件解码");
        buttonMute.ToolTip = TranslationHelper.Get("BTN_Volume", translationFile, zhCN, "音量");

        buttonPlayPause.Click += TogglePlayPause;
        buttonLoop.Click += ToggleShouldLoop;
        buttonHardwareAcceleration.Click += ToggleHardwareAcceleration;
        buttonSeekBack.Click += (_, _) => { _mpv?.Send("seek", -5d, "relative"); ShowToast("后退 5 秒"); };
        buttonSeekForward.Click += (_, _) => { _mpv?.Send("seek", 5d, "relative"); ShowToast("前进 5 秒"); };
        buttonFrameBack.Click += (_, _) => { _mpv?.Send("frame-back-step"); ShowToast("上一帧"); };
        buttonFrameStep.Click += (_, _) => { _mpv?.Send("frame-step"); ShowToast("下一帧"); };
        buttonScreenshot.Click += TakeScreenshot;
        buttonSubtitle.Click += (_, _) => { _mpv?.Send("cycle", "sid"); ShowToast("字幕已切换"); };
        buttonSpeed.Click += (_, _) =>
        {
            // Set placement explicitly at open time. A XAML ElementName binding
            // on ContextMenu is unreliable (different namescope) and made the
            // menu drift to the_screen corner instead of above the button.
            speedMenu.PlacementTarget = buttonSpeed;
            speedMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            speedMenu.IsOpen = true;
        };
        buttonTime.Click += (_, _) => buttonTime.Tag = (string)buttonTime.Tag == "Time" ? "Remaining" : "Time";
        buttonMute.Click += (_, _) =>
        {
            volumeSliderLayer.Visibility = Visibility.Visible;
            ShowToast($"音量 {Math.Round(LinearVolume * 100d)}%");
        };
        volumeSliderLayer.MouseDown += (_, _) => volumeSliderLayer.Visibility = Visibility.Collapsed;
        volumeSlider.PreviewMouseUp += (_, _) => ChangeVolumeTo(volumeSlider.Value);

        sliderProgress.PreviewMouseDown += (sender, e) =>
        {
            var slider = (Slider)sender;
            _wasPlaying = IsPlaying;
            _seekDownPoint = e.GetPosition(slider);
            _pendingSeekTicks = GetSliderValueAt(slider, _seekDownPoint);
            _mpv?.Send("set_property", "pause", true);
            // Seek on press so a click works even if the mouse-up is consumed.
            _mpv?.Send("seek", _pendingSeekTicks.Value / TicksPerSecond, "absolute+exact");
        };
        sliderProgress.PreviewMouseUp += (sender, e) =>
        {
            var slider = (Slider)sender;
            var moved = Math.Abs(e.GetPosition(slider).X - _seekDownPoint.X) > 3d;
            if (moved)
                _mpv?.Send("seek", slider.Value / TicksPerSecond, "absolute+exact");

            _pendingSeekTicks = null;
            if (_wasPlaying) _mpv?.Send("set_property", "pause", false);
            ShowToast("已跳转");
        };

        // Keyboard shortcuts are intentionally disabled for the preview: they
        // conflict with QuickLook's own Space/Esc handling. All playback
        // controls are mouse-driven (buttons, progress bar, volume slider).
        // PreviewMouseWheel does not fire over the WindowsFormsHost child area.
        // Hook the top-level window's WndProc so WM_MOUSEWHEEL is caught for the
        // whole preview, including the video surface.
        Loaded += (_, _) =>
        {
            Focus();
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            if (_hwndSource != null)
            {
                _hwndHook = OnWindowMessage;
                _hwndSource.AddHook(_hwndHook);
            }
        };
        Unloaded += (_, _) => DetachWindowHook();
    }

    private void DetachWindowHook()
    {
        if (_hwndSource != null && _hwndHook != null)
        {
            _hwndSource.RemoveHook(_hwndHook);
            _hwndHook = null;
        }
        _hwndSource = null;
    }

    private static double GetSliderValueAt(Slider slider, Point position)
    {
        if (slider.Maximum <= slider.Minimum || slider.ActualWidth <= 0d)
            return slider.Value;

        var ratio = Math.Max(0d, Math.Min(1d, position.X / slider.ActualWidth));
        return slider.Minimum + ratio * (slider.Maximum - slider.Minimum);
    }

    private const int WM_MOUSEWHEEL = 0x020A;

    private static short HiWord(IntPtr value) =>
        unchecked((short)(((long)value >> 16) & 0xFFFF));

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_MOUSEWHEEL || _mpv == null || !_mpv.IsRunning || _disposed)
            return IntPtr.Zero;

        // Wheel over the bottom control bar -> seek; over the video -> volume.
        // lParam is screen coords for WM_MOUSEWHEEL.
        var screenY = (short)(((long)lParam >> 16) & 0xFFFF);
        var screenX = (short)((long)lParam & 0xFFFF);
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var pt = new Point(screenX, screenY);

        var overControlBar = false;
        if (volumeSliderLayer.Visibility != Visibility.Visible)
        {
            try
            {
                var barTop = videoControlContainer.PointToScreen(new Point(0, 0)).Y;
                overControlBar = pt.Y >= barTop;
            }
            catch (InvalidOperationException)
            {
                overControlBar = true;
            }
        }

        var delta = HiWord(wParam); // 120 = up, -120 = down
        if (overControlBar && volumeSliderLayer.Visibility != Visibility.Visible)
        {
            var step = ctrl ? 20d : 5d;
            var forward = delta < 0;
            _mpv.Send("seek", forward ? step : -step, "keyframes");
            ShowToast(forward ? $"前进 {step:0} 秒" : $"后退 {step:0} 秒");
        }
        else
        {
            // Video surface or volume popup: wheel UP (delta>0) raises volume,
            // wheel DOWN lowers it (conventional direction).
            var volStep = ctrl ? 0.10d : 0.05d;
            ChangeVolume(delta > 0 ? volStep : -volStep);
        }
        handled = true;
        return IntPtr.Zero;
    }

    private partial void LoadAndInsertGlassLayer();

    public bool HasVideo
    {
        get => _hasVideo;
        private set
        {
            if (value == _hasVideo) return;
            _hasVideo = value;
            OnPropertyChanged();
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (value == _isPlaying) return;
            _isPlaying = value;
            OnPropertyChanged();
        }
    }

    public bool ShouldLoop
    {
        get => _shouldLoop;
        private set
        {
            if (value == _shouldLoop) return;
            _shouldLoop = value;
            OnPropertyChanged();
        }
    }

    public bool UseHardwareAcceleration
    {
        get => _useHardwareAcceleration;
        private set
        {
            if (value == _useHardwareAcceleration) return;
            _useHardwareAcceleration = value;
            OnPropertyChanged();
        }
    }

    public BitmapSource CoverArt
    {
        get => _coverArt;
        private set
        {
            if (ReferenceEquals(value, _coverArt) || value == null) return;
            _coverArt = value;
            OnPropertyChanged();
        }
    }

    public double LinearVolume
    {
        get => _linearVolume;
        private set
        {
            if (Math.Abs(value - _linearVolume) < 0.000001d) return;
            _linearVolume = value;
            OnPropertyChanged();
        }
    }

    public string SpeedText
    {
        get => _speedText;
        private set
        {
            if (value == _speedText) return;
            _speedText = value;
            OnPropertyChanged();
        }
    }

    private static string FormatSpeed(double speed) => $"{speed:0.0}x";

    private static double LoadSavedSpeed()
    {
        var raw = SettingHelper.Get("PlaybackSpeed", "1", "QuickLook.Plugin.VideoViewer");
        if (!double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var saved)) return 1.0;
        // Only accept one of the offered steps; anything else falls back to 1.0.
        return Array.IndexOf(SpeedSteps, saved) >= 0 ? saved : 1.0;
    }

    public long MediaPositionTicks
    {
        get => _mediaPositionTicks;
        private set
        {
            if (value == _mediaPositionTicks) return;
            _mediaPositionTicks = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MediaRemainingTicks));
        }
    }

    public long MediaDurationTicks
    {
        get => _mediaDurationTicks;
        private set
        {
            if (value == _mediaDurationTicks) return;
            _mediaDurationTicks = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MediaRemainingTicks));
        }
    }

    public long MediaRemainingTicks => Math.Max(0, _mediaDurationTicks - _mediaPositionTicks);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DetachWindowHook();

        SettingHelper.Set("VolumeDouble", LinearVolume, "QuickLook.Plugin.VideoViewer");
        SettingHelper.Set("ShouldLoop", ShouldLoop, "QuickLook.Plugin.VideoViewer");
        SettingHelper.Set("UseHardwareAccelerationMpv", UseHardwareAcceleration, "QuickLook.Plugin.VideoViewer");

        try
        {
            _mpv?.Dispose();
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
        }
        _mpv = null;

        _lyricTimer?.Stop();
        _lyricTimer = null;
        _lyricLines = null;
        _midiPlayer?.Dispose();
        _midiPlayer = null;
    }

    private void Panel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        // The control bar handles its own clicks. Starting a window drag here
        // would swallow the mouse-up and prevent progress-bar click seeking.
        if (videoControlContainer.IsMouseOver || volumeSliderLayer.IsMouseOver)
            return;

        var wnd = Window.GetWindow(this);
        if (wnd?.WindowStyle == WindowStyle.None)
            return;

        wnd?.DragMove();
    }

    public event PropertyChangedEventHandler PropertyChanged;

    private void OnFileLoaded()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _context.IsBusy = false;
            IsPlaying = true;
        }));
    }

    private void OnEnded()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ShouldLoop)
            {
                _mpv?.Send("seek", 0d, "absolute+exact");
                _mpv?.Send("set_property", "pause", false);
            }
            else
            {
                IsPlaying = false;
                _mpv?.Send("set_property", "pause", true);
            }
        }));
    }

    private void OnMpvError(string message)
    {
        Debug.WriteLine("[mpv] " + message);
        if (_disposed || string.IsNullOrWhiteSpace(message)) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            _context.ViewerContent = new TextBlock
            {
                Text = "mpv error: " + message,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(24),
            };
            _context.IsBusy = false;
        }));
    }

    private void OnMpvPropertyChanged(object sender, MpvPlayer.PropertyChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            switch (e.Name)
            {
                case "time-pos":
                    MediaPositionTicks = (long)(ToDouble(e.Value) * TicksPerSecond);
                    break;
                case "duration":
                    MediaDurationTicks = (long)(ToDouble(e.Value) * TicksPerSecond);
                    break;
                case "pause":
                    IsPlaying = !(e.Value is bool paused && paused);
                    break;
                case "volume":
                    LinearVolume = Math.Max(0d, Math.Min(1d, ToDouble(e.Value) / 100d));
                    break;
            }
        }));
    }

    private static double ToDouble(object value)
    {
        return value switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            _ => double.TryParse(value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0d,
        };
    }

    private void ViewerPanel_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mpv == null || !_mpv.IsRunning) return;

        // ALL wheel input is handled here in WPF. Verified: when the preview
        // has focus, Windows delivers WM_MOUSEWHEEL to the WPF window (the
        // focus window), NOT to mpv's embedded child window - so mpv-input.conf
        // WHEEL bindings never fire and returning early made the video area
        // dead. Split only by pointer position:
        //   - bottom control bar: seek the timeline.
        //   - video surface / volume popup open: tune volume.
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        var overControlBar = false;
        if (volumeSliderLayer.Visibility != Visibility.Visible)
        {
            try
            {
                var pos = e.GetPosition(this);
                var barTop = videoControlContainer.TransformToVisual(this)
                    .Transform(new Point(0, 0)).Y;
                overControlBar = pos.Y >= barTop;
            }
            catch (InvalidOperationException)
            {
                // Layout not ready; assume control bar.
                overControlBar = true;
            }
        }

        if (overControlBar)
        {
            var step = ctrl ? 20d : 5d;
            var forward = e.Delta <= 0;
            _mpv.Send("seek", forward ? step : -step, "keyframes");
            ShowToast(forward ? $"前进 {step:0} 秒" : $"后退 {step:0} 秒");
        }
        else
        {
            // Wheel UP raises volume, wheel DOWN lowers it (conventional).
            var volStep = ctrl ? 0.10d : 0.05d;
            ChangeVolume(e.Delta > 0 ? volStep : -volStep);
        }
        e.Handled = true;
    }

    private void ShowToast(string message)
    {
        if (_mpv == null || !_mpv.IsRunning || string.IsNullOrWhiteSpace(message)) return;
        _mpv.Send("show-text", message);
    }

    private void TogglePlayPause(object sender, EventArgs e)
    {
        ShowToast(IsPlaying ? "暂停" : "播放");
        _mpv?.Send("cycle", "pause");
    }

    private void ToggleShouldLoop(object sender, EventArgs e)
    {
        ShouldLoop = !ShouldLoop;
        _mpv?.Send("set_property", "loop-file", ShouldLoop ? "inf" : "no");
        ShowToast(ShouldLoop ? "循环 开" : "循环 关");
    }

    private void ToggleHardwareAcceleration(object sender, EventArgs e)
    {
        UseHardwareAcceleration = !UseHardwareAcceleration;
        _mpv?.Send("set_property", "hwdec", UseHardwareAcceleration ? "auto" : "no");
        ShowToast(UseHardwareAcceleration ? "硬解 开" : "硬解 关");
    }

    private void SpeedMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item) return;
        if (!double.TryParse((string)item.Tag, NumberStyles.Any, CultureInfo.InvariantCulture, out var speed)) return;

        _playbackSpeed = speed;
        SpeedText = FormatSpeed(speed);
        SettingHelper.Set("PlaybackSpeed", speed.ToString("0.0", CultureInfo.InvariantCulture), "QuickLook.Plugin.VideoViewer");
        _mpv?.Send("set_property", "speed", speed);
        ShowToast($"倍速 {SpeedText}");
    }

    private void ChangeVolume(double delta) => ChangeVolumeTo(LinearVolume + delta);

    private void ChangeVolumeTo(double value)
    {
        LinearVolume = Math.Max(0d, Math.Min(1d, value));
        var percent = Math.Round(LinearVolume * 100d);
        _mpv?.Send("set_property", "volume", percent);
        ShowToast($"音量 {percent}%");
    }

    private void TakeScreenshot(object sender, EventArgs e)
    {
        if (_mpv == null || !_mpv.IsRunning) return;

        var directory = _mpv.ScreenshotDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return;

        var baseName = Path.GetFileNameWithoutExtension(_mediaPath ?? "quicklook");
        var target = Path.Combine(directory, $"{baseName}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
        _mpv.SendAsync("screenshot-to-file", target, "subtitles").ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                Debug.WriteLine(t.Exception);
                ShowToast("截图失败");
            }
            else
            {
                Debug.WriteLine("[mpv] screenshot saved: " + target);
                ShowToast("截图已保存");
            }
        }, TaskScheduler.Default);
    }

    private void UpdateMeta(string path, MediaInfoNative info)
    {
        if (HasVideo) return;

        try
        {
            if (info == null)
                throw new NullReferenceException();

            var title = info.Get(StreamKind.General, 0, "Title");
            var artist = info.Get(StreamKind.General, 0, "Performer");
            var album = info.Get(StreamKind.General, 0, "Album");

            metaTitle.Text = !string.IsNullOrWhiteSpace(title) ? title : Path.GetFileName(path);
            metaArtists.Text = artist;
            metaAlbum.Text = album;

            var coverData = info.Get(StreamKind.General, 0, "Cover_Data");
            var coverBytes = CoverDataExtractor.Extract(coverData);
            CoverArt = CoverDataExtractor.Extract(coverBytes);
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
            metaTitle.Text = Path.GetFileName(path);
            metaArtists.Text = metaAlbum.Text = string.Empty;
        }

        metaArtists.Visibility = string.IsNullOrEmpty(metaArtists.Text) ? Visibility.Collapsed : Visibility.Visible;
        metaAlbum.Visibility = string.IsNullOrEmpty(metaAlbum.Text) ? Visibility.Collapsed : Visibility.Visible;

        var lyricPath = Path.ChangeExtension(path, ".lrc");
        _lyricTimer?.Stop();
        _lyricTimer = null;
        _lyricLines = null;

        if (File.Exists(lyricPath))
        {
            var buffer = File.ReadAllBytes(lyricPath);
            var encoding = CharsetDetector.DetectFromBytes(buffer).Detected?.Encoding ?? Encoding.Default;
            _lyricLines = [.. LrcHelper.ParseText(encoding.GetString(buffer))];
        }
        else
        {
            var embeddedLyrics = info?.Get(StreamKind.General, 0, "Lyrics");
            if (!string.IsNullOrWhiteSpace(embeddedLyrics))
            {
                var file = TagLib.File.Create(path);
                embeddedLyrics = file.Tag.Lyrics;
                if (!string.IsNullOrWhiteSpace(embeddedLyrics))
                    _lyricLines = [.. LrcHelper.ParseText(embeddedLyrics)];
            }
        }

        if (_lyricLines != null && _lyricLines.Length != 0)
        {
            _lyricTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _lyricTimer.Tick += (_, _) =>
            {
                if (_lyricLines != null && _lyricLines.Length != 0)
                    metaLyric.Text = LrcHelper.GetNearestLrc(_lyricLines, TimeSpan.FromTicks(MediaPositionTicks))?.LrcText?.Trim();
                else
                {
                    metaLyric.Text = null;
                    metaLyric.Visibility = Visibility.Collapsed;
                }
            };
            _lyricTimer.Start();
            metaLyric.Visibility = Visibility.Visible;
        }
        else
        {
            metaLyric.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Loads media for playback. Video (and normal audio) goes through mpv;
    /// MIDI keeps the existing dedicated player because mpv cannot play it.
    /// </summary>
    public void LoadAndPlay(string path, MediaInfoNative info)
    {
        _mediaPath = path;

        var audioCodec = info?.Get(StreamKind.Audio, 0, "Format");
        if (audioCodec?.Equals("MIDI", StringComparison.OrdinalIgnoreCase) ?? false)
        {
            _midiPlayer = new MidiPlayer(this, _context);
            _midiPlayer.LoadAndPlay(path);
            return;
        }

        UpdateMeta(path, info);

        HasVideo = !string.IsNullOrWhiteSpace(info?.Get(StreamKind.Video, 0, "Format"));

        var mpvExe = MpvLocator.Find();
        if (string.IsNullOrEmpty(mpvExe) || !File.Exists(mpvExe))
        {
            OnMpvError("mpv.exe was not found. Put mpv.exe next to the plugin (mpv\\mpv.exe) or add it to PATH.");
            return;
        }

        var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        // Save screenshots next to the video being previewed. Fall back only when
        // the video has no local folder (e.g. a virtual/URL path).
        var videoDir = Path.GetDirectoryName(path);
        var screenshotDir = !string.IsNullOrWhiteSpace(videoDir) && Directory.Exists(videoDir)
            ? videoDir
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "QuickLook");

        var options = new MpvPlayer.LaunchOptions
        {
            HardwareDecoding = UseHardwareAcceleration,
            LoopFile = ShouldLoop,
            Volume01 = Math.Max(0d, Math.Min(1d, SettingHelper.Get("VolumeDouble", 1d, "QuickLook.Plugin.VideoViewer"))),
            Speed = _playbackSpeed,
            InputConfPath = Path.Combine(pluginDir ?? string.Empty, "mpv-input.conf"),
            ScreenshotDirectory = screenshotDir,
        };

        _mpv = new MpvPlayer(mpvExe, options);
        _mpv.FileLoaded += OnFileLoaded;
        _mpv.Ended += OnEnded;
        _mpv.Error += OnMpvError;
        _mpv.PropertyChanged += OnMpvPropertyChanged;

        try
        {
            LinearVolume = options.Volume01;
            SpeedText = FormatSpeed(options.Speed);
            _mpv.Start(videoPanel.Handle, path);
            _mpv.Observe("time-pos", "duration", "pause", "volume");
        }
        catch (Exception e)
        {
            OnMpvError(e.Message);
        }
    }

    [NotifyPropertyChangedInvocator]
    protected virtual void OnPropertyChanged([CallerMemberName] string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
