using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace OpenDesk;

internal sealed record AudioOutput(string Id, string Name)
{
    public override string ToString() => Name;

    internal static AudioOutput[] List()
    {
        using var enumerator = new MMDeviceEnumerator();
        var outputs = new List<AudioOutput>();
        string? primary = null;
        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
        {
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            primary = device.ID;
        }
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
                outputs.Add(new(device.ID, device.FriendlyName));
        }
        return outputs.OrderByDescending(output => output.Id == primary).ThenBy(output => output.Name).ToArray();
    }
}

// One capture per parent output. A slow viewer may drop old packets independently of the other viewer.
internal sealed class AudioMirror(ViewerPreferences preferences) : IDisposable
{
    internal const int HeaderLength = 12;
    internal static long ClockMicros => (long)(Stopwatch.GetTimestamp() * (1000000d / Stopwatch.Frequency));
    private readonly object gate = new();
    private readonly ConcurrentDictionary<ViewerPreferences.Viewer, Feed> feeds = new();
    private Capture? capture;
    private bool disposed;
    private volatile string? error;
    private long lastPacket;
    internal string? Error => error;

    private sealed class Capture(MMDevice device) : WasapiCapture(device, true, 20)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            base.GetAudioClientStreamFlags() | AudioClientStreamFlags.Loopback;
    }

    internal sealed class Feed
    {
        internal readonly Channel<byte[]> Packets = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
    }

    internal bool IsStreaming(ViewerPreferences.Viewer viewer) => feeds.ContainsKey(viewer);

    internal void SetParent(string id)
    {
        lock (gate)
        {
            if (preferences.AudioParent == id) return;
            preferences.AudioParent = id;
            foreach (var viewer in feeds.Keys) Remove(viewer);
            error = null;
        }
    }

    internal void Enable(ViewerPreferences.Viewer viewer, bool enabled)
    {
        lock (gate)
        {
            viewer.MirrorAudio = enabled;
            if (!enabled) Remove(viewer);
            preferences.Save();
        }
    }

    internal Feed? Subscribe(ViewerPreferences.Viewer viewer)
    {
        lock (gate)
        {
            if (disposed || !viewer.MirrorAudio || preferences.AudioParent is not { } id || feeds.ContainsKey(viewer))
                return null;
            var feed = new Feed();
            feeds[viewer] = feed;
            try
            {
                if (capture is null)
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var output = enumerator.GetDevice(id);
                    capture = new Capture(output) { WaveFormat = new WaveFormat(48000, 16, 2) };
                    capture.DataAvailable += OnData;
                    capture.RecordingStopped += OnStopped;
                    capture.StartRecording();
                    error = null;
                }
                return feed;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException or ArgumentException)
            {
                error = "Cannot capture the selected Windows output. Check the device or choose another output.";
                Remove(viewer);
                return null;
            }
        }
    }

    private void OnData(object? sender, WaveInEventArgs packet)
    {
        if (packet.BytesRecorded == 0) return;
        var bytes = GC.AllocateUninitializedArray<byte>(HeaderLength + packet.BytesRecorded);
        long now = ClockMicros;
        Interlocked.Exchange(ref lastPacket, now);
        BinaryPrimitives.WriteInt64BigEndian(bytes, now);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), packet.BytesRecorded);
        packet.Buffer.AsSpan(0, packet.BytesRecorded).CopyTo(bytes.AsSpan(HeaderLength));
        foreach (var entry in feeds)
            entry.Value.Packets.Writer.TryWrite(bytes);
    }

    internal void PulseIfSilent()
    {
        if (feeds.IsEmpty || ClockMicros - Interlocked.Read(ref lastPacket) < 1000000) return;
        var heartbeat = new byte[HeaderLength];
        BinaryPrimitives.WriteInt64BigEndian(heartbeat, ClockMicros);
        foreach (var entry in feeds) entry.Value.Packets.Writer.TryWrite(heartbeat);
    }

    private void OnStopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception is null) return;
        error = "Audio capture stopped. Check the selected Windows output.";
        foreach (var entry in feeds)
            entry.Value.Packets.Writer.TryComplete();
    }

    internal void Unsubscribe(ViewerPreferences.Viewer viewer, Feed feed)
    {
        lock (gate)
            if (feeds.TryGetValue(viewer, out var current) && current == feed) Remove(viewer);
    }

    internal void EndStream(ViewerPreferences.Viewer viewer)
    {
        lock (gate) Remove(viewer);
    }

    private void Remove(ViewerPreferences.Viewer viewer)
    {
        if (feeds.TryRemove(viewer, out var feed)) feed.Packets.Writer.TryComplete();
        if (feeds.IsEmpty && capture is not null)
        {
            capture.DataAvailable -= OnData;
            capture.RecordingStopped -= OnStopped;
            capture.Dispose();
            capture = null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var viewer in feeds.Keys) Remove(viewer);
        }
    }
}
