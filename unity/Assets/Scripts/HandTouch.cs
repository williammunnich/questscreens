// -----------------------------------------------------------------------------
// HandTouch.cs
//
// What this file is for:
//   Uses the Mac screen like a touchscreen. When an index fingertip comes close
//   to the floating screen (within hoverMetres in front of it), the Mac pointer
//   jumps under the fingertip; pushing the fingertip onto the screen presses the
//   mouse button, pulling it back releases it. So:
//     tap                         click (tap twice quickly = double click)
//     touch, slide, lift          drag (select text, move windows)
//     index + middle fingertips   scroll: touch with both and slide up/down/left/right
//   Far from the screen, the laser pointer (HandPointer.cs, pinch to click) is used
//   instead; while a finger is near the screen, HandTouch.Active tells
//   HandPointer to stay quiet.
//
//   Fingertip positions come from XR Hands joint tracking (index and middle tips).
//   Messages go to the Mac over HandPointer's connection (same QSI1 lines).
//
// Why a press needs the finger to go slightly "into" the screen and a release
// needs it to come back out further (pressDepth / releaseDepth): a gap between the
// two stops tracking jitter from producing many tiny clicks.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.XR.Hands;

/// <summary>
/// Fingertip touch on the Mac screen. Runs before HandPointer (order -5) so Active is current.
/// </summary>
[DefaultExecutionOrder(-5)]
public class HandTouch : MonoBehaviour
{
    /// <summary>True this frame when a fingertip is close to the screen (touch mode).</summary>
    public static bool Active => _activeFrame == Time.frameCount;

    /// <summary>Frame in which touch mode was last on.</summary>
    private static int _activeFrame = -1;

    /// <summary>The screen to touch.</summary>
    public ScreenStreamer screen;

    /// <summary>Further screens (multi-screen): touch works on whichever screen the fingertip is at.</summary>
    public ScreenStreamer[] extraScreens = new ScreenStreamer[0];

    /// <summary>The screen being touched (0 = screen, 1.. = extraScreens).</summary>
    private int _touchScreen;

    /// <summary>Where messages are sent (its connection to the Mac).</summary>
    public HandPointer pointer;

    /// <summary>Fingertip distance in front of the screen that counts as "near" (pointer follows).</summary>
    public float hoverMetres = 0.06f;

    /// <summary>Fingertip distance at which the button is pressed (negative = behind the surface).</summary>
    public float pressDepth = 0.005f;

    /// <summary>Fingertip distance at which the button is released again.</summary>
    public float releaseDepth = 0.015f;

    /// <summary>Pixels scrolled per metre the two fingertips slide.</summary>
    public float scrollPixelsPerMetre = 3000f;

    /// <summary>The hand subsystem, found on first use.</summary>
    private XRHandSubsystem _hands;

    /// <summary>True while the button is held by a touching fingertip.</summary>
    private bool _pressed;

    /// <summary>True while two fingertips are scrolling, and where they were last.</summary>
    private bool _scrolling;
    private Vector3 _scrollAnchor;

    /// <summary>The last picture position sent, to skip tiny changes.</summary>
    private Vector2 _lastSent = new Vector2(-1f, -1f);

    /// <summary>Checks both hands each frame and sends touch input for the nearest fingertip.</summary>
    private void Update()
    {
        Transform surface = screen != null ? screen.ScreenTransform : null;
        if (surface == null || pointer == null || !FindHands())
        {
            Release();
            return;
        }

        // Pick the hand whose index fingertip is near the screen (right wins a tie).
        bool found = false;
        Vector2 uv = default;
        float depth = 0f;
        Vector3 indexLocal = default, middleLocal = default;
        bool middleNear = false;
        foreach (XRHand hand in new[] { _hands.rightHand, _hands.leftHand })
        {
            if (!hand.isTracked || !hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out Pose index))
                continue;
            // The screen this fingertip is at (kept while pressed).
            ScreenStreamer near = null;
            for (int s = 0; s <= extraScreens.Length && near == null; s++)
            {
                if (_pressed && s != _touchScreen) continue;
                ScreenStreamer candidate = s == 0 ? screen : extraScreens[s - 1];
                if (candidate == null || candidate.ScreenTransform == null || !candidate.Live) continue;
                if (TryNear(candidate, index.position, out uv, out depth, out indexLocal)) { near = candidate; _touchScreen = s; }
            }
            if (near == null)
                continue;
            found = true;
            middleNear = hand.GetJoint(XRHandJointID.MiddleTip).TryGetPose(out Pose middle)
                && TryNear(near, middle.position, out _, out float middleDepth, out middleLocal)
                && middleDepth < releaseDepth;
            break;
        }

        if (!found)
        {
            Release();
            return;
        }
        _activeFrame = Time.frameCount;

        // Two fingertips on the screen: scroll, no button.
        if (middleNear && depth < releaseDepth)
        {
            if (_pressed) { pointer.Send("{\"type\":\"up\"}"); _pressed = false; }
            Vector3 middleOfFingers = (indexLocal + middleLocal) * 0.5f;
            if (!_scrolling)
            {
                _scrolling = true;
                _scrollAnchor = middleOfFingers;
            }
            else
            {
                Vector3 delta = middleOfFingers - _scrollAnchor;
                float dy = delta.y * scrollPixelsPerMetre;
                float dx = -delta.x * scrollPixelsPerMetre;
                if (Mathf.Abs(dy) >= 1f || Mathf.Abs(dx) >= 1f)
                {
                    pointer.Send(string.Format(CultureInfo.InvariantCulture,
                        "{{\"type\":\"scroll\",\"dx\":{0:F0},\"dy\":{1:F0}}}", dx, dy));
                    _scrollAnchor = middleOfFingers;
                }
            }
            return;
        }
        _scrolling = false;

        // One fingertip: the pointer follows it, and pushing in presses the button.
        if ((uv - _lastSent).sqrMagnitude > 0.0002f * 0.0002f)
        {
            pointer.Send(string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"move\",\"x\":{0:F5},\"y\":{1:F5},\"screen\":{2}}}", uv.x, uv.y, _touchScreen));
            _lastSent = uv;
        }
        if (!_pressed && depth <= pressDepth)
        {
            _pressed = true;
            pointer.Send("{\"type\":\"down\"}");
            QSLog.Action("touch press at screen " + uv.ToString("F2"));
        }
        else if (_pressed && depth >= releaseDepth)
        {
            _pressed = false;
            pointer.Send("{\"type\":\"up\"}");
        }
    }

    /// <summary>
    /// Checks whether a fingertip is close in front of (or just behind) the screen and over it.
    /// </summary>
    /// <param name="target">The screen.</param>
    /// <param name="tip">Fingertip, world space.</param>
    /// <param name="uv">Position on the picture, 0..1 from the top-left.</param>
    /// <param name="depth">Distance in front of the surface (negative = pushed through it).</param>
    /// <param name="local">Fingertip in the screen's local axes.</param>
    /// <returns>True when the fingertip is over the picture and within hoverMetres.</returns>
    private bool TryNear(ScreenStreamer target, Vector3 tip, out Vector2 uv, out float depth, out Vector3 local)
    {
        Transform surface = target.ScreenTransform;
        local = surface.InverseTransformPoint(tip);
        // The screen's forward axis points away from the viewer, so "in front" is -z.
        depth = -local.z;
        Vector2 size = target.ScreenSize;
        uv = new Vector2(local.x / size.x + 0.5f, 0.5f - local.y / size.y);
        bool over = uv.x >= 0f && uv.x <= 1f && uv.y >= 0f && uv.y <= 1f;
        // Up to 4 cm "through" the screen still counts, so a firm press is not lost.
        return over && depth <= hoverMetres && depth >= -0.04f;
    }

    /// <summary>Releases the button when touch is switched off (menu).</summary>
    private void OnDisable() => Release();

    /// <summary>Leaves touch mode, releasing the button if it is held.</summary>
    private void Release()
    {
        if (_pressed && pointer != null)
            pointer.Send("{\"type\":\"up\"}");
        _pressed = false;
        _scrolling = false;
    }

    /// <summary>
    /// Finds the running hand subsystem.
    /// </summary>
    /// <returns>True when one is running.</returns>
    private bool FindHands()
    {
        if (_hands != null && _hands.running)
            return true;
        var list = new List<XRHandSubsystem>();
        SubsystemManager.GetSubsystems(list);
        _hands = list.Find(subsystem => subsystem.running);
        return _hands != null;
    }
}
