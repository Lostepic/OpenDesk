package org.opendesk.viewer;

import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTimestamp;
import android.media.AudioTrack;
import android.os.Process;
import android.util.Log;
import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.ShortBuffer;
import javax.net.ssl.HttpsURLConnection;

/** Plays the paired PC's 48 kHz stereo PCM directly into the Android mixer. */
final class MirrorPlayback extends Thread {
    interface ConnectionFactory { HttpsURLConnection open() throws IOException; }

    private static final int RATE = 48000;
    private static final int FRAME_BYTES = 4;
    private static final int MAX_PACKET_BYTES = 32768;
    private static final long TARGET_DELAY_US = 62000;
    private static final String TAG = "OpenDeskAudio";
    private final ConnectionFactory factory;
    private final int burstFrames;
    private volatile boolean closed;
    private volatile HttpsURLConnection connection;
    private volatile ClockSample clockSample;

    private static final class ClockSample {
        final long offsetUs, roundTripUs, measuredAtUs;
        ClockSample(long sent, long received, long hostTime) {
            roundTripUs = received - sent;
            offsetUs = sent + roundTripUs / 2 - hostTime;
            measuredAtUs = received;
        }
    }

    MirrorPlayback(Context context, ConnectionFactory factory) {
        super("OpenDesk playback");
        this.factory = factory;
        AudioManager manager = (AudioManager)context.getSystemService(Context.AUDIO_SERVICE);
        int frames = 480;
        try { frames = Integer.parseInt(manager.getProperty(AudioManager.PROPERTY_OUTPUT_FRAMES_PER_BUFFER)); }
        catch (NumberFormatException ignored) { }
        burstFrames = Math.max(192, Math.min(960, frames));
    }

    void close() {
        closed = true;
        interrupt();
        HttpsURLConnection current = connection;
        if (current != null) new Thread(current::disconnect, "OpenDesk audio close").start();
    }

    @Override public void run() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO);
        while (!closed) {
            try {
                HttpsURLConnection request = factory.open();
                connection = request;
                if (closed) return;
                request.setConnectTimeout(3500);
                request.setReadTimeout(15000);
                request.setRequestMethod("POST");
                request.setRequestProperty("Accept-Encoding", "identity");
                request.setRequestProperty("X-OpenDesk-Audio", "pcm16-v1");
                if (request.getResponseCode() == 200) {
                    long hostClock = request.getHeaderFieldLong("X-OpenDesk-Clock", -1);
                    if (hostClock <= 0) throw new IOException("Missing capture clock");
                    long initialOffset = micros() - hostClock;
                    Thread clock = null;
                    clockSample = null;
                    if ("clock-v1".equals(request.getHeaderField("X-OpenDesk-Audio-Timing"))) {
                        clock = new Thread(() -> measureClock(request), "OpenDesk playback clock");
                        clock.start();
                    }
                    try { play(request, initialOffset); }
                    finally { if (clock != null) clock.interrupt(); }
                }
            } catch (IOException | IllegalStateException | IllegalArgumentException ignored) {
                // Source changes and display reconnects can close the audio request.
            } finally {
                HttpsURLConnection current = connection;
                connection = null;
                if (current != null) current.disconnect();
            }
            if (!closed) {
                try { Thread.sleep(600); }
                catch (InterruptedException ignored) { }
            }
        }
    }

    private void measureClock(HttpsURLConnection stream) {
        while (!closed && connection == stream && !Thread.currentThread().isInterrupted()) {
            ClockSample best = null;
            for (int i = 0; i < 3 && !closed && connection == stream; i++) {
                HttpsURLConnection probe = null;
                try {
                    probe = factory.open();
                    probe.setConnectTimeout(2000);
                    probe.setReadTimeout(2000);
                    probe.setRequestMethod("POST");
                    probe.setDoOutput(true);
                    probe.setFixedLengthStreamingMode(1);
                    probe.setRequestProperty("X-OpenDesk-Audio", "clock-v1");
                    long sent;
                    try (OutputStream body = probe.getOutputStream()) {
                        sent = micros();
                        body.write(1);
                    }
                    if (probe.getResponseCode() != 204) break;
                    long received = micros();
                    long host = probe.getHeaderFieldLong("X-OpenDesk-Clock", -1);
                    if (host <= 0) break;
                    ClockSample sample = new ClockSample(sent, received, host);
                    if (sample.roundTripUs <= 30000 && (best == null || sample.roundTripUs < best.roundTripUs))
                        best = sample;
                } catch (IOException ignored) {
                    break;
                } finally {
                    if (probe != null) probe.disconnect();
                }
            }
            if (best != null && connection == stream) clockSample = best;
            try { Thread.sleep(30000); }
            catch (InterruptedException ended) { return; }
        }
    }

    private static int resizeStereo(ShortBuffer stereo, int inputFrames, int outputFrames) {
        // Read ahead when shrinking or work backwards when expanding to keep the interpolation in place.
        boolean expand = outputFrames > inputFrames;
        for (int step = 1; step < outputFrames; step++) {
            int out = expand ? outputFrames - step : step;
            double position = (double)out * (inputFrames - 1) / (outputFrames - 1);
            int index = (int)position;
            int next = Math.min(index + 1, inputFrames - 1);
            double fraction = position - index;
            for (int channel = 0; channel < 2; channel++) {
                int a = stereo.get(index * 2 + channel);
                int b = stereo.get(next * 2 + channel);
                stereo.put(out * 2 + channel, (short)Math.round(a + (b - a) * fraction));
            }
        }
        return outputFrames;
    }

    private static long micros() { return System.nanoTime() / 1000; }

    private void play(HttpsURLConnection request, long offset) throws IOException {
        AudioFormat format = new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).setSampleRate(RATE).build();
        int minimum = AudioTrack.getMinBufferSize(RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        AudioTrack track = new AudioTrack.Builder().setAudioAttributes(new AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
            .setAudioFormat(format).setTransferMode(AudioTrack.MODE_STREAM)
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .setBufferSizeInBytes(Math.max(minimum, 2 * burstFrames * FRAME_BYTES)).build();
        try (DataInputStream input = new DataInputStream(new BufferedInputStream(request.getInputStream()))) {
            // The mixer wakes once per hardware burst. Leave half a burst of headroom for Wi-Fi jitter.
            track.setBufferSizeInFrames(burstFrames + burstFrames / 2);
            byte[] samples = new byte[MAX_PACKET_BYTES + 256 * FRAME_BYTES];
            ShortBuffer stereo = ByteBuffer.wrap(samples).order(ByteOrder.LITTLE_ENDIAN).asShortBuffer();
            AudioTimestamp stamp = new AudioTimestamp();
            long written = 0, lastReport = micros(), lastArrival = lastReport;
            int dropped = 0, lastUnderruns = 0, reportedUnderruns = 0, measurements = 0;
            long nextTimingCheck = 0, stableSince = micros(), accumulatedDelayUs = 0;
            double filteredDelayUs = 0, frameCorrection = 0;
            boolean playing = false;
            while (!closed) {
                long captured = input.readLong();
                int length = input.readInt();
                if (length == 0) continue; // Idle heartbeat while the parent is silent.
                if (length < 0 || length > MAX_PACKET_BYTES || length % FRAME_BYTES != 0)
                    throw new IOException("Invalid audio packet");
                input.readFully(samples, 0, length);
                long arrival = micros();
                long transit = arrival - captured;
                // Track the shortest observed transit. Allow slow clock drift without following bursts of queued data.
                offset = Math.min(transit, offset + Math.max(0, arrival - lastArrival) / 1000);
                lastArrival = arrival;
                ClockSample clock = clockSample;
                if (clock != null && arrival - clock.measuredAtUs > 90000000) clock = null;
                long hostOffset = clock == null ? offset : clock.offsetUs;
                long age = transit - hostOffset;
                if (age > 45000) {
                    dropped++;
                    continue;
                }
                if (!playing) {
                    track.play();
                    playing = true;
                }
                int frames = length / FRAME_BYTES;
                if (arrival >= nextTimingCheck) {
                    int underruns = track.getUnderrunCount();
                    if (underruns != lastUnderruns) stableSince = arrival;
                    lastUnderruns = underruns;
                    if (track.getTimestamp(stamp) && Math.abs(micros() - stamp.nanoTime / 1000) < 150000) {
                        long presented = stamp.nanoTime / 1000 + (written - stamp.framePosition) * 1000000 / RATE;
                        long firstCaptured = captured + hostOffset - frames * 1000000L / RATE;
                        long delayUs = presented - firstCaptured;
                        if (delayUs > 0 && delayUs < 250000) {
                            filteredDelayUs = filteredDelayUs == 0 ? delayUs : (3 * filteredDelayUs + delayUs) / 4;
                            accumulatedDelayUs += delayUs;
                            measurements++;
                        } else filteredDelayUs = 0;
                    } else filteredDelayUs = 0;
                    nextTimingCheck = arrival + 100000;
                }
                // Both viewers follow the same PC presentation deadline. Slow the early speaker slightly
                // and drain delay at the late speaker. Leave the hardware queue alone after underruns.
                if (filteredDelayUs > 0 && frames > 2) {
                    double errorUs = filteredDelayUs - TARGET_DELAY_US;
                    if (Math.abs(errorUs) > 2000 && (errorUs < 0 || arrival - stableSince > 1500000)) {
                        double correction = Math.max(-0.004, Math.min(0.006, errorUs / 2000000));
                        frameCorrection += frames * correction;
                        int adjust = (int)frameCorrection;
                        if (adjust != 0) {
                            length = resizeStereo(stereo, frames, frames - adjust) * FRAME_BYTES;
                            frameCorrection -= adjust;
                        }
                    }
                }
                for (int pos = 0; pos < length && !closed;) {
                    int count = track.write(samples, pos, length - pos, AudioTrack.WRITE_BLOCKING);
                    if (count <= 0) throw new IOException("Playback interrupted");
                    pos += count;
                    written += count / FRAME_BYTES;
                }
                if (arrival - lastReport >= 5000000) {
                    int underruns = track.getUnderrunCount();
                    if (measurements > 0) {
                        Log.d(TAG, "Estimated capture-to-output ms=" + accumulatedDelayUs / measurements / 1000
                            + " clockRttUs=" + (clock == null ? -1 : clock.roundTripUs)
                            + " latePackets=" + dropped + " underruns=" + (underruns - reportedUnderruns));
                    }
                    reportedUnderruns = underruns;
                    accumulatedDelayUs = 0;
                    measurements = 0;
                    lastReport = arrival;
                    dropped = 0;
                }
            }
        } finally {
            if (track.getPlayState() == AudioTrack.PLAYSTATE_PLAYING) track.pause();
            track.flush();
            track.release();
        }
    }
}
