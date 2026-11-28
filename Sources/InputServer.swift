/**
 * @file InputServer.swift
 * Hand control on the Mac side: listens on TCP port 9946 for the headset's input messages
 * (protocol "QSI1", see InputLogic.swift) and turns them into real mouse moves, clicks, drags
 * and scrolls with CGEvent.
 *
 * Permission: posting mouse events needs Accessibility (System Settings, Privacy & Security,
 * Accessibility, Quest Screens on). start() asks for it; until it is granted macOS silently
 * drops the events. Because build.sh signs the app with a fixed certificate, the permission
 * survives rebuilds.
 *
 * Which part of the screen the picture shows (`frame`) is set by main.swift from the shared
 * display's or window's bounds.
 *
 * The connection also carries commands the other way, Mac -> headset, as the same kind of
 * JSON lines (see sendToHeadsets), e.g. {"type":"calibrate_keyboard"} from the window's
 * "Calibrate keyboard" button (2026-11-27).
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import AppKit
import CoreGraphics
import ApplicationServices
import Darwin

/** Receives input lines from the headset and posts the matching mouse events. */
final class InputServer {
    /** The listening socket, or -1 when stopped. Only touched on `queue`/start/stop. */
    private var listenFD: Int32 = -1
    /** Runs the accept loop and one reader per headset. */
    private let queue = DispatchQueue(label: "questscreens.input", attributes: .concurrent)
    /** Serializes event posting, so moves and clicks from two readers never interleave. */
    private let postQueue = DispatchQueue(label: "questscreens.input.post")

    /** What the first streamed picture shows, in global screen points (top-left origin). Set before start(). */
    var frame: CGRect = .zero

    /**
     What each further screen shows (index 1, 2, ...): a fixed rectangle for a display, or a
     window (its id and owner) whose rectangle is looked up while in use, because windows move.
     Set by main.swift for the second screen (2026-11-27, multi-screen).
     */
    struct ScreenTarget {
        var frame: CGRect
        var windowID: CGWindowID?
        var processID: pid_t?
        var title: String?
    }
    var extraScreens: [Int: ScreenTarget] = [:]

    /** The screen of the last move (clicks go to that screen). Only on postQueue. */
    private var currentScreen = 0
    /** When a window's rectangle was last looked up, per screen. Only on postQueue. */
    private var lastFrameLookup: [Int: Date] = [:]
    /** The window last brought to the front, so it is not raised on every click. Only on postQueue. */
    private var raisedWindow: CGWindowID?

    /** When the headset last moved the pointer (a click right after a move goes to that spot). Only on postQueue. */
    private var lastMoveTime = Date.distantPast
    /** True while the (pinch) button is held, so moves become drags. Only on postQueue. */
    private var buttonDown = false
    /** Where the pointer was last put. Only on postQueue. */
    private var lastPoint = CGPoint.zero
    /** When and where the previous press happened, and its click count (for double clicks). */
    private var lastPressTime = Date.distantPast
    private var lastPressPoint = CGPoint.zero
    private var lastClickCount = 0

    /** Connected headset sockets, for sendToHeadsets. Only touched under clientsLock. */
    private var clients: [Int32] = []
    private let clientsLock = NSLock()

    /** How many events have been received from headsets since start (for the window's diagnostics). */
    private(set) var eventsReceived = 0

    /** Whether macOS currently lets this app post mouse events (Accessibility permission). */
    var accessibilityAllowed: Bool { AXIsProcessTrusted() }

    /** Called when the headset menu's "Record video" is pressed ({"type":"record"}). */
    var onRecordToggle: (() -> Void)?

    /**
     Called on the main thread for the headset menu's screen commands: ("add_screen", 0),
     ("remove_screen", 0), or ("close_screen", n) from a screen's close button.
     */
    var onScreenCommand: ((String, Int) -> Void)?

    /**
     Called on the main thread with the headset's screen arrangement: the main screen's width in
     metres and, per extra desktop, its number and centre (metres; see DisplayArrangement.swift).
     */
    var onArrangement: ((Double, [(Int, CGPoint)]) -> Void)?

    /** Called on the main thread when the headset reshapes extra desktop n: (n, width / height). */
    var onReshape: ((Int, Double) -> Void)?

    /** Called on the main thread with a short sentence whenever a headset connects or leaves. */
    var onStatus: ((String) -> Void)?

    /**
     Opens port 9946 and starts accepting headsets. Asks macOS for Accessibility the first time.
     - Throws: StreamServerError when the port cannot be opened.
     */
    func start() throws {
        // Shows macOS's "allow Quest Screens to control this computer" prompt if not yet allowed.
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(options)

        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { throw StreamServerError.socketFailed(errno) }
        var one: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))

        var address = sockaddr_in()
        address.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = ExtraPorts.input.bigEndian
        address.sin_addr = in_addr(s_addr: INADDR_ANY)
        let bound = withUnsafePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
        guard bound == 0 else { let code = errno; close(fd); throw StreamServerError.bindFailed(code) }
        guard listen(fd, 4) == 0 else { let code = errno; close(fd); throw StreamServerError.listenFailed(code) }
        listenFD = fd
        queue.async { [weak self] in self?.acceptLoop(fd) }
    }

    /** Closes the port. Readers end when their headset disconnects. Releases a held button. */
    func stop() {
        if listenFD >= 0 {
            shutdown(listenFD, SHUT_RDWR)
            close(listenFD)
            listenFD = -1
        }
        postQueue.async { [weak self] in
            guard let self, self.buttonDown else { return }
            self.post(.up)
        }
    }

    /**
     Accepts headsets until the listening socket is closed.
     - Parameter listener: the listening socket.
     */
    private func acceptLoop(_ listener: Int32) {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 {
                if errno == EINTR { continue }
                return
            }
            var one: Int32 = 1
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
            clientsLock.lock(); clients.append(client); clientsLock.unlock()
            report("Hand control connected.")
            queue.async { [weak self] in self?.readLoop(client) }
        }
    }

    /**
     Reads newline-separated JSON from one headset and posts each event.
     - Parameter fd: the headset's socket; closed when the loop ends.
     */
    private func readLoop(_ fd: Int32) {
        var pending = Data()
        var buffer = [UInt8](repeating: 0, count: 4096)
        while true {
            let count = recv(fd, &buffer, buffer.count, 0)
            if count <= 0 { break }
            pending.append(contentsOf: buffer[0..<count])
            while let newline = pending.firstIndex(of: 0x0A) {
                let lineData = pending[pending.startIndex..<newline]
                pending.removeSubrange(pending.startIndex...newline)
                if let line = String(data: lineData, encoding: .utf8), line.contains("\"type\":\"arrangement\""),
                   let object = (try? JSONSerialization.jsonObject(with: lineData)) as? [String: Any],
                   let main = object["main"] as? [NSNumber], main.count == 2,
                   let screens = object["screens"] as? [[NSNumber]] {
                    let items = screens.filter { $0.count >= 3 }.map { ($0[0].intValue, CGPoint(x: $0[1].doubleValue, y: $0[2].doubleValue)) }
                    DispatchQueue.main.async { [weak self] in self?.onArrangement?(main[0].doubleValue, items) }
                } else if let line = String(data: lineData, encoding: .utf8), line.contains("\"type\":\"reshape\""),
                   let object = (try? JSONSerialization.jsonObject(with: lineData)) as? [String: Any],
                   let aspect = (object["aspect"] as? NSNumber)?.doubleValue {
                    let number = parseScreenIndex(line)
                    DispatchQueue.main.async { [weak self] in self?.onReshape?(number, aspect) }
                } else if let line = String(data: lineData, encoding: .utf8),
                   let kind = ["add_screen", "remove_screen", "close_screen"].first(where: { line.contains("\"type\":\"\($0)\"") }) {
                    let number = parseScreenIndex(line)
                    DispatchQueue.main.async { [weak self] in self?.onScreenCommand?(kind, number) }
                } else if let line = String(data: lineData, encoding: .utf8), line.contains("\"type\":\"record\"") {
                    onRecordToggle?()
                } else if let line = String(data: lineData, encoding: .utf8), line.contains("\"type\":\"enter\"") {
                    // Palm-flip gesture (HandGestures.cs): press Return (key code 36).
                    postQueue.async {
                        for down in [true, false] {
                            CGEvent(keyboardEventSource: nil, virtualKey: 36, keyDown: down)?.post(tap: .cghidEventTap)
                        }
                    }
                } else if let line = String(data: lineData, encoding: .utf8), line.contains("\"type\":\"swipe\"") {
                    // Open-hand swipe from the headset (HandGestures.cs) = three-finger trackpad swipe.
                    let direction = ["left", "right", "up", "down"].first { line.contains("\"dir\":\"\($0)\"") }
                    if let direction { postQueue.async { InputServer.pressSwipeShortcut(direction) } }
                } else if let line = String(data: lineData, encoding: .utf8), let event = parseInputLine(line) {
                    let screen = parseScreenIndex(line)
                    postQueue.async { [weak self] in
                        self?.eventsReceived += 1
                        if case .move = event { self?.currentScreen = screen }
                        self?.post(event)
                    }
                }
            }
            // A line longer than 64 KB is not from our headset app; drop it instead of growing forever.
            if pending.count > 65_536 { pending.removeAll() }
        }
        clientsLock.lock(); clients.removeAll { $0 == fd }; clientsLock.unlock()
        close(fd)
        // Never leave the button stuck down when the headset goes away mid-pinch.
        postQueue.async { [weak self] in
            guard let self, self.buttonDown else { return }
            self.post(.up)
        }
        report("Hand control disconnected.")
    }

    /**
     Sends one JSON line to every connected headset (Mac -> headset commands).
     - Parameter json: one JSON object, without the newline, e.g. {"type":"calibrate_keyboard"}.
     - Returns: how many headsets it was sent to.
     */
    @discardableResult
    func sendToHeadsets(_ json: String) -> Int {
        let bytes = Array((json + "\n").utf8)
        clientsLock.lock()
        let targets = clients
        clientsLock.unlock()
        for fd in targets {
            _ = bytes.withUnsafeBytes { send(fd, $0.baseAddress, $0.count, 0) }
        }
        return targets.count
    }

    /**
     Posts one event to macOS as if it came from a real mouse. Runs on postQueue only.
     - Parameter event: what the headset asked for.
     */
    private func post(_ event: InputEvent) {
        switch event {
        case .move(let x, let y):
            let target = frameOf(screen: currentScreen)
            guard target.width > 1, target.height > 1 else { return }
            let point = mapToScreen(x: x, y: y, frame: target)
            lastPoint = point
            lastMoveTime = Date()
            // While the button is held a move must be a "dragged" event, or apps do not see a drag.
            let type: CGEventType = buttonDown ? .leftMouseDragged : .mouseMoved
            CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: point, mouseButton: .left)?
                .post(tap: .cghidEventTap)

        case .down:
            // Click where the pointer is now. Since 2026-11-27 the headset's pinch only
            // clicks (it no longer moves the pointer), so the pointer may have been moved
            // by the real trackpad since the last "move" from the headset.
            // Click where the headset just moved the pointer (pinch at the laser dot, or a
            // touch); otherwise where the pointer is now (it may have been moved by the
            // real trackpad since the headset's last move).
            if Date().timeIntervalSince(lastMoveTime) > 0.25 { lastPoint = currentPointer() ?? lastPoint }
            raiseWindowIfNeeded(screen: currentScreen)
            let now = Date()
            let distance = hypot(lastPoint.x - lastPressPoint.x, lastPoint.y - lastPressPoint.y)
            lastClickCount = nextClickCount(previousCount: lastClickCount,
                                            secondsSincePrevious: now.timeIntervalSince(lastPressTime),
                                            distance: Double(distance))
            lastPressTime = now
            lastPressPoint = lastPoint
            buttonDown = true
            let down = CGEvent(mouseEventSource: nil, mouseType: .leftMouseDown, mouseCursorPosition: lastPoint, mouseButton: .left)
            down?.setIntegerValueField(.mouseEventClickState, value: Int64(lastClickCount))
            down?.post(tap: .cghidEventTap)

        case .up:
            if Date().timeIntervalSince(lastMoveTime) > 0.25 { lastPoint = currentPointer() ?? lastPoint }
            buttonDown = false
            let up = CGEvent(mouseEventSource: nil, mouseType: .leftMouseUp, mouseCursorPosition: lastPoint, mouseButton: .left)
            up?.setIntegerValueField(.mouseEventClickState, value: Int64(max(lastClickCount, 1)))
            up?.post(tap: .cghidEventTap)

        case .scroll(let dx, let dy):
            CGEvent(scrollWheelEvent2Source: nil, units: .pixel, wheelCount: 2,
                    wheel1: Int32(dy.rounded()), wheel2: Int32(dx.rounded()), wheel3: 0)?
                .post(tap: .cghidEventTap)
        }
    }

    /**
     The rectangle a screen's picture shows. For a window, it is looked up again at most twice a
     second (windows can be moved or resized while shared).
     - Parameter screen: 0 = first screen, 1 = second, ...
     - Returns: global screen points, top-left origin (zero when unknown).
     */
    private func frameOf(screen: Int) -> CGRect {
        guard screen > 0, var target = extraScreens[screen] else { return frame }
        if let windowID = target.windowID, Date().timeIntervalSince(lastFrameLookup[screen] ?? .distantPast) > 0.5 {
            lastFrameLookup[screen] = Date()
            if let info = (CGWindowListCopyWindowInfo([.optionIncludingWindow], windowID) as? [[String: Any]])?.first,
               let bounds = info[kCGWindowBounds as String] as? [String: Any],
               let rect = CGRect(dictionaryRepresentation: bounds as CFDictionary) {
                target.frame = rect
                extraScreens[screen] = target
            }
        }
        return target.frame
    }

    /**
     Before clicking into a shared WINDOW, brings that window to the front (its app first),
     because a click goes to whatever is on top at that spot, and the shared window may be
     covered on the Mac even though the headset shows it whole. Done once per window switch.
     - Parameter screen: the screen being clicked.
     */
    private func raiseWindowIfNeeded(screen: Int) {
        guard screen > 0, let target = extraScreens[screen], let windowID = target.windowID,
              windowID != raisedWindow, let pid = target.processID else {
            if screen == 0 { raisedWindow = nil }
            return
        }
        raisedWindow = windowID
        NSRunningApplication(processIdentifier: pid)?.activate()
        // Raise the matching window of that app through Accessibility (by title, else the first).
        let app = AXUIElementCreateApplication(pid)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXWindowsAttribute as CFString, &value) == .success,
              let windows = value as? [AXUIElement] else { return }
        let match = windows.first { window in
            var title: CFTypeRef?
            AXUIElementCopyAttributeValue(window, kAXTitleAttribute as CFString, &title)
            return (title as? String) == target.title
        } ?? windows.first
        if let match { AXUIElementPerformAction(match, kAXRaiseAction as CFString) }
        // Give the window server a moment, so the click lands on the raised window.
        usleep(60_000)
    }

    /**
     Presses the keyboard shortcut that does what a three-finger trackpad swipe does:
     hand left = next desktop (Control + Right arrow), hand right = previous desktop
     (Control + Left arrow), up = Mission Control (Control + Up arrow), down = App Expose
     (Control + Down arrow). macOS offers no way to fake a real trackpad gesture.
     - Parameter direction: "left", "right", "up" or "down" (the hand's movement).
     */
    static func pressSwipeShortcut(_ direction: String) {
        let keys: [String: CGKeyCode] = ["left": 124, "right": 123, "up": 126, "down": 125]
        guard let key = keys[direction] else { return }
        for down in [true, false] {
            let event = CGEvent(keyboardEventSource: nil, virtualKey: key, keyDown: down)
            // Arrow keys also carry the "function key" and "number pad" flags when typed for real.
            event?.flags = [.maskControl, .maskSecondaryFn, .maskNumericPad]
            event?.post(tap: .cghidEventTap)
        }
    }

    /**
     Where the mouse pointer is right now, in global screen points (top-left origin).
     - Returns: the position, or nil if macOS does not say.
     */
    private func currentPointer() -> CGPoint? {
        CGEvent(source: nil)?.location
    }

    /**
     Passes a status sentence to the window on the main thread.
     - Parameter text: what to show.
     */
    private func report(_ text: String) {
        DispatchQueue.main.async { [weak self] in self?.onStatus?(text) }
    }
}
