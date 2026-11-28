// -----------------------------------------------------------------------------
// KeyboardProp.cs
//
// What this file is for:
//   A 3D model of an Apple Magic Keyboard (without numeric keypad) and
//   Magic Trackpad, placed exactly where the real ones are on the desk, so they
//   can be seen and found with the headset on. HandModel.cs draws virtual hands
//   on top of it.
//
// It shows up straight away, in front of the user at about desk height. Two
// ways to put the parts (keyboard, trackpad, desk) where the real ones are:
//
// 1. Handles (PropHandles.cs): each part has a white bar in front of its front
//    edge (grab it to move that part) and a white ball on a corner (grab it to
//    resize). Each part moves on its own and stays level.
//
// 2. Calibration (Calibration.cs, started from the headset menu or the Mac's
//    "Calibrate keyboard"): pressing esc and the right-arrow key with the index
//    finger (keyboard), clicking the trackpad's four corners (trackpad), or
//    touching the desk's four corners (desk). It uses this file's SetKeyboardPose,
//    SetTrackpadPose and SetDesk, and the key positions from KeyCentre.
//
// Locks (KeyboardLocked, TrackpadLocked, DeskLocked): a locked part hides its
// handles and cannot be moved. Calibration locks the part it lined up.
//
// Desk: a plain slab (deskSize) whose top is at the desk height found by the
// calibration, centred left-right under keyboard + trackpad, reaching a little
// in front of the keyboard and further behind it. Gives the keyboard something
// to sit on and shows where the real desk edge is.
//
// Recentering: when the user recenters, the Quest moves its coordinate system,
// so the model is moved by the same amount to stay on the real keyboard.
//
// Sizes (Apple tech specs): Magic Keyboard 27.89 x 11.49 cm, 0.41-1.09 cm high;
// Magic Trackpad 16.0 x 11.49 cm, placed 3 mm right of the keyboard (as on
// a desk photo, 2026-11-27). The keys come from
// Assets/Resources/KeyboardLayout.json (US compact Magic Keyboard with Touch ID,
// from that photo); their legends are a texture drawn from the same file by
// tools/make-key-legends.swift.
//
// Key lights: the Mac app reports real key presses and trackpad clicks
// (Sources/KeyWatcher.swift); the matching virtual key turns light blue and
// glows, then fades out over fadeSeconds after release.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

/// <summary>
/// Builds the keyboard and trackpad model and keeps it lined up with the real ones.
/// </summary>
public class KeyboardProp : MonoBehaviour
{
    /// <summary>Material for the key caps' sides (white).</summary>
    public Material keyMaterial;

    /// <summary>
    /// Material for the key tops: URP Lit with the legend texture
    /// (Assets/Textures/KeyLegends.png, made by tools/make-key-legends.swift)
    /// and emission switched on, so a pressed key can glow.
    /// </summary>
    public Material legendMaterial;

    /// <summary>Material for the trackpad's glass top (white, smoother than the body).</summary>
    public Material trackpadMaterial;

    /// <summary>Colour and glow of a pressed key, and how long the glow takes to fade (seconds).</summary>
    public Color pressTint = new Color(0.78f, 0.88f, 1f, 1f);
    public Color pressGlow = new Color(0.15f, 0.35f, 0.9f, 1f);
    public float fadeSeconds = 0.25f;

    /// <summary>Material for the keyboard body and the trackpad (silver/white).</summary>
    public Material bodyMaterial;

    /// <summary>Material for the desk slab.</summary>
    public Material deskMaterial;

    /// <summary>Desk slab size in metres: width, thickness, depth.</summary>
    public Vector3 deskSize = new Vector3(1.2f, 0.025f, 0.6f);

    /// <summary>How far the desk reaches in front of the keyboard's front edge, in metres.</summary>
    public float deskFrontOverhang = 0.12f;

    /// <summary>Material for the move/resize handles (PropHandles.cs).</summary>
    public Material handleMaterial;

    /// <summary>Gap between keyboard and trackpad, in metres.</summary>
    public float trackpadGapMetres = 0.003f;

    /// <summary>Keyboard width and depth in metres (Apple tech specs).</summary>
    private const float KeyboardWidth = 0.2789f;
    private const float KeyboardDepth = 0.1149f;

    /// <summary>Trackpad width in metres (same depth as the keyboard).</summary>
    private const float TrackpadWidth = 0.160f;

    /// <summary>Thickness of the body slab and the height keys stand above it, in metres.</summary>
    private const float BodyHeight = 0.006f;
    private const float KeyHeight = 0.003f;

    /// <summary>The keyboard's root: origin at its front-left corner, on the desk.</summary>
    private Transform _model;

    /// <summary>The trackpad's root (origin at its front-left corner) and the desk's root
    /// (origin at its top front-left corner). Separate objects so each can be moved alone.</summary>
    private Transform _trackpadPart;
    private Transform _deskPart;


    /// <summary>True while a hand is on a move/resize handle (PropHandles); HandPointer stays quiet then.</summary>
    public static bool Grabbing { get; private set; }


    /// <summary>True once the model has been put in front of the user the first time.</summary>
    private bool _placedOnce;

    /// <summary>XR input subsystems we listen to for recentering.</summary>
    private readonly List<XRInputSubsystem> _inputSubsystems = new List<XRInputSubsystem>();

    /// <summary>Head position and yaw in the previous frame (to follow a recenter).</summary>
    private Vector3 _lastHeadPosition;
    private float _lastHeadYaw;

    /// <summary>Set by the recenter event; handled in the next LateUpdate.</summary>
    private bool _recentered;

    /// <summary>Builds the model (hidden until the first calibration).</summary>
    private void Start()
    {
        _model = BuildModel().transform;
        _model.SetParent(transform, false);
        _trackpadPart.SetParent(transform, false);
        _deskPart.SetParent(transform, false);
        _keyboardHandles = AddHandles(_model, PropHandles.Kind.Keyboard, KeyboardWidth, KeyboardDepth, BodyHeight + KeyHeight);
        _trackpadHandles = AddHandles(_trackpadPart, PropHandles.Kind.Trackpad, TrackpadWidth, KeyboardDepth, BodyHeight);
        _deskHandles = AddHandles(_deskPart, PropHandles.Kind.Desk, deskSize.x, deskSize.z, 0f);
        _deskHandles.onDeskResized = ResizeDesk;
        AddGizmo(_model, KeyboardWidth, BodyHeight + KeyHeight, KeyboardDepth, () => _keyboardHandles.locked);
        AddGizmo(_trackpadPart, TrackpadWidth, BodyHeight, KeyboardDepth, () => _trackpadHandles.locked);
        AddDeskGizmo();
        SetVisible(false);
    }

    /// <summary>Subscribes to recenter events.</summary>
    private void OnEnable()
    {
        SubsystemManager.GetSubsystems(_inputSubsystems);
        foreach (XRInputSubsystem subsystem in _inputSubsystems)
            subsystem.trackingOriginUpdated += OnRecentered;
    }

    /// <summary>Unsubscribes from recenter events.</summary>
    private void OnDisable()
    {
        foreach (XRInputSubsystem subsystem in _inputSubsystems)
            subsystem.trackingOriginUpdated -= OnRecentered;
        _inputSubsystems.Clear();
    }

    /// <summary>Remembers that the user recentered (handled in LateUpdate).</summary>
    /// <param name="subsystem">The subsystem whose origin changed.</param>
    private void OnRecentered(XRInputSubsystem subsystem) => _recentered = true;

    /// <summary>Reads Mac commands and runs calibration.</summary>
    private void Update()
    {
        while (HandPointer.Commands.TryDequeue(out string command))
            HandleCommand(command);
        UpdateGlows();

        if (_model == null)
            return;
        if (!_placedOnce)
            PlaceInFront();
        Grabbing = PropHandles.HandBusy;
        FollowTrackedKeyboard();
    }

    /// <summary>When the headset last logged the tracked keyboard's place (every 10 s).</summary>
    private float _trackLogAt;

    /// <summary>
    /// Real keyboard tracking (KeyboardTrackingFeature.cs): when the headset sees the real
    /// keyboard, the virtual one sits on it. The tracked pose is the keyboard's centre (assumed:
    /// +x along the keys to the right, +z away from the user; the log shows the raw pose so this
    /// can be checked). The trackpad and desk keep their calibrated places.
    /// </summary>
    private void FollowTrackedKeyboard()
    {
        if (!KeyboardTrackingFeature.TryGetPose(out Pose tracked)) return;
        Transform space = Camera.main != null ? Camera.main.transform.parent : null;
        Vector3 centre = space != null ? space.TransformPoint(tracked.position) : tracked.position;
        Quaternion rotation = space != null ? space.rotation * tracked.rotation : tracked.rotation;
        // The model's origin is its front-left corner; its centre is half the width and depth in.
        Vector3 middle = new Vector3(KeyboardWidth * 0.5f, 0f, KeyboardDepth * 0.5f) * _model.localScale.x;
        Vector3 target = centre - rotation * middle;
        // Light smoothing: tracking jitters by a millimetre or two.
        _model.SetPositionAndRotation(Vector3.Lerp(_model.position, target, 0.5f), Quaternion.Slerp(_model.rotation, rotation, 0.5f));
        if (Time.time >= _trackLogAt)
        {
            _trackLogAt = Time.time + 10f;
            QSLog.Action("keyboard tracking: real keyboard at " + QSLog.P(centre) + ", turned " + rotation.eulerAngles.ToString("F0"));
        }
    }

    /// <summary>
    /// First placement: 45 cm ahead and 45 cm below the eyes, facing away from
    /// the user, so the model is visible before it is lined up.
    /// </summary>
    private void PlaceInFront()
    {
        Camera cam = Camera.main;
        if (cam == null || cam.transform.localPosition == Vector3.zero)
            return;
        Vector3 forward = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.0001f)
            return;
        forward.Normalize();
        Vector3 right = Vector3.Cross(Vector3.up, forward);
        Vector3 frontMiddle = cam.transform.position + forward * 0.35f - Vector3.up * 0.45f;
        _model.SetPositionAndRotation(frontMiddle - right * (KeyboardWidth * 0.5f), Quaternion.LookRotation(forward, Vector3.up));
        ArrangeAroundKeyboard();
        SetVisible(true);
        _placedOnce = true;
        QSLog.Action("keyboard, trackpad and desk shown in front of the user at " + QSLog.P(_model.position));
    }

    /// <summary>The desk slab inside the desk root (resized by its corner handle).</summary>
    private Transform _deskSlab;

    /// <summary>
    /// Adds move/resize handles to one part.
    /// </summary>
    /// <param name="part">The part's root.</param>
    /// <param name="kind">Keyboard, trackpad or desk.</param>
    /// <param name="width">Width in metres.</param>
    /// <param name="depth">Depth in metres.</param>
    /// <param name="top">Height of its top surface above its origin, in metres.</param>
    /// <returns>The handles component.</returns>
    private PropHandles AddHandles(Transform part, PropHandles.Kind kind, float width, float depth, float top)
    {
        PropHandles handles = part.gameObject.AddComponent<PropHandles>();
        handles.kind = kind;
        handles.width = width;
        handles.depth = depth;
        handles.top = top;
        handles.handleMaterial = handleMaterial != null ? handleMaterial : bodyMaterial;
        return handles;
    }

    /// <summary>
    /// Adds a move/rotate/size gizmo (TransformGizmo.cs) to the keyboard or trackpad:
    /// it works on the part's middle and sizes it by its overall scale.
    /// </summary>
    /// <param name="part">The part's root (origin at its front-left corner).</param>
    /// <param name="width">Width (x), metres.</param>
    /// <param name="height">Height (y), metres.</param>
    /// <param name="depth">Depth (z), metres.</param>
    /// <param name="locked">Whether the part is locked.</param>
    private void AddGizmo(Transform part, float width, float height, float depth, System.Func<bool> locked)
    {
        Vector3 middle = new Vector3(width * 0.5f, height * 0.5f, depth * 0.5f);
        TransformGizmo gizmo = part.gameObject.AddComponent<TransformGizmo>();
        gizmo.handleMaterial = handleMaterial;
        gizmo.isLocked = locked;
        gizmo.getPose = () => new Pose(part.TransformPoint(middle), part.rotation);
        gizmo.setPose = pose => part.SetPositionAndRotation(pose.position - pose.rotation * (middle * part.localScale.x), pose.rotation);
        gizmo.getSize = () => part.localScale.x;
        gizmo.setSize = size =>
        {
            Vector3 centre = part.TransformPoint(middle);
            part.localScale = Vector3.one * Mathf.Clamp(size, 0.5f, 2f);
            part.position = centre - part.rotation * (middle * part.localScale.x);
        };
    }

    /// <summary>
    /// Adds the desk's gizmo: works on the desk top's middle; the size measure is
    /// the width, and depth follows in proportion.
    /// </summary>
    private void AddDeskGizmo()
    {
        TransformGizmo gizmo = _deskPart.gameObject.AddComponent<TransformGizmo>();
        gizmo.handleMaterial = handleMaterial;
        gizmo.reach = 0.18f;
        gizmo.isLocked = () => _deskHandles.locked;
        Vector3 Middle() => new Vector3(deskSize.x * 0.5f, 0f, deskSize.z * 0.5f);
        gizmo.getPose = () => new Pose(_deskPart.TransformPoint(Middle()), _deskPart.rotation);
        gizmo.setPose = pose => _deskPart.SetPositionAndRotation(pose.position - pose.rotation * Middle(), pose.rotation);
        gizmo.getSize = () => deskSize.x;
        gizmo.setSize = size =>
        {
            Vector3 centre = _deskPart.TransformPoint(Middle());
            float width = Mathf.Clamp(size, 0.3f, 3f);
            float depth = deskSize.z * width / deskSize.x;
            ResizeDesk(width, depth);
            _deskHandles.width = width;
            _deskHandles.depth = depth;
            _deskPart.position = centre - _deskPart.rotation * Middle();
        };
        // Width and depth separately (orange bars on the right and far edges), centre stays put.
        gizmo.shapeIsDepth = true;
        gizmo.getShape = () => new Vector2(deskSize.x, deskSize.z);
        gizmo.setShape = shape =>
        {
            Vector3 centre = _deskPart.TransformPoint(Middle());
            float width = Mathf.Clamp(shape.x, 0.3f, 3f), depth = Mathf.Clamp(shape.y, 0.2f, 2f);
            ResizeDesk(width, depth);
            _deskHandles.width = width;
            _deskHandles.depth = depth;
            _deskPart.position = centre - _deskPart.rotation * Middle();
        };
    }

    /// <summary>
    /// Resizes the desk slab (called by the desk's corner handle). The front-left corner stays put.
    /// </summary>
    /// <param name="width">New width in metres.</param>
    /// <param name="depth">New depth in metres.</param>
    private void ResizeDesk(float width, float depth)
    {
        deskSize = new Vector3(width, deskSize.y, depth);
        _deskSlab.localScale = deskSize;
        _deskSlab.localPosition = new Vector3(width * 0.5f, -deskSize.y * 0.5f, depth * 0.5f);
    }

    /// <summary>
    /// Puts the trackpad right of the keyboard (front edges in line) and the desk
    /// under both, matching the keyboard's current place. Used when the keyboard
    /// is first shown and when it is calibrated; after that each part can be moved alone.
    /// </summary>
    private void ArrangeAroundKeyboard()
    {
        _trackpadPart.SetPositionAndRotation(_model.TransformPoint(new Vector3(KeyboardWidth + trackpadGapMetres, 0f, 0f)), _model.rotation);
        float centreX = (KeyboardWidth + trackpadGapMetres + TrackpadWidth) * 0.5f;
        _deskPart.SetPositionAndRotation(_model.TransformPoint(new Vector3(centreX - deskSize.x * 0.5f, 0f, -deskFrontOverhang)), _model.rotation);
    }

    /// <summary>True once the parts have been shown (placed); before that everything stays hidden.</summary>
    private bool _shown;

    /// <summary>Menu switches (MenuPanel.cs): keyboard + trackpad, and desk.</summary>
    private bool _showKeyboard = true, _showDesk = true;

    /// <summary>
    /// Shows or hides the parts. Each part is only drawn when its menu switch is on.
    /// </summary>
    /// <param name="visible">True to show.</param>
    private void SetVisible(bool visible)
    {
        _shown = visible;
        _model.gameObject.SetActive(visible && _showKeyboard);
        _trackpadPart.gameObject.SetActive(visible && _showKeyboard);
        _deskPart.gameObject.SetActive(visible && _showDesk);
    }

    /// <summary>Menu switch: keyboard and trackpad shown or hidden.</summary>
    public bool KeyboardVisible
    {
        get => _showKeyboard;
        set { _showKeyboard = value; if (_model != null) SetVisible(_shown); }
    }

    /// <summary>Menu switch: desk shown or hidden.</summary>
    public bool DeskVisible
    {
        get => _showDesk;
        set { _showDesk = value; if (_model != null) SetVisible(_shown); }
    }

    /// <summary>Menu action: put keyboard, trackpad and desk in front of the user again (unlocks them).</summary>
    public void ResetLayout()
    {
        KeyboardLocked = TrackpadLocked = DeskLocked = false;
        _placedOnce = false;
    }

    // --- Used by Calibration.cs -------------------------------------------------

    /// <summary>Fired for every real key press/release the Mac reports: (macOS key code, down).</summary>
    public static event System.Action<int, bool> MacKey;

    /// <summary>Fired for every real trackpad click the Mac reports: down.</summary>
    public static event System.Action<bool> MacClick;

    /// <summary>Keyboard and trackpad sizes in metres, for calibration.</summary>
    public static float KeyboardSize => KeyboardWidth;
    public static float TrackpadSize => TrackpadWidth;
    public static float PartDepth => KeyboardDepth;
    /// <summary>Height of the key tops and of the trackpad top above the desk, in metres.</summary>
    public static float KeyTopHeight => BodyHeight + KeyHeight;
    public static float TrackpadTopHeight => BodyHeight;

    /// <summary>Centre of each key's top, in the keyboard's local space, by macOS key code.</summary>
    private readonly Dictionary<int, Vector3> _keyCentres = new Dictionary<int, Vector3>();

    /// <summary>
    /// Where a key's top centre is on the model (keyboard local space: x right,
    /// z away from the user, origin at the front-left corner on the desk).
    /// </summary>
    /// <param name="code">macOS key code, e.g. 53 = esc, 124 = right arrow.</param>
    /// <param name="local">The position.</param>
    /// <returns>True when the key exists.</returns>
    public bool KeyCentre(int code, out Vector3 local) => _keyCentres.TryGetValue(code, out local);

    /// <summary>Places the keyboard (origin = front-left corner on the desk), unscaled, and shows it.</summary>
    /// <param name="position">World position of the origin.</param>
    /// <param name="rotation">World rotation (level).</param>
    public void SetKeyboardPose(Vector3 position, Quaternion rotation)
    {
        _model.localScale = Vector3.one;
        _model.SetPositionAndRotation(position, rotation);
        // Bring the trackpad and desk along unless they were placed and locked separately.
        Pose trackpad = new Pose(_trackpadPart.position, _trackpadPart.rotation);
        Pose desk = new Pose(_deskPart.position, _deskPart.rotation);
        ArrangeAroundKeyboard();
        if (TrackpadLocked) _trackpadPart.SetPositionAndRotation(trackpad.position, trackpad.rotation);
        if (DeskLocked) _deskPart.SetPositionAndRotation(desk.position, desk.rotation);
        _placedOnce = true;
        SetVisible(true);
    }

    /// <summary>
    /// For HandModel's typing snap: whether a point is over the keyboard or trackpad
    /// (a little margin around them) and how high above the key tops it is.
    /// </summary>
    /// <param name="point">World point (e.g. a palm).</param>
    /// <param name="keyTopY">World height of the key tops there.</param>
    /// <returns>True when the point is over the keyboard/trackpad area, from 3 cm below to 12 cm above the keys.</returns>
    public bool OverKeys(Vector3 point, out float keyTopY)
    {
        keyTopY = 0f;
        if (_model == null || !_model.gameObject.activeInHierarchy) return false;
        Vector3 local = _model.InverseTransformPoint(point);
        float width = KeyboardWidth + trackpadGapMetres + TrackpadWidth;
        keyTopY = _model.TransformPoint(new Vector3(0f, BodyHeight + KeyHeight, 0f)).y;
        float above = point.y - keyTopY;
        // The palm sits behind the fingertips, so the area reaches 10 cm towards the user.
        return local.x > -0.04f && local.x < width + 0.04f && local.z > -0.10f && local.z < KeyboardDepth + 0.03f
            && above > -0.03f && above < 0.12f;
    }

    /// <summary>The trackpad model's middle (world), for choosing the clicking hand during calibration.</summary>
    public Vector3 TrackpadCentre => _trackpadPart.TransformPoint(new Vector3(TrackpadWidth * 0.5f, 0f, KeyboardDepth * 0.5f));

    /// <summary>Places the trackpad (origin = front-left corner on the desk), unscaled, and shows it.</summary>
    /// <param name="position">World position of the origin.</param>
    /// <param name="rotation">World rotation (level).</param>
    public void SetTrackpadPose(Vector3 position, Quaternion rotation)
    {
        _trackpadPart.localScale = Vector3.one;
        _trackpadPart.SetPositionAndRotation(position, rotation);
        _placedOnce = true;
        SetVisible(true);
    }

    /// <summary>
    /// Places and sizes the desk.
    /// </summary>
    /// <param name="frontLeft">World position of the desk top's front-left corner.</param>
    /// <param name="rotation">World rotation (level; forward = away from the user).</param>
    /// <param name="width">Width in metres.</param>
    /// <param name="depth">Depth in metres.</param>
    public void SetDesk(Vector3 frontLeft, Quaternion rotation, float width, float depth)
    {
        _deskPart.SetPositionAndRotation(frontLeft, rotation);
        ResizeDesk(width, depth);
        _deskHandles.width = width;
        _deskHandles.depth = depth;
        _placedOnce = true;
        SetVisible(true);
    }

    /// <summary>The three parts' roots, for saving the layout (WorkspaceStore.cs).</summary>
    public Transform KeyboardRoot => _model;
    public Transform TrackpadRoot => _trackpadPart;
    public Transform DeskRoot => _deskPart;

    /// <summary>The three parts' handles, kept for the locks.</summary>
    private PropHandles _keyboardHandles, _trackpadHandles, _deskHandles;

    /// <summary>Lock: a locked keyboard hides its handles and cannot be moved.</summary>
    public bool KeyboardLocked { get => _keyboardHandles.locked; set => _keyboardHandles.locked = value; }

    /// <summary>Lock: a locked trackpad hides its handles and cannot be moved.</summary>
    public bool TrackpadLocked { get => _trackpadHandles.locked; set => _trackpadHandles.locked = value; }

    /// <summary>Lock: a locked desk hides its handles and cannot be moved.</summary>
    public bool DeskLocked { get => _deskHandles.locked; set => _deskHandles.locked = value; }

    /// <summary>
    /// Follows a recenter: the head did not really move, so the jump in its
    /// pose is the change of coordinates, and the model is moved by the same.
    /// </summary>
    private void LateUpdate()
    {
        Camera cam = Camera.main;
        if (cam == null || _model == null)
            return;
        Vector3 headPosition = cam.transform.position;
        float headYaw = cam.transform.eulerAngles.y;

        if (_recentered && WorkspaceStore.HasLayout)
            _recentered = false;   // WorkspaceStore puts the parts back from the room anchor.
        if (_recentered)
        {
            _recentered = false;
            Quaternion turn = Quaternion.Euler(0f, headYaw - _lastHeadYaw, 0f);
            // Rotate each part about the old head position, then carry it to the new one.
            foreach (Transform part in new[] { _model, _trackpadPart, _deskPart })
            {
                Vector3 offset = part.position - _lastHeadPosition;
                part.position = headPosition + turn * offset;
                part.rotation = turn * part.rotation;
            }
            QSLog.Action("recenter: keyboard, trackpad and desk moved along");
        }

        _lastHeadPosition = headPosition;
        _lastHeadYaw = headYaw;
    }

    // --- Commands from the Mac ------------------------------------------------

    /// <summary>
    /// Handles one JSON line from the Mac: "calibrate_keyboard", a key press or
    /// release ({"type":"key","code":N,"down":true}), or a real trackpad click
    /// ({"type":"click","down":true}). A tiny field search is enough for these
    /// flat one-line messages.
    /// </summary>
    /// <param name="line">The JSON line.</param>
    private void HandleCommand(string line)
    {
        if (line.Contains("\"toggle_menu\""))
        {
            if (MenuPanel.Instance != null) MenuPanel.Instance.Toggle();
        }
        else if (line.Contains("\"calibrate_keyboard\""))
        {
            if (Calibration.Instance != null) Calibration.Instance.StartKeyboard();
        }
        else if (line.Contains("\"type\":\"key\""))
        {
            int code = ReadInt(line, "\"code\":");
            bool down = line.Contains("\"down\":true");
            if (_keys.TryGetValue(code, out KeyVisual key))
                key.down = down;
            MacKey?.Invoke(code, down);
        }
        else if (line.Contains("\"type\":\"click\""))
        {
            bool down = line.Contains("\"down\":true");
            if (_trackpad != null) _trackpad.down = down;
            MacClick?.Invoke(down);
        }
    }

    /// <summary>
    /// Reads the integer after a field name, e.g. "code": in {"code":12}.
    /// </summary>
    /// <param name="line">The JSON line.</param>
    /// <param name="field">The field name with quotes and colon.</param>
    /// <returns>The number, or int.MinValue when missing.</returns>
    private static int ReadInt(string line, string field)
    {
        int start = line.IndexOf(field, System.StringComparison.Ordinal);
        if (start < 0) return int.MinValue;
        start += field.Length;
        int end = start;
        while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '-')) end++;
        return int.TryParse(line.Substring(start, end - start), out int value) ? value : int.MinValue;
    }

    // --- Key lights ------------------------------------------------------------

    /// <summary>One key (or the trackpad) that can light up.</summary>
    private class KeyVisual
    {
        /// <summary>Renderers to tint: the cap and its legend top.</summary>
        public Renderer[] renderers;
        /// <summary>True while the real key is held down.</summary>
        public bool down;
        /// <summary>Current glow, 0..1 (fades after release).</summary>
        public float glow;
    }

    /// <summary>Keys by macOS key code (see KeyboardLayout.json).</summary>
    private readonly Dictionary<int, KeyVisual> _keys = new Dictionary<int, KeyVisual>();

    /// <summary>The trackpad, which glows on a real click.</summary>
    private KeyVisual _trackpad;

    /// <summary>Reused for setting per-key colours without copying materials.</summary>
    private MaterialPropertyBlock _block;

    /// <summary>Moves every glow towards its target and applies the colours.</summary>
    private void UpdateGlows()
    {
        if (_block == null) _block = new MaterialPropertyBlock();
        foreach (KeyVisual key in _keys.Values)
            UpdateGlow(key);
        if (_trackpad != null)
            UpdateGlow(_trackpad);
    }

    /// <summary>
    /// Updates one key's glow: full while held, fading out over fadeSeconds after release.
    /// </summary>
    /// <param name="key">The key.</param>
    private void UpdateGlow(KeyVisual key)
    {
        float target = key.down ? 1f : 0f;
        if (Mathf.Approximately(key.glow, target) && !key.down && key.glow == 0f)
            return;
        key.glow = key.down ? 1f : Mathf.MoveTowards(key.glow, 0f, Time.deltaTime / Mathf.Max(0.01f, fadeSeconds));
        foreach (Renderer renderer in key.renderers)
        {
            renderer.GetPropertyBlock(_block);
            _block.SetColor("_BaseColor", Color.Lerp(Color.white, pressTint, key.glow));
            _block.SetColor("_EmissionColor", pressGlow * key.glow);
            renderer.SetPropertyBlock(_block);
        }
    }

    // --- The model -----------------------------------------------------------

    /// <summary>Layout file classes (Assets/Resources/KeyboardLayout.json, read with JsonUtility).</summary>
    [System.Serializable] private class LayoutFile { public float unitMetres; public float gapMetres; public RowDef[] rows; }
    [System.Serializable] private class RowDef { public float h; public KeyDef[] keys; }
    [System.Serializable] private class KeyDef { public float w; public int code = -1; public string name; public SubKey[] stack; }
    [System.Serializable] private class SubKey { public float w; public int code = -1; public string name; }

    /// <summary>Corner radius of the keyboard and trackpad bodies, in metres.</summary>
    private const float BodyCorner = 0.009f;

    /// <summary>
    /// Builds keyboard and trackpad. Local axes: x right, y up, z away from the
    /// user; origin at the keyboard's front-left corner on the desk. The keys come
    /// from KeyboardLayout.json (rows from the back); each key is a white cap with
    /// a thin top that shows its part of the legend texture.
    /// </summary>
    /// <returns>The root object.</returns>
    private GameObject BuildModel()
    {
        var root = new GameObject("Keyboard");

        AddMesh(root.transform, "Keyboard Body", bodyMaterial, RoundedSlab(KeyboardWidth, BodyHeight, KeyboardDepth, BodyCorner), Vector3.zero);

        var file = Resources.Load<TextAsset>("KeyboardLayout");
        LayoutFile layout = file != null ? JsonUtility.FromJson<LayoutFile>(file.text) : null;
        if (layout != null && layout.rows != null)
            BuildKeys(root.transform, layout);
        else
            Debug.LogError("[KeyboardProp] Resources/KeyboardLayout.json missing or unreadable; keyboard has no keys.");

        // Trackpad and desk are separate objects (own roots) so each can be moved
        // alone; ArrangeAroundKeyboard puts them next to / under the keyboard.
        _trackpadPart = new GameObject("Trackpad Prop").transform;
        GameObject trackpad = AddMesh(_trackpadPart, "Trackpad", trackpadMaterial != null ? trackpadMaterial : bodyMaterial,
            RoundedSlab(TrackpadWidth, BodyHeight, KeyboardDepth, BodyCorner), Vector3.zero);
        _trackpad = new KeyVisual { renderers = new Renderer[] { trackpad.GetComponent<MeshRenderer>() } };

        // The desk: top surface at y = 0 of its root, origin at its front-left corner.
        _deskPart = new GameObject("Desk Prop").transform;
        _deskSlab = AddBox(_deskPart, "Desk", deskMaterial != null ? deskMaterial : bodyMaterial,
            new Vector3(deskSize.x * 0.5f, -deskSize.y * 0.5f, deskSize.z * 0.5f), deskSize).transform;

        return root;
    }

    /// <summary>
    /// Adds every key from the layout.
    /// </summary>
    /// <param name="parent">The model root.</param>
    /// <param name="layout">The parsed layout file.</param>
    private void BuildKeys(Transform parent, LayoutFile layout)
    {
        float unit = layout.unitMetres;
        float gap = layout.gapMetres;
        float rowsUnits = 0f;
        foreach (RowDef row in layout.rows) rowsUnits += row.h;
        const float RowUnits = 14.5f;
        float left = (KeyboardWidth - RowUnits * unit) * 0.5f;
        float back = KeyboardDepth - (KeyboardDepth - rowsUnits * unit) * 0.5f;

        float rowTopUnits = 0f;   // distance from the back of the key area, in units
        foreach (RowDef row in layout.rows)
        {
            float xUnits = 0f;
            foreach (KeyDef key in row.keys)
            {
                if (key.stack != null && key.stack.Length > 0)
                {
                    float half = row.h / key.stack.Length;
                    for (int i = 0; i < key.stack.Length; i++)
                        AddKey(parent, key.stack[i].name, key.stack[i].code, xUnits, rowTopUnits + half * i, key.w, half, unit, gap, left, back, rowsUnits);
                }
                else
                {
                    AddKey(parent, key.name, key.code, xUnits, rowTopUnits, key.w, row.h, unit, gap, left, back, rowsUnits);
                }
                xUnits += key.w;
            }
            rowTopUnits += row.h;
        }
    }

    /// <summary>
    /// Adds one key: a cap box and a thin top showing its legend.
    /// </summary>
    /// <param name="parent">The model root.</param>
    /// <param name="name">Key name (for the object name).</param>
    /// <param name="code">macOS key code, or -1.</param>
    /// <param name="xUnits">Cell's left edge in units from the left of the key area.</param>
    /// <param name="topUnits">Cell's back edge in units from the back of the key area.</param>
    /// <param name="wUnits">Cell width in units.</param>
    /// <param name="hUnits">Cell depth in units.</param>
    /// <param name="unit">Metres per unit.</param>
    /// <param name="gap">Gap between caps in metres.</param>
    /// <param name="left">x of the key area's left edge (metres).</param>
    /// <param name="back">z of the key area's back edge (metres).</param>
    /// <param name="rowsUnits">Depth of the key area in units (the texture's height).</param>
    private void AddKey(Transform parent, string name, int code, float xUnits, float topUnits, float wUnits, float hUnits,
        float unit, float gap, float left, float back, float rowsUnits)
    {
        float capW = wUnits * unit - gap, capD = hUnits * unit - gap;
        float centreX = left + (xUnits + wUnits * 0.5f) * unit;
        float centreZ = back - (topUnits + hUnits * 0.5f) * unit;

        GameObject cap = AddBox(parent, "Key " + name, keyMaterial,
            new Vector3(centreX, BodyHeight + KeyHeight * 0.5f, centreZ), new Vector3(capW, KeyHeight, capD));

        // The legend top: the cap's rectangle in the texture (made with the same layout
        // and the same gap by tools/make-key-legends.swift). u runs left to right over
        // 14.5 units, v from the bottom; the back row is at the top of the texture.
        float g = gap / unit * 0.5f;
        float u0 = (xUnits + g) / 14.5f, u1 = (xUnits + wUnits - g) / 14.5f;
        float vTop = 1f - (topUnits + g) / rowsUnits, vBottom = 1f - (topUnits + hUnits - g) / rowsUnits;
        var mesh = new Mesh { name = "Legend " + name };
        float hw = capW * 0.5f, hd = capD * 0.5f;
        mesh.vertices = new[] { new Vector3(-hw, 0, -hd), new Vector3(-hw, 0, hd), new Vector3(hw, 0, hd), new Vector3(hw, 0, -hd) };
        mesh.uv = new[] { new Vector2(u0, vBottom), new Vector2(u0, vTop), new Vector2(u1, vTop), new Vector2(u1, vBottom) };
        mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        GameObject top = AddMesh(parent, "Legend " + name, legendMaterial != null ? legendMaterial : keyMaterial, mesh,
            new Vector3(centreX, BodyHeight + KeyHeight + 0.0002f, centreZ));

        if (code >= 0)
            _keyCentres[code] = new Vector3(centreX, BodyHeight + KeyHeight, centreZ);
        if (code >= 0)
            _keys[code] = new KeyVisual { renderers = new Renderer[] { cap.GetComponent<MeshRenderer>(), top.GetComponent<MeshRenderer>() } };
    }

    /// <summary>
    /// Makes a slab with rounded corners (seen from above), standing on y = 0,
    /// spanning x 0..width and z 0..depth.
    /// </summary>
    /// <param name="width">Size along x (metres).</param>
    /// <param name="height">Thickness (metres).</param>
    /// <param name="depth">Size along z (metres).</param>
    /// <param name="radius">Corner radius (metres).</param>
    /// <returns>The mesh.</returns>
    private static Mesh RoundedSlab(float width, float height, float depth, float radius)
    {
        const int Segments = 6;
        // Outline, counter-clockwise seen from above, starting at the front-right corner arc.
        var outline = new List<Vector2>();
        Vector2[] centres = { new Vector2(width - radius, radius), new Vector2(width - radius, depth - radius),
                              new Vector2(radius, depth - radius), new Vector2(radius, radius) };
        for (int c = 0; c < 4; c++)
        {
            float start = -90f + 90f * c;
            for (int i = 0; i <= Segments; i++)
            {
                float a = (start + 90f * i / Segments) * Mathf.Deg2Rad;
                outline.Add(centres[c] + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius);
            }
        }

        var vertices = new List<Vector3>();
        var triangles = new List<int>();
        int n = outline.Count;
        // Top and bottom: fans around the centre.
        Vector3 middle = new Vector3(width * 0.5f, 0f, depth * 0.5f);
        foreach (float y in new[] { height, 0f })
        {
            int centre = vertices.Count;
            vertices.Add(middle + Vector3.up * y);
            for (int i = 0; i < n; i++)
                vertices.Add(new Vector3(outline[i].x, y, outline[i].y));
            for (int i = 0; i < n; i++)
            {
                int a = centre + 1 + i, b = centre + 1 + (i + 1) % n;
                // Top faces up (clockwise from above in Unity's left-handed space), bottom faces down.
                if (y > 0f) { triangles.Add(centre); triangles.Add(b); triangles.Add(a); }
                else { triangles.Add(centre); triangles.Add(a); triangles.Add(b); }
            }
        }
        // Sides: one quad per outline edge, with its own vertices so the normals stay sharp at the rims.
        for (int i = 0; i < n; i++)
        {
            Vector2 p = outline[i], q = outline[(i + 1) % n];
            int v = vertices.Count;
            vertices.Add(new Vector3(p.x, 0f, p.y));
            vertices.Add(new Vector3(q.x, 0f, q.y));
            vertices.Add(new Vector3(q.x, height, q.y));
            vertices.Add(new Vector3(p.x, height, p.y));
            triangles.AddRange(new[] { v, v + 2, v + 1, v, v + 3, v + 2 });
        }

        var mesh = new Mesh { name = "Rounded Slab" };
        mesh.SetVertices(vertices);
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    /// <summary>
    /// Adds an object that draws a mesh.
    /// </summary>
    /// <param name="parent">Parent transform.</param>
    /// <param name="name">Object name.</param>
    /// <param name="material">Material.</param>
    /// <param name="mesh">The mesh.</param>
    /// <param name="position">Local position.</param>
    /// <returns>The new object.</returns>
    private static GameObject AddMesh(Transform parent, string name, Material material, Mesh mesh, Vector3 position)
    {
        var obj = new GameObject(name);
        obj.transform.SetParent(parent, false);
        obj.transform.localPosition = position;
        obj.AddComponent<MeshFilter>().sharedMesh = mesh;
        MeshRenderer renderer = obj.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return obj;
    }

    /// <summary>
    /// Adds one box (a scaled cube without a collider).
    /// </summary>
    /// <param name="parent">Parent transform.</param>
    /// <param name="name">Object name.</param>
    /// <param name="material">Material to draw it with.</param>
    /// <param name="centre">Centre in the parent's local space (metres).</param>
    /// <param name="size">Size in metres.</param>
    /// <returns>The new object.</returns>
    private static GameObject AddBox(Transform parent, string name, Material material, Vector3 centre, Vector3 size)
    {
        GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        box.name = name;
        Destroy(box.GetComponent<Collider>());
        box.transform.SetParent(parent, false);
        box.transform.localPosition = centre;
        box.transform.localScale = size;
        if (material != null)
            box.GetComponent<MeshRenderer>().sharedMaterial = material;
        box.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return box;
    }
}
