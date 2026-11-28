/*
 * ScreenStreamClient.java
 *
 * What this file is for:
 *   The headset half of the Quest Screens video stream. It connects to the Mac host app
 *   (see ../../../../Sources/AppLogic.swift for the "QS1" protocol), receives H.264 video,
 *   and decodes it with Android's hardware decoder (MediaCodec) straight onto an
 *   android.view.Surface.
 *
 *   That Surface belongs to an OpenXR composition layer (see Assets/Scripts/ScreenStreamer.cs).
 *   The headset's compositor draws it directly, so decoded pictures never pass through Unity's
 *   renderer: no copies, low latency, and sharp text.
 *
 * How it is used (from C#, through AndroidJavaObject):
 *   client = new ScreenStreamClient(surface, "127.0.0.1", 9944);
 *   client.start();          // starts a background thread; reconnects by itself
 *   client.getStatus();      // one line of text for the log or a status display
 *   client.stop();           // closes the socket, stops the decoder
 *
 * Threads:
 *   - "QS-net": connects, reads messages, feeds the decoder's input side.
 *   - "QS-out": takes decoded pictures from the decoder and shows them on the Surface.
 *   One Decoder object (MediaCodec + its "QS-out" thread) exists per connection.
 *
 * Why the stream is rewritten from AVCC to Annex-B here:
 *   The Mac sends what VideoToolbox makes: NAL units with a 4-byte length in front (AVCC),
 *   and the SPS/PPS inside an "avcC" record. Android's decoder documentation asks for
 *   start codes (00 00 00 01) in front of each NAL unit and for SPS in "csd-0" and PPS in
 *   "csd-1". With a 4-byte length the rewrite is done in place: the length becomes the
 *   start code, so nothing is copied.
 *
 * Logs go to logcat with the tag "QuestScreens":  adb logcat -s QuestScreens
 * Every 5 seconds a "Stats" line gives frames received per second, Mbit/s, and the delay:
 * how much later than usual frames are arriving (arrival time minus the Mac's capture time,
 * relative to the smallest value seen). A delay that keeps growing means a backlog.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
package com.example.questscreens;

import android.media.MediaCodec;
import android.media.MediaFormat;
import android.util.Log;
import android.view.Surface;

import org.json.JSONObject;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;

/**
 * Receives the Mac's screen stream and decodes it onto a Surface. Reconnects on its own
 * until {@link #stop()} is called, so the headset app can be started before the Mac app.
 */
public final class ScreenStreamClient {

    /** Logcat tag. */
    private static final String TAG = "QuestScreens";

    /** First thing sent after connecting; must match StreamProtocol.clientHello on the Mac. */
    private static final byte[] CLIENT_HELLO = "QS1\n".getBytes(StandardCharsets.US_ASCII);

    /** Message kind for the AVCC decoder configuration record (MessageKind.codecConfig). */
    private static final int KIND_CODEC_CONFIG = 1;

    /** Message kind for one video frame (MessageKind.videoFrame). */
    private static final int KIND_VIDEO_FRAME = 2;

    /** Biggest message accepted. A 1440p key frame at 30 Mbit/s is well under 2 MB. */
    private static final int MAX_MESSAGE_BYTES = 16 * 1024 * 1024;

    /** How long to wait between connection attempts. */
    private static final long RETRY_DELAY_MS = 1000;

    /** Where decoded pictures go (owned by the composition layer, not by this class). */
    private final Surface surface;

    /** Mac address: "127.0.0.1" over USB with adb reverse, or the Mac's LAN address. */
    private final String host;

    /** Mac TCP port, 9944. */
    private final int port;

    /** False once stop() was called; every loop checks it. */
    private volatile boolean running;

    /** The network thread, or null when stopped. */
    private Thread netThread;

    /** The open connection, kept so stop() can close it and unblock a pending read. */
    private volatile Socket socket;

    /** Human readable state, read by C# for logging. */
    private volatile String status = "Not started";

    /** Frames shown since start (counted by the output thread). */
    private volatile long framesShown;

    /** Picture size the Mac announced in its handshake; 0 until connected. Read by C# to size the panel. */
    private volatile int videoWidth;
    private volatile int videoHeight;

    /** True while connected to the Mac (extra desktops are hidden in the headset otherwise). */
    private volatile boolean connected;

    /**
     * Creates a client. Nothing happens until start().
     *
     * @param surfaceObject the android.view.Surface to draw into. Typed as Object because
     *                      that is how Unity's OpenXR layer utility hands it over.
     * @param host          Mac host name or address.
     * @param port          Mac TCP port.
     * @throws IllegalArgumentException when surfaceObject is not a Surface.
     */
    public ScreenStreamClient(Object surfaceObject, String host, int port) {
        if (!(surfaceObject instanceof Surface)) {
            throw new IllegalArgumentException("Expected an android.view.Surface, got "
                    + (surfaceObject == null ? "null" : surfaceObject.getClass().getName()));
        }
        this.surface = (Surface) surfaceObject;
        this.host = host;
        this.port = port;
    }

    /** Starts the background thread. Calling it twice does nothing the second time. */
    public synchronized void start() {
        if (running) {
            return;
        }
        running = true;
        netThread = new Thread(this::runLoop, "QS-net");
        netThread.start();
    }

    /**
     * Stops everything and waits up to two seconds for the network thread to finish.
     * Closing the socket is what wakes a thread that is blocked reading.
     */
    public synchronized void stop() {
        running = false;
        closeQuietly(socket);
        if (netThread != null) {
            try {
                netThread.join(2000);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
            netThread = null;
        }
        setStatus("Stopped");
    }

    /**
     * @return one line describing what the client is doing, e.g. "Streaming 1920x1080, 1234 frames".
     */
    public String getStatus() {
        return status;
    }

    /** @return picture width from the Mac's handshake, or 0 before the first connection. */
    public int getVideoWidth() {
        return videoWidth;
    }

    /** @return picture height from the Mac's handshake, or 0 before the first connection. */
    public int getVideoHeight() {
        return videoHeight;
    }

    /** @return true while connected to the Mac's stream. */
    public boolean isConnected() {
        return connected;
    }

    /** @return number of frames shown on the Surface since start(). */
    public long getFramesShown() {
        return framesShown;
    }

    // ------------------------------------------------------------------------------------------
    // Network thread
    // ------------------------------------------------------------------------------------------

    /** Body of the "QS-net" thread: connect, stream, and on any failure wait and try again. */
    private void runLoop() {
        while (running) {
            Decoder decoder = null;
            try {
                setStatus("Connecting to " + host + ":" + port);
                Socket s = new Socket();
                socket = s;
                // No delay: frames are small and latency matters more than packet count.
                s.setTcpNoDelay(true);
                s.setReceiveBufferSize(1024 * 1024);
                s.connect(new InetSocketAddress(host, port), 2000);

                OutputStream out = s.getOutputStream();
                out.write(CLIENT_HELLO);
                out.flush();

                DataInputStream in = new DataInputStream(s.getInputStream());
                JSONObject hello = new JSONObject(readLine(in));
                int width = hello.getInt("width");
                int height = hello.getInt("height");
                videoWidth = width;
                videoHeight = height;
                connected = true;
                Log.i(TAG, "Connected. Mac says: " + hello);
                setStatus("Connected, waiting for video " + width + "x" + height);

                decoder = streamFrames(in, width, height);
            } catch (Exception e) {
                if (running) {
                    Log.w(TAG, "Connection ended: " + e);
                    setStatus("Waiting for the Mac app (" + e.getClass().getSimpleName() + ")");
                }
            } finally {
                connected = false;
                if (decoder != null) {
                    decoder.release();
                }
                closeQuietly(socket);
                socket = null;
            }
            sleepQuietly(RETRY_DELAY_MS);
        }
    }

    /**
     * Reads binary messages until the connection ends, feeding video into a decoder.
     *
     * @param in     the socket stream, positioned just after the JSON line.
     * @param width  picture width from the JSON line.
     * @param height picture height from the JSON line.
     * @return the decoder that was in use (the caller releases it), or null if none was made.
     * @throws IOException when the connection fails or a message is malformed.
     */
    private Decoder streamFrames(DataInputStream in, int width, int height) throws IOException {
        Decoder decoder = null;
        int nalLengthSize = 4;
        // A decoder can only start at a key frame; frames before the first one are skipped.
        boolean seenKeyFrame = false;

        // Statistics for the 5-second "Stats" log line (see the file header).
        long statsStartMs = System.currentTimeMillis();
        int statsFrames = 0;
        long statsBytes = 0;
        long minTransitUs = Long.MAX_VALUE;
        long maxDelayUs = 0;
        long sumDelayUs = 0;

        try {
            while (running) {
                int length = in.readInt();
                if (length < 1 || length > MAX_MESSAGE_BYTES) {
                    throw new IOException("Bad message length " + length);
                }
                int kind = in.readUnsignedByte();
                byte[] payload = new byte[length - 1];
                in.readFully(payload);

                if (kind == KIND_CODEC_CONFIG) {
                    AvcConfig config = AvcConfig.parse(payload);
                    nalLengthSize = config.nalLengthSize;
                    if (decoder != null) {
                        decoder.release();
                    }
                    decoder = new Decoder(surface, width, height, config);
                    seenKeyFrame = false;
                    setStatus("Decoder ready " + width + "x" + height);
                } else if (kind == KIND_VIDEO_FRAME) {
                    if (decoder == null || payload.length <= 8) {
                        continue;
                    }
                    long timestampUs = ByteBuffer.wrap(payload, 0, 8).getLong();

                    // Transit = arrival minus capture time. The two clocks are unrelated, so only
                    // the change matters: delay = transit minus the smallest transit seen.
                    long transitUs = System.nanoTime() / 1000 - timestampUs;
                    minTransitUs = Math.min(minTransitUs, transitUs);
                    long delayUs = transitUs - minTransitUs;
                    statsFrames++;
                    statsBytes += payload.length;
                    sumDelayUs += delayUs;
                    maxDelayUs = Math.max(maxDelayUs, delayUs);
                    long nowMs = System.currentTimeMillis();
                    if (nowMs - statsStartMs >= 5000) {
                        double seconds = (nowMs - statsStartMs) / 1000.0;
                        Log.i(TAG, String.format(java.util.Locale.US,
                                "Stats port " + port + ": %.1f fps received, %.1f Mbit/s, delay avg %d ms, max %d ms, decoder hold avg %d ms, %d shown in total",
                                statsFrames / seconds, statsBytes * 8 / seconds / 1e6,
                                sumDelayUs / Math.max(1, statsFrames) / 1000, maxDelayUs / 1000,
                                decoder != null ? decoder.holdSumUs / Math.max(1, decoder.holdCount) / 1000 : -1, framesShown));
                        if (decoder != null) { decoder.holdSumUs = 0; decoder.holdCount = 0; }
                        statsStartMs = nowMs;
                        statsFrames = 0;
                        statsBytes = 0;
                        sumDelayUs = 0;
                        maxDelayUs = 0;
                    }

                    byte[] annexB = avccToAnnexB(payload, 8, nalLengthSize);
                    if (!seenKeyFrame) {
                        if (!containsIdr(annexB)) {
                            continue;
                        }
                        seenKeyFrame = true;
                        Log.i(TAG, "First key frame received, decoding starts.");
                    }
                    decoder.queue(annexB, timestampUs);
                    setStatus("Streaming " + width + "x" + height + ", " + framesShown + " frames shown");
                }
                // Unknown kinds are skipped so a newer Mac app does not break an older headset app.
            }
        } catch (IOException | RuntimeException e) {
            if (decoder != null) {
                decoder.release();
            }
            throw e;
        }
        return decoder;
    }

    /**
     * Reads one "\n"-terminated UTF-8 line (the JSON handshake).
     *
     * @param in the socket stream.
     * @return the line without the newline.
     * @throws IOException when the connection ends first or the line is unreasonably long.
     */
    private static String readLine(InputStream in) throws IOException {
        byte[] buffer = new byte[4096];
        int count = 0;
        while (true) {
            int b = in.read();
            if (b < 0) {
                throw new IOException("Connection closed during handshake");
            }
            if (b == '\n') {
                return new String(buffer, 0, count, StandardCharsets.UTF_8);
            }
            if (count == buffer.length) {
                throw new IOException("Handshake line too long");
            }
            buffer[count++] = (byte) b;
        }
    }

    // ------------------------------------------------------------------------------------------
    // H.264 byte handling
    // ------------------------------------------------------------------------------------------

    /**
     * Turns an AVCC access unit (length-prefixed NAL units) into Annex-B (start-code-prefixed).
     * With 4-byte lengths the result has the same size, so it is rewritten in place.
     *
     * @param data          message payload.
     * @param offset        where the access unit starts (after the 8-byte timestamp).
     * @param nalLengthSize 1, 2 or 4, from the avcC record.
     * @return the Annex-B bytes.
     * @throws IOException when a NAL length runs past the end of the data.
     */
    static byte[] avccToAnnexB(byte[] data, int offset, int nalLengthSize) throws IOException {
        if (nalLengthSize == 4) {
            byte[] out = new byte[data.length - offset];
            System.arraycopy(data, offset, out, 0, out.length);
            int pos = 0;
            while (pos + 4 <= out.length) {
                int nalLength = ((out[pos] & 0xFF) << 24) | ((out[pos + 1] & 0xFF) << 16)
                        | ((out[pos + 2] & 0xFF) << 8) | (out[pos + 3] & 0xFF);
                if (nalLength < 0 || pos + 4 + nalLength > out.length) {
                    throw new IOException("NAL length " + nalLength + " runs past the frame");
                }
                out[pos] = 0;
                out[pos + 1] = 0;
                out[pos + 2] = 0;
                out[pos + 3] = 1;
                pos += 4 + nalLength;
            }
            return out;
        }

        // 1- or 2-byte lengths: VideoToolbox does not produce these, but the record allows them.
        java.io.ByteArrayOutputStream out = new java.io.ByteArrayOutputStream(data.length);
        int pos = offset;
        while (pos + nalLengthSize <= data.length) {
            int nalLength = 0;
            for (int i = 0; i < nalLengthSize; i++) {
                nalLength = (nalLength << 8) | (data[pos + i] & 0xFF);
            }
            pos += nalLengthSize;
            if (pos + nalLength > data.length) {
                throw new IOException("NAL length " + nalLength + " runs past the frame");
            }
            out.write(0);
            out.write(0);
            out.write(0);
            out.write(1);
            out.write(data, pos, nalLength);
            pos += nalLength;
        }
        return out.toByteArray();
    }

    /**
     * Checks whether an Annex-B access unit holds an IDR slice (NAL type 5), i.e. is a key frame.
     *
     * @param annexB access unit with 4-byte start codes.
     * @return true when a decoder can start at this frame.
     */
    static boolean containsIdr(byte[] annexB) {
        for (int i = 0; i + 4 < annexB.length; i++) {
            if (annexB[i] == 0 && annexB[i + 1] == 0 && annexB[i + 2] == 0 && annexB[i + 3] == 1) {
                if ((annexB[i + 4] & 0x1F) == 5) {
                    return true;
                }
                i += 3;
            }
        }
        return false;
    }

    /** The parts of an avcC decoder configuration record that MediaCodec needs. */
    static final class AvcConfig {
        /** SPS NAL units, each with a start code in front ("csd-0"). */
        final byte[] sps;
        /** PPS NAL units, each with a start code in front ("csd-1"). */
        final byte[] pps;
        /** Size of the length field in front of each NAL unit in frames: 1, 2 or 4. */
        final int nalLengthSize;

        /**
         * @param sps           SPS with start codes.
         * @param pps           PPS with start codes.
         * @param nalLengthSize 1, 2 or 4.
         */
        private AvcConfig(byte[] sps, byte[] pps, int nalLengthSize) {
            this.sps = sps;
            this.pps = pps;
            this.nalLengthSize = nalLengthSize;
        }

        /**
         * Parses an avcC record (ISO/IEC 14496-15, AVCDecoderConfigurationRecord):
         * version, profile, compatibility, level, 0xFC|lengthSizeMinusOne,
         * 0xE0|numSPS, then each SPS as [2-byte length][bytes], numPPS, then each PPS likewise.
         *
         * @param record the bytes of the codec-config message.
         * @return SPS, PPS and length size.
         * @throws IOException when the record is too short or not version 1.
         */
        static AvcConfig parse(byte[] record) throws IOException {
            try {
                if (record.length < 7 || record[0] != 1) {
                    throw new IOException("Not an avcC record");
                }
                int nalLengthSize = (record[4] & 0x03) + 1;
                java.io.ByteArrayOutputStream sps = new java.io.ByteArrayOutputStream();
                java.io.ByteArrayOutputStream pps = new java.io.ByteArrayOutputStream();
                int pos = 5;
                int numSps = record[pos++] & 0x1F;
                for (int i = 0; i < numSps; i++) {
                    int len = ((record[pos] & 0xFF) << 8) | (record[pos + 1] & 0xFF);
                    pos += 2;
                    sps.write(new byte[] {0, 0, 0, 1});
                    sps.write(record, pos, len);
                    pos += len;
                }
                int numPps = record[pos++] & 0xFF;
                for (int i = 0; i < numPps; i++) {
                    int len = ((record[pos] & 0xFF) << 8) | (record[pos + 1] & 0xFF);
                    pos += 2;
                    pps.write(new byte[] {0, 0, 0, 1});
                    pps.write(record, pos, len);
                    pos += len;
                }
                return new AvcConfig(sps.toByteArray(), pps.toByteArray(), nalLengthSize);
            } catch (ArrayIndexOutOfBoundsException e) {
                throw new IOException("avcC record is cut short", e);
            }
        }
    }

    // ------------------------------------------------------------------------------------------
    // Decoder
    // ------------------------------------------------------------------------------------------

    /**
     * One hardware H.264 decoder that renders onto the Surface, plus the "QS-out" thread that
     * releases each decoded picture to the Surface as soon as it is ready.
     */
    private final class Decoder {
        /** The Android hardware decoder. */
        private final MediaCodec codec;
        /** Drains decoded pictures; ends when release() sets done. */
        private final Thread outputThread;
        /** Set by release() so the output thread stops. */
        private volatile boolean done;

        /**
         * When each frame went into the decoder (by its timestamp), to measure how long the
         * decoder holds frames before showing them (logged in the Stats line as "decoder
         * hold"). Some decoders keep a frame until the next one arrives, which adds lag
         * when frames are sparse (2026-11-27).
         */
        private final java.util.concurrent.ConcurrentHashMap<Long, Long> queuedAt = new java.util.concurrent.ConcurrentHashMap<>();
        /** Sum and count of hold times since the last Stats line (microseconds). */
        volatile long holdSumUs, holdCount;

        /**
         * Creates, configures and starts the decoder and its output thread.
         *
         * @param surface where pictures go.
         * @param width   picture width.
         * @param height  picture height.
         * @param config  SPS/PPS from the avcC record.
         * @throws IOException when the device has no H.264 decoder.
         */
        Decoder(Surface surface, int width, int height, AvcConfig config) throws IOException {
            MediaFormat format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height);
            format.setByteBuffer("csd-0", ByteBuffer.wrap(config.sps));
            format.setByteBuffer("csd-1", ByteBuffer.wrap(config.pps));
            // Ask for low-latency output: show each frame as soon as it is decoded instead of
            // holding a few back. KEY_LOW_LATENCY is the standard key (Android 11+); the
            // "vendor.qti-ext..." key is the Qualcomm one the Quest 2's XR2 chip understands.
            // Decoders ignore keys they do not know.
            format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
            format.setInteger("vendor.qti-ext-dec-low-latency.enable", 1);
            // Qualcomm: give frames out in decode order instead of holding them for possible
            // reordering (the stream is Baseline, which never reorders). Measured 2026-11-27: the
            // decoder held each frame ~135 ms without this and with a High-profile stream.
            format.setInteger("vendor.qti-ext-dec-picture-order.enable", 1);
            // Priority 0 means "real time".
            format.setInteger(MediaFormat.KEY_PRIORITY, 0);

            codec = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
            codec.configure(format, surface, null, 0);
            codec.start();
            Log.i(TAG, "Decoder " + codec.getName() + " started for " + width + "x" + height);

            outputThread = new Thread(this::drainOutput, "QS-out");
            outputThread.start();
        }

        /**
         * Hands one access unit to the decoder. Waits for a free input buffer rather than
         * dropping the frame, because a dropped frame breaks every frame after it until the
         * next key frame.
         *
         * @param annexB      the frame with start codes.
         * @param timestampUs the Mac's capture time in microseconds.
         */
        void queue(byte[] annexB, long timestampUs) {
            while (running && !done) {
                int index = codec.dequeueInputBuffer(10_000);
                if (index >= 0) {
                    ByteBuffer input = codec.getInputBuffer(index);
                    if (input == null || input.capacity() < annexB.length) {
                        Log.w(TAG, "Frame of " + annexB.length + " bytes does not fit the decoder's buffer; skipped.");
                        codec.queueInputBuffer(index, 0, 0, timestampUs, 0);
                        return;
                    }
                    input.clear();
                    input.put(annexB);
                    queuedAt.put(timestampUs, System.nanoTime());
                    codec.queueInputBuffer(index, 0, annexB.length, timestampUs, 0);
                    return;
                }
            }
        }

        /** Body of "QS-out": shows each decoded picture immediately (render = true). */
        private void drainOutput() {
            MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
            while (!done) {
                int index;
                try {
                    index = codec.dequeueOutputBuffer(info, 10_000);
                } catch (IllegalStateException e) {
                    // The codec was released while waiting; that is the normal way out.
                    return;
                }
                if (index >= 0) {
                    Long queued = queuedAt.remove(info.presentationTimeUs);
                    if (queued != null) {
                        holdSumUs += (System.nanoTime() - queued) / 1000;
                        holdCount++;
                    }
                    if (queuedAt.size() > 300) queuedAt.clear();
                    codec.releaseOutputBuffer(index, true);
                    framesShown++;
                } else if (index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    Log.i(TAG, "Decoder output format: " + codec.getOutputFormat());
                }
            }
        }

        /** Stops the output thread, then stops and frees the decoder. Safe to call twice. */
        void release() {
            if (done) {
                return;
            }
            done = true;
            try {
                outputThread.join(1000);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
            try {
                codec.stop();
            } catch (IllegalStateException ignored) {
                // Already stopped.
            }
            codec.release();
            Log.i(TAG, "Decoder released.");
        }
    }

    // ------------------------------------------------------------------------------------------
    // Small helpers
    // ------------------------------------------------------------------------------------------

    /**
     * Stores a new status line and logs it when it changes in kind (not on every frame count).
     *
     * @param text the new status.
     */
    private void setStatus(String text) {
        String old = status;
        status = text;
        if (!text.startsWith("Streaming") || old == null || !old.startsWith("Streaming")) {
            Log.i(TAG, text);
        }
    }

    /**
     * Closes a socket and ignores errors (used on paths that are already failing).
     *
     * @param s the socket, may be null.
     */
    private static void closeQuietly(Socket s) {
        if (s == null) {
            return;
        }
        try {
            s.close();
        } catch (IOException ignored) {
            // Nothing useful to do.
        }
    }

    /**
     * Sleeps without throwing; keeps the interrupt flag if interrupted.
     *
     * @param ms milliseconds.
     */
    private static void sleepQuietly(long ms) {
        try {
            Thread.sleep(ms);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
    }
}
