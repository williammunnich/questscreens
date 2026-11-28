/**
 * @file CaptureEngine.swift
 * Turns what is on screen into H.264 video with the Mac's hardware encoder.
 * Two pieces work together here:
 *   - CaptureEngine uses ScreenCaptureKit to receive frames of one display or one window.
 *   - H264Encoder feeds those frames to VideoToolbox and hands back compressed AVCC frames.
 * The rest of the app never sees pixel buffers; it only gets the codec record and frames.
 *
 * Why ScreenCaptureKit: it is Apple's supported way to capture the screen, it gives the
 * newest frame only (no backlog), and it can capture a single window without touching the
 * other windows.
 *
 * Steady frame rate (2026-11-27): ScreenCaptureKit only delivers a frame when the screen
 * changes, so a terminal gave 1-5 frames a second. The Quest's hardware decoder holds each
 * frame until the next one arrives, so every change showed up one gap late (often half a
 * second or more). A timer therefore re-encodes the last picture whenever no new frame came
 * for a frame's time; an unchanged picture encodes to a tiny frame, and the decoder always
 * has a next frame, so real changes appear within about 1/fps.
 *
 * Key frames on connect: a decoder can only start on a key frame (IDR). The encoder makes
 * one every two seconds, but ScreenCaptureKit sends no frames while the screen is still, so
 * a headset that connects to a still screen would wait forever. requestKeyFrame() therefore
 * re-encodes the last captured picture as a key frame straight away.
 *
 * Project: Quest Screens
 * @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import ScreenCaptureKit
import VideoToolbox
import CoreMedia
import CoreVideo

/** Everything that can go wrong while capturing or encoding. */
enum CaptureError: Error, CustomStringConvertible {
    /** VideoToolbox refused to make an encoder. */
    case encoderUnavailable(String)
    /** ScreenCaptureKit refused to start. */
    case stream(String)

    /** A sentence for the window's status line. */
    var description: String {
        switch self {
        case .encoderUnavailable(let reason): return "The video encoder could not start: \(reason)"
        case .stream(let reason): return "Screen capture could not start: \(reason)"
        }
    }
}

/** Compresses BGRA frames to H.264 and reports the AVCC codec record once. */
final class H264Encoder {
    /** The VideoToolbox session, nil until start(). */
    private var session: VTCompressionSession?
    /** Size, frame rate and bit rate to use. */
    private let settings: StreamSettings
    /** True after the codec record was handed to onCodec. */
    private var sentCodec = false
    /** When true, the next encode() asks VideoToolbox for a key frame. Only touched on the capture queue. */
    var forceNextKeyFrame = false

    /** Called once with the AVCC decoder configuration record. */
    var onCodec: ((Data) -> Void)?
    /** Called for every compressed frame: AVCC bytes, host time in microseconds, and whether it is a key frame. */
    var onFrame: ((Data, UInt64, Bool) -> Void)?

    /**
     Remembers the settings. Nothing is allocated until start().
     - Parameter settings: size, frame rate and bit rate.
     */
    init(settings: StreamSettings) {
        self.settings = settings
    }

    /**
     Creates the compression session and sets the real-time properties.
     - Throws: CaptureError.encoderUnavailable when VideoToolbox says no.
     */
    func start() throws {
        var created: VTCompressionSession?
        let status = VTCompressionSessionCreate(
            allocator: nil,
            width: Int32(settings.width),
            height: Int32(settings.height),
            codecType: kCMVideoCodecType_H264,
            encoderSpecification: nil,
            imageBufferAttributes: nil,
            compressedDataAllocator: nil,
            outputCallback: nil,
            refcon: nil,
            compressionSessionOut: &created)
        guard status == noErr, let created else {
            throw CaptureError.encoderUnavailable("status \(status)")
        }
        session = created

        // Real time: keep latency low instead of making the file smaller.
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_RealTime, value: kCFBooleanTrue)
        // No B frames: every frame can be decoded immediately, with no reordering delay.
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_AllowFrameReordering, value: kCFBooleanFalse)
        // Baseline profile (2026-11-27): it cannot reorder frames, so the headset's decoder shows
        // each frame as soon as it is decoded. With High profile the Quest's decoder kept about
        // four frames in reserve (measured "decoder hold" ~135 ms), which was most of the lag.
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_ProfileLevel, value: kVTProfileLevel_H264_Baseline_AutoLevel)
        // Never hold frames back inside the encoder either.
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_MaxFrameDelayCount, value: NSNumber(value: 0))
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_AverageBitRate, value: NSNumber(value: settings.bitrateBps))
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_ExpectedFrameRate, value: NSNumber(value: settings.fps))
        VTSessionSetProperty(created, key: kVTCompressionPropertyKey_MaxKeyFrameInterval, value: NSNumber(value: settings.fps * 2))
        VTCompressionSessionPrepareToEncodeFrames(created)
    }

    /**
     Compresses one frame. The result arrives on the callback, not here.
     Call it on the capture queue only, because it reads and clears forceNextKeyFrame.
     - Parameter pixelBuffer: the captured frame.
     - Parameter time: when the frame was captured.
     */
    func encode(_ pixelBuffer: CVImageBuffer, time: CMTime) {
        guard let session else { return }
        var properties: CFDictionary? = nil
        if forceNextKeyFrame {
            forceNextKeyFrame = false
            properties = [kVTEncodeFrameOptionKey_ForceKeyFrame: kCFBooleanTrue] as CFDictionary
        }
        VTCompressionSessionEncodeFrame(session, imageBuffer: pixelBuffer,
            presentationTimeStamp: time,
            duration: CMTime(value: 1, timescale: CMTimeScale(settings.fps)),
            frameProperties: properties, infoFlagsOut: nil) { [weak self] status, _, sampleBuffer in
            guard status == noErr, let sampleBuffer else { return }
            self?.handle(sampleBuffer)
        }
    }

    /** Stops the encoder and drops the session. */
    func stop() {
        guard let session else { return }
        VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid)
        VTCompressionSessionInvalidate(session)
        self.session = nil
        sentCodec = false
    }

    /**
     Sends the codec record the first time, then copies the compressed bytes out.
     - Parameter sampleBuffer: one encoded frame from VideoToolbox.
     */
    private func handle(_ sampleBuffer: CMSampleBuffer) {
        if !sentCodec, let format = CMSampleBufferGetFormatDescription(sampleBuffer),
           let extensions = CMFormatDescriptionGetExtensions(format) as? [String: Any],
           let atoms = extensions[kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms as String] as? [String: Any],
           let record = atoms["avcC"] as? Data {
            sentCodec = true
            onCodec?(record)
        }

        guard let block = CMSampleBufferGetDataBuffer(sampleBuffer) else { return }
        let length = CMBlockBufferGetDataLength(block)
        guard length > 0 else { return }
        var data = Data(count: length)
        let copyStatus = data.withUnsafeMutableBytes { raw -> OSStatus in
            guard let base = raw.baseAddress else { return -1 }
            return CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: length, destination: base)
        }
        guard copyStatus == kCMBlockBufferNoErr else { return }

        let time = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        let seconds = CMTimeGetSeconds(time)
        let micros = UInt64(max(0, seconds) * 1_000_000)
        // A frame is a key frame unless VideoToolbox marked it "not sync".
        var isKeyFrame = true
        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[CFString: Any]],
           let notSync = attachments.first?[kCMSampleAttachmentKey_NotSync] as? Bool {
            isKeyFrame = !notSync
        }
        onFrame?(data, micros, isKeyFrame)
    }
}

/** Receives screen frames for one display or window and passes them to the encoder. */
final class CaptureEngine: NSObject, SCStreamOutput, SCStreamDelegate {
    /** Size, frame rate and bit rate to use. */
    private let settings: StreamSettings
    /** The encoder that turns frames into video. */
    private let encoder: H264Encoder
    /** The running capture, nil before start() and after stop(). */
    private var stream: SCStream?
    /** Serial queue for the frames ScreenCaptureKit delivers. Encoder calls happen only here. */
    private let frameQueue = DispatchQueue(label: "questscreens.capture")
    /** The newest complete picture, kept so requestKeyFrame() can re-encode it. Capture queue only. */
    private var lastImage: CVImageBuffer?
    /** Presentation time of lastImage. Capture queue only. */
    private var lastTime = CMTime.invalid
    /** When a key frame was last asked for, and how many real frames came since. Capture queue only. */
    private var lastKeyRequest = CMTime.invalid
    private var framesSinceKeyRequest = 0
    /** Frames ScreenCaptureKit delivered (complete ones), for the stream statistics log. */
    let stats = StreamStats()
    /** Keeps the frame rate steady by repeating the last picture (see the file header). */
    private var repeatTimer: DispatchSourceTimer?
    /** Host-clock time of the last frame encoded (real or repeated). Capture queue only. */
    private var lastEncodeHost = CMTime.invalid

    /** Called once with the AVCC codec record. */
    var onCodec: ((Data) -> Void)? {
        get { encoder.onCodec }
        set { encoder.onCodec = newValue }
    }
    /** Called for every compressed frame. */
    var onFrame: ((Data, UInt64, Bool) -> Void)? {
        get { encoder.onFrame }
        set { encoder.onFrame = newValue }
    }
    /** Called when capture stops because of an error. */
    var onError: ((String) -> Void)?

    /**
     Remembers the settings and makes the encoder.
     - Parameter settings: size, frame rate and bit rate.
     */
    init(settings: StreamSettings) {
        self.settings = settings
        self.encoder = H264Encoder(settings: settings)
        super.init()
    }

    /**
     Starts encoding and capturing.
     - Parameter filter: what to capture (a display or one window).
     - Parameter completion: called on an arbitrary thread with nil on success or the error.
     */
    func start(filter: SCContentFilter, completion: @escaping (Error?) -> Void) {
        let configuration = SCStreamConfiguration()
        configuration.width = settings.width
        configuration.height = settings.height
        configuration.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(settings.fps))
        configuration.pixelFormat = kCVPixelFormatType_32BGRA
        configuration.queueDepth = 3
        configuration.showsCursor = true

        let stream = SCStream(filter: filter, configuration: configuration, delegate: self)
        do {
            try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: frameQueue)
        } catch {
            completion(error)
            return
        }
        do {
            try encoder.start()
        } catch {
            completion(error)
            return
        }
        self.stream = stream
        stream.startCapture { [weak self] error in
            if error == nil { self?.startRepeatTimer() }
            completion(error)
        }
    }

    /**
     Sends a key frame as soon as possible: re-encodes the last picture as one, or, if nothing
     was captured yet, makes the next captured frame one. Safe to call from any thread.
     Used when a headset connects (see main.swift), because a decoder must start on a key frame.
     */
    func requestKeyFrame() {
        frameQueue.async { [self] in
            // At most one request every half second: each key frame is big, and asking for
            // them back to back made the stream fall further behind (2026-11-27).
            let now = CMClockGetTime(CMClockGetHostTimeClock())
            if lastKeyRequest.isValid && CMTimeGetSeconds(CMTimeSubtract(now, lastKeyRequest)) < 0.5 { return }
            lastKeyRequest = now
            encoder.forceNextKeyFrame = true
            framesSinceKeyRequest = 0
            // If the screen is still, no new frame will come to carry the key frame:
            // after 100 ms without one, re-encode the last picture, stamped with the
            // current clock (the same clock ScreenCaptureKit stamps frames with), so the
            // stamps never run ahead of real time. (They used to be "last stamp + half a
            // frame", which ran ahead when repeated and made every real frame look old.)
            frameQueue.asyncAfter(deadline: .now() + 0.1) { [self] in
                guard framesSinceKeyRequest == 0, let image = lastImage else { return }
                let stamp = CMClockGetTime(CMClockGetHostTimeClock())
                guard !lastTime.isValid || CMTimeCompare(stamp, lastTime) > 0 else { return }
                lastTime = stamp
                lastEncodeHost = stamp
                encoder.encode(image, time: stamp)
            }
        }
    }

    /** Stops the capture and the encoder. */
    func stop() {
        repeatTimer?.cancel()
        repeatTimer = nil
        stream?.stopCapture { _ in }
        stream = nil
        encoder.stop()
    }

    /**
     Starts the timer that repeats the last picture when the screen is still, so the stream
     never drops below the chosen frame rate (see the file header for why).
     */
    private func startRepeatTimer() {
        let timer = DispatchSource.makeTimerSource(queue: frameQueue)
        let interval = 1.0 / Double(settings.fps)
        timer.schedule(deadline: .now() + interval, repeating: interval, leeway: .milliseconds(2))
        timer.setEventHandler { [weak self] in
            guard let self, let image = self.lastImage else { return }
            let now = CMClockGetTime(CMClockGetHostTimeClock())
            // Only when no frame went out for a little more than one frame's time.
            // 0.9: repeat on every tick without a real frame. (1.2 skipped every other tick,
            // which halved the rate to 30 fps.)
            if self.lastEncodeHost.isValid && CMTimeGetSeconds(CMTimeSubtract(now, self.lastEncodeHost)) < interval * 0.9 { return }
            guard !self.lastTime.isValid || CMTimeCompare(now, self.lastTime) > 0 else { return }
            self.lastTime = now
            self.lastEncodeHost = now
            self.encoder.encode(image, time: now)
        }
        timer.resume()
        repeatTimer = timer
    }

    /**
     ScreenCaptureKit's frame callback. Ignores frames that are not complete pictures.
     - Parameter stream: the stream that produced the frame.
     - Parameter sampleBuffer: the captured frame.
     - Parameter type: screen, audio or microphone; only screen is used.
     */
    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sampleBuffer.isValid else { return }
        guard let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
              let rawStatus = attachments.first?[.status] as? Int,
              SCFrameStatus(rawValue: rawStatus) == .complete else { return }
        guard let image = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let time = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        // A capture timestamp can never go backwards past a re-encoded key frame's time.
        if lastTime.isValid && CMTimeCompare(time, lastTime) <= 0 { return }
        lastImage = image
        lastTime = time
        lastEncodeHost = CMClockGetTime(CMClockGetHostTimeClock())
        framesSinceKeyRequest += 1
        stats.captured += 1
        encoder.encode(image, time: time)
    }

    /**
     ScreenCaptureKit's stop callback.
     - Parameter stream: the stream that stopped.
     - Parameter error: why it stopped.
     */
    func stream(_ stream: SCStream, didStopWithError error: Error) {
        onError?(error.localizedDescription)
    }
}
