using System.Diagnostics;
using System.Buffers.Text;
using System.Threading.Channels;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace OpenDesk;

internal sealed record NetworkChoice(IPAddress Address, int PrefixLength, string Label)
{
    internal static NetworkChoice[] GetAvailable()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(adapter => (adapter.Name, Properties: adapter.GetIPProperties()))
            .OrderByDescending(adapter => adapter.Properties.GatewayAddresses.Any(
                gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(adapter => adapter.Properties.UnicastAddresses
                .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork &&
                    item.PrefixLength is > 0 and < 32 &&
                    !item.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .Select(item => new NetworkChoice(item.Address, item.PrefixLength, adapter.Name)))
            .Append(new NetworkChoice(IPAddress.Loopback, 32, "This PC only"))
            .ToArray();
    }

    internal bool Includes(IPAddress? peer)
    {
        if (peer?.AddressFamily != AddressFamily.InterNetwork)
            return false;

        byte[] local = Address.GetAddressBytes();
        byte[] remote = peer.GetAddressBytes();
        for (int bit = 0; bit < PrefixLength; bit += 8)
        {
            int mask = 255 << Math.Max(0, 8 - (PrefixLength - bit));
            if (((local[bit / 8] ^ remote[bit / 8]) & mask) != 0)
                return false;
        }

        return true;
    }

    public override string ToString() => $"{Label}  ·  {Address}";
}

internal sealed class ShareSession : IAsyncDisposable
{
    internal const int Port = 47824;
    private const int MaxConnections = 8;
    private static readonly byte[] Ready = "ready"u8.ToArray();
    private static readonly byte[] Still = "still"u8.ToArray();

    private readonly NetworkChoice network;
    private readonly DisplayChoice display;
    private readonly StreamProfile profile;
    private readonly Func<StreamProfile>? quality;
    private readonly int port;
    private readonly IPAddress? expectedViewer;
    private readonly VirtualDesktop.Target? target;
    private readonly Func<bool>? allowTouch;
    private readonly TouchInput? touch;
    private readonly AudioMirror? audio;
    private readonly ViewerPreferences.Viewer? viewer;
    private volatile DisplayChoice latestDisplay;
    private readonly string authority;
    private readonly string origin;
    private readonly string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly CancellationTokenSource ending = new();
    private readonly object frameLock = new();
    private TaskCompletionSource nextFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Frame? latest;
    private WebApplication? app;
    private Task? captureTask;
    private int connections;
    private int viewers;
    private volatile string? captureError;
    private readonly SemaphoreSlim captureWake = new(0, 1);
    private long lastTouch = -10000;
    private volatile int displayedFps = -1;
    private volatile int drawDelayMs = -1;
    private long lastDrawReport;

    internal ShareSession(NetworkChoice network, DisplayChoice display, StreamProfile profile,
        int port = Port, IPAddress? expectedViewer = null, VirtualDesktop.Target? target = null,
        Func<bool>? allowTouch = null, Func<StreamProfile>? quality = null,
        AudioMirror? audio = null, ViewerPreferences.Viewer? viewer = null)
    {
        this.network = network;
        this.display = display;
        this.profile = profile;
        this.quality = quality;
        this.port = port;
        this.expectedViewer = expectedViewer;
        this.target = target;
        this.allowTouch = allowTouch;
        this.audio = audio;
        this.viewer = viewer;
        touch = allowTouch is null ? null : new TouchInput();
        latestDisplay = display;
        authority = $"{network.Address}:{port}";
        origin = $"https://{authority}";
    }

    internal string Invite => $"{origin}/#{key}";
    internal int Viewers => Volatile.Read(ref viewers);
    internal string DeviceName => latestDisplay.DeviceName;
    internal string? CaptureError => captureError;
    internal byte[]? PreviewJpeg { get { lock (frameLock) return latest?.Bytes; } }
    internal Size DisplaySize => latestDisplay.Bounds.Size;
    internal int DisplayedFps => Viewers > 0 ? displayedFps : -1;
    internal int DrawDelayMs => Viewers > 0 && Environment.TickCount64 - Interlocked.Read(ref lastDrawReport) < 4000
        ? drawDelayMs : -1;

    private void WakeCapture()
    {
        lock (captureWake)
            if (captureWake.CurrentCount == 0) captureWake.Release();
    }

    internal bool MatchesKey(string candidate) => candidate.Length == key.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(key));

    internal async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 1024;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            server.Listen(network.Address, port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                listener.UseHttps(HostCertificate.Certificate);
            });
        });
        app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!network.Includes(context.Connection.RemoteIpAddress) ||
                (expectedViewer is not null && !expectedViewer.Equals(context.Connection.RemoteIpAddress)) ||
                !string.Equals(context.Request.Host.Value, authority, StringComparison.Ordinal))
            {
                context.Response.StatusCode = 403;
                return;
            }

            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; script-src 'self'; style-src 'self'; img-src blob:; " +
                $"connect-src 'self' wss://{authority}; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            await next(context);
        });
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            AllowedOrigins = { origin }
        });
        MapAsset("/", "index.html", "text/html; charset=utf-8");
        MapAsset("/viewer.css", "viewer.css", "text/css; charset=utf-8");
        MapAsset("/viewer.js", "viewer.js", "text/javascript; charset=utf-8");
        app.MapGet("/stream", StreamAsync);
        if (audio is not null) app.MapPost("/audio", SendAudioAsync);
        if (touch is not null)
            app.MapPost("/touch", TouchAsync);

        await app.StartAsync();
        captureTask = Task.Run(CaptureAsync);
    }

    private async Task SendAudioAsync(HttpContext context)
    {
        if (Viewers == 0 || viewer is null || !viewer.MirrorAudio ||
            context.Request.Headers.Origin != origin || !MatchesKey(context.Request.Headers["X-OpenDesk-Key"].ToString()))
        {
            context.Response.StatusCode = 403;
            return;
        }
        // The client sends one byte after TLS setup so the clock measurement excludes the handshake.
        if (context.Request.Headers["X-OpenDesk-Audio"] == "clock-v1")
        {
            if (context.Request.ContentLength != 1 ||
                await context.Request.Body.ReadAsync(new byte[1], context.RequestAborted) != 1)
            {
                context.Response.StatusCode = 400;
                return;
            }
            context.Response.Headers["X-OpenDesk-Clock"] = AudioMirror.ClockMicros.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            context.Response.StatusCode = 204;
            return;
        }
        var feed = audio!.Subscribe(viewer);
        if (feed is null)
        {
            context.Response.StatusCode = 503;
            return;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ending.Token, context.RequestAborted);
        try
        {
            bool framed = context.Request.Headers["X-OpenDesk-Audio"] == "pcm16-v1";
            if (framed)
            {
                context.Response.Headers["X-OpenDesk-Audio-Timing"] = "clock-v1";
                context.Response.Headers["X-OpenDesk-Clock"] = AudioMirror.ClockMicros.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
            }
            context.Response.ContentType = "application/octet-stream";
            await context.Response.StartAsync(lifetime.Token);
            await context.Response.Body.FlushAsync(lifetime.Token);
            await foreach (var bytes in feed.Packets.Reader.ReadAllAsync(lifetime.Token))
            {
                if (!viewer.MirrorAudio || Viewers == 0) break;
                long captured = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes);
                if ((!framed && bytes.Length == AudioMirror.HeaderLength) || AudioMirror.ClockMicros - captured > 40000) continue;
                await context.Response.Body.WriteAsync(bytes.AsMemory(framed ? 0 : AudioMirror.HeaderLength), lifetime.Token);
                await context.Response.Body.FlushAsync(lifetime.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
        finally { audio.Unsubscribe(viewer, feed); }
    }

    private async Task TouchAsync(HttpContext context)
    {
        var request = context.Request;
        if (Viewers == 0 || ending.IsCancellationRequested || allowTouch?.Invoke() != true ||
            request.Headers.Origin != origin || !MatchesKey(request.Headers["X-OpenDesk-Key"].ToString()))
        {
            context.Response.StatusCode = 403;
            return;
        }
        if (request.ContentLength is not (>= 7 and <= 25))
        {
            context.Response.StatusCode = 400;
            return;
        }
        using var reader = new StreamReader(request.Body);
        string[] tokens = (await reader.ReadToEndAsync(context.RequestAborted)).Split(' ');
        if (tokens.Length != 4 || tokens[0] is not ("d" or "m" or "u" or "c") ||
            !int.TryParse(tokens[1], out int id) || id < 0 ||
            !ushort.TryParse(tokens[2], out ushort x) || !ushort.TryParse(tokens[3], out ushort y))
        {
            context.Response.StatusCode = 400;
            return;
        }
        if (allowTouch?.Invoke() != true || ending.IsCancellationRequested)
        {
            context.Response.StatusCode = 403;
            return;
        }
        var current = latestDisplay;
        var bounds = current.Bounds;
        Point point = new(bounds.Left + x * (bounds.Width - 1) / ushort.MaxValue,
            bounds.Top + y * (bounds.Height - 1) / ushort.MaxValue);
        if (tokens[0] != "c" && Screen.FromPoint(point).DeviceName != current.DeviceName)
        {
            touch!.Cancel();
            context.Response.StatusCode = 204;
        }
        else
        {
            context.Response.StatusCode = touch!.Send(tokens[0][0], id, point) ? 204 : 409;
            if (context.Response.StatusCode == 204 && tokens[0] is "d" or "m")
            {
                long now = Environment.TickCount64;
                if (now - Interlocked.Exchange(ref lastTouch, now) > 300) WakeCapture();
            }
        }
    }

    private void MapAsset(string path, string name, string contentType)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"OpenDesk.Viewer.{name}")
            ?? throw new InvalidOperationException($"Viewer asset missing: {name}");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        byte[] content = buffer.ToArray();
        app!.MapGet(path, () => Results.Bytes(content, contentType));
    }

    private async Task StreamAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest ||
            !string.Equals(context.Request.Headers.Origin, origin, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 403;
            return;
        }

        if (Interlocked.Increment(ref connections) > MaxConnections)
        {
            Interlocked.Decrement(ref connections);
            context.Response.StatusCode = 503;
            return;
        }

        try
        {
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
                ending.Token, context.RequestAborted);
            try
            {
                byte[] challenge = Encoding.ASCII.GetBytes(key);
                var message = new byte[challenge.Length];
                using (var authentication = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                {
                    authentication.CancelAfter(TimeSpan.FromSeconds(5));
                    var received = await socket.ReceiveAsync(message.AsMemory(), authentication.Token);
                    if (received.MessageType != WebSocketMessageType.Text || !received.EndOfMessage ||
                        received.Count != challenge.Length ||
                        !CryptographicOperations.FixedTimeEquals(message, challenge))
                    {
                        if (socket.State == WebSocketState.Open)
                            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Invalid invite",
                                authentication.Token);
                        return;
                    }
                }

                Interlocked.Increment(ref viewers);
                WakeCapture();
                try
                {
                    await socket.SendAsync(Ready.AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
                    int version = context.Request.Query["v"].ToString() switch { "2" => 2, "3" => 3, _ => 1 };
                    await DeliverFramesAsync(socket, version, lifetime);
                }
                finally
                {
                    if (Interlocked.Decrement(ref viewers) == 0)
                    {
                        displayedFps = drawDelayMs = -1;
                        touch?.Cancel();
                        if (viewer is not null) audio?.EndStream(viewer);
                    }
                }
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException)
            {
                // Closing a tab or ending sharing can interrupt either direction.
            }
        }
        finally
        {
            Interlocked.Decrement(ref connections);
        }
    }

    private sealed record Frame(byte[] Bytes, long CaptureStarted);

    private async Task DeliverFramesAsync(WebSocket socket, int version, CancellationTokenSource lifetime)
    {
        // A second frame can cross the LAN while the first acknowledgement is in flight.
        // At capacity, wait for credit before choosing the newest available capture.
        bool reportsFps = version >= 2;
        int capacity = reportsFps ? 2 : 1;
        using var credit = new SemaphoreSlim(capacity, capacity);
        var sent = Channel.CreateBounded<long>(new BoundedChannelOptions(capacity) { SingleReader = true, SingleWriter = true });
        var feedback = ReadFeedbackAsync(socket, sent.Reader, credit, version, lifetime);
        try
        {
            Frame? previous = null;
            bool audioEnabled = false;
            while (!lifetime.IsCancellationRequested)
            {
                await credit.WaitAsync(lifetime.Token);
                Frame frame = await WaitForFrameAsync(previous, lifetime.Token);
                bool wantsAudio = viewer?.MirrorAudio == true;
                if (wantsAudio != audioEnabled)
                {
                    await socket.SendAsync(Encoding.ASCII.GetBytes(wantsAudio ? "audio-on" : "audio-off").AsMemory(),
                        WebSocketMessageType.Text, true, lifetime.Token);
                    audioEnabled = wantsAudio;
                }
                bool still = reportsFps && ReferenceEquals(previous?.Bytes, frame.Bytes);
                await sent.Writer.WriteAsync(still ? 0 : frame.CaptureStarted, lifetime.Token);
                if (still)
                    await socket.SendAsync(Still.AsMemory(), WebSocketMessageType.Text, true, lifetime.Token);
                else
                    await socket.SendAsync(frame.Bytes.AsMemory(), WebSocketMessageType.Binary, true, lifetime.Token);
                previous = frame;
            }
        }
        finally
        {
            lifetime.Cancel();
            sent.Writer.TryComplete();
            await feedback;
        }
    }

    private async Task ReadFeedbackAsync(WebSocket socket, ChannelReader<long> sent, SemaphoreSlim credit,
        int version, CancellationTokenSource lifetime)
    {
        var data = new byte[64];
        var captures = new long[64];
        long ordinal = 0;
        long lastReport = Stopwatch.GetTimestamp();
        long previousCount = 0;
        try
        {
            await foreach (long stamp in sent.ReadAllAsync(lifetime.Token))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var ack = await socket.ReceiveAsync(data.AsMemory(), timeout.Token);
                if (!ack.EndOfMessage || ack.MessageType != WebSocketMessageType.Text ||
                    ack.Count < 1 || data[0] != (byte)'1') break;
                if (version >= 2)
                {
                    captures[++ordinal % captures.Length] = stamp;
                    if (ack.Count < 3 || data[1] != (byte)' ' ||
                        !Utf8Parser.TryParse(data.AsSpan(2, ack.Count - 2), out long count, out int used) ||
                        count < previousCount) break;
                    if (used + 2 < ack.Count && (version != 3 ||
                        !AcceptDrawReport(data.AsSpan(used + 2, ack.Count - used - 2), ordinal, captures))) break;
                    double seconds = Stopwatch.GetElapsedTime(lastReport).TotalSeconds;
                    if (seconds >= 1)
                    {
                        displayedFps = (int)Math.Min(240, Math.Round((count - previousCount) / seconds));
                        previousCount = count;
                        lastReport = Stopwatch.GetTimestamp();
                    }
                }
                else if (ack.Count != 1) break;
                credit.Release();
            }
        }
        finally { lifetime.Cancel(); }
    }

    private bool AcceptDrawReport(ReadOnlySpan<byte> report, long ordinal, long[] captures)
    {
        // A v3 ACK may piggyback the ordinal of a previously drawn frame and the local
        // milliseconds since its draw. Subtract the wait for this ACK without comparing clocks.
        if (report.Length < 4 || report[0] != (byte)' ' ||
            !Utf8Parser.TryParse(report[1..], out long drawn, out int used) ||
            used + 2 >= report.Length || report[used + 1] != (byte)' ' ||
            !Utf8Parser.TryParse(report[(used + 2)..], out int age, out int ageLength) ||
            used + 2 + ageLength != report.Length || drawn <= 0 || drawn >= ordinal || age < 0)
            return false;
        if (ordinal - drawn >= captures.Length) return true;
        long start = captures[drawn % captures.Length];
        if (start != 0 && age < 8000)
        {
            double estimate = Stopwatch.GetElapsedTime(start).TotalMilliseconds - age;
            if (estimate >= -1 && estimate <= 8000)
            {
                drawDelayMs = Math.Max(0, (int)Math.Round(estimate));
                Interlocked.Exchange(ref lastDrawReport, Environment.TickCount64);
            }
        }
        return true;
    }

    private async Task<Frame> WaitForFrameAsync(Frame? previous, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            Task changed;
            lock (frameLock)
            {
                if (latest is not null && !ReferenceEquals(latest, previous))
                    return latest;
                changed = nextFrame.Task;
            }
            await changed.WaitAsync(cancellation);
        }
    }

    private async Task CaptureAsync()
    {
        DesktopCapture? capture = null;
        GraphicsCapture? graphics = null;
        byte[]? lastFrame = null;
        long frameCaptureStart = 0;
        StreamProfile activeProfile = quality?.Invoke() ?? profile;
        Rectangle captureBounds = Rectangle.Empty;
        long? unavailableSince = null;
        try
        {
            long lastTick = Stopwatch.GetTimestamp();
            int pollFps = activeProfile.Fps;
            Stopwatch topology = Stopwatch.StartNew();
            Stopwatch published = Stopwatch.StartNew();
            Stopwatch frameActivity = Stopwatch.StartNew();
            while (!ending.IsCancellationRequested)
            {
                // Newer WGC sessions notify us when the source actually has a frame. Poll older
                // capture APIs on a deadline that accounts for time already spent encoding.
                TimeSpan delay = Viewers == 0 || graphics?.SignalsFrames == true ? TimeSpan.FromMilliseconds(250) :
                    TimeSpan.FromSeconds(1d / pollFps) - Stopwatch.GetElapsedTime(lastTick);
                await captureWake.WaitAsync(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, ending.Token);
                lastTick = Stopwatch.GetTimestamp();
                if (Viewers == 0)
                {
                    graphics?.Dispose();
                    graphics = null;
                    capture?.Dispose();
                    capture = null;
                    lock (frameLock)
                        latest = null;
                    continue;
                }

                StreamProfile selectedProfile = quality?.Invoke() ?? profile;
                bool newProfile = activeProfile != selectedProfile;
                if ((capture is null && graphics is null) || newProfile || topology.ElapsedMilliseconds >= 1000)
                {
                    var current = target is { } monitor ? VirtualDesktop.GetDisplay(monitor) :
                        DisplayChoice.GetActive().FirstOrDefault(item =>
                            item.DeviceName == display.DeviceName && item.Identity == display.Identity);
                    if (current is null && target is not null)
                    {
                        touch?.Cancel();
                        unavailableSince ??= Environment.TickCount64;
                        if (Environment.TickCount64 - unavailableSince < 3500)
                            continue;
                    }
                    if (current is null || (expectedViewer is null && current.Bounds != display.Bounds))
                        throw new InvalidOperationException("The selected display changed. Choose it again to resume.");
                    unavailableSince = null;
                    bool newDisplay = captureBounds != current.Bounds || current.DeviceName != latestDisplay.DeviceName;
                    if ((capture is null && graphics is null) || newDisplay || newProfile)
                    {
                        if (newDisplay) touch?.Cancel();
                        capture?.Dispose();
                        graphics?.Dispose();
                        graphics = target is null ? null : TryStartGraphicsCapture(current, selectedProfile);
                        capture = graphics is null ? new DesktopCapture(current.Bounds, selectedProfile) : null;
                        lastFrame = null;
                        frameActivity.Restart();
                        activeProfile = selectedProfile;
                        pollFps = activeProfile.Fps;
                        captureBounds = current.Bounds;
                        lock (frameLock)
                            latest = null;
                    }
                    latestDisplay = current;
                    topology.Restart();
                }

                if (allowTouch?.Invoke() == false)
                    touch?.Cancel();
                else
                    touch?.CancelIfIdle();

                // Avoid desktop readback while a window is being dragged on another screen.
                // The cached frame still supplies the normal stream keepalive.
                bool hold = target is not null && lastFrame is not null && Native.IsMovingWindowOutside(captureBounds);
                bool interacting = Environment.TickCount64 - Interlocked.Read(ref lastTouch) < 450;
                byte[]? previousFrame = lastFrame;
                long capturingAt = Stopwatch.GetTimestamp();
                if (graphics is not null)
                {
                    try
                    {
                        int captureFps = hold ? 8 : interacting || frameActivity.ElapsedMilliseconds < 750 ? activeProfile.Fps : 12;
                        graphics.SetFrameRate(captureFps);
                        if (!hold)
                            lastFrame = await graphics.GrabAsync(lastFrame is null) ?? lastFrame;
                        if (lastFrame is null && frameActivity.ElapsedMilliseconds >= 2500)
                            throw new InvalidOperationException("Windows Graphics Capture did not deliver an initial frame.");
                    }
                    catch (Exception error) when (IsGraphicsCaptureFailure(error))
                    {
                        Trace.TraceWarning("OpenDesk switched to compatible capture ({0}).", error.GetType().Name);
                        graphics.Dispose();
                        graphics = null;
                        capture = new DesktopCapture(captureBounds, activeProfile);
                        frameActivity.Restart();
                    }
                }
                if (!hold && capture is not null)
                    lastFrame = capture.Grab();
                if (lastFrame is not { } frame)
                    continue;
                if (!ReferenceEquals(previousFrame, frame))
                {
                    frameActivity.Restart();
                    frameCaptureStart = capturingAt;
                }
                if (target is not null)
                {
                    // Static virtual screens need fewer readbacks. A fresh frame restores the selected cap.
                    int idleFps = graphics is null ? 8 : 12;
                    pollFps = hold ? 8 : interacting || frameActivity.ElapsedMilliseconds < 750 ? activeProfile.Fps : idleFps;
                }
                lock (frameLock)
                {
                    if (ReferenceEquals(frame, latest?.Bytes) && published.ElapsedMilliseconds < 1500)
                        continue;
                    latest = new Frame(frame, frameCaptureStart);
                    published.Restart();
                    nextFrame.TrySetResult();
                    nextFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
        catch (OperationCanceledException) when (ending.IsCancellationRequested) { }
        catch (Exception error)
        {
            captureError = error.Message;
            await ending.CancelAsync();
        }
        finally
        {
            graphics?.Dispose();
            capture?.Dispose();
        }
    }

    private GraphicsCapture? TryStartGraphicsCapture(DisplayChoice display, StreamProfile profile)
    {
        try { return new GraphicsCapture(display, profile, WakeCapture); }
        catch (Exception error) when (IsGraphicsCaptureFailure(error))
        {
            Trace.TraceWarning("OpenDesk could not start Windows Graphics Capture ({0}).", error.GetType().Name);
            return null;
        }
    }

    private static bool IsGraphicsCaptureFailure(Exception error) =>
        error is InvalidOperationException or NotSupportedException or UnauthorizedAccessException or
            InvalidCastException or System.Runtime.InteropServices.ExternalException;

    public async ValueTask DisposeAsync()
    {
        await ending.CancelAsync();
        touch?.Dispose();
        try
        {
            if (captureTask is not null)
                await captureTask;
            if (app is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await app.StopAsync(timeout.Token);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
                await app.DisposeAsync();
            }
        }
        finally
        {
            ending.Dispose();
        }
    }
}
