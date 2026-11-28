/**
 * @file KeyWatcher.swift
 * Watches the real keyboard and trackpad so the headset's virtual Magic Keyboard can light up
 * the key being pressed (KeyboardProp.cs). It only listens; it never changes or blocks input.
 *
 * Every key press and release is sent to the headset over the hand-control connection
 * (InputServer.sendToHeadsets) as {"type":"key","code":<macOS key code>,"down":true|false}.
 * Modifier keys (shift, control, option, command, fn, caps lock) arrive as "flags changed"
 * events, so whether they went down or up is read from the modifier flags. A real trackpad
 * click is sent as {"type":"click","down":true|false}; clicks that Quest Screens itself makes
 * for hand control are skipped (they carry this app's process id).
 *
 * Permission: listening to keys needs Input Monitoring (System Settings, Privacy & Security,
 * Input Monitoring, Quest Screens on). start() asks for it and returns false until it is granted.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import CoreGraphics

/** Listens to key and click events and reports them as JSON lines. */
final class KeyWatcher {
    /** Where each JSON line goes (main.swift connects it to InputServer.sendToHeadsets). */
    var onEvent: ((String) -> Void)?

    /** The event tap and its run loop source; nil while stopped. */
    private var tap: CFMachPort?
    private var source: CFRunLoopSource?

    /** Which modifier flag belongs to which modifier key code (for "flags changed" events). */
    private static let modifierFlags: [Int64: CGEventFlags] = [
        56: .maskShift, 60: .maskShift,
        59: .maskControl, 62: .maskControl,
        58: .maskAlternate, 61: .maskAlternate,
        55: .maskCommand, 54: .maskCommand,
        63: .maskSecondaryFn,
        57: .maskAlphaShift,
    ]

    /**
     Starts listening. Asks macOS for Input Monitoring the first time.
     - Returns: true when listening; false when the permission is still missing.
     */
    @discardableResult
    func start() -> Bool {
        guard tap == nil else { return true }
        if !CGPreflightListenEventAccess() {
            _ = CGRequestListenEventAccess()
            return false
        }
        let mask: CGEventMask = (1 << CGEventType.keyDown.rawValue) | (1 << CGEventType.keyUp.rawValue)
            | (1 << CGEventType.flagsChanged.rawValue)
            | (1 << CGEventType.leftMouseDown.rawValue) | (1 << CGEventType.leftMouseUp.rawValue)
        let me = Unmanaged.passUnretained(self).toOpaque()
        guard let created = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .tailAppendEventTap,
                                              options: .listenOnly, eventsOfInterest: mask,
                                              callback: { _, type, event, context in
            if let context {
                Unmanaged<KeyWatcher>.fromOpaque(context).takeUnretainedValue().handle(type, event)
            }
            return Unmanaged.passUnretained(event)
        }, userInfo: me) else { return false }
        tap = created
        source = CFMachPortCreateRunLoopSource(nil, created, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: created, enable: true)
        return true
    }

    /** Stops listening. Safe to call when not running. */
    func stop() {
        if let tap { CGEvent.tapEnable(tap: tap, enable: false) }
        if let source { CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes) }
        tap = nil
        source = nil
    }

    /**
     Turns one event into a JSON line.
     - Parameter type: the event type.
     - Parameter event: the event.
     */
    private func handle(_ type: CGEventType, _ event: CGEvent) {
        switch type {
        case .tapDisabledByTimeout, .tapDisabledByUserInput:
            // macOS switches a slow tap off; switch it straight back on.
            if let tap { CGEvent.tapEnable(tap: tap, enable: true) }
        case .keyDown, .keyUp:
            // Held keys repeat; only the first press matters for the light.
            if event.getIntegerValueField(.keyboardEventAutorepeat) != 0 { return }
            let code = event.getIntegerValueField(.keyboardEventKeycode)
            onEvent?("{\"type\":\"key\",\"code\":\(code),\"down\":\(type == .keyDown)}")
        case .flagsChanged:
            let code = event.getIntegerValueField(.keyboardEventKeycode)
            guard let flag = KeyWatcher.modifierFlags[code] else { return }
            onEvent?("{\"type\":\"key\",\"code\":\(code),\"down\":\(event.flags.contains(flag))}")
        case .leftMouseDown, .leftMouseUp:
            // Skip clicks Quest Screens posted itself (hand control).
            if event.getIntegerValueField(.eventSourceUnixProcessID) == Int64(getpid()) { return }
            onEvent?("{\"type\":\"click\",\"down\":\(type == .leftMouseDown)}")
        default:
            break
        }
    }
}
