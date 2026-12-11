// Copyright © 2017-2026 QL-Win Contributors
//
// This file is part of QuickLook program.
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QuickLook.Plugin.VideoViewer;

/// <summary>
/// Wraps a single mpv.exe instance attached to a parent HWND (--wid) and
/// controlled through mpv's JSON IPC over a Windows named pipe.
/// </summary>
internal sealed class MpvPlayer : IDisposable
{
    public sealed class LaunchOptions
    {
        public bool HardwareDecoding { get; set; }
        public bool LoopFile { get; set; }
        public double Volume01 { get; set; } = 1.0;
        public double Speed { get; set; } = 1.0;
        public string InputConfPath { get; set; }
        public string ScreenshotDirectory { get; set; }
        public string SubCodepage { get; set; } = "GB18030";
    }

    public sealed class PropertyChangedEventArgs : EventArgs
    {
        public string Name { get; set; }
        public object Value { get; set; }
    }

    public event Action FileLoaded;
    public event Action PlaybackRestarted;
    public event Action Ended;
    public event Action<string> Error;
    public event EventHandler<PropertyChangedEventArgs> PropertyChanged;

    private readonly string _exePath;
    private readonly LaunchOptions _options;
    private readonly string _pipeName;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JToken>> _pending = new();
    private readonly object _writeLock = new();
    private readonly StringBuilder _stderrTail = new();

    private int _nextId;
    private int _nextObserveId;
    private Process _process;
    private NamedPipeClientStream _pipe;
    private StreamReader _reader;
    private StreamWriter _writer;
    private CancellationTokenSource _cts;
    private Task _readTask;
    private bool _disposed;

    public MpvPlayer(string exePath, LaunchOptions options)
    {
        _exePath = exePath ?? throw new ArgumentNullException(nameof(exePath));
        _options = options ?? new LaunchOptions();
        _pipeName = "ql-mpv-" + Guid.NewGuid().ToString("N");
    }

    public bool IsRunning => _pipe != null && _pipe.IsConnected && _process != null && !_process.HasExited;

    public string ScreenshotDirectory => _options.ScreenshotDirectory;

    public void Start(IntPtr hwnd, string filePath)
    {
        if (hwnd == IntPtr.Zero)
            throw new ArgumentException("Parent window handle is zero.", nameof(hwnd));
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Media file not found.", filePath);

        var sb = new StringBuilder();
        sb.Append("--no-config");
        sb.Append(" --terminal=yes");
        sb.Append(" --msg-level=all=error");
        sb.Append(" --input-default-bindings=no");
        sb.Append(" --input-ime=no");
        sb.Append(" --hidpi-window-scale=no");
        sb.Append(" --osc=no");
        sb.Append(" --osd-level=0");
        // show-text still renders at osd-level=0; keep it short and unobtrusive.
        sb.Append(" --osd-duration=1200");
        sb.Append(" --osd-font-size=30");
        sb.Append(" --osd-align-x=center");
        sb.Append(" --osd-align-y=top");
        sb.Append(" --osd-margin-x=16");
        sb.Append(" --osd-margin-y=16");
        sb.Append(" --force-window=no");
        sb.Append(" --idle=no");
        sb.Append(" --keep-open=yes");
        sb.Append(" --pause=no");
        sb.Append(" --keepaspect-window=no");
        sb.Append(" --vo=gpu-next");
        sb.Append(" --gpu-context=d3d11");
        // auto picks the best native path for the codec; unsupported codecs fall back to software.
        sb.Append(" --hwdec=").Append(_options.HardwareDecoding ? "auto" : "no");
        sb.Append(" --hwdec-codecs=h264,hevc,vp8,vp9,av1,ffv1");
        sb.Append(" --hr-seek-framedrop=no");
        sb.Append(" --target-colorspace-hint=no");
        sb.Append(" --cache=yes");
        sb.Append(" --demuxer-max-bytes=256MiB");
        sb.Append(" --demuxer-max-back-bytes=128MiB");
        sb.Append(" --loop-file=").Append(_options.LoopFile ? "inf" : "no");
        sb.Append(" --volume=").Append(Math.Round(Math.Max(0d, Math.Min(1d, _options.Volume01)) * 100d).ToString("0", CultureInfo.InvariantCulture));
        sb.Append(" --volume-max=100");
        sb.Append(" --speed=").Append(Math.Max(0.1d, _options.Speed).ToString("0.0", CultureInfo.InvariantCulture));
        sb.Append(" --sub-auto=fuzzy");
        sb.Append(" --sub-file-paths=").Append(Quote("sub;Subs;subtitles"));
        sb.Append(" --slang=").Append(Quote("chs,sc,zh-cn,chi,zh,zh-tw,cht,zho,ze"));
        sb.Append(" --subs-fallback=yes");
        sb.Append(" --sub-codepage=").Append(Quote(_options.SubCodepage ?? "GB18030"));
        sb.Append(" --alang=").Append(Quote("chs,sc,zh-cn,chi,zh,zh-tw,cht,zho,ze"));
        sb.Append(" --audio-file-auto=fuzzy");

        if (!string.IsNullOrWhiteSpace(_options.ScreenshotDirectory))
        {
            Directory.CreateDirectory(_options.ScreenshotDirectory);
            sb.Append(" --screenshot-directory=").Append(Quote(_options.ScreenshotDirectory));
        }
        sb.Append(" --screenshot-format=png");
        sb.Append(" --screenshot-high-bit-depth=no");
        sb.Append(" --screenshot-png-compression=4");
        sb.Append(" --screenshot-tag-colorspace=no");
        sb.Append(" --screenshot-template=ql-%F-%n");

        if (!string.IsNullOrWhiteSpace(_options.InputConfPath) && File.Exists(_options.InputConfPath))
            sb.Append(" --input-conf=").Append(Quote(_options.InputConfPath));

        sb.Append(" --input-ipc-server=").Append(Quote(@"\\.\pipe\" + _pipeName));
        sb.Append(" --wid=").Append(hwnd.ToInt64().ToString(CultureInfo.InvariantCulture));
        sb.Append(" --").Append(' ').Append(Quote(filePath));

        var psi = new ProcessStartInfo(_exePath)
        {
            Arguments = sb.ToString(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_exePath) ?? Environment.CurrentDirectory,
        };

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            lock (_stderrTail)
            {
                _stderrTail.AppendLine(e.Data);
                if (_stderrTail.Length > 8000)
                    _stderrTail.Remove(0, _stderrTail.Length - 8000);
            }
        };
        _process.Exited += (_, _) => Error?.Invoke("mpv exited. " + GetStderrTail());

        if (!_process.Start())
            throw new InvalidOperationException("Failed to start mpv.exe");
        _process.BeginErrorReadLine();

        _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        _pipe.Connect(8000);
        _reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 4096, true);
        _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };

        _cts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    public void Observe(params string[] properties)
    {
        if (properties == null) return;
        foreach (var name in properties)
            Send("observe_property", ++_nextObserveId, name);
    }

    public Task<JToken> SendAsync(string command, params object[] args)
    {
        if (_pipe == null || !_pipe.IsConnected)
            return Task.FromException<JToken>(new InvalidOperationException("mpv is not connected."));

        var id = Interlocked.Increment(ref _nextId);
        var arr = new JArray { command };
        foreach (var arg in args)
            arr.Add(arg is JToken token ? token : JToken.FromObject(arg));

        var payload = new JObject
        {
            ["command"] = arr,
            ["request_id"] = id,
        };

        var tcs = new TaskCompletionSource<JToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            lock (_writeLock)
                _writer.WriteLine(payload.ToString(Formatting.None));
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            tcs.TrySetException(ex);
        }

        return tcs.Task;
    }

    /// <summary>Fire-and-forget IPC command. Failures are surfaced through the Error event.</summary>
    public void Send(string command, params object[] args)
    {
        _ = SendAsync(command, args).ContinueWith(t =>
        {
            if (t.IsFaulted && !_disposed)
                Error?.Invoke("mpv command failed: " + command + " - " + t.Exception?.GetBaseException().Message);
        }, TaskScheduler.Default);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;

                JObject obj;
                try { obj = JObject.Parse(line); }
                catch { continue; }

                var id = obj.Value<int?>("request_id");
                if (id.HasValue && _pending.TryRemove(id.Value, out var tcs))
                {
                    var error = obj.Value<string>("error");
                    if (string.Equals(error, "success", StringComparison.OrdinalIgnoreCase))
                        tcs.TrySetResult(obj["data"] ?? JValue.CreateNull());
                    else
                        tcs.TrySetException(new InvalidOperationException(error ?? "mpv error"));
                    continue;
                }

                var eventName = obj.Value<string>("event");
                if (eventName != null)
                    HandleEvent(eventName, obj);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Error?.Invoke(ex.Message + " " + GetStderrTail());
        }
    }

    private void HandleEvent(string name, JObject obj)
    {
        switch (name)
        {
            case "file-loaded":
                FileLoaded?.Invoke();
                break;
            case "playback-restart":
                PlaybackRestarted?.Invoke();
                break;
            case "end-file":
                if (string.Equals(obj.Value<string>("reason"), "eof", StringComparison.OrdinalIgnoreCase))
                    Ended?.Invoke();
                break;
            case "error":
                Error?.Invoke("mpv: " + (obj.Value<string>("error") ?? "unknown error"));
                break;
            case "property-change":
                var prop = obj.Value<string>("name");
                if (prop != null)
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs { Name = prop, Value = ToClr(obj["data"]) });
                break;
        }
    }

    private static object ToClr(JToken token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        return token is JValue value ? value.Value : token;
    }

    private string GetStderrTail()
    {
        lock (_stderrTail)
            return _stderrTail.ToString().Trim();
    }

    private static string Quote(string value)
    {
        return "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_pipe != null && _pipe.IsConnected)
            {
                var arr = new JArray { "quit" };
                var payload = new JObject { ["command"] = arr, ["request_id"] = int.MaxValue };
                lock (_writeLock)
                    _writer?.WriteLine(payload.ToString(Formatting.None));
            }
        }
        catch { /* best effort */ }

        try { _process?.WaitForExit(1200); }
        catch { /* ignore */ }

        try
        {
            if (_process != null && !_process.HasExited)
                _process.Kill();
        }
        catch { /* ignore */ }

        foreach (var pair in _pending)
            pair.Value.TrySetCanceled();
        _pending.Clear();

        _cts?.Cancel();
        try { _readTask?.Wait(300); }
        catch { /* ignore */ }

        try { _pipe?.Dispose(); } catch { /* ignore */ }
        try { _process?.Dispose(); } catch { /* ignore */ }
    }
}

/// <summary>Locates the bundled mpv.exe (preferred) or one available on PATH.</summary>
internal static class MpvLocator
{
    public static string Find()
    {
        var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            var bundled = Path.Combine(pluginDir, "mpv", "mpv.exe");
            if (File.Exists(bundled)) return bundled;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var dir in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), "mpv.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { /* ignore invalid PATH entries */ }
            }
        }

        return null;
    }
}
