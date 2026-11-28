// -----------------------------------------------------------------------------
// HandPointer.cs
//
// What this file is for:
//   Hand control of the Mac. It uses the hand's pointing ray from HandInput.cs
//   (built from the hand joints, like the Quest's own system pointer) to tell
//   whether the hand is aimed at the Mac screen. Since 2026-11-27 pointing does
//   NOT move the Mac pointer: a pinch clicks wherever the pointer already is
//   (the Mac app clicks at the current pointer position), and the real trackpad
//   moves it. Moving the pointer by touch is HandTouch.cs.
//   finds where that ray hits the floating Mac screen, and sends the spot to the
//   Mac app, which moves the real mouse there (Sources/InputServer.swift).
//
//   Gestures (while the hand points at the screen):
//     index finger + thumb pinch the pointer jumps to the laser dot and clicks there;
//                                hold and move = drag
//     middle finger + thumb pinch, then move the hand up/down/left/right   scroll
//
//   The Mac pointer is drawn into the video, so the pointer you see on the
//   screen is the real one.
//
// Network: TCP to the Mac's port 9946 (over USB: adb reverse tcp:9946 tcp:9946,
// done by build-quest.sh), one JSON object per line ("QSI1", documented in
// Sources/InputLogic.swift). A background thread does the sending, so a slow or
// missing Mac never stalls rendering; it reconnects by itself.
//
// Why the pointer is smoothed and briefly frozen around a pinch: closing the
// fingers moves the aim ray a little, which would turn every click into a tiny
// drag. Holding the pointer still for a moment after the pinch starts (and
// smoothing hand tremor) makes clicks land where you aimed.
//
// The same connection brings commands back from the Mac (JSON lines, e.g.
// {"type":"calibrate_keyboard"} from the Mac window's "Calibrate keyboard"
// button). They are put in HandPointer.Commands for other scripts
// (KeyboardProp.cs) to read on the main thread.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.XR.Hands;

/// <summary>
/// Reads the Quest hand aim rays every frame and sends pointer, click and scroll
/// messages for the screen it is given.
/// </summary>
public class HandPointer : MonoBehaviour
{
    /// <summary>
    /// Each JSON line received from the Mac, oldest first (for example
    /// {"type":"key","code":0,"down":true} or {"type":"calibrate_keyboard"}). Filled by the
    /// network thread, emptied on the main thread by KeyboardProp.
    /// </summary>
    public static readonly ConcurrentQueue<string> Commands = new ConcurrentQueue<string>();

    /// <summary>The Mac screen to aim at (its ScreenTransform and ScreenSize are used).</summary>
    public ScreenStreamer screen;

    /// <summary>
    /// Further screens (multi-screen, 2026-11-27): index 1 = the second floating screen. The
    /// laser works on whichever screen it hits first; messages say which ("screen" field).
    /// </summary>
    public ScreenStreamer[] extraScreens = new ScreenStreamer[0];

    /// <summary>The screen the hand is on (0 = screen, 1.. = extraScreens), kept during a drag.</summary>
    private int _activeScreen;

    /// <summary>The keyboard: while a hand rests on it (typing), the laser does not move the mouse.</summary>
    public KeyboardProp keyboard;

    /// <summary>Mac address. 127.0.0.1 over USB (with adb reverse).</summary>
    public string macHost = "127.0.0.1";

    /// <summary>Mac input port; must match ExtraPorts.input in the Mac app.</summary>
    public int macPort = 9946;

    /// <summary>Menu switch: when false, pinches never click or scroll the Mac.</summary>
    public bool pinchClickEnabled = true;

    /// <summary>Pixels of scrolling per metre of hand movement while middle-pinching.</summary>
    public float scrollPixelsPerMetre = 4000f;

    /// <summary>How long the pointer stays still after a pinch starts or ends, in seconds.</summary>
    public float pinchFreezeSeconds = 0.15f;

    /// <summary>How much of each new position is used per frame (0..1); lower is smoother but slower.</summary>
    [Range(0.05f, 1f)]
    public float smoothing = 0.5f;

    /// <summary>Messages waiting for the network thread.</summary>
    private readonly ConcurrentQueue<string> _outbox = new ConcurrentQueue<string>();

    /// <summary>Wakes the network thread when a message is queued.</summary>
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);

    /// <summary>The network thread.</summary>
    private Thread _thread;

    /// <summary>Cleared in OnDestroy to end the network thread.</summary>
    private volatile bool _running;

    /// <summary>True while the index pinch (left button) is held.</summary>
    private bool _buttonDown;

    /// <summary>True while the middle pinch (scroll) is held.</summary>
    private bool _scrolling;

    /// <summary>Hand position when scrolling last sent, in the screen's local axes.</summary>
    private Vector3 _scrollAnchor;

    /// <summary>Smoothed pointer position on the picture (0..1).</summary>
    private Vector2 _smoothed;

    /// <summary>True once _smoothed holds a real position.</summary>
    private bool _haveSmoothed;

    /// <summary>The last position sent, to skip sending tiny changes.</summary>
    private Vector2 _lastSent = new Vector2(-1f, -1f);

    /// <summary>Until this time the pointer does not move (see the file header).</summary>
    private float _freezeUntil;

    /// <summary>Starts the network thread.</summary>
    /// <summary>The one HandPointer (on the main screen), for scripts that send to the Mac.</summary>
    public static HandPointer Instance { get; private set; }

    /// <summary>Registers as Instance.</summary>
    private void Awake() { Instance = this; }

    private void Start()
    {
        _running = true;
        _thread = new Thread(NetworkLoop) { IsBackground = true, Name = "QS-input" };
        _thread.Start();
    }

    /// <summary>
    /// Every frame: pick the hand that points at the screen, then send moves,
    /// clicks and scrolls for it.
    /// </summary>
    private void Update()
    {
        LogDiagnostics();
        if (screen == null || screen.ScreenTransform == null)
            return;
        Transform screenTransform = screen.ScreenTransform;

        // A hand on a grab bar is moving a screen (ScreenMover.cs), and a finger
        // near the screen is using it as a touchscreen (HandTouch.cs): no ray input then.
        // Also never while the headset menu is open (or just closed) or a calibration runs:
        // the pinch clicks wherever the Mac pointer is, which once kept pressing the Mac
        // window's "Calibrate keyboard" button by accident (session log 2026-11-27).
        bool menuGuard = MenuPanel.IsOpen || Time.time - MenuPanel.LastClosedTime < 0.8f || Calibration.Active;
        bool pinchStarted = HandInput.PinchStarted(true) || HandInput.PinchStarted(false);
        if (menuGuard || !pinchClickEnabled || ScreenMover.HandBusy || HandTouch.Active || KeyboardProp.Grabbing || PropHandles.HandBusy || TransformGizmo.HandBusy || MenuPanel.HandBusy)
        {
            // Say why a pinch did not click (2026-11-27: clicks "only work very rarely").
            if (pinchStarted)
                QSLog.Action("pinch NOT clicked: " + (MenuPanel.IsOpen ? "menu open" : menuGuard ? (Calibration.Active ? "calibrating" : "menu just closed")
                    : !pinchClickEnabled ? "pinch click switched off" : ScreenMover.HandBusy ? "hand on screen bar/corner"
                    : HandTouch.Active ? "fingertip near screen (touch mode)" : PropHandles.HandBusy || KeyboardProp.Grabbing ? "hand on a keyboard/trackpad/desk handle"
                    : TransformGizmo.HandBusy ? "hand on an edit gizmo" : "hand on the menu"));
            if (_buttonDown) { Send("{\"type\":\"up\"}"); _buttonDown = false; }
            _haveSmoothed = false;
            return;
        }

        // The right hand wins when both hands point at a screen; of several screens on the
        // ray, the nearest. During a drag the screen stays the same.
        HandInput.State hand = default;
        bool found = false;
        Vector2 uv = default;
        Vector3 local = default;
        foreach (bool right in new[] { true, false })
        {
            HandInput.State candidate = HandInput.Get(right);
            float nearest = float.MaxValue;
            for (int index = 0; index <= extraScreens.Length; index++)
            {
                if (_buttonDown && index != _activeScreen) continue;
                ScreenStreamer target = index == 0 ? screen : extraScreens[index - 1];
                if (target == null || target.ScreenTransform == null || !target.Live) continue;
                if (TryAim(candidate, target, out Vector2 hitUv, out Vector3 hitLocal, out float distance) && distance < nearest)
                {
                    nearest = distance;
                    uv = hitUv;
                    local = hitLocal;
                    _activeScreen = index;
                    screenTransform = target.ScreenTransform;
                    hand = candidate;
                    found = true;
                }
            }
            if (found) break;
        }

        if (!found)
        {
            if (pinchStarted)
            {
                // Where the right hand's ray meets each visible screen (u, v: 0..1 = on it), to
                // see why a pinch missed (screen 4 never took clicks, 2026-11-27).
                var detail = new System.Text.StringBuilder();
                HandInput.State right = HandInput.Get(true);
                for (int index = 0; index <= extraScreens.Length; index++)
                {
                    ScreenStreamer target = index == 0 ? screen : extraScreens[index - 1];
                    if (target == null || target.ScreenTransform == null || !target.Live) continue;
                    bool hit = TryAim(right, target, out Vector2 hitUv, out _, out float distance);
                    detail.Append(" | " + target.name + (hit ? " HIT" : "") + " uv " + hitUv.x.ToString("F2") + "," + hitUv.y.ToString("F2")
                        + " d " + distance.ToString("F2") + " size " + target.ScreenSize.x.ToString("F2") + "x" + target.ScreenSize.y.ToString("F2")
                        + " at " + QSLog.P(target.ScreenTransform.position));
                }
                QSLog.Action("pinch NOT clicked: laser not on the screen (right: " + right.source + ", left: " + HandInput.Get(false).source + ")"
                    + " ray from " + QSLog.P(right.ray.origin) + " dir " + QSLog.P(right.ray.direction) + detail);
            }
            // No hand on the screen: let go of anything held, so nothing stays stuck.
            if (_buttonDown) { Send("{\"type\":\"up\"}"); _buttonDown = false; }
            _scrolling = false;
            _haveSmoothed = false;
            return;
        }

        bool indexPinch = hand.indexPinch;
        bool middlePinch = hand.middlePinch;

        // --- Scrolling (middle pinch) ---------------------------------------
        if (middlePinch)
        {
            Vector3 handLocal = screenTransform.InverseTransformPoint(hand.pinchPoint);
            if (!_scrolling)
            {
                _scrolling = true;
                _scrollAnchor = handLocal;
            }
            else
            {
                // Hand up = content up (like dragging a page on a phone).
                Vector3 delta = handLocal - _scrollAnchor;
                float dy = delta.y * scrollPixelsPerMetre;
                float dx = -delta.x * scrollPixelsPerMetre;
                if (Mathf.Abs(dy) >= 1f || Mathf.Abs(dx) >= 1f)
                {
                    Send(string.Format(CultureInfo.InvariantCulture,
                        "{{\"type\":\"scroll\",\"dx\":{0:F0},\"dy\":{1:F0}}}", dx, dy));
                    _scrollAnchor = handLocal;
                }
            }
            return; // the pointer stays still while scrolling
        }
        _scrolling = false;

        // --- Pointer --------------------------------------------------------
        // Pointing alone does NOT move the Mac pointer, so the real trackpad keeps
        // control. A pinch moves the pointer to the laser dot and clicks THERE;
        // holding the pinch drags; letting go leaves the pointer where it is.
        // (2026-11-27: "click where the mouse already is" read as "clicking does not
        // work", because the pointer was usually somewhere else.)
        // Closing the fingers nudges the ray, so the click uses where the hand
        // pointed a moment (pinchFreezeSeconds) before the pinch closed.
        _recentUv.Enqueue((Time.time, uv));

        // The laser dot IS the mouse (user request, 2026-11-27, latest wish): while the laser is on
        // the screen, the Mac pointer follows it (smoothed), so clicks, drags and highlighting
        // happen exactly at the dot and the pointer is seen moving with it. Not while the hand
        // rests on the keyboard (typing), so typing never jerks the pointer.
        bool typing = !hand.fingerPointing && keyboard != null && hand.hasJoints && keyboard.OverKeys(hand.palm.position, out float keyTop)
            && hand.palm.position.y - keyTop < 0.06f;
        if (!_buttonDown && !typing && Time.time >= _freezeUntil)
        {
            _smoothed = _haveSmoothed ? Vector2.Lerp(_smoothed, uv, smoothing) : uv;
            _haveSmoothed = true;
            SendMove(_smoothed);
        }
        while (_recentUv.Count > 0 && Time.time - _recentUv.Peek().time > 0.5f) _recentUv.Dequeue();

        // --- Click / drag (index pinch) -------------------------------------
        if (indexPinch && !_buttonDown)
        {
            Vector2 aimed = uv;
            foreach (var sample in _recentUv)
                if (Time.time - sample.time >= pinchFreezeSeconds * 0.8f) aimed = sample.uv;
            _smoothed = aimed;
            _buttonDown = true;
            _freezeUntil = Time.time + pinchFreezeSeconds;
            SendMove(aimed, true);
            Send("{\"type\":\"down\"}");
            QSLog.Action("pinch click at screen " + aimed.ToString("F2") + " (" + hand.source + ")");
        }
        else if (indexPinch && _buttonDown)
        {
            // Dragging: follow the ray (smoothed), after the short freeze.
            if (Time.time >= _freezeUntil)
            {
                _smoothed = Vector2.Lerp(_smoothed, uv, smoothing);
                SendMove(_smoothed);
            }
        }
        else if (!indexPinch && _buttonDown)
        {
            _buttonDown = false;
            _freezeUntil = Time.time + pinchFreezeSeconds;
            Send("{\"type\":\"up\"}");
            QSLog.Action("pinch click up");
        }
    }

    /// <summary>The screen of the last move sent.</summary>
    private int _lastSentScreen;

    /// <summary>Recent pointing spots (time, picture position), to click where the hand aimed before pinching.</summary>
    private readonly System.Collections.Generic.Queue<(float time, Vector2 uv)> _recentUv = new System.Collections.Generic.Queue<(float, Vector2)>();

    /// <summary>
    /// Sends a pointer move to a picture position, unless it is the same as the last one sent.
    /// </summary>
    /// <param name="position">0..1 on the picture, top-left origin.</param>
    /// <param name="force">Send even when unchanged (a pinch must always say where it clicks:
    /// the real trackpad may have moved the pointer since).</param>
    private void SendMove(Vector2 position, bool force = false)
    {
        if (!force && _activeScreen == _lastSentScreen && (position - _lastSent).sqrMagnitude <= 0.0002f * 0.0002f) return;
        Send(string.Format(CultureInfo.InvariantCulture,
            "{{\"type\":\"move\",\"x\":{0:F5},\"y\":{1:F5},\"screen\":{2}}}", position.x, position.y, _activeScreen));
        _lastSent = position;
        _lastSentScreen = _activeScreen;
    }

    /// <summary>Messages queued for the Mac since start (for diagnostics).</summary>
    private int _messagesQueued;

    /// <summary>When the next diagnostics line is due.</summary>
    private float _nextDiagnostics;

    /// <summary>
    /// Every 3 seconds, logs what the hands are doing as far as this script can
    /// see, so `adb logcat -s Unity` shows where hand control stops working:
    /// whether the aim devices exist, whether their rays are valid and hit the
    /// screen, whether pinches are seen, and how many messages were queued.
    /// </summary>
    private void LogDiagnostics()
    {
        if (Time.time < _nextDiagnostics)
            return;
        _nextDiagnostics = Time.time + 3f;
        string Describe(bool right)
        {
            HandInput.State hand = HandInput.Get(right);
            Transform surface = screen != null ? screen.ScreenTransform : null;
            bool hit = surface != null && TryAim(hand, screen, out _, out _, out _);
            return "source=" + hand.source + " tracked=" + hand.tracked + " hit=" + hit + " pinch=" + hand.indexPinch
                + " middle=" + hand.middlePinch + " origin=" + hand.ray.origin.ToString("F2") + " dir=" + hand.ray.direction.ToString("F2");
        }
        Debug.Log("[HandPointer] joints: " + HandInput.JointStatus());
        Debug.Log("[HandPointer] diag: right(" + Describe(true) + ") left(" + Describe(false)
            + ") touch=" + HandTouch.Active + " grab=" + ScreenMover.HandBusy + " queued=" + _messagesQueued
            + " head=" + (Camera.main != null ? Camera.main.transform.position.ToString("F2") : "none")
            + " screen=" + (screen != null && screen.ScreenTransform != null ? screen.ScreenTransform.position.ToString("F2") + " fwd=" + screen.ScreenTransform.forward.ToString("F2") : "none"));
    }

    /// <summary>
    /// Casts one hand's pointing ray (HandInput.cs) at one screen.
    /// </summary>
    /// <param name="hand">The hand's state this frame.</param>
    /// <param name="target">The floating screen.</param>
    /// <param name="uv">Where the ray hits, on the picture: 0..1, top-left origin.</param>
    /// <param name="local">The hit point in the screen's local axes (metres).</param>
    /// <param name="distance">Ray length to the hit.</param>
    /// <returns>True when the hand is tracked and its ray hits the screen (with a small margin).</returns>
    private bool TryAim(HandInput.State hand, ScreenStreamer target, out Vector2 uv, out Vector3 local, out float distance)
    {
        uv = default;
        local = default;
        distance = 0f;
        Transform screenTransform = target.ScreenTransform;
        if (!hand.tracked || screenTransform == null)
            return false;

        var plane = new Plane(screenTransform.forward, screenTransform.position);
        if (!plane.Raycast(hand.ray, out distance) || distance <= 0f)
            return false;

        local = screenTransform.InverseTransformPoint(hand.ray.GetPoint(distance));
        Vector2 size = target.ScreenSize;
        // Local x runs right, y runs up, centred on the screen; the picture's v runs down.
        uv = new Vector2(local.x / size.x + 0.5f, 0.5f - local.y / size.y);

        // A 5% margin keeps control when the ray slips just off the edge (the Mac clamps it).
        return uv.x > -0.05f && uv.x < 1.05f && uv.y > -0.05f && uv.y < 1.05f;
    }

    /// <summary>
    /// Queues one message for the network thread. Public so HandTouch.cs can send
    /// its touch moves, presses and scrolls over the same connection.
    /// </summary>
    /// <param name="json">One JSON object, without the newline.</param>
    public void Send(string json)
    {
        // Keep the queue short: if the Mac is away, old pointer moves are worthless.
        while (_outbox.Count > 120 && _outbox.TryDequeue(out _)) { }
        _outbox.Enqueue(json);
        _messagesQueued++;
        _wake.Set();
    }

    /// <summary>
    /// Body of the "QS-input" thread: connect, send queued lines, reconnect after errors.
    /// </summary>
    private void NetworkLoop()
    {
        while (_running)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    client.NoDelay = true;
                    client.Connect(macHost, macPort);
                    Debug.Log("[HandPointer] Connected to " + macHost + ":" + macPort);
                    NetworkStream stream = client.GetStream();
                    // Anything queued while disconnected is stale.
                    while (_outbox.TryDequeue(out _)) { }

                    var incoming = new StringBuilder();
                    var readBuffer = new byte[1024];
                    while (_running)
                    {
                        // Short wait: commands from the Mac are checked at least 10 times a second.
                        _wake.WaitOne(100);
                        while (_outbox.TryDequeue(out string line))
                        {
                            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
                            stream.Write(bytes, 0, bytes.Length);
                        }
                        while (stream.DataAvailable)
                        {
                            int count = stream.Read(readBuffer, 0, readBuffer.Length);
                            if (count <= 0) break;
                            incoming.Append(Encoding.UTF8.GetString(readBuffer, 0, count));
                        }
                        ExtractCommands(incoming);
                    }
                }
            }
            catch (Exception e)
            {
                if (_running)
                    Debug.Log("[HandPointer] Waiting for the Mac's hand control port (" + e.GetType().Name + ")");
            }
            if (_running)
                Thread.Sleep(1000);
        }
    }

    /// <summary>
    /// Takes every complete line out of the buffer and queues it in Commands.
    /// </summary>
    /// <param name="incoming">Text received so far; complete lines are removed from it.</param>
    private static void ExtractCommands(StringBuilder incoming)
    {
        string text = incoming.ToString();
        int newline;
        while ((newline = text.IndexOf('\n')) >= 0)
        {
            string line = text.Substring(0, newline).Trim();
            text = text.Substring(newline + 1);
            if (line.Length > 0)
                Commands.Enqueue(line);
        }
        incoming.Clear();
        incoming.Append(text);
    }

    /// <summary>Ends the network thread.</summary>
    private void OnDestroy()
    {
        _running = false;
        _wake.Set();
    }
}
