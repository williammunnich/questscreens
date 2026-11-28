/**
 * @file HeadsetRecorder.swift
 * Records a video of what the headset wearer sees, for sharing: started and stopped from the
 * headset menu's "Record video" button (the headset sends {"type":"record"} over the hand-control
 * connection; InputServer passes it here).
 *
 * How (tested 2026-11-27): Android's screen recorder on the Quest, over USB:
 *   adb shell screenrecord --size 1832x960 --bit-rate 16000000 --time-limit 180 /sdcard/qs-recording.mp4
 * It records both eyes side by side, passthrough included, no sound. Stop = Control-C to it
 * (adb shell pkill -INT screenrecord). Android stops by itself after 180 s (its limit).
 * The video is copied to the Mac, cropped to the left eye with ffmpeg (Homebrew) and saved as
 * ~/Downloads/Quest Screens <date time>.mp4, then shown in Finder; without ffmpeg the
 * two-eye video is saved as is.
 * Not used: the Quest's own recorder (com.oculus.metacam START_CAPTURE/STOP_CAPTURE) accepts
 * the commands but saves nothing; the default screenrecord size fails ("Encoder failed").
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import AppKit

/** Starts/stops a headset screen recording and fetches the video. */
final class HeadsetRecorder {
    /** The running `adb shell screenrecord`, nil when not recording. Only touched on `queue`. */
    private var process: Process?
    /** Runs the adb steps off the main thread. */
    private let queue = DispatchQueue(label: "questscreens.recorder")
    /** Where the headset writes the video while recording. */
    private let remoteFile = "/sdcard/qs-recording.mp4"

    /** Starts recording if stopped, stops (and fetches the video) if recording. */
    func toggle() {
        queue.async { [self] in
            guard let adb = HeadsetLauncher.adbCandidates.first(where: { FileManager.default.isExecutableFile(atPath: $0) }) else {
                StreamLog.write("recording: adb not found")
                return
            }
            guard let quest = questSerial(adb) else { StreamLog.write("recording: no Quest over USB"); return }
            if let running = process {
                stop(adb: adb, quest: quest, running: running)
            } else {
                start(adb: adb, quest: quest)
            }
        }
    }

    /**
     Starts screenrecord on the headset (runs until stopped or 180 s).
     - Parameter adb: path to adb.
     - Parameter quest: the Quest's serial.
     */
    private func start(adb: String, quest: String) {
        let recorder = Process()
        recorder.executableURL = URL(fileURLWithPath: adb)
        recorder.arguments = ["-s", quest, "shell", "screenrecord", "--size", "1832x960", "--bit-rate", "16000000",
                              "--time-limit", "180", remoteFile]
        recorder.standardOutput = FileHandle.nullDevice
        recorder.standardError = FileHandle.nullDevice
        do {
            try recorder.run()
            process = recorder
            StreamLog.write("recording: started (at most 3 minutes)")
        } catch {
            StreamLog.write("recording: could not start: \(error)")
        }
    }

    /**
     Stops screenrecord, copies the video to the Mac, crops it to one eye and saves it in Downloads.
     - Parameter adb: path to adb.
     - Parameter quest: the Quest's serial.
     - Parameter running: the screenrecord process.
     */
    private func stop(adb: String, quest: String, running: Process) {
        process = nil
        _ = run(adb, ["-s", quest, "shell", "pkill", "-INT", "screenrecord"])
        // screenrecord finishes the file after Control-C; wait for it (at most 10 s).
        let deadline = Date().addingTimeInterval(10)
        while running.isRunning && Date() < deadline { Thread.sleep(forTimeInterval: 0.2) }
        let formatter = DateFormatter()
        formatter.dateFormat = "yyyy-MM-dd HH.mm.ss"
        let downloads = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Downloads", isDirectory: true)
        let target = downloads.appendingPathComponent("Quest Screens \(formatter.string(from: Date())).mp4")
        let raw = FileManager.default.temporaryDirectory.appendingPathComponent("qs-recording-raw.mp4")
        try? FileManager.default.removeItem(at: raw)
        _ = run(adb, ["-s", quest, "pull", remoteFile, raw.path])
        _ = run(adb, ["-s", quest, "shell", "rm", "-f", remoteFile])
        let rawSize = (try? FileManager.default.attributesOfItem(atPath: raw.path)[.size] as? Int) ?? 0
        // A few KB = no frames (the headset was asleep / not worn: its display is off then).
        guard rawSize > 50_000 else {
            try? FileManager.default.removeItem(at: raw)
            StreamLog.write("recording: stopped, but the video is empty (\(rawSize) bytes); was the headset worn?")
            return
        }
        // Left eye only, trimmed to the lens's clear middle (the edges are black and warped).
        let ffmpeg = ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg"].first { FileManager.default.isExecutableFile(atPath: $0) }
        if let ffmpeg {
            _ = run(ffmpeg, ["-v", "error", "-y", "-i", raw.path,
                             "-vf", "crop=iw/2*0.78:ih*0.72:iw/2*0.11:ih*0.12",
                             "-c:v", "libx264", "-crf", "20", "-preset", "veryfast", "-movflags", "+faststart", target.path])
        }
        // ffmpeg failed (it can leave an empty file): keep the two-eye original instead.
        let croppedSize = (try? FileManager.default.attributesOfItem(atPath: target.path)[.size] as? Int) ?? 0
        if croppedSize == 0 {
            try? FileManager.default.removeItem(at: target)
            try? FileManager.default.moveItem(at: raw, to: target)
        }
        try? FileManager.default.removeItem(at: raw)
        if FileManager.default.fileExists(atPath: target.path) {
            StreamLog.write("recording: saved \(target.path)")
            DispatchQueue.main.async { NSWorkspace.shared.activateFileViewerSelecting([target]) }
        } else {
            StreamLog.write("recording: could not save the video")
        }
    }

    /**
     The Quest's adb serial (a phone may be plugged in too).
     - Parameter adb: path to adb.
     - Returns: the serial, or nil.
     */
    private func questSerial(_ adb: String) -> String? {
        run(adb, ["devices", "-l"]).split(separator: "\n").first(where: { $0.contains("model:Quest") })
            .flatMap { $0.split(separator: " ").first.map(String.init) }
    }

    /**
     Runs a program and returns its output.
     - Parameter path: the program.
     - Parameter arguments: its arguments.
     - Returns: standard output and error.
     */
    private func run(_ path: String, _ arguments: [String]) -> String {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = arguments
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = pipe
        guard (try? process.run()) != nil else { return "" }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return String(data: data, encoding: .utf8) ?? ""
    }
}
