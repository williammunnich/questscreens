/**
 * @file CameraStream.swift
 * Streams one camera to the headset as its own QS1 stream (same protocol as the screen, see
 * AppLogic.swift), so the headset reuses the same client code for it. Two cameras are used:
 *
 *   .deskView  port 9945  the MacBook's Desk View camera: a top-down view of the desk in front
 *                         of the laptop, so the Magic Keyboard and Trackpad can be seen in colour.
 *                         Only with the lid open; it does not show the laptop's own keyboard.
 *   .external  port 9947  the first external (USB) camera, e.g. an Insta360 X5 in USB webcam
 *                         mode taped on top of the headset, for a colour view of the room.
 *                         A 360 camera's 2:1 panorama is preferred, and only its eye-level band
 *                         (+/- 35 degrees, see equirectBand) is sent; the headset wraps it
 *                         around the user on a 360-degree cylinder.
 *                         With `deskFromPanorama`, the same panorama also feeds a second stream
 *                         on port 9945: a normal camera view looking 50 degrees down at the desk
 *                         (EquirectProjector.swift), shown on the headset's keyboard panel.
 *                         This replaces the Desk View camera (2026-11-27: Desk View looked odd).
 *
 * Notes:
 *   - macOS asks for Camera permission the first time (Info.plist has NSCameraUsageDescription).
 *   - The picture is encoded at the camera's own size and rate (read from its active format),
 *     and the handshake line tells the headset that size, so the panel gets the right shape.
 *   - This file was DeskCamera.swift until 2026-11-27, when the external camera was added.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import AVFoundation
import CoreMedia
import CoreImage

/** Which camera a CameraStream uses. */
enum CameraKind {
    /** The MacBook's built-in Desk View camera. */
    case deskView
    /** The first external (USB) camera, such as an Insta360 in webcam mode. */
    case external
}

/** Everything that can go wrong when starting a camera stream. */
enum CameraStreamError: Error, CustomStringConvertible {
    /** This Mac has no Desk View camera (or it is in use / unavailable). */
    case noDeskView
    /** No external camera is connected (or it is not in webcam mode). */
    case noExternal
    /** Camera permission was refused. */
    case notAllowed
    /** AVFoundation refused the camera input. */
    case input(String)

    /** A sentence for the window's status line. */
    var description: String {
        switch self {
        case .noDeskView: return "No Desk View camera found (is the lid open?)."
        case .noExternal: return "No USB camera found. Connect the Insta360 and choose its webcam (UVC) USB mode."
        case .notAllowed: return "Camera access is off for Quest Screens (System Settings, Privacy & Security, Camera)."
        case .input(let reason): return "The camera could not start: \(reason)"
        }
    }
}

/** Captures one camera, encodes it, and serves it on its own port. */
final class CameraStream: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate {
    /** Which camera this stream uses. */
    let kind: CameraKind
    /** The capture session, nil when stopped. */
    private var session: AVCaptureSession?
    /** Frames arrive on this queue; the encoder is only used here. */
    private let frameQueue = DispatchQueue(label: "questscreens.camera")
    /** The H.264 encoder (same class as for the screen); made in startGranted() once the size is known. */
    private var encoder: H264Encoder?
    /** The TCP server headsets connect to for this stream. */
    let server = StreamServer()

    /**
     For a 360 panorama: how far above and below the horizon the sent band reaches. 35 degrees
     keeps the eye-level part (desk, doors, people) and halves the data; the headset shows the
     rest of the view as normal passthrough.
     */
    static let bandHalfAngleDegrees = 35.0
    /** First row of the band in the camera picture (only for a panorama). Set in startGranted. */
    private var cropTop = 0
    /** Buffers for the cropped band; nil when the camera is not a panorama (no cropping). */
    private var cropPool: CVPixelBufferPool?
    /** Core Image context (GPU) used to copy the band out of each panorama frame. */
    private let ciContext = CIContext()

    /** True when this (external, 360) camera should also serve the desk view on port 9945. */
    let deskFromPanorama: Bool
    /** Desk view settings: where it looks and how wide (must match the headset's keyboard panel). */
    static let deskPitchDegrees = -50.0
    static let deskFovDegrees = 90.0
    static let deskWidth = 1280
    static let deskHeight = 960
    /** Makes the desk view out of each panorama frame; nil when not in use. */
    private var deskProjector: EquirectProjector?
    /** Panorama size, kept so the projector can be rebuilt when the forward direction changes. */
    private var panoramaSize = (width: 0, height: 0)

    /**
     Which direction of the 360 panorama is the user's forward, in degrees: 0 = the camera's
     front lens, negative = to the left of it. Depends on how the camera is taped on; set from
     the window's slider. Only read and written on frameQueue (use setForwardDegrees).
     */
    private var forwardDegrees = 0.0

    /**
     Changes the panorama's forward direction; the band and the desk view follow from the next frame.
     Safe to call from any thread.
     - Parameter degrees: -180...180, negative = left of the camera's front.
     */
    func setForwardDegrees(_ degrees: Double) {
        frameQueue.async { [self] in
            forwardDegrees = degrees
            if deskProjector != nil {
                deskProjector = makeDeskProjector()
            }
        }
    }

    /**
     Builds the desk view projector for the current panorama size and forward direction.
     - Returns: the projector.
     */
    private func makeDeskProjector() -> EquirectProjector {
        EquirectProjector(sourceWidth: panoramaSize.width, sourceHeight: panoramaSize.height,
                          width: CameraStream.deskWidth, height: CameraStream.deskHeight,
                          horizontalFovDegrees: CameraStream.deskFovDegrees,
                          pitchDegrees: CameraStream.deskPitchDegrees, yawDegrees: forwardDegrees)
    }
    /** Encoder and server for the desk view; nil when not in use. */
    private var deskEncoder: H264Encoder?
    private var deskServer: StreamServer?

    /**
     - Parameter kind: which camera to use.
     - Parameter deskFromPanorama: for a 360 camera, also serve a downward desk view on port 9945.
     */
    init(kind: CameraKind, deskFromPanorama: Bool = false) {
        self.kind = kind
        self.deskFromPanorama = deskFromPanorama
        super.init()
    }

    /** The TCP port for this kind of camera. */
    var port: UInt16 { kind == .deskView ? ExtraPorts.deskCamera : ExtraPorts.externalCamera }

    /**
     Opens port 9945, asks for camera access if needed, and starts the camera.
     - Parameter completion: called on the main thread with nil on success or the error.
     */
    func start(completion: @escaping (Error?) -> Void) {
        AVCaptureDevice.requestAccess(for: .video) { granted in
            DispatchQueue.main.async {
                guard granted else { completion(CameraStreamError.notAllowed); return }
                do {
                    try self.startGranted()
                    completion(nil)
                } catch {
                    completion(error)
                }
            }
        }
    }

    /**
     Does the real work of start() once permission is known.
     - Throws: CameraStreamError or StreamServerError.
     */
    private func startGranted() throws {
        let types: [AVCaptureDevice.DeviceType] = kind == .deskView ? [.deskViewCamera] : [.external]
        let discovery = AVCaptureDevice.DiscoverySession(deviceTypes: types, mediaType: .video, position: .unspecified)
        guard let device = discovery.devices.first else {
            throw kind == .deskView ? CameraStreamError.noDeskView : CameraStreamError.noExternal
        }

        let session = AVCaptureSession()
        session.beginConfiguration()
        let input: AVCaptureDeviceInput
        do {
            input = try AVCaptureDeviceInput(device: device)
        } catch {
            throw CameraStreamError.input(error.localizedDescription)
        }
        guard session.canAddInput(input) else { throw CameraStreamError.input("input refused") }
        session.addInput(input)

        // A 360-degree camera (an Insta360 in 360 webcam mode) offers a 2:1 panorama format
        // (2880 x 1440 on the X5) next to a 16:9 one. Prefer the panorama, then send only its
        // eye-level band (see equirectBand), which the headset wraps around the user.
        if kind == .external, let panorama = device.formats.first(where: {
            let d = CMVideoFormatDescriptionGetDimensions($0.formatDescription)
            return d.width == 2 * d.height
        }) {
            try device.lockForConfiguration()
            device.activeFormat = panorama
            device.unlockForConfiguration()
        }

        // Encode at the camera's own size (or the band's), capped at 30 fps to keep the bit rate modest.
        let dimensions = CMVideoFormatDescriptionGetDimensions(device.activeFormat.formatDescription)
        let maxRate = device.activeFormat.videoSupportedFrameRateRanges.map { $0.maxFrameRate }.max() ?? 30
        let width = Int(dimensions.width)
        var height = Int(dimensions.height)
        var bitrate = 8_000_000
        if width == 2 * height {
            if deskFromPanorama {
                try startDeskView(sourceWidth: width, sourceHeight: height)
            }
            let band = equirectBand(height: height, halfAngleDegrees: CameraStream.bandHalfAngleDegrees)
            cropTop = band.top
            height = band.rows
            cropPool = makePixelBufferPool(width: width, height: height)
            bitrate = 12_000_000
        }
        let settings = StreamSettings(width: width, height: height,
                                      fps: min(30, max(1, Int(maxRate))), bitrateBps: bitrate)
        let encoder = H264Encoder(settings: settings)
        self.encoder = encoder

        try server.start(port: port, greeting: settings.jsonLine(), bitrateBps: settings.bitrateBps)
        encoder.onCodec = { [server] record in
            server.setCodec(makeMessage(kind: .codecConfig, payload: record))
        }
        encoder.onFrame = { [server] data, micros, isKeyFrame in
            server.broadcast(makeVideoMessage(timestampMicros: micros, accessUnit: data), isKeyFrame: isKeyFrame)
        }
        // New or lagging headsets need a key frame; the camera sends a fresh frame 30 times a
        // second, so marking the next one as a key frame is enough.
        server.onClientsChanged = { [weak self] count in
            if count > 0 { self?.frameQueue.async { self?.encoder?.forceNextKeyFrame = true } }
        }
        server.onNeedKeyFrame = { [weak self] in
            self?.frameQueue.async { self?.encoder?.forceNextKeyFrame = true }
        }
        try encoder.start()

        let output = AVCaptureVideoDataOutput()
        // Drop late frames instead of queueing them: old frames are only extra delay.
        output.alwaysDiscardsLateVideoFrames = true
        output.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA]
        output.setSampleBufferDelegate(self, queue: frameQueue)
        guard session.canAddOutput(output) else { throw CameraStreamError.input("output refused") }
        session.addOutput(output)
        session.commitConfiguration()
        session.startRunning()
        self.session = session
    }

    /**
     Sets up the downward desk view: projector, encoder and a server on port 9945.
     - Parameter sourceWidth: panorama width.
     - Parameter sourceHeight: panorama height.
     - Throws: StreamServerError (for example when the Desk View camera already uses port 9945).
     */
    private func startDeskView(sourceWidth: Int, sourceHeight: Int) throws {
        let settings = StreamSettings(width: CameraStream.deskWidth, height: CameraStream.deskHeight, fps: 30, bitrateBps: 8_000_000)
        let server = StreamServer()
        try server.start(port: ExtraPorts.deskCamera, greeting: settings.jsonLine(), bitrateBps: settings.bitrateBps)
        let encoder = H264Encoder(settings: settings)
        encoder.onCodec = { [server] record in server.setCodec(makeMessage(kind: .codecConfig, payload: record)) }
        encoder.onFrame = { [server] data, micros, isKeyFrame in
            server.broadcast(makeVideoMessage(timestampMicros: micros, accessUnit: data), isKeyFrame: isKeyFrame)
        }
        server.onClientsChanged = { [weak self] count in
            if count > 0 { self?.frameQueue.async { self?.deskEncoder?.forceNextKeyFrame = true } }
        }
        server.onNeedKeyFrame = { [weak self] in self?.frameQueue.async { self?.deskEncoder?.forceNextKeyFrame = true } }
        try encoder.start()
        panoramaSize = (sourceWidth, sourceHeight)
        frameQueue.sync { deskProjector = makeDeskProjector() }
        deskEncoder = encoder
        deskServer = server
    }

    /** Stops the camera, the encoders and the servers. Safe to call when not running. */
    func stop() {
        session?.stopRunning()
        session = nil
        frameQueue.sync {
            encoder?.stop()
            deskEncoder?.stop()
        }
        server.stop()
        deskServer?.stop()
        deskServer = nil
    }

    /**
     AVFoundation's frame callback: encodes each camera frame.
     - Parameter output: the video output.
     - Parameter sampleBuffer: one camera frame.
     - Parameter connection: the camera connection.
     */
    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard let image = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let time = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        if let projector = deskProjector, let deskEncoder, let view = projector.project(image) {
            deskEncoder.encode(view, time: time)
        }
        if let pool = cropPool {
            // Panorama: copy out the eye-level band on the GPU, then encode that.
            var band: CVPixelBuffer?
            guard CVPixelBufferPoolCreatePixelBuffer(nil, pool, &band) == kCVReturnSuccess, let band else { return }
            let full = CIImage(cvPixelBuffer: image)
            let fullHeight = CVPixelBufferGetHeight(image)
            let bandHeight = CVPixelBufferGetHeight(band)
            // Core Image counts y from the bottom, so the band starts at fullHeight - top - rows.
            let originY = CGFloat(fullHeight - cropTop - bandHeight)
            let width = CGFloat(CVPixelBufferGetWidth(band))
            // Turn the panorama so the user's forward direction is in the middle: shift it
            // sideways and wrap the part that falls off one edge around to the other edge.
            var shift = CGFloat(-forwardDegrees / 360) * width
            shift -= (shift / width).rounded(.down) * width          // 0 ..< width
            let row = full.cropped(to: CGRect(x: 0, y: originY, width: width, height: CGFloat(bandHeight)))
                .transformed(by: CGAffineTransform(translationX: 0, y: -originY))
            let wrapped = row.transformed(by: CGAffineTransform(translationX: shift, y: 0))
                .composited(over: row.transformed(by: CGAffineTransform(translationX: shift - width, y: 0)))
                .cropped(to: CGRect(x: 0, y: 0, width: width, height: CGFloat(bandHeight)))
            ciContext.render(wrapped, to: band)
            encoder?.encode(band, time: time)
        } else {
            encoder?.encode(image, time: time)
        }
    }

    /**
     Makes a pool of BGRA pixel buffers for the cropped band, so no buffer is allocated per frame.
     - Parameter width: band width in pixels.
     - Parameter height: band height in pixels.
     - Returns: the pool, or nil if Core Video refused.
     */
    private func makePixelBufferPool(width: Int, height: Int) -> CVPixelBufferPool? {
        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
            kCVPixelBufferWidthKey as String: width,
            kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferIOSurfacePropertiesKey as String: [:],
        ]
        var pool: CVPixelBufferPool?
        CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool)
        return pool
    }
}

/**
 Works out which rows of an equirectangular (360 x 180 degree) picture cover the band from
 +halfAngle to -halfAngle degrees around the horizon. Rows map linearly to latitude:
 row 0 is straight up (+90), the last row straight down (-90).
 - Parameter height: picture height in pixels (the width is twice this).
 - Parameter halfAngleDegrees: how far above and below the horizon to keep.
 - Returns: the first row and the number of rows (both even, which video encoders need).
 */
func equirectBand(height: Int, halfAngleDegrees: Double) -> (top: Int, rows: Int) {
    var rows = Int((Double(height) * (2 * halfAngleDegrees) / 180).rounded())
    rows -= rows % 2
    var top = (height - rows) / 2
    top -= top % 2
    return (top, rows)
}
