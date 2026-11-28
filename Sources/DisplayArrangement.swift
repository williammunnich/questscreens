/**
 * @file DisplayArrangement.swift
 * Works out where macOS should put the extra desktops (virtual displays) so their arrangement
 * matches how the screens are placed in the headset (user request, 2026-11-27: "if I moved one above
 * another ... the mouse would pass through relative to the geometry"). The result is applied
 * like System Settings > Displays > Arrange (main.swift, applyArrangement).
 *
 * Input: the main display's rectangle in points, its size in the headset in metres, and for
 * each extra desktop its centre (metres, main screen's plane, x right / y up from the main
 * screen's centre) and its size in points.
 * Rule: positions are scaled by the main screen's points per metre; then each display is
 * pushed so it touches the nearest already placed display along its main direction (macOS
 * wants displays to touch, not overlap), sliding sideways only as needed to share an edge.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import CoreGraphics

/** One extra desktop to place. */
struct ArrangementItem {
    /** Desktop number. */
    var number: Int
    /** Centre in metres, main screen's plane (x right, y up, from the main screen's centre). */
    var centreMetres: CGPoint
    /** The display's size in points. */
    var sizePoints: CGSize
}

/**
 Computes display origins (points, top-left origin, y down) for the extra desktops.
 - Parameter main: the main display's rectangle (points).
 - Parameter mainWidthMetres: the main screen's width in the headset.
 - Parameter items: the extra desktops.
 - Returns: desktop number -> origin.
 */
func arrangeDisplays(main: CGRect, mainWidthMetres: Double, items: [ArrangementItem]) -> [Int: CGPoint] {
    guard mainWidthMetres > 0.05 else { return [:] }
    let pointsPerMetre = Double(main.width) / mainWidthMetres
    var placed: [CGRect] = [main]
    var result: [Int: CGPoint] = [:]
    // Nearest to the main screen first, so farther ones line up against nearer ones.
    let ordered = items.sorted { hypot($0.centreMetres.x, $0.centreMetres.y) < hypot($1.centreMetres.x, $1.centreMetres.y) }
    for item in ordered {
        let centre = CGPoint(x: main.midX + item.centreMetres.x * pointsPerMetre,
                             y: main.midY - item.centreMetres.y * pointsPerMetre)
        var rect = CGRect(x: centre.x - item.sizePoints.width / 2, y: centre.y - item.sizePoints.height / 2,
                          width: item.sizePoints.width, height: item.sizePoints.height)
        // The nearest placed display, and the side of it this one is on.
        let anchor = placed.min { hypot($0.midX - centre.x, $0.midY - centre.y) < hypot($1.midX - centre.x, $1.midY - centre.y) }!
        let dx = (centre.x - anchor.midX) / max(anchor.width, 1), dy = (centre.y - anchor.midY) / max(anchor.height, 1)
        if abs(dx) >= abs(dy) {
            rect.origin.x = dx >= 0 ? anchor.maxX : anchor.minX - rect.width
            // Share at least a quarter of the edge so the mouse can cross.
            let overlap = min(rect.height, anchor.height) * 0.25
            rect.origin.y = min(max(rect.origin.y, anchor.minY - rect.height + overlap), anchor.maxY - overlap)
        } else {
            rect.origin.y = dy >= 0 ? anchor.maxY : anchor.minY - rect.height
            let overlap = min(rect.width, anchor.width) * 0.25
            rect.origin.x = min(max(rect.origin.x, anchor.minX - rect.width + overlap), anchor.maxX - overlap)
        }
        // Still overlapping another display: keep stepping away from the anchor.
        var guardSteps = 0
        while placed.contains(where: { $0.intersects(rect.insetBy(dx: 1, dy: 1)) }) && guardSteps < 50 {
            if abs(dx) >= abs(dy) { rect.origin.x += dx >= 0 ? 40 : -40 } else { rect.origin.y += dy >= 0 ? 40 : -40 }
            guardSteps += 1
        }
        rect.origin = CGPoint(x: rect.origin.x.rounded(), y: rect.origin.y.rounded())
        placed.append(rect)
        result[item.number] = rect.origin
    }
    return result
}
