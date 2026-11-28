/**
 * @file HeadsetLauncher.swift
 * Starts the Quest Screens app on the headset from the Mac, over USB, using adb (the same
 * steps as `unity/build-quest.sh deploy`, without installing):
 *   1. pick the Quest among the connected adb devices (a phone may be plugged in too),
 *   2. map ports 9944-9956 back to this Mac (adb reverse),
 *   3. allow the hand tracking app-op (the headset withholds hand data otherwise) and the
 *      microphone permission (dictation),
 *   4. start the app (or bring it to the front).
 * Used by the menu bar's "Open app in headset" item, for example after quitting it by accident.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation

/** Runs the adb steps that (re)open the headset app. */
enum HeadsetLauncher {
    /** Android package id of the headset app. */
    static let package = "com.example.questscreens"

    /** Where adb may be: Homebrew first, then the copy inside the Unity editor. */
    static let adbCandidates = [
        "/opt/homebrew/bin/adb",
        "/usr/local/bin/adb",
        "/Applications/Unity/Hub/Editor/6000.6.10f1/PlayBackEngines/AndroidPlayer/SDK/platform-tools/adb",
    ]

    /**
     Opens the app on the headset. Runs in the background; reports on the main thread.
     - Parameter completion: a sentence saying what happened.
     */
    static func openApp(completion: @escaping (String) -> Void) {
        DispatchQueue.global(qos: .userInitiated).async {
            let message = run()
            DispatchQueue.main.async { completion(message) }
        }
    }

    /**
     Does the work of openApp.
     - Returns: a sentence for the window or menu.
     */
    private static func run() -> String {
        guard let adb = adbCandidates.first(where: { FileManager.default.isExecutableFile(atPath: $0) }) else {
            return "adb not found (install it with: brew install android-platform-tools)."
        }
        // Pick the Quest: the line of `adb devices -l` that mentions model:Quest.
        let devices = shell(adb, ["devices", "-l"])
        guard let line = devices.split(separator: "\n").first(where: { $0.contains("model:Quest") }) else {
            if devices.contains("unauthorized") {
                return "The headset asks to allow USB debugging: put it on and accept."
            }
            return "No Quest found over USB. Plug it in and make sure it is switched on."
        }
        let serial = String(line.split(separator: " ").first ?? "")
        for port in 9944...9956 {
            _ = shell(adb, ["-s", serial, "reverse", "tcp:\(port)", "tcp:\(port)"])
        }
        _ = shell(adb, ["-s", serial, "shell", "cmd", "appops", "set", package, "INTERNAL_ACCESS_HAND_TRACKING", "allow"])
        _ = shell(adb, ["-s", serial, "shell", "pm", "grant", package, "android.permission.RECORD_AUDIO"])
        _ = shell(adb, ["-s", serial, "shell", "monkey", "-p", package, "-c", "android.intent.category.LAUNCHER", "1"])
        return "Opened Quest Screens on the headset."
    }

    /**
     Runs a program and returns what it printed.
     - Parameter path: the program.
     - Parameter arguments: its arguments.
     - Returns: standard output and standard error together (empty if it could not run).
     */
    private static func shell(_ path: String, _ arguments: [String]) -> String {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = arguments
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = pipe
        do {
            try process.run()
        } catch {
            return ""
        }
        let data = pipe.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        return String(data: data, encoding: .utf8) ?? ""
    }
}
