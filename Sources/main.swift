/**
 * @file main.swift
 * Entry point and window of Quest Screens, the Mac half of a small "virtual screens" app for
 * the Quest 2. It lists what can be shared (each display and each window), lets the user pick
 * a size, frame rate and bit rate, and then captures, encodes and serves that picture to the
 * headset over TCP (see AppLogic.swift for the wire protocol).
 *
 * With Start it also runs, when enabled:
 *   - the Desk View keyboard camera stream on port 9945 (CameraStream.swift),
 *   - an external USB camera stream on port 9947 (CameraStream.swift; e.g. Insta360 X5), and
 *   - hand control on port 9946 (InputServer.swift): the headset's pinch ray moves the real
 *     mouse over the shared display or window.
 *
 * It starts streaming the first display (the main one) about 2 seconds after launch.
 * Multi-screen (2026-11-27): a "Second screen" picker streams one more display or window on
 * port 9949 (the headset shows it as a second floating screen). At launch it picks the largest
 * Google Chrome window, if Chrome is open.
 * The app also puts an icon in the menu bar (top right), so it can be controlled from any app:
 * start/stop streaming, open the app in the headset, open the headset menu, calibrate the
 * keyboard, show this window. Closing the window keeps the app running in the menu bar.
 *
 * Two ways to check the app without looking at the screen:
 *   --snapshot <file.png>   draw the window into a PNG and quit (./build.sh snapshot)
 *   --selftest              drive the real controls, check the labels, print PASS or FAIL
 *
 * Project: Quest Screens
 * @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import AppKit
import ScreenCaptureKit

/** One thing that can be shared: a whole display or one window. */
struct CaptureTarget {
    /** What the popup shows. */
    let label: String
    /** The display, when this target is a whole display. */
    let display: SCDisplay?
    /** The window, when this target is one window. */
    let window: SCWindow?

    /**
     Builds the ScreenCaptureKit filter for this target.
     - Returns: the filter, or nil when the target has neither a display nor a window.
     */
    func makeFilter() -> SCContentFilter? {
        if let display { return SCContentFilter(display: display, excludingWindows: []) }
        if let window { return SCContentFilter(desktopIndependentWindow: window) }
        return nil
    }
}

/** Builds the window, reacts to buttons, and runs the snapshot and self-test modes. */
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    /** The app's only window. */
    var window: NSWindow!
    /** What to share: one display or one window. */
    var targets: [CaptureTarget] = []
    /** The list the user picks from. */
    let targetPopUp = NSPopUpButton()
    /** Re-reads the list of displays and windows. */
    let refreshButton = NSButton(title: "Refresh", target: nil, action: nil)
    /** Picture size choices, in the same order as `resolutionSizes`. */
    let resolutionPopUp = NSPopUpButton()
    /** Picture sizes behind the resolution choices. */
    let resolutionSizes = [(1920, 1080), (2560, 1440), (1280, 720)]
    /** Frame rate choices. */
    let fpsPopUp = NSPopUpButton()
    /** Frame rates behind the choices. */
    let fpsChoices = [60, 30]
    /** Bit rate choices. */
    let bitratePopUp = NSPopUpButton()
    /** Bit rates behind the choices, in Mbit/s. */
    let bitrateChoices = [20, 10, 30]
    /** Starts the stream. */
    let startButton = NSButton(title: "Start", target: nil, action: nil)
    /** Stops the stream. */
    let stopButton = NSButton(title: "Stop", target: nil, action: nil)
    /** One or two sentences about what is happening. */
    let statusLabel = NSTextField(labelWithString: "Ready. Pick what to share, then press Start.")
    /** The hint under the buttons. */
    let hintLabel = NSTextField(labelWithString: "USB: unity/build-quest.sh deploy sets up adb reverse for ports 9944-9947. Wi-Fi: same network.")
    /** Turns the Desk View keyboard camera stream on or off (takes effect at Start). */
    let deskCameraCheckbox = NSButton(checkboxWithTitle: "Keyboard camera panel (Desk View; off = virtual keyboard only)", target: nil, action: nil)
    /** Turns the external USB camera stream on or off (takes effect at Start). */
    let externalCameraCheckbox = NSButton(checkboxWithTitle: "Show USB camera (e.g. Insta360 in webcam mode)", target: nil, action: nil)
    /** Which way of the 360 camera's panorama is the user's forward (see CameraStream.setForwardDegrees). */
    let forwardSlider = NSSlider(value: -146, minValue: -180, maxValue: 180, target: nil, action: nil)
    /** Shows the slider's value. */
    let forwardLabel = NSTextField(labelWithString: "")
    /** Where the slider's value is remembered between launches. */
    static let forwardDefaultsKey = "360ForwardDegrees"
    /** Asks the headset to line up its virtual keyboard with the real one (fingertips on the front corners). */
    let calibrateButton = NSButton(title: "Calibrate keyboard", target: nil, action: nil)
    /** Opens or closes the menu panel in the headset (MenuPanel.cs). */
    let menuButton = NSButton(title: "Open menu", target: nil, action: nil)
    /** Turns hand control on or off (takes effect at Start). */
    let handControlCheckbox = NSButton(checkboxWithTitle: "Hand control (pinch to click; needs Accessibility)", target: nil, action: nil)
    /** The Desk View camera stream, nil unless running. */
    var deskCamera: CameraStream?
    /** The external USB camera stream, nil unless running. */
    var externalCamera: CameraStream?
    /** The hand control receiver, nil unless running. */
    var inputServer: InputServer?
    /** Reports real key presses and clicks to the headset (virtual keyboard lights), nil unless running. */
    var keyWatcher: KeyWatcher?
    /** Records the headset view on request from the headset menu (HeadsetRecorder.swift). */
    let recorder = HeadsetRecorder()
    /** Dictation from the headset microphone (port 9948), nil unless running. */
    var dictation: DictationServer?
    /**
     Extra desktops (2026-11-27, user request: "just make n number of extended desktops"): empty
     virtual displays (VirtualDisplay.swift), numbered from 1, each streamed to its own headset
     screen ("Mac Screen 2" on port 9949, "Mac Screen 3" on 9950, ...). Windows are dragged onto
     them and the mouse moves between them like between real monitors. Which ones run: a set of
     numbers 1...maxExtraDesktops, changed from the window (how many), the menu bar (each one on
     or off) or the headset menu (Add screen / Remove screen / a screen's close button),
     remembered between launches (default: 1 and 2).
     (Replaces the earlier "share one window" second/third screen.)
     */
    let desktopCountPopUp = NSPopUpButton()
    static let maxExtraDesktops = 8
    static let activeDesktopsKey = "activeExtraDesktops"
    /** The extra desktops that should run (numbers 1...maxExtraDesktops), saved between launches. */
    var activeDesktops: Set<Int> {
        get { Set((UserDefaults.standard.array(forKey: AppDelegate.activeDesktopsKey) as? [Int]) ?? [1, 2]) }
        set { UserDefaults.standard.set(newValue.sorted(), forKey: AppDelegate.activeDesktopsKey) }
    }
    /** Port of extra desktop n (1 -> 9949, 2 -> 9950, ...). */
    static func extraPort(_ n: Int) -> UInt16 { UInt16(9948 + n) }
    var extraServers: [Int: StreamServer] = [:]
    var extraEngines: [Int: CaptureEngine] = [:]
    var extraVirtualDisplays: [Int: VirtualDisplay] = [:]
    /** The TCP server, nil until Start. */
    var server: StreamServer?
    /** The capture and encoder, nil until Start. */
    var engine: CaptureEngine?
    /** The menu bar icon and its menu (see buildStatusItem). */
    var statusItem: NSStatusItem?
    /** Menu bar "Extra desktops" submenu: 0-4, the current number ticked. */
    let extraDesktopsMenuItem = NSMenuItem(title: "Extra desktops", action: nil, keyEquivalent: "")
    /** The menu bar item that says Start or Stop, updated when the menu opens. */
    let startStopItem = NSMenuItem(title: "Start streaming", action: nil, keyEquivalent: "")
    /** Ticks once a second to refresh the status line. */
    var statusTimer: Timer?
    /** For the 5-second stream statistics log (StreamLog.swift): counts at the last line and when. */
    var logCaptured: UInt64 = 0
    var logSent: UInt64 = 0
    var logSkipped: UInt64 = 0
    var logTime = Date()
    /** Frames sent at the previous tick, to work out the rate. */
    var lastFrames: UInt64 = 0
    /** When the previous tick happened. */
    var lastTick = Date()

    /** Called by macOS when the app has started. */
    func applicationDidFinishLaunching(_ note: Notification) {
        buildWindow()
        let args = CommandLine.arguments
        if let index = args.firstIndex(of: "--snapshot"), index + 1 < args.count {
            showSampleContent()
            let ok = writeSnapshot(to: args[index + 1])
            exit(ok ? 0 : 1)
        }
        if args.contains("--selftest") {
            exit(selfTest() ? 0 : 1)
        }
        NSApp.activate(ignoringOtherApps: true)
        buildStatusItem()
        refreshTargets()
        // Start streaming the main display straight away (2026-11-27): pressing Start after
        // every relaunch was easy to forget. The window and menu bar can still stop or change it.
        DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in
            guard let self, self.engine == nil, !self.targets.isEmpty else { return }
            self.targetPopUp.selectItem(at: 0)
            self.start()
        }
    }

    /** Keep running when the window is closed: the menu bar icon still controls everything. */
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    /**
     Makes the menu bar icon and its menu. The icon is the SF Symbol "visionpro" (a headset).
     */
    func buildStatusItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let image = NSImage(systemSymbolName: "visionpro", accessibilityDescription: "Quest Screens") {
            image.isTemplate = true
            item.button?.image = image
        } else {
            item.button?.title = "QS"
        }
        let menu = NSMenu()
        menu.delegate = self
        startStopItem.target = self
        startStopItem.action = #selector(startOrStopFromMenu)
        menu.addItem(startStopItem)
        menu.addItem(menuItem("Open app in headset", #selector(openHeadsetApp)))
        extraDesktopsMenuItem.submenu = NSMenu()
        menu.addItem(extraDesktopsMenuItem)
        menu.addItem(menuItem("Open headset menu", #selector(toggleHeadsetMenu)))
        menu.addItem(menuItem("Calibrate keyboard", #selector(calibrateKeyboard)))
        menu.addItem(.separator())
        menu.addItem(menuItem("Show window", #selector(showWindow)))
        menu.addItem(menuItem("Quit Quest Screens", #selector(NSApplication.terminate(_:)), target: NSApp))
        item.menu = menu
        statusItem = item
    }

    /**
     Makes one menu bar menu item.
     - Parameter title: what it says.
     - Parameter action: what it does.
     - Parameter target: who does it (this app delegate unless given).
     - Returns: the item.
     */
    func menuItem(_ title: String, _ action: Selector, target: AnyObject? = nil) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: "")
        item.target = target ?? self
        return item
    }

    /** Menu bar: start streaming (the chosen target, or the main display) or stop. */
    @objc func startOrStopFromMenu() {
        if engine != nil {
            stop()
            return
        }
        if targets.isEmpty || targetPopUp.indexOfSelectedItem < 0 {
            // Nothing listed yet: read the list, then share the first display.
            refreshTargets()
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                guard let self, !self.targets.isEmpty else { return }
                self.targetPopUp.selectItem(at: 0)
                self.start()
            }
        } else {
            start()
        }
    }

    /** Menu bar: (re)open the app on the headset over USB. */
    @objc func openHeadsetApp() {
        HeadsetLauncher.openApp { [weak self] message in
            self?.hintLabel.stringValue = message
            self?.statusItem?.button?.toolTip = message
        }
    }

    /** Menu bar: bring the window to the front. */
    @objc func showWindow() {
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
    }

    /** Creates the window and lays out every control with Auto Layout. */
    func buildWindow() {
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 600, height: 420),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable],
                          backing: .buffered, defer: false)
        window.title = "Quest Screens"

        targetPopUp.addItem(withTitle: "(press Refresh)")
        resolutionPopUp.addItems(withTitles: ["1920 × 1080", "2560 × 1440", "1280 × 720"])
        fpsPopUp.addItems(withTitles: ["60", "30"])
        bitratePopUp.addItems(withTitles: ["20 Mbit/s", "10 Mbit/s", "30 Mbit/s"])

        refreshButton.target = self
        refreshButton.action = #selector(refreshTargets)
        startButton.target = self
        startButton.action = #selector(start)
        stopButton.target = self
        stopButton.action = #selector(stop)
        stopButton.isEnabled = false
        // -146 degrees was measured on 2026-11-27 with the X5 on the top strap; it is remembered.
        if UserDefaults.standard.object(forKey: AppDelegate.forwardDefaultsKey) != nil {
            forwardSlider.doubleValue = UserDefaults.standard.double(forKey: AppDelegate.forwardDefaultsKey)
        }
        forwardSlider.target = self
        forwardSlider.action = #selector(forwardChanged)
        forwardLabel.stringValue = forwardText()
        // Off by default since 2026-11-27: the 360 camera's desk view replaces it (see startExtras).
        deskCameraCheckbox.state = .off
        // Off by default since 2026-11-27: the headset app does not show the 360 band for now.
        externalCameraCheckbox.state = .off
        handControlCheckbox.state = .on

        statusLabel.lineBreakMode = .byWordWrapping
        statusLabel.maximumNumberOfLines = 4
        hintLabel.font = NSFont.systemFont(ofSize: 11)
        hintLabel.textColor = .secondaryLabelColor

        let targetRow = NSStackView(views: [targetPopUp, refreshButton])
        targetRow.orientation = .horizontal
        targetRow.spacing = 8
        desktopCountPopUp.addItems(withTitles: (0...AppDelegate.maxExtraDesktops).map { "\($0)" })
        desktopCountPopUp.selectItem(at: activeDesktops.count)
        desktopCountPopUp.target = self
        desktopCountPopUp.action = #selector(desktopCountChanged)
        let secondRow = NSStackView(views: [NSTextField(labelWithString: "Extra desktops in the headset:"), desktopCountPopUp])
        secondRow.orientation = .horizontal
        secondRow.spacing = 8
        let rateRow = NSStackView(views: [resolutionPopUp, fpsPopUp, bitratePopUp])
        rateRow.orientation = .horizontal
        rateRow.spacing = 8
        calibrateButton.target = self
        calibrateButton.action = #selector(calibrateKeyboard)
        menuButton.target = self
        menuButton.action = #selector(toggleHeadsetMenu)
        let buttonRow = NSStackView(views: [startButton, stopButton, calibrateButton, menuButton])
        buttonRow.orientation = .horizontal
        buttonRow.spacing = 8

        let forwardRow = NSStackView(views: [NSTextField(labelWithString: "360 camera forward:"), forwardSlider, forwardLabel])
        forwardRow.orientation = .horizontal
        forwardRow.spacing = 8
        forwardSlider.widthAnchor.constraint(equalToConstant: 260).isActive = true
        let root = NSStackView(views: [targetRow, secondRow, rateRow, deskCameraCheckbox, externalCameraCheckbox, forwardRow, handControlCheckbox, buttonRow, statusLabel, hintLabel])
        root.orientation = .vertical
        root.alignment = .leading
        root.spacing = 12
        root.edgeInsets = NSEdgeInsets(top: 18, left: 18, bottom: 18, right: 18)
        root.translatesAutoresizingMaskIntoConstraints = false
        window.contentView!.addSubview(root)
        NSLayoutConstraint.activate([
            root.leadingAnchor.constraint(equalTo: window.contentView!.leadingAnchor),
            root.trailingAnchor.constraint(equalTo: window.contentView!.trailingAnchor),
            root.topAnchor.constraint(equalTo: window.contentView!.topAnchor),
            targetPopUp.widthAnchor.constraint(greaterThanOrEqualToConstant: 420),
            statusLabel.widthAnchor.constraint(equalToConstant: 540),
            hintLabel.widthAnchor.constraint(equalToConstant: 540),
        ])
        window.center()
        window.makeKeyAndOrderFront(nil)
    }

    /** Reads the displays and windows that can be shared and fills the popup. */
    @objc func refreshTargets() {
        statusLabel.stringValue = "Looking for displays and windows…"
        Task {
            do {
                let content = try await SCShareableContent.current
                let displays = content.displays.map { display in
                    CaptureTarget(label: "Display \(display.displayID) (\(display.width) × \(display.height))",
                                  display: display, window: nil)
                }
                let windows = content.windows
                    .filter { ($0.isOnScreen || $0.windowLayer == 0) && $0.frame.width >= 200 && $0.frame.height >= 120 }
                    // macOS's own background windows are never worth sharing; they crowded the list.
                    .filter { window in
                        let app = window.owningApplication?.applicationName ?? ""
                        let systemApps: Set<String> = ["", "WindowManager", "Wallpaper", "Notification Center", "Control Center",
                                                       "Dock", "Window Server", "SystemUIServer", "Spotlight", "loginwindow", "Quest Screens"]
                        return !systemApps.contains(app) && window.title?.isEmpty == false
                    }
                    // Windows visible right now first, then those on other desktops.
                    .sorted { ($0.isOnScreen ? 0 : 1) < ($1.isOnScreen ? 0 : 1) }
                    // windowLayer 0 = normal app windows, also when on another desktop (Space) or
                    // covered; they can still be captured, e.g. a Google Meet window (2026-11-27).
                    .map { window -> CaptureTarget in
                        let app = window.owningApplication?.applicationName ?? "App"
                        let title = (window.title?.isEmpty == false) ? window.title! : "Untitled"
                        return CaptureTarget(label: "\(app) — \(title)", display: nil, window: window)
                    }
                let found = displays + windows
                await MainActor.run {
                    targets = found
                    targetPopUp.removeAllItems()
                    if found.isEmpty {
                        targetPopUp.addItem(withTitle: "(nothing to share)")
                        statusLabel.stringValue = "Nothing found. Grant Screen Recording to this app, then press Refresh."
                    } else {
                        targetPopUp.addItems(withTitles: found.map { $0.label })
                        statusLabel.stringValue = "\(found.count) things to share. Pick one, then press Start."
                    }
                }
            } catch {
                await MainActor.run {
                    statusLabel.stringValue = "Could not read the screen list: \(error.localizedDescription)"
                }
            }
        }
    }

    /**
     Reads the chosen target, size, frame rate and bit rate.
     - Returns: the settings to stream with.
     */
    func selectedSettings() -> StreamSettings {
        let size = resolutionSizes[max(0, min(resolutionPopUp.indexOfSelectedItem, resolutionSizes.count - 1))]
        let fps = fpsChoices[max(0, min(fpsPopUp.indexOfSelectedItem, fpsChoices.count - 1))]
        let mbits = bitrateChoices[max(0, min(bitratePopUp.indexOfSelectedItem, bitrateChoices.count - 1))]
        return StreamSettings(width: size.0, height: size.1, fps: fps, bitrateBps: mbits * 1_000_000)
    }

    /** Starts capturing, encoding and serving the chosen target. */
    @objc func start() {
        guard engine == nil else { return }
        let index = targetPopUp.indexOfSelectedItem
        guard index >= 0, index < targets.count else {
            statusLabel.stringValue = "Pick what to share first (press Refresh if the list is empty)."
            return
        }
        let target = targets[index]
        guard let filter = target.makeFilter() else {
            statusLabel.stringValue = "That target is not available any more. Press Refresh."
            return
        }

        if !CGPreflightScreenCaptureAccess() {
            _ = CGRequestScreenCaptureAccess()
            statusLabel.stringValue = "Grant Screen Recording to Quest Screens in System Settings, Privacy & Security, Screen Recording. Then quit and reopen this app."
            return
        }

        // Stream at the shared display's / window's own shape (no black bars), so the
        // headset picture and the hand-control click positions match it exactly.
        let sourceSize = target.display.map { CGDisplayBounds($0.displayID).size } ?? target.window?.frame.size ?? .zero
        let settings = matchingShape(selectedSettings(), sourceWidth: Double(sourceSize.width), sourceHeight: Double(sourceSize.height))
        let server = StreamServer()
        server.onClientsChanged = { [weak self] count in
            // A headset that just connected can only start decoding at a key frame,
            // so ask for one now instead of waiting up to two seconds (or forever on a still screen).
            if count > 0 { self?.engine?.requestKeyFrame() }
            DispatchQueue.main.async {
                guard let self, let server = self.server else { return }
                self.statusLabel.stringValue = statusText(clients: count, frames: server.framesSent, fps: 0)
            }
        }
        do {
            try server.start(port: StreamProtocol.port, greeting: settings.jsonLine(), bitrateBps: settings.bitrateBps)
        } catch {
            statusLabel.stringValue = "\(error)"
            return
        }

        let engine = CaptureEngine(settings: settings)
        engine.onCodec = { record in
            server.setCodec(makeMessage(kind: .codecConfig, payload: record))
        }
        engine.onFrame = { data, micros, isKeyFrame in
            server.broadcast(makeVideoMessage(timestampMicros: micros, accessUnit: data), isKeyFrame: isKeyFrame)
        }
        // A headset that fell behind skips frames until the next key frame; ask for one now.
        server.onNeedKeyFrame = { [weak engine] in engine?.requestKeyFrame() }
        engine.onError = { [weak self] message in
            DispatchQueue.main.async {
                self?.statusLabel.stringValue = "Capture stopped: \(message)"
                self?.stop()
            }
        }

        self.server = server
        self.engine = engine
        startExtras(target: target)
        startExtraDesktops()
        lastFrames = 0
        lastTick = Date()
        startButton.isEnabled = false
        stopButton.isEnabled = true
        targetPopUp.isEnabled = false
        statusLabel.stringValue = "Starting…"

        engine.start(filter: filter) { [weak self] error in
            DispatchQueue.main.async {
                guard let self else { return }
                if let error {
                    self.statusLabel.stringValue = "Could not start: \(error.localizedDescription)"
                    self.stop()
                } else {
                    self.statusLabel.stringValue = "Streaming \(target.label). Waiting for the headset on port \(StreamProtocol.port)."
                    self.startStatusTimer()
                }
            }
        }
    }

    /** Stops capturing and closes the port. Safe to call when nothing is running. */
    @objc func stop() {
        statusTimer?.invalidate()
        statusTimer = nil
        engine?.stop()
        engine = nil
        server?.stop()
        server = nil
        for n in 1...AppDelegate.maxExtraDesktops { stopExtraScreen(n) }
        deskCamera?.stop()
        deskCamera = nil
        externalCamera?.stop()
        externalCamera = nil
        inputServer?.stop()
        inputServer = nil
        keyWatcher?.stop()
        keyWatcher = nil
        dictation?.stop()
        dictation = nil
        startButton.isEnabled = true
        stopButton.isEnabled = false
        targetPopUp.isEnabled = true
        if statusLabel.stringValue.hasPrefix("Streaming") {
            statusLabel.stringValue = "Stopped."
        }
    }

    /**
     Starts the optional parts that run beside the screen stream: hand control and the
     Desk View camera. A failure here is shown in the hint line but does not stop the screen.
     - Parameter target: what is being shared; hand control maps onto its rectangle.
     */
    func startExtras(target: CaptureTarget) {
        if handControlCheckbox.state == .on {
            let input = InputServer()
            // The rectangle the picture shows, in global screen points (top-left origin).
            if let display = target.display {
                input.frame = CGDisplayBounds(display.displayID)
            } else if let window = target.window {
                input.frame = window.frame
            }
            input.onStatus = { [weak self] text in self?.hintLabel.stringValue = text }
            input.onRecordToggle = { [weak self] in self?.recorder.toggle() }
            input.onScreenCommand = { [weak self] kind, number in self?.handleScreenCommand(kind, number) }
            input.onReshape = { [weak self] number, aspect in self?.reshapeDesktop(number, aspect: aspect) }
            input.onArrangement = { [weak self] width, items in self?.applyArrangement(mainWidthMetres: width, items: items) }
            do {
                try input.start()
                inputServer = input
                // Real key presses light up the headset's virtual keyboard (needs Input Monitoring).
                let watcher = KeyWatcher()
                watcher.onEvent = { [weak input] line in input?.sendToHeadsets(line) }
                if !watcher.start() {
                    hintLabel.stringValue = "Allow Input Monitoring for Quest Screens (System Settings › Privacy & Security), then Stop/Start, so keys light up in the headset."
                }
                keyWatcher = watcher
                // Dictation rides along with hand control (it types like the keyboard).
                let dictationServer = DictationServer()
                dictationServer.onStatus = { [weak self] text in self?.hintLabel.stringValue = text }
                try? dictationServer.start()
                dictation = dictationServer
            } catch {
                hintLabel.stringValue = "Hand control could not start: \(error)"
            }
        }
        if deskCameraCheckbox.state == .on {
            let camera = CameraStream(kind: .deskView)
            deskCamera = camera
            camera.start { [weak self] error in
                guard let error else { return }
                self?.hintLabel.stringValue = "\(error)"
                self?.deskCamera?.stop()
                self?.deskCamera = nil
            }
        }
        if externalCameraCheckbox.state == .on {
            // The headset shows a virtual keyboard instead of a camera view of it (2026-11-27), so
            // the 360 camera's desk view (port 9945) is not made. Pass true to bring it back.
            let camera = CameraStream(kind: .external, deskFromPanorama: false)
            camera.setForwardDegrees(forwardSlider.doubleValue)
            externalCamera = camera
            camera.start { [weak self] error in
                guard let error else { return }
                self?.hintLabel.stringValue = "\(error)"
                self?.externalCamera?.stop()
                self?.externalCamera = nil
            }
        }
    }

    /** Sends "calibrate_keyboard" to the headset; the hint line says what to do next. */
    @objc func calibrateKeyboard() {
        guard let inputServer, inputServer.sendToHeadsets("{\"type\":\"calibrate_keyboard\"}") > 0 else {
            hintLabel.stringValue = "No headset on hand control yet. Press Start, open the headset app, then try again."
            return
        }
        hintLabel.stringValue = "In the headset: rest both index fingertips on the keyboard's front corners for 2 seconds."
    }

    /**
     Called just before the menu bar menu opens: the first item says Start or Stop.
     - Parameter menu: the menu.
     */
    func menuWillOpen(_ menu: NSMenu) {
        refreshTargets()
        fillSecondScreenMenu()
        startStopItem.title = engine != nil ? "Stop streaming" : "Start streaming"
    }

    /**
     Fills the menu bar's "Extra desktops" submenu: one item per possible desktop, ticked when
     it runs; choosing one turns it on or off.
     */
    func fillSecondScreenMenu() {
        guard let submenu = extraDesktopsMenuItem.submenu else { return }
        submenu.removeAllItems()
        let active = activeDesktops
        for n in 1...AppDelegate.maxExtraDesktops {
            let item = NSMenuItem(title: "Desktop \(n + 1) (headset \"Mac Screen \(n + 1)\")",
                                  action: #selector(toggleDesktop(_:)), keyEquivalent: "")
            item.target = self
            item.tag = n
            item.state = active.contains(n) ? .on : .off
            submenu.addItem(item)
        }
    }

    /** Menu bar: turn one extra desktop on or off (tag = its number). */
    @objc func toggleDesktop(_ sender: NSMenuItem) {
        var active = activeDesktops
        if active.contains(sender.tag) { active.remove(sender.tag) } else { active.insert(sender.tag) }
        setActiveDesktops(active)
    }

    /** Window: the number of extra desktops changed: desktops 1...that number run. */
    @objc func desktopCountChanged() {
        let count = desktopCountPopUp.indexOfSelectedItem
        setActiveDesktops(count == 0 ? [] : Set(1...count))
    }

    /**
     Headset menu commands (InputServer.onScreenCommand).
     - Parameter kind: "add_screen" (start the lowest-numbered desktop that isn't running),
       "remove_screen" (stop the highest), "close_screen" (stop desktop `number`).
     - Parameter number: the desktop for "close_screen", else 0.
     */
    func handleScreenCommand(_ kind: String, _ number: Int) {
        var active = activeDesktops
        switch kind {
        case "add_screen":
            guard let free = (1...AppDelegate.maxExtraDesktops).first(where: { !active.contains($0) }) else {
                StreamLog.write("headset: add screen, but all \(AppDelegate.maxExtraDesktops) desktops already run")
                return
            }
            active.insert(free)
        case "remove_screen":
            if let highest = active.max() { active.remove(highest) }
        case "close_screen":
            active.remove(number)
        default:
            return
        }
        StreamLog.write("headset: \(kind) \(number > 0 ? "\(number + 1)" : "") -> desktops \(active.sorted().map { $0 + 1 })")
        setActiveDesktops(active)
    }

    /**
     Saves which extra desktops should run and applies it now (if streaming).
     - Parameter active: desktop numbers.
     */
    func setActiveDesktops(_ active: Set<Int>) {
        activeDesktops = active
        desktopCountPopUp.selectItem(at: min(active.count, AppDelegate.maxExtraDesktops))
        if engine != nil { startExtraDesktops() }
    }

    /**
     Makes the running extra desktops match activeDesktops: starts the missing ones and stops
     the others (their windows move back to the other displays by themselves).
     */
    func startExtraDesktops() {
        let active = activeDesktops
        for n in 1...AppDelegate.maxExtraDesktops {
            if active.contains(n) {
                if extraServers[n] == nil { startExtraScreen(n) }
            } else {
                stopExtraScreen(n)
            }
        }
    }

    /**
     Arranges the extra desktops like the headset's screens (DisplayArrangement.swift), as in
     System Settings > Displays > Arrange, so the mouse crosses where the screens touch. Only
     changes anything when a display would move by more than 40 points (each change makes the
     displays blink briefly).
     - Parameter mainWidthMetres: the main screen's width in the headset.
     - Parameter items: (desktop number, centre in metres from the main screen's centre).
     */
    func applyArrangement(mainWidthMetres: Double, items: [(Int, CGPoint)]) {
        // The main screen's picture: what hand control maps the first screen to.
        guard let main = inputServer?.frame, main.width > 0 else { return }
        let list = items.compactMap { number, centre -> ArrangementItem? in
            guard let display = extraVirtualDisplays[number] else { return nil }
            return ArrangementItem(number: number, centreMetres: centre, sizePoints: display.bounds.size)
        }
        let origins = arrangeDisplays(main: main, mainWidthMetres: mainWidthMetres, items: list)
        let changes = origins.filter { number, origin in
            guard let current = extraVirtualDisplays[number]?.bounds.origin else { return false }
            return abs(current.x - origin.x) > 40 || abs(current.y - origin.y) > 40
        }
        guard !changes.isEmpty else { return }
        var config: CGDisplayConfigRef?
        guard CGBeginDisplayConfiguration(&config) == .success, let config else { return }
        for (number, origin) in changes {
            if let display = extraVirtualDisplays[number] {
                CGConfigureDisplayOrigin(config, display.displayID, Int32(origin.x), Int32(origin.y))
            }
        }
        let result = CGCompleteDisplayConfiguration(config, .forSession)
        StreamLog.write("arrangement: " + changes.map { "desktop \($0.key + 1) at \(Int($0.value.x)),\(Int($0.value.y))" }.joined(separator: ", ")
                        + (result == .success ? "" : " (macOS refused: \(result.rawValue))"))
        refreshDesktopFrames()
    }

    /**
     Gives hand control each extra desktop's current place on the Mac's desktop. Needed whenever
     macOS moves displays (rearranging, or another display added/removed); without it clicks
     would land where a display used to be.
     */
    func refreshDesktopFrames() {
        guard let input = inputServer else { return }
        for (number, display) in extraVirtualDisplays where extraServers[number] != nil {
            input.extraScreens[number] = InputServer.ScreenTarget(frame: display.bounds, windowID: nil, processID: nil, title: nil)
        }
    }

    /**
     Extra desktop n's resolution: 1920 x 1080 unless the headset reshaped it (saved per desktop).
     - Parameter n: desktop number.
     - Returns: width and height in pixels.
     */
    func desktopSize(_ n: Int) -> (width: Int, height: Int) {
        if let saved = UserDefaults.standard.array(forKey: "desktopSize\(n)") as? [Int], saved.count == 2 {
            return (saved[0], saved[1])
        }
        return (1920, 1080)
    }

    /**
     Headset: desktop n was reshaped to a new width:height ratio. Picks a resolution with about
     as many pixels as 1920 x 1080 in that shape, applies it to the virtual display, and restarts
     only the desktop's stream (the display, and the windows on it, stay).
     - Parameter n: desktop number.
     - Parameter aspect: width / height.
     */
    func reshapeDesktop(_ n: Int, aspect: Double) {
        guard let display = extraVirtualDisplays[n], aspect > 0.2, aspect < 5 else { return }
        let pixels = 1920.0 * 1080.0
        var height = (pixels / aspect).squareRoot()
        var width = height * aspect
        let scale = min(1, 3840 / max(width, height))
        width *= scale; height *= scale
        // Even sizes, multiples of 8: what the H.264 encoder and decoder handle best.
        let w = max(480, Int(width / 8) * 8), h = max(480, Int(height / 8) * 8)
        guard display.setResolution(width: w, height: h) else {
            StreamLog.write("desktop \(n + 1): macOS refused \(w) x \(h)")
            return
        }
        UserDefaults.standard.set([w, h], forKey: "desktopSize\(n)")
        StreamLog.write("desktop \(n + 1): reshaped to \(w) x \(h)")
        extraEngines[n]?.stop(); extraEngines[n] = nil
        extraServers[n]?.stop(); extraServers[n] = nil
        Task { @MainActor in
            try? await Task.sleep(nanoseconds: 1_000_000_000)
            guard self.extraVirtualDisplays[n] === display,
                  let content = try? await SCShareableContent.current,
                  let scDisplay = content.displays.first(where: { $0.displayID == display.displayID }) else { return }
            self.beginExtraStream(n, filter: SCContentFilter(display: scDisplay, excludingWindows: []), size: display.bounds.size,
                                  frame: display.bounds, windowID: nil, processID: nil, title: nil,
                                  label: "Quest Desktop \(n + 1) (virtual display)")
        }
    }

    /**
     Stops extra screen n: capture, server, its virtual display, and its hand-control target.
     - Parameter n: 1 = second screen, 2 = third.
     */
    func stopExtraScreen(_ n: Int) {
        extraEngines[n]?.stop(); extraEngines[n] = nil
        extraServers[n]?.stop(); extraServers[n] = nil
        extraVirtualDisplays[n] = nil
        inputServer?.extraScreens[n] = nil
    }

    /** Sends "toggle_menu" so the headset opens (or closes) its menu panel in front of the user. */
    @objc func toggleHeadsetMenu() {
        guard let inputServer, inputServer.sendToHeadsets("{\"type\":\"toggle_menu\"}") > 0 else {
            hintLabel.stringValue = "No headset on hand control yet. Press Start, open the headset app, then try again."
            return
        }
    }

    /** Called when the forward slider moves: remembers the value and turns the 360 views live. */
    @objc func forwardChanged() {
        UserDefaults.standard.set(forwardSlider.doubleValue, forKey: AppDelegate.forwardDefaultsKey)
        forwardLabel.stringValue = forwardText()
        externalCamera?.setForwardDegrees(forwardSlider.doubleValue)
    }

    /**
     - Returns: the slider value as text, e.g. "-146° (left of the lens)".
     */
    func forwardText() -> String {
        let value = Int(forwardSlider.doubleValue.rounded())
        return "\(value)°" + (value < 0 ? " (left of the lens)" : value > 0 ? " (right of the lens)" : "")
    }

    /**
     Starts extra desktop n: an empty 1920 x 1080 virtual display, streamed on port 9948 + n.
     - Parameter n: 1, 2, ... up to maxExtraDesktops.
     */
    func startExtraScreen(_ n: Int) {
        let size = desktopSize(n)
        guard let display = VirtualDisplay(name: "Quest Desktop \(n + 1)", width: size.width, height: size.height, serial: UInt32(n + 1)) else {
            StreamLog.write("desktop \(n + 1): macOS refused to create the virtual display")
            return
        }
        extraVirtualDisplays[n] = display
        Task { @MainActor in
            // Give macOS a moment to set the display up before capturing it.
            try? await Task.sleep(nanoseconds: 1_000_000_000)
            guard self.extraVirtualDisplays[n] === display,
                  let content = try? await SCShareableContent.current,
                  let scDisplay = content.displays.first(where: { $0.displayID == display.displayID }) else {
                StreamLog.write("desktop \(n + 1): virtual display not visible to capture")
                return
            }
            self.beginExtraStream(n, filter: SCContentFilter(display: scDisplay, excludingWindows: []), size: display.bounds.size,
                                  frame: display.bounds, windowID: nil, processID: nil, title: nil,
                                  label: "Quest Desktop \(n + 1) (virtual display)")
        }
    }

    /**
     Starts extra desktop n's capture and stream (port 9948 + n) and tells hand control what the
     picture shows. Same steps as the first screen: shape-matched size, key frame on connect
     and when a headset lags.
     - Parameter n: 1 = second screen (port 9949), 2 = third (port 9950).
     - Parameter filter: what to capture.
     - Parameter size: its size (for the picture shape).
     - Parameter frame: where it is on the Mac's desktop (for hand control).
     - Parameter windowID: the window, when a single window is captured (hand control raises it).
     - Parameter processID: its app.
     - Parameter title: its title.
     - Parameter label: for the log.
     */
    func beginExtraStream(_ n: Int, filter: SCContentFilter, size: CGSize, frame: CGRect, windowID: CGWindowID?,
                           processID: pid_t?, title: String?, label: String) {
        inputServer?.extraScreens[n] = InputServer.ScreenTarget(frame: frame, windowID: windowID, processID: processID, title: title)
        let settings = matchingShape(selectedSettings(), sourceWidth: Double(size.width), sourceHeight: Double(size.height))
        let server = StreamServer()
        do {
            try server.start(port: AppDelegate.extraPort(n), greeting: settings.jsonLine(), bitrateBps: settings.bitrateBps)
        } catch {
            hintLabel.stringValue = "Screen \(n + 1) could not start: \(error)"
            StreamLog.write("screen \(n + 1): could not start: \(error)")
            return
        }
        let engine = CaptureEngine(settings: settings)
        engine.onCodec = { record in server.setCodec(makeMessage(kind: .codecConfig, payload: record)) }
        engine.onFrame = { data, micros, isKeyFrame in
            server.broadcast(makeVideoMessage(timestampMicros: micros, accessUnit: data), isKeyFrame: isKeyFrame)
        }
        server.onNeedKeyFrame = { [weak engine] in engine?.requestKeyFrame() }
        server.onClientsChanged = { [weak engine] count in if count > 0 { engine?.requestKeyFrame() } }
        engine.onError = { [weak self] message in
            DispatchQueue.main.async { self?.hintLabel.stringValue = "Screen \(n + 1) stopped: \(message)" }
        }
        extraServers[n] = server
        extraEngines[n] = engine
        engine.start(filter: filter) { [weak self] error in
            if let error {
                DispatchQueue.main.async { self?.hintLabel.stringValue = "Screen \(n + 1) could not start: \(error.localizedDescription)" }
            }
        }
        StreamLog.write("screen \(n + 1): \(label), \(settings.width) x \(settings.height)")
    }

    /** Refreshes the status line once a second while streaming. */
    func startStatusTimer() {
        statusTimer?.invalidate()
        statusTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            guard let self, let server = self.server else { return }
            let frames = server.framesSent
            let now = Date()
            let seconds = now.timeIntervalSince(self.lastTick)
            let rate = seconds > 0 ? Double(frames - self.lastFrames) / seconds : 0
            self.lastFrames = frames
            self.lastTick = now
            self.statusLabel.stringValue = statusText(clients: server.clientCount, frames: frames, fps: rate)
            // Displays can move (one added or removed): keep clicks on the right place.
            self.refreshDesktopFrames()
            self.logStreamStatistics(server: server)
            // Hand control diagnostics: are events arriving, and may they move the mouse?
            if let input = self.inputServer {
                self.hintLabel.stringValue = "Hand control: \(input.eventsReceived) events received · Accessibility "
                    + (input.accessibilityAllowed ? "allowed" : "NOT allowed: System Settings › Privacy & Security › Accessibility › Quest Screens on, then Stop/Start")
            }
        }
    }

    /**
     Every 5 seconds, writes captured / sent / skipped frame rates to the stream log.
     - Parameter server: the running screen stream server.
     */
    func logStreamStatistics(server: StreamServer) {
        let now = Date()
        let seconds = now.timeIntervalSince(logTime)
        guard seconds >= 5, let engine else { return }
        let captured = engine.stats.captured, sent = server.framesSent, skipped = server.framesSkipped
        StreamLog.write(String(format: "captured %.1f fps  sent %.1f fps  skipped %llu  headsets %d  bitrate %d Mbit/s  hand events %d  accessibility %@",
                               Double(captured - logCaptured) / seconds, Double(sent - logSent) / seconds,
                               skipped - logSkipped, server.clientCount, selectedSettings().bitrateBps / 1_000_000,
                               inputServer?.eventsReceived ?? 0, (inputServer?.accessibilityAllowed ?? false) ? "allowed" : "NOT allowed"))
        logCaptured = captured
        logSent = sent
        logSkipped = skipped
        logTime = now
    }

    /** Fills the window with believable content for --snapshot, without touching the screen. */
    func showSampleContent() {
        targets = [
            CaptureTarget(label: "Display 1 (1728 × 1117)", display: nil, window: nil),
            CaptureTarget(label: "Xcode — QuestScreens", display: nil, window: nil),
        ]
        targetPopUp.removeAllItems()
        targetPopUp.addItems(withTitles: targets.map { $0.label })
        statusLabel.stringValue = "1 headset connected · 1240 frames sent · 60 fps"
    }

    /**
     Draws the window's content into a PNG file, so the look can be checked without a screenshot.
     - Parameter path: where to write the PNG.
     - Returns: true when the file was written.
     */
    func writeSnapshot(to path: String) -> Bool {
        guard let view = window.contentView else { return false }
        view.layoutSubtreeIfNeeded()
        guard let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return false }
        view.cacheDisplay(in: view.bounds, to: rep)
        guard let png = rep.representation(using: .png, properties: [:]) else { return false }
        printLayout(of: view)
        return (try? png.write(to: URL(fileURLWithPath: path))) != nil
    }

    /**
     Prints where every control sits, so layout questions can be answered with numbers.
     - Parameter root: the window's content view.
     */
    func printLayout(of root: NSView) {
        func walk(_ view: NSView) {
            if view is NSControl || view is NSTextView {
                let frame = view.convert(view.bounds, to: root)
                let text = (view as? NSControl)?.stringValue ?? ""
                let top = root.isFlipped ? frame.minY : root.bounds.height - frame.maxY
                print("layout: \(type(of: view)) \"\(text.prefix(30))\" x=\(Int(frame.minX)) y=\(Int(top)) w=\(Int(frame.width)) h=\(Int(frame.height))")
            }
            view.subviews.forEach(walk)
        }
        print("layout: window content \(Int(root.bounds.width))x\(Int(root.bounds.height))")
        walk(root)
    }

    /**
     Checks the rules and the controls without a screen or a headset.
     - Returns: true when every check passed.
     */
    func selfTest() -> Bool {
        var ok = true
        func check(_ name: String, _ got: String, _ expected: String) {
            let pass = got == expected
            print("\(pass ? "ok  " : "FAIL") \(name): \(got)")
            ok = ok && pass
        }
        check("status line", statusText(clients: 0, frames: 0, fps: 0), "No headset connected · 0 frames sent · no frames yet")
        check("status line with a client", statusText(clients: 1, frames: 60, fps: 60), "1 headset connected · 60 frames sent · 60 fps")

        showSampleContent()
        check("sample target", targets.first?.label ?? "", "Display 1 (1728 × 1117)")
        check("start without a target", {
            targetPopUp.selectItem(at: -1)
            start()
            return statusLabel.stringValue
        }(), "Pick what to share first (press Refresh if the list is empty).")

        let settings = selectedSettings()
        check("default size", "\(settings.width) × \(settings.height)", "1920 × 1080")
        print(ok ? "PASS" : "FAIL")
        return ok
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.regular)
app.run()
