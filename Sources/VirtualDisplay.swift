/**
 * @file VirtualDisplay.swift
 * Creates an extra display that exists only in the headset (a macOS virtual display, via the
 * private classes declared in CGVirtualDisplay.h) and moves a window onto it.
 *
 * Why (2026-11-27): a shared window that is covered by other windows or sits on another desktop
 * is not drawn by its app (Chrome stops painting hidden windows), so the headset showed it
 * black "unless I'm on it". On its own virtual display nothing covers it, it keeps being drawn,
 * and the mouse can move onto it like onto a real monitor.
 *
 * The display lives as long as the VirtualDisplay object; when Quest Screens stops or quits it
 * disappears and macOS moves its windows back to the main display.
 * Moving the window uses Accessibility (the "Device Control" permission Quest Screens has).
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import AppKit
import CoreGraphics
import ApplicationServices

/** One virtual display. */
final class VirtualDisplay {
    /** The private display object; the display exists while this is kept. */
    private let display: CGVirtualDisplay
    /** The display's id, for capturing it and finding its place on the desktop. */
    var displayID: CGDirectDisplayID { display.displayID }
    /** Where it sits in the global desktop (points, top-left origin). */
    var bounds: CGRect { CGDisplayBounds(display.displayID) }

    /**
     Creates the display.
     - Parameter name: shown in System Settings › Displays.
     - Parameter width: width in pixels (= points; not Retina, so text stays the size it is now).
     - Parameter height: height in pixels.
     - Parameter serial: a number unique to this display; macOS refuses a second display with
       the same vendor/product/serial (the third screen failed that way, 2026-11-27).
     - Returns: nil when macOS refuses (for example if the private API changed).
     */
    init?(name: String, width: Int, height: Int, serial: UInt32) {
        let descriptor = CGVirtualDisplayDescriptor()
        descriptor.queue = DispatchQueue.main
        descriptor.name = name
        // Room for any shape up to 3840 on a side, so setResolution can reshape it later.
        descriptor.maxPixelsWide = 3840
        descriptor.maxPixelsHigh = 3840
        // About a 24" monitor; only used by macOS for its default scaling.
        descriptor.sizeInMillimeters = CGSize(width: 530, height: 300)
        descriptor.vendorID = 0x5153   // "QS"
        descriptor.productID = 0x0002
        descriptor.serialNum = serial
        guard let display = CGVirtualDisplay(descriptor: descriptor) else { return nil }
        let settings = CGVirtualDisplaySettings()
        settings.hiDPI = 0
        settings.modes = [CGVirtualDisplayMode(width: UInt32(width), height: UInt32(height), refreshRate: 60)]
        guard display.displayID != 0, display.apply(settings) else { return nil }
        self.display = display
    }

    /**
     Changes the display's resolution (the headset's width/height handles reshape a desktop,
     2026-11-27). Windows on it stay; macOS moves them to fit.
     - Parameter width: new width in pixels (at most 3840).
     - Parameter height: new height in pixels (at most 3840).
     - Returns: true when macOS accepted it.
     */
    @discardableResult
    func setResolution(width: Int, height: Int) -> Bool {
        let settings = CGVirtualDisplaySettings()
        settings.hiDPI = 0
        settings.modes = [CGVirtualDisplayMode(width: UInt32(width), height: UInt32(height), refreshRate: 60)]
        return display.apply(settings)
    }

    /**
     Moves a window onto this display and makes it fill it (Accessibility).
     - Parameter processID: the window's app.
     - Parameter title: the window's title (used to find it among the app's windows).
     - Returns: true when the window was found and moved.
     */
    @discardableResult
    func adopt(processID: pid_t, title: String?) -> Bool {
        let app = AXUIElementCreateApplication(processID)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(app, kAXWindowsAttribute as CFString, &value) == .success,
              let windows = value as? [AXUIElement] else { return false }
        let window = windows.first { candidate in
            var windowTitle: CFTypeRef?
            AXUIElementCopyAttributeValue(candidate, kAXTitleAttribute as CFString, &windowTitle)
            return (windowTitle as? String) == title
        } ?? windows.first
        guard let window else { return false }
        // A window in macOS full screen (its own Space) cannot be moved: take it out of full
        // screen first; the caller tries again after the animation (Meet was full screen, 2026-11-27).
        var fullScreen: CFTypeRef?
        if AXUIElementCopyAttributeValue(window, "AXFullScreen" as CFString, &fullScreen) == .success,
           (fullScreen as? Bool) == true {
            AXUIElementSetAttributeValue(window, "AXFullScreen" as CFString, kCFBooleanFalse)
            return false
        }
        var origin = bounds.origin
        var size = bounds.size
        if let position = AXValueCreate(.cgPoint, &origin) {
            AXUIElementSetAttributeValue(window, kAXPositionAttribute as CFString, position)
        }
        if let extent = AXValueCreate(.cgSize, &size) {
            AXUIElementSetAttributeValue(window, kAXSizeAttribute as CFString, extent)
        }
        // Some windows keep their own size (iPhone Mirroring): centre those on the display.
        var actual: CFTypeRef?
        var current = CGSize.zero
        if AXUIElementCopyAttributeValue(window, kAXSizeAttribute as CFString, &actual) == .success,
           let value = actual, CFGetTypeID(value) == AXValueGetTypeID(),
           AXValueGetValue(value as! AXValue, .cgSize, &current),
           current.width < bounds.width - 10 || current.height < bounds.height - 10 {
            var centred = CGPoint(x: bounds.midX - current.width / 2, y: bounds.midY - current.height / 2)
            if let position = AXValueCreate(.cgPoint, &centred) {
                AXUIElementSetAttributeValue(window, kAXPositionAttribute as CFString, position)
            }
        }
        return true
    }
}
