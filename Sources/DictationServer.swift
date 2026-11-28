/**
 * @file DictationServer.swift
 * Dictation from the headset: the headset streams its microphone while the user holds a fist
 * (Dictation.cs), the Mac turns the speech into text with Apple's speech recognition, and types
 * the text into whatever app has keyboard focus, as if it had been typed.
 *
 * Protocol ("QSA1"), headset -> Mac, TCP port 9948 (over USB: adb reverse tcp:9948 tcp:9948):
 *   each message is [1 byte kind][4 bytes length, big-endian][payload]
 *     kind 1 = start of an utterance (no payload)
 *     kind 2 = audio: 16-bit little-endian mono PCM at 16 000 samples per second
 *     kind 3 = end of the utterance (no payload): the Mac finishes recognising and types
 *
 * Permissions: Speech Recognition (asked the first time; Info.plist has
 * NSSpeechRecognitionUsageDescription) and Accessibility (typing, same as hand control).
 * Recognition runs on the Mac itself when the Mac supports that (requiresOnDeviceRecognition).
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import Speech
import AVFoundation
import CoreGraphics

/** Receives headset audio, recognises it and types the result. */
final class DictationServer {
    /** TCP port for the audio. */
    static let port: UInt16 = 9948
    /** Sample rate of the headset audio. */
    static let sampleRate = 16_000.0

    /** Called on the main thread with a short status sentence for the window. */
    var onStatus: ((String) -> Void)?

    /** The listening socket, or -1. */
    private var listenFD: Int32 = -1
    /** Background work: accepting and reading. */
    private let queue = DispatchQueue(label: "questscreens.dictation", attributes: .concurrent)
    /** The recogniser (the Mac's current language). */
    private let recognizer = SFSpeechRecognizer()
    /** The utterance being recognised, if any. Only touched on `serial`. */
    private var request: SFSpeechAudioBufferRecognitionRequest?
    private var task: SFSpeechRecognitionTask?
    /** Keeps recognition steps in order. */
    private let serial = DispatchQueue(label: "questscreens.dictation.serial")
    /** The audio format of the headset's samples. */
    private let format = AVAudioFormat(commonFormat: .pcmFormatInt16, sampleRate: DictationServer.sampleRate, channels: 1, interleaved: true)!

    /**
     Asks for Speech Recognition permission (first time) and opens port 9948.
     - Throws: StreamServerError when the port cannot be opened.
     */
    func start() throws {
        SFSpeechRecognizer.requestAuthorization { [weak self] status in
            if status != .authorized {
                self?.report("Dictation needs Speech Recognition: System Settings › Privacy & Security › Speech Recognition › Quest Screens.")
            }
        }
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw StreamServerError.socketFailed(errno) }
        var one: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))
        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = DictationServer.port.bigEndian
        address.sin_addr = in_addr(s_addr: INADDR_ANY)
        let bound = withUnsafePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard bound == 0 else { let code = errno; close(fd); throw StreamServerError.bindFailed(code) }
        guard listen(fd, 2) == 0 else { let code = errno; close(fd); throw StreamServerError.listenFailed(code) }
        listenFD = fd
        queue.async { [weak self] in self?.acceptLoop(fd) }
    }

    /** Closes the port and cancels any utterance. */
    func stop() {
        if listenFD >= 0 { shutdown(listenFD, SHUT_RDWR); close(listenFD); listenFD = -1 }
        serial.async { [weak self] in
            self?.task?.cancel()
            self?.task = nil
            self?.request = nil
        }
    }

    /**
     Accepts headsets until the port closes.
     - Parameter listener: the listening socket.
     */
    private func acceptLoop(_ listener: Int32) {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 { if errno == EINTR { continue }; return }
            queue.async { [weak self] in self?.readLoop(client) }
        }
    }

    /**
     Reads framed messages from one headset.
     - Parameter fd: the headset socket (closed at the end).
     */
    private func readLoop(_ fd: Int32) {
        defer { close(fd) }
        var header = [UInt8](repeating: 0, count: 5)
        while readFully(fd, &header, count: 5) {
            let kind = header[0]
            let length = Int(header[1]) << 24 | Int(header[2]) << 16 | Int(header[3]) << 8 | Int(header[4])
            guard length >= 0, length <= 1_000_000 else { return }
            var payload = [UInt8](repeating: 0, count: length)
            if length > 0 && !readFully(fd, &payload, count: length) { return }
            switch kind {
            case 1: serial.async { [weak self] in self?.beginUtterance() }
            case 2: serial.async { [weak self] in self?.appendAudio(payload) }
            case 3: serial.async { [weak self] in self?.endUtterance() }
            default: break
            }
        }
    }

    /**
     Reads exactly `count` bytes.
     - Parameter fd: the socket.
     - Parameter buffer: where to put them.
     - Parameter count: how many.
     - Returns: false when the connection ended first.
     */
    private func readFully(_ fd: Int32, _ buffer: inout [UInt8], count: Int) -> Bool {
        var got = 0
        while got < count {
            let n = buffer.withUnsafeMutableBytes { recv(fd, $0.baseAddress! + got, count - got, 0) }
            if n <= 0 { return false }
            got += n
        }
        return true
    }

    /** Starts recognising a new utterance. Runs on `serial`. */
    private func beginUtterance() {
        task?.cancel()
        guard let recognizer, recognizer.isAvailable else {
            report("Speech recognition is not available right now.")
            return
        }
        let request = SFSpeechAudioBufferRecognitionRequest()
        request.shouldReportPartialResults = false
        if recognizer.supportsOnDeviceRecognition { request.requiresOnDeviceRecognition = true }
        request.addsPunctuation = true
        self.request = request
        report("Listening…")
        task = recognizer.recognitionTask(with: request) { [weak self] result, error in
            guard let self else { return }
            if let result, result.isFinal {
                let text = result.bestTranscription.formattedString
                self.report(text.isEmpty ? "Heard nothing." : "Typed: \(text)")
                if !text.isEmpty { DictationServer.type(text + " ") }
            } else if let error {
                self.report("Dictation: \(error.localizedDescription)")
            }
        }
    }

    /**
     Adds one chunk of headset audio to the utterance. Runs on `serial`.
     - Parameter bytes: 16-bit little-endian mono samples.
     */
    private func appendAudio(_ bytes: [UInt8]) {
        guard let request, bytes.count >= 2 else { return }
        let frames = AVAudioFrameCount(bytes.count / 2)
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames) else { return }
        buffer.frameLength = frames
        bytes.withUnsafeBytes { raw in
            buffer.int16ChannelData![0].update(from: raw.bindMemory(to: Int16.self).baseAddress!, count: Int(frames))
        }
        request.append(buffer)
    }

    /** Ends the utterance; the result arrives in the recognition callback and is typed. Runs on `serial`. */
    private func endUtterance() {
        request?.endAudio()
        request = nil
    }

    /**
     Types text into the focused app, as keyboard events carrying the characters
     (not key codes), so any language and punctuation work.
     - Parameter text: what to type.
     */
    static func type(_ text: String) {
        let units = Array(text.utf16)
        var start = 0
        // macOS accepts up to 20 UTF-16 units per event.
        while start < units.count {
            let chunk = Array(units[start..<min(start + 20, units.count)])
            for down in [true, false] {
                guard let event = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: down) else { continue }
                event.keyboardSetUnicodeString(stringLength: chunk.count, unicodeString: chunk)
                event.post(tap: .cghidEventTap)
            }
            start += 20
        }
    }

    /**
     Passes a status sentence to the window (main thread) and the stream log.
     - Parameter text: the sentence.
     */
    private func report(_ text: String) {
        StreamLog.write("dictation: " + text)
        DispatchQueue.main.async { [weak self] in self?.onStatus?(text) }
    }
}
