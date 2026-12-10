using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// TabDeck (not part of PhoneBox): "watch on the tablet". The video playing in the PC's browser (YouTube, say: the
/// browser tells MPRIS its address) moves to the media card on the tablet. The browser pauses; yt-dlp finds the video
/// stream, which the tablet plays muted from a small local server (the tablet has no internet of its own, so the bytes
/// come through the PC, over an adb reverse tunnel); mpv plays the sound on the PC, so it comes out of the PC's speakers
/// (and on the tablet too when its Listen button is on). mpv's clock leads: the tablet keeps its picture on it.
/// Linux only: playerctl, yt-dlp and mpv.
/// </summary>
public sealed class TabletVideo(ConfigStore cfg, ILogger<TabletVideo> log) : IDisposable
{
    public const int StreamPort = 8767;
    private const long ChunkBytes = 4L * 1024 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None })
        { Timeout = TimeSpan.FromSeconds(60) };

    private sealed record Session(string Token, string PageUrl, string Title, string Player, string StreamUrl, long Size,
        string Mime, Dictionary<string, string> Headers, Process Mpv, string Socket, long DurationMs)
    {
        public long StartedAt { get; } = Environment.TickCount64;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Session? _s;
    private volatile string? _error;
    private volatile bool _starting;
    private HttpListener? _listener;

    // ------------------------------------------------------------------ routes

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/tabdeck/video", async (TabletVideo v) => Results.Json(await v.State()));
        app.MapPost("/api/tabdeck/video/start", async (TabletVideo v) => Results.Json(await v.Start()));
        app.MapPost("/api/tabdeck/video/pause", async (string? paused, TabletVideo v) =>
            Results.Json(await v.SetPause(paused is null ? null : paused is "1" or "true")));
        app.MapPost("/api/tabdeck/video/volume", async (int v, TabletVideo t) => Results.Json(await t.SetVolume(v)));
        app.MapPost("/api/tabdeck/video/seek", async (long ms, TabletVideo v) => Results.Json(await v.Seek(ms)));
        app.MapPost("/api/tabdeck/video/stop", async (string? resume, TabletVideo v) => Results.Json(await v.Stop(resume is "1" or "true")));
    }

    public async Task<object> State()
    {
        var s = _s;
        if (s is null) return new { active = false, starting = _starting, error = Environment.TickCount64 - _errorAt < 10_000 ? _error : null, can = await CanStart() };
        if (s.Mpv.HasExited)
        {
            // the end of the video (or mpv closed): the tablet closes its picture. Only this session: during a switch to
            // another video the old mpv is closed on purpose, and the new session must not go with it
            bool replaced;
            await _gate.WaitAsync();
            try { replaced = !ReferenceEquals(_s, s); if (!replaced) await StopCore(false); }
            finally { _gate.Release(); }
            if (replaced && _s is not null) return await State();
            return new { active = false, ended = true };
        }
        var pos = await Mpv(s, "get_property", "time-pos");
        var paused = await Mpv(s, "get_property", "pause");
        var dur = await Mpv(s, "get_property", "duration");
        if (await Mpv(s, "get_property", "volume") is { ValueKind: JsonValueKind.Number } vol) _volume = (int)Math.Round(vol.GetDouble());
        return new
        {
            active = true,
            src = $"http://127.0.0.1:{StreamPort}/v/{s.Token}",
            title = s.Title,
            loading = pos is not { ValueKind: JsonValueKind.Number },
            pos = pos is { ValueKind: JsonValueKind.Number } p ? (long)(p.GetDouble() * 1000) : 0,
            paused = paused is { ValueKind: JsonValueKind.True },
            dur = dur is { ValueKind: JsonValueKind.Number } d ? (long)(d.GetDouble() * 1000) : s.DurationMs,
            volume = _volume,
        };
    }

    private long _canAt = long.MinValue / 2;
    private bool _can;

    /// <summary>Whether a browser plays a page with an address now (the panel shows its button then); read at most
    /// every 2 s however many panels ask.</summary>
    private async Task<bool> CanStart()
    {
        if (!OperatingSystem.IsLinux()) return false;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _canAt) < 2000) return _can;
        Interlocked.Exchange(ref _canAt, now);
        return _can = await Task.Run(() => PlayingVideo() is not null);
    }

    // ------------------------------------------------------------------ start / stop

    public async Task<object> Start()
    {
        if (!OperatingSystem.IsLinux()) return new { ok = false, error = "Só no Linux" };
        foreach (var tool in new[] { "playerctl", "yt-dlp", "mpv" })
            if (Sh.Which(tool) is null) return new { ok = false, error = $"Falta instalar o {tool}" };
        if (!await _gate.WaitAsync(0)) return new { ok = false, error = "Já está abrindo" };
        _starting = true; _error = null;
        try
        {
            // another video while one is on the tablet: the old one's sound stops now, and the tablet keeps its picture
            // (paused) until the new one is ready, instead of closing and opening again
            var old = _s;
            if (old is not null) await Mpv(old, "set_property", "pause", true);
            var player = await Task.Run(PlayingVideo);
            if (player is null) { if (old is not null) await StopCore(false); return Fail("Nenhum vídeo com endereço tocando no PC"); }
            var (instance, pageUrl, posMs, title, _) = player.Value;

            // the picture: H.264 in MP4 up to 720p (the tablet decodes it in hardware), a plain https stream
            var ytdlp = new ProcessStartInfo(Sh.Which("yt-dlp")!);
            foreach (var a in new[] { "-j", "--no-playlist", "--no-warnings", "-f",
                         "bv*[vcodec^=avc1][height<=720][ext=mp4][protocol=https]/b[vcodec^=avc1][height<=720][ext=mp4][protocol=https]/b[ext=mp4][protocol=https]",
                         "--", pageUrl })
                ytdlp.ArgumentList.Add(a);
            var found = await ToolProcess.RunAsync(ytdlp, TimeSpan.FromSeconds(30), CancellationToken.None);
            var json = found.ExitCode == 0 && found.Output.Length > 0 ? found.Output : null;
            if (json is null)
            {
                // the PC keeps the new video: the tablet must not hold the old one, paused, for good
                if (old is not null) await StopCore(false);
                log.LogInformation("tablet video: yt-dlp could not open {Url}: {Error}", pageUrl, found.Error.Trim());
                // Netflix, Crunchyroll, Prime...: the stream is encrypted, only the browser holds the licence
                return Fail(found.Error.Contains("DRM", StringComparison.Ordinal)
                    ? "Este site protege o vídeo (DRM): ele só toca no navegador do PC"
                    : "Não deu para pegar o vídeo deste site");
            }
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var streamUrl = r.GetProperty("url").GetString()!;
            long size = r.TryGetProperty("filesize", out var fs) && fs.ValueKind == JsonValueKind.Number ? fs.GetInt64() : 0;
            if (size <= 0) size = await ProbeSize(streamUrl, Headers(r));
            var durMs = r.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? (long)(du.GetDouble() * 1000) : 0;
            if (r.TryGetProperty("title", out var ti) && ti.GetString() is { Length: > 0 } t) title = t;

            // the PC stops showing it; the sound continues from the same point in mpv
            Sh.Run("playerctl", "-p", instance, "pause");
            if (old is not null) Quit(old);
            var sock = Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath(), "tabdeck-video.sock");
            try { File.Delete(sock); } catch { }
            var psi = new ProcessStartInfo(Sh.Which("mpv")!)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false,
            };
            foreach (var a in new[] { "--no-video", "--no-terminal", "--idle=no", "--force-window=no", "--load-scripts=no",
                         "--ytdl-format=bestaudio/best", $"--volume={_volume}", $"--start={posMs / 1000.0:0.###}".Replace(',', '.'),
                         $"--input-ipc-server={sock}", "--title=TabDeck: vídeo no tablet", "--", pageUrl })
                psi.ArgumentList.Add(a);
            var mpv = Process.Start(psi)!;
            mpv.OutputDataReceived += (_, _) => { };
            mpv.ErrorDataReceived += (_, _) => { };
            mpv.BeginOutputReadLine(); mpv.BeginErrorReadLine();

            EnsureListener();
            EnsureWatch();
            Reverse();
            _s = new Session(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                pageUrl, title, instance, streamUrl, size, "video/mp4", Headers(r), mpv, sock, durMs);
            log.LogInformation("tablet video: {Title} ({Size} bytes) from {Pos} ms", title, size, posMs);
            return new { ok = true };
        }
        catch (Exception ex)
        {
            log.LogWarning("tablet video: {Msg}", ex.Message);
            if (_s is { } left && left.Mpv.HasExited) _s = null;
            return Fail("Não deu para abrir: " + ex.Message);
        }
        finally { _starting = false; _gate.Release(); }
    }

    private long _errorAt = long.MinValue / 2;
    /// <summary>The panel shows it: in reply to its own tap, and through the state for 10 s (a switch the agent started
    /// by itself, when another video began on the PC, has nobody waiting for its reply).</summary>
    private object Fail(string message) { _error = message; _errorAt = Environment.TickCount64; return new { ok = false, error = message }; }

    public async Task<object> Stop(bool resume)
    {
        await _gate.WaitAsync();
        try { return await StopCore(resume); } finally { _gate.Release(); }
    }

    private async Task<object> StopCore(bool resume)
    {
        var s = _s;
        if (s is null) return new { ok = true };
        long? at = null;
        if (resume && !s.Mpv.HasExited && await Mpv(s, "get_property", "time-pos") is { ValueKind: JsonValueKind.Number } p) at = (long)(p.GetDouble() * 1000);
        _s = null;
        Quit(s);
        if (at is { } ms)
        {
            // back on the PC, from where the tablet was
            Sh.Run("playerctl", "-p", s.Player, "position", (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
            Sh.Run("playerctl", "-p", s.Player, "play");
        }
        return new { ok = true };
    }

    private static void Quit(Session s)
    {
        try { if (!s.Mpv.HasExited) { s.Mpv.Kill(); s.Mpv.WaitForExit(1500); } } catch { }
        s.Mpv.Dispose();
    }

    // ------------------------------------------------------------------ following the browser

    private int _watching;

    /// <summary>While a video is on the tablet, the browser is watched every second: a click on another video there
    /// (it starts playing) sends the new one to the tablet; play pressed on the same video takes it back to the PC.</summary>
    private void EnsureWatch()
    {
        if (Interlocked.Exchange(ref _watching, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(1000);
                try { await WatchOnce(); } catch (Exception ex) { log.LogDebug("tablet video watch: {Msg}", ex.Message); }
            }
        });
    }

    private async Task WatchOnce()
    {
        var s = _s;
        // a few seconds after a start: the pause sent to the browser may not have been read back yet
        if (s is null || _starting || Environment.TickCount64 - s.StartedAt < 4000) return;
        if (await Task.Run(PlayingVideo) is not { } p || !p.Playing) return;
        if (SameVideo(p.Url, s.PageUrl))
        {
            log.LogInformation("tablet video: played again on the PC, the tablet lets it go");
            await Stop(false);
        }
        else
        {
            log.LogInformation("tablet video: another video on the PC ({Url}), it goes to the tablet", p.Url);
            await Start();
        }
    }

    /// <summary>The same video: on YouTube the same v= (the address also changes with &t=, a playlist's index...),
    /// elsewhere the same address without its #fragment.</summary>
    internal static bool SameVideo(string a, string b)
    {
        static string Key(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
            var host = u.Host.ToLowerInvariant();
            if (host == "youtu.be") return "yt:" + u.AbsolutePath.Trim('/');
            if (host.EndsWith("youtube.com"))
            {
                var v = System.Web.HttpUtility.ParseQueryString(u.Query)["v"];
                if (!string.IsNullOrEmpty(v)) return "yt:" + v;
                if (u.AbsolutePath.StartsWith("/shorts/")) return "yt:" + u.AbsolutePath[8..].Trim('/');
            }
            return u.GetLeftPart(UriPartial.Query);
        }
        return Key(a) == Key(b);
    }

    public async Task<object> SetPause(bool? paused)
    {
        if (_s is not { } s) return new { ok = false };
        if (paused is null) await Mpv(s, "cycle", "pause");
        else await Mpv(s, "set_property", "pause", paused.Value);
        return await State();
    }

    // mpv's volume (0-100), kept for the next video too; the PC's own volume (and the media card's) stays as it is
    private volatile int _volume = 100;

    public async Task<object> SetVolume(int v)
    {
        _volume = Math.Clamp(v, 0, 100);
        if (_s is not { } s) return new { ok = false };
        await Mpv(s, "set_property", "volume", _volume);
        return await State();
    }

    public async Task<object> Seek(long ms)
    {
        if (_s is not { } s) return new { ok = false };
        await Mpv(s, "seek", ms / 1000.0, "absolute");
        return await State();
    }

    /// <summary>The browser player playing a page with an address (KDE's Plasma Integration publishes it): its playerctl
    /// instance, the page, the position and the title. A playing one first, else a paused one.</summary>
    private static (string Instance, string Url, long PosMs, string Title, bool Playing)? PlayingVideo()
    {
        var lines = Sh.RunKeepingOutput("playerctl", "--all-players", "metadata", "--format",
            "{{playerInstance}}\t{{status}}\t{{xesam:url}}\t{{position}}\t{{xesam:title}}");
        var players = (lines ?? "").Split('\n').Select(l => l.TrimEnd('\r').Split('\t'))
            .Where(f => f.Length >= 5 && f[2].StartsWith("http", StringComparison.OrdinalIgnoreCase)).ToList();
        var f = players.FirstOrDefault(p => p[1] == "Playing") ?? players.FirstOrDefault();
        if (f is null) return null;
        long.TryParse(f[3], out var us);
        return (f[0], f[2], us / 1000, f[4], f[1] == "Playing");
    }

    private static Dictionary<string, string> Headers(JsonElement r)
    {
        var h = new Dictionary<string, string>();
        if (r.TryGetProperty("http_headers", out var hh))
            foreach (var p in hh.EnumerateObject()) if (p.Value.GetString() is { } v) h[p.Name] = v;
        return h;
    }

    private static bool IsGoogleVideo(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.EndsWith(".googlevideo.com");

    private static async Task<long> ProbeSize(string url, Dictionary<string, string> headers)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var res = await Http.SendAsync(req);
            return res.Content.Headers.ContentLength ?? 0;
        }
        catch { return 0; }
    }

    // ------------------------------------------------------------------ mpv

    private static async Task<JsonElement?> Mpv(Session s, params object[] command)
    {
        try
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = new CancellationTokenSource(1500);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(s.Socket), cts.Token);
            var id = Random.Shared.Next(1, int.MaxValue);
            var line = JsonSerializer.Serialize(new { command, request_id = id }) + "\n";
            await sock.SendAsync(Encoding.UTF8.GetBytes(line), SocketFlags.None, cts.Token);
            var buf = new byte[16384];
            var acc = new StringBuilder();
            while (true)
            {
                var n = await sock.ReceiveAsync(buf, SocketFlags.None, cts.Token);
                if (n == 0) return null;
                acc.Append(Encoding.UTF8.GetString(buf, 0, n));
                var text = acc.ToString();
                int nl;
                while ((nl = text.IndexOf('\n')) >= 0)
                {
                    var one = text[..nl]; text = text[(nl + 1)..];
                    using var d = JsonDocument.Parse(one);
                    if (d.RootElement.TryGetProperty("request_id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt32() == id)
                        return d.RootElement.TryGetProperty("data", out var data) ? data.Clone() : null;
                }
                acc.Clear().Append(text);
            }
        }
        catch { return null; } // mpv still starting (no socket yet) or gone
    }

    // ------------------------------------------------------------------ the picture's bytes, for the tablet

    /// <summary>The tablet reaches 127.0.0.1:8767 through adb reverse, as the Home Assistant widget does with 8123.</summary>
    private void Reverse()
    {
        if (AdbReverse.FindAdb(cfg.Get().AdbPath) is not { } adb) return;
        var devices = Sh.Run(adb, "devices") ?? "";
        foreach (var l in devices.Split('\n').Skip(1))
        {
            var f = l.Split('\t');
            if (f.Length == 2 && f[1].Trim() == "device")
                Sh.Run(adb, "-s", f[0], "reverse", $"tcp:{StreamPort}", $"tcp:{StreamPort}");
        }
    }

    private void EnsureListener()
    {
        if (_listener is { IsListening: true }) return;
        var l = new HttpListener();
        l.Prefixes.Add($"http://127.0.0.1:{StreamPort}/");
        l.Start();
        _listener = l;
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await l.GetContextAsync(); } catch { break; }
                _ = Task.Run(() => Serve(ctx));
            }
        });
    }

    private async Task Serve(HttpListenerContext ctx)
    {
        var res = ctx.Response;
        try
        {
            var s = _s;
            if (s is null || ctx.Request.Url?.AbsolutePath != "/v/" + s.Token) { res.StatusCode = 404; return; }
            res.ContentType = s.Mime;
            res.Headers["Accept-Ranges"] = "bytes";
            res.Headers["Cache-Control"] = "no-store";
            res.Headers["Access-Control-Allow-Origin"] = "*";
            long start = 0, end = s.Size - 1;
            var range = ctx.Request.Headers["Range"];
            if (s.Size > 0 && range is { } rg && rg.StartsWith("bytes="))
            {
                var parts = rg[6..].Split(',')[0].Split('-');
                if (long.TryParse(parts[0], out var a)) start = a;
                if (parts.Length > 1 && long.TryParse(parts[1], out var b)) end = Math.Min(b, s.Size - 1);
                if (start > end) { res.StatusCode = 416; res.Headers["Content-Range"] = $"bytes */{s.Size}"; return; }
                res.StatusCode = 206;
                res.Headers["Content-Range"] = $"bytes {start}-{end}/{s.Size}";
            }
            if (s.Size > 0) res.ContentLength64 = end - start + 1;
            else res.SendChunked = true;
            if (ctx.Request.HttpMethod == "HEAD") return;
            var output = res.OutputStream;
            if (s.Size <= 0) { await Copy(s, s.StreamUrl, null, output); return; }
            // googlevideo serves big pieces only through its own range= parameter (a Range header gets 403), in chunks
            for (var at = start; at <= end && ReferenceEquals(s, _s); at += ChunkBytes)
            {
                var last = Math.Min(end, at + ChunkBytes - 1);
                if (IsGoogleVideo(s.StreamUrl)) await Copy(s, s.StreamUrl + $"&range={at}-{last}", null, output);
                else await Copy(s, s.StreamUrl, (at, last), output);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { log.LogDebug("tablet video stream: {Msg}", ex.Message); }
        finally { try { res.Close(); } catch { } }
    }

    private static async Task Copy(Session s, string url, (long, long)? range, Stream output)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (k, v) in s.Headers) req.Headers.TryAddWithoutValidation(k, v);
        if (range is { } r) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(r.Item1, r.Item2);
        using var up = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        up.EnsureSuccessStatusCode();
        await using var body = await up.Content.ReadAsStreamAsync();
        await body.CopyToAsync(output);
    }

    public void Dispose()
    {
        var s = _s;
        _s = null;
        try { if (s is not null && !s.Mpv.HasExited) s.Mpv.Kill(); } catch { }
        try { _listener?.Close(); } catch { }
    }
}
