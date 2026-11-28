/**
 * @file StreamLog.swift
 * Development statistics for the screen stream, written every 5 seconds to
 * ~/Library/Logs/QuestScreens/stream.log, for example:
 *   2026-11-27 16:20:05  captured 58.2 fps  sent 58.2 fps  skipped 0  headsets 1  bitrate 20 Mbit/s
 * "captured" = complete frames ScreenCaptureKit delivered; "sent" = frames given to the
 * server; "skipped" = frames dropped for a headset that fell behind (StreamServer). Compare with
 * the headset's own "Stats" lines (adb logcat -s QuestScreens) to see where frames are lost.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation

/** Counters filled by the capture code (only incremented; read for the log). */
final class StreamStats {
    /** Complete frames delivered by ScreenCaptureKit since start. */
    var captured: UInt64 = 0
}

/** Appends lines to ~/Library/Logs/QuestScreens/stream.log. */
enum StreamLog {
    /** The log file. */
    static let url: URL = {
        let folder = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Logs/QuestScreens", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder.appendingPathComponent("stream.log")
    }()

    /** Formats the time at the start of each line. */
    private static let formatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.dateFormat = "yyyy-MM-dd HH:mm:ss"
        return formatter
    }()

    /**
     Appends one line, starting with the date and time.
     - Parameter text: the line without the time.
     */
    static func write(_ text: String) {
        let line = formatter.string(from: Date()) + "  " + text + "\n"
        guard let data = line.data(using: .utf8) else { return }
        if let handle = try? FileHandle(forWritingTo: url) {
            handle.seekToEndOfFile()
            handle.write(data)
            try? handle.close()
        } else {
            try? data.write(to: url)
        }
    }
}
