// -----------------------------------------------------------------------------
// TransformGizmo.cs
//
// What this file is for:
//   A move / rotate / size gizmo like Bambu Studio's (2026-11-27), for
//   the screen, keyboard, trackpad and desk. Shown on every UNLOCKED part while
//   the menu's "Edit mode" is on (TransformGizmo.EditMode); the simple bars and
//   balls (PropHandles, ScreenMover) hide meanwhile.
//     - three arrows: red = X (left/right), green = Y (up/down), blue = Z
//       (forward/back), along the room's axes as seen from where the user faced
//       when edit mode was switched on. Grab one to move the part ONLY along it.
//     - three rings to turn the part: yellow = about the vertical (turn left/
//       right), pink = about the part's own left-right line (tilt forward/back),
//       cyan = about the line through its face (roll). Grab a ring and move the
//       hand around it.
//     - a white cube: grab it to size the part (screen: width; desk: width and
//       depth; keyboard/trackpad: overall scale).
//     - the desk: two orange bars on its right and far edges set width and
//       depth separately.
//     - screens of extra desktops only: two orange bars on the right and top
//       edges set width and height separately (any rectangle). The Mac then gives
//       that desktop a matching resolution, so the picture is never stretched
//       (2026-11-27). The main screen mirrors the real Mac display, so
//       it keeps that display's shape.
//   While dragging, only the handle being used stays visible ("isolate"), so it
//   is clear what is changing. Grab = point at a handle and pinch, or pinch with
//   the fingers on it. A finished drag saves the layout (WorkspaceStore).
//
//   Each gizmo works on a "target" given as functions (where it is, move it,
//   how big, resize it), so the same code serves all four parts. KeyboardProp
//   and MakeTestScene set those up.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using UnityEngine;

/// <summary>
/// One move/rotate/size gizmo for one part.
/// </summary>
[DefaultExecutionOrder(-11)]
public class TransformGizmo : MonoBehaviour
{
    /// <summary>Menu switch: show gizmos (and hide the simple handles).</summary>
    public static bool EditMode;

    /// <summary>True this frame when a hand is on any gizmo (HandPointer stays quiet).</summary>
    public static bool HandBusy => _busyFrame == Time.frameCount;
    private static int _busyFrame = -1;

    /// <summary>Only one gizmo handle is held at a time.</summary>
    private static TransformGizmo _holder;

    /// <summary>The axes the arrows use: chosen from the user's facing when edit mode turned on.</summary>
    private static Quaternion _axes = Quaternion.identity;
    private static bool _axesSet;

    /// <summary>The part: where its centre is and how it is turned (world).</summary>
    public Func<Pose> getPose;
    /// <summary>Moves/turns the part so its centre is at the given pose.</summary>
    public Action<Pose> setPose;
    /// <summary>The part's size measure (screen width, desk width, or scale 1 = real size).</summary>
    public Func<float> getSize;
    /// <summary>Applies a new size measure.</summary>
    public Action<float> setSize;
    /// <summary>Whether the part is locked (no gizmo then).</summary>
    public Func<bool> isLocked;
    /// <summary>Optional: the part's width and height in metres (shows the edge handles when set).</summary>
    public Func<Vector2> getShape;
    /// <summary>Optional: applies a new width and height.</summary>
    public Action<Vector2> setShape;
    /// <summary>Optional: called when an edge handle is let go (the Mac reshapes the desktop then).</summary>
    public Action onShapeDone;
    /// <summary>
    /// True for flat parts (the desk): the second edge bar sets the DEPTH, on the far edge
    /// along the part's forward, instead of the height on the top edge (screens).
    /// </summary>
    public bool shapeIsDepth;
    /// <summary>How far the arrows reach from the centre, in metres.</summary>
    public float reach = 0.12f;

    /// <summary>Material for the handles (URP Lit; colour per handle).</summary>
    public Material handleMaterial;

    /// <summary>
    /// Handle objects: 0..2 arrows (x, y, z), 3 turn ring, 4 size cube, 5 tilt ring, 6 roll ring,
    /// 7 width bar, 8 height bar; and their base colours.
    /// </summary>
    private const int Count = 9;
    private readonly Transform[] _handles = new Transform[Count];
    private readonly Renderer[] _renderers = new Renderer[Count];
    private static readonly Color[] Colours =
    {
        new Color(0.95f, 0.3f, 0.3f), new Color(0.35f, 0.85f, 0.4f), new Color(0.3f, 0.5f, 1f),
        new Color(1f, 0.85f, 0.25f), new Color(0.92f, 0.92f, 0.95f), new Color(1f, 0.45f, 0.8f),
        new Color(0.3f, 0.9f, 0.95f), new Color(1f, 0.6f, 0.2f), new Color(1f, 0.6f, 0.2f),
    };

    /// <summary>True for the three rings.</summary>
    private static bool IsRing(int i) => i == 3 || i == 5 || i == 6;
    private MaterialPropertyBlock _block;

    /// <summary>The held handle (-1 none), the hand, and the state at grab time.</summary>
    private int _held = -1;
    private bool _holdRight, _byRay;
    private Pose _startPose;
    private float _startSize, _startAlong, _rayDistance;
    private Vector3 _startPoint;
    private Vector2 _startShape;

    /// <summary>Builds the handles (hidden until edit mode).</summary>
    private void Start()
    {
        _block = new MaterialPropertyBlock();
        for (int i = 0; i < 3; i++)
            _handles[i] = MakeArrow(i);
        _handles[3] = MakeRing(RingRadius(3));
        _handles[4] = MakeBox("Size", Vector3.one * 0.022f);
        _handles[5] = MakeRing(RingRadius(5));
        _handles[6] = MakeRing(RingRadius(6));
        _handles[7] = MakeBox("Width", new Vector3(0.015f, 0.09f, 0.015f));
        _handles[8] = MakeBox("Height", new Vector3(0.09f, 0.015f, 0.015f));
        for (int i = 0; i < Count; i++)
            _renderers[i] = _handles[i].GetComponentInChildren<Renderer>();
        SetVisible(false);
    }

    /// <summary>Shows/hides, hovers, grabs and drags.</summary>
    private void Update()
    {
        bool show = EditMode && getPose != null && (isLocked == null || !isLocked());
        if (!EditMode) _axesSet = false;
        if (show && !_axesSet && Camera.main != null)
        {
            // Arrow axes: the user's facing (level) when edit mode turned on, like a 3D view's axes.
            Vector3 forward = Vector3.ProjectOnPlane(Camera.main.transform.forward, Vector3.up);
            _axes = forward.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(forward.normalized, Vector3.up) : Quaternion.identity;
            _axesSet = true;
        }
        if (!show)
        {
            if (_holder == this) _holder = null;
            _held = -1;
            SetVisible(false);
            return;
        }

        Pose pose = getPose();
        PlaceHandles(pose);

        if (_held >= 0)
        {
            Drag(pose);
            return;
        }

        int hovered = -1;
        foreach (bool right in new[] { true, false })
        {
            HandInput.State hand = HandInput.Get(right);
            if (!hand.tracked || (_holder != null && _holder != this) || HandInput.PalmTowardsFace(right)) continue;
            int handle = Hit(hand, out bool byRay, out float distance);
            if (handle < 0) continue;
            hovered = handle;
            _busyFrame = Time.frameCount;
            if (HandInput.PinchStarted(right) && _holder == null)
            {
                _holder = this;
                _held = handle;
                _holdRight = right;
                _byRay = byRay;
                _rayDistance = distance;
                _startPose = pose;
                _startSize = getSize != null ? getSize() : 1f;
                _startPoint = GrabPoint(hand);
                _startAlong = Vector3.Dot(_startPoint - pose.position, DragDirection(handle, pose));
                _startShape = getShape != null ? getShape() : Vector2.one;
                QSLog.Action(name + " gizmo grabbed: " + HandleName(handle));
                return;
            }
        }
        Colour(hovered, -1);
        SetVisible(true);
    }

    /// <summary>
    /// Applies the drag of the held handle, until the pinch ends.
    /// </summary>
    /// <param name="pose">The part's current pose.</param>
    private void Drag(Pose pose)
    {
        _busyFrame = Time.frameCount;
        HandInput.State hand = HandInput.Get(_holdRight);
        if (!hand.tracked || !hand.indexPinch)
        {
            QSLog.Action(name + " gizmo let go (" + HandleName(_held) + "): at " + QSLog.P(pose.position)
                + ", turn " + pose.rotation.eulerAngles.y.ToString("F0") + " deg, size " + (getSize != null ? getSize().ToString("F2") : "-"));
            if (_held >= 7 && onShapeDone != null) onShapeDone();
            _held = -1;
            _holder = null;
            if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
            return;
        }
        Vector3 point = GrabPoint(hand);
        if (_held < 3)
        {
            // Move along one axis only.
            Vector3 axis = Axis(_held);
            float along = Vector3.Dot(point - _startPose.position, axis);
            setPose(new Pose(_startPose.position + axis * (along - _startAlong), _startPose.rotation));
        }
        else if (IsRing(_held))
        {
            // Turn about the ring's axis by the angle the hand has gone round it.
            Vector3 axis = RingAxis(_held, _startPose);
            Vector3 from = Vector3.ProjectOnPlane(_startPoint - _startPose.position, axis);
            Vector3 to = Vector3.ProjectOnPlane(point - _startPose.position, axis);
            if (from.sqrMagnitude > 0.0001f && to.sqrMagnitude > 0.0001f)
            {
                float delta = Vector3.SignedAngle(from, to, axis);
                setPose(new Pose(_startPose.position, Quaternion.AngleAxis(delta, axis) * _startPose.rotation));
            }
        }
        else if (_held >= 7 && setShape != null)
        {
            // Width (7) or height (8): both edges move apart, the centre stays.
            float along = Vector3.Dot(point - _startPose.position, DragDirection(_held, _startPose));
            float change = 2f * (along - _startAlong);
            // Width (7) or height/depth (8).
            setShape(_held == 7 ? new Vector2(Mathf.Max(0.2f, _startShape.x + change), _startShape.y)
                                : new Vector2(_startShape.x, Mathf.Max(0.15f, _startShape.y + change)));
        }
        else if (getSize != null && setSize != null)
        {
            // Size: by how much farther from (or nearer to) the centre the hand is than at the start.
            float start = Vector3.Distance(_startPoint, _startPose.position);
            float now = Vector3.Distance(point, _startPose.position);
            if (start > 0.01f) setSize(_startSize * Mathf.Clamp(now / start, 0.25f, 4f));
        }
        Colour(-1, _held);
        // Isolate: only the handle in use stays visible.
        for (int i = 0; i < Count; i++) _handles[i].gameObject.SetActive(i == _held);
    }

    /// <summary>
    /// Which handle a hand is on: by pointing (ray passes within 3 cm) or by fingers (pinch point within 4 cm).
    /// </summary>
    /// <param name="hand">The hand.</param>
    /// <param name="byRay">True when found by pointing.</param>
    /// <param name="distance">Ray length to the handle (pointing).</param>
    /// <returns>Handle index, or -1.</returns>
    private int Hit(HandInput.State hand, out bool byRay, out float distance)
    {
        byRay = false;
        distance = 0f;
        int best = -1;
        float bestScore = float.MaxValue;
        Pose pose = getPose();
        for (int i = 0; i < Count; i++)
        {
            if (i >= 7 && !ShapeHandlesOn) continue;
            if (IsRing(i))
            {
                // Rings: how far the fingers / the ray's crossing of the ring's plane are from the circle.
                Vector3 axis = RingAxis(i, pose);
                float radius = RingRadius(i);
                Vector3 offset = hand.pinchPoint - pose.position;
                float height = Vector3.Dot(offset, axis);
                float fingerOff = new Vector2(Vector3.ProjectOnPlane(offset, axis).magnitude - radius, height).magnitude;
                if (fingerOff < 0.03f && fingerOff < bestScore) { best = i; bestScore = fingerOff; byRay = false; }
                var plane = new Plane(axis, pose.position);
                if (plane.Raycast(hand.ray, out float enter) && enter > 0f)
                {
                    float rayOff = Mathf.Abs(Vector3.Distance(hand.ray.GetPoint(enter), pose.position) - radius);
                    if (rayOff < 0.02f && rayOff + 0.05f < bestScore) { best = i; bestScore = rayOff + 0.05f; byRay = true; distance = enter; }
                }
                continue;
            }
            Vector3 centre = HandleCentre(i);
            float finger = Vector3.Distance(hand.pinchPoint, centre);
            if (finger < 0.04f && finger < bestScore) { best = i; bestScore = finger; byRay = false; }
            float along = Vector3.Dot(centre - hand.ray.origin, hand.ray.direction);
            if (along <= 0f) continue;
            float off = Vector3.Distance(hand.ray.origin + hand.ray.direction * along, centre);
            if (off < 0.03f && off + 0.05f < bestScore) { best = i; bestScore = off + 0.05f; byRay = true; distance = along; }
        }
        return best;
    }

    /// <summary>The hand's grab point: along the ray at the grab distance, or the pinch point.</summary>
    /// <param name="hand">The hand.</param>
    /// <returns>World point.</returns>
    private Vector3 GrabPoint(HandInput.State hand) => _byRay ? hand.ray.GetPoint(_rayDistance) : hand.pinchPoint;

    /// <summary>World direction of arrow i (0 x, 1 y, 2 z).</summary>
    /// <param name="i">Arrow index.</param>
    /// <returns>Unit direction.</returns>
    private static Vector3 Axis(int i) => _axes * (i == 0 ? Vector3.right : i == 1 ? Vector3.up : Vector3.forward);

    /// <summary>True when this part has width/height handles (getShape and setShape set).</summary>
    private bool ShapeHandlesOn => getShape != null && setShape != null;

    /// <summary>
    /// The axis a ring turns about: 3 = vertical, 5 = the part's own left-right line (tilt),
    /// 6 = the line through its face (roll).
    /// </summary>
    /// <param name="i">Ring index.</param>
    /// <param name="pose">The part's pose.</param>
    /// <returns>Unit axis (world).</returns>
    private static Vector3 RingAxis(int i, Pose pose) =>
        i == 3 ? Vector3.up : i == 5 ? pose.rotation * Vector3.right : pose.rotation * Vector3.forward;

    /// <summary>Ring radius in metres (different per ring so they don't sit on each other).</summary>
    /// <param name="i">Ring index.</param>
    /// <returns>Metres.</returns>
    private float RingRadius(int i) => reach * (i == 3 ? 0.8f : i == 5 ? 0.95f : 1.1f);

    /// <summary>
    /// The direction a handle is dragged along: an arrow's axis, the part's right (width bar)
    /// or up (height bar; forward = depth for the desk); zero for the others.
    /// </summary>
    /// <param name="i">Handle index.</param>
    /// <param name="pose">The part's pose.</param>
    /// <returns>Unit direction or zero.</returns>
    private Vector3 DragDirection(int i, Pose pose) =>
        i < 3 ? Axis(i) : i == 7 ? pose.rotation * Vector3.right
        : i == 8 ? pose.rotation * (shapeIsDepth ? Vector3.forward : Vector3.up) : Vector3.zero;

    /// <summary>Where handle i's grab spot is (world).</summary>
    /// <param name="i">Handle index.</param>
    /// <returns>World point.</returns>
    private Vector3 HandleCentre(int i) => _handles[i].position + (i < 3 ? Axis(i) * reach * 0.5f : Vector3.zero);

    /// <summary>
    /// Puts the handles around the part's centre: arrows from the centre, the
    /// ring around it, the size cube up and to the right.
    /// </summary>
    /// <param name="pose">The part's pose.</param>
    private void PlaceHandles(Pose pose)
    {
        for (int i = 0; i < 3; i++)
            _handles[i].SetPositionAndRotation(pose.position, Quaternion.LookRotation(Axis(i), i == 1 ? _axes * Vector3.forward : Vector3.up));
        _handles[3].SetPositionAndRotation(pose.position, Quaternion.identity);
        _handles[4].position = pose.position + (Axis(0) + Axis(1)) * reach * 0.75f;
        _handles[4].rotation = _axes;
        // Tilt and roll rings: their flat side faces along their axis.
        _handles[5].SetPositionAndRotation(pose.position, Quaternion.FromToRotation(Vector3.up, RingAxis(5, pose)));
        _handles[6].SetPositionAndRotation(pose.position, Quaternion.FromToRotation(Vector3.up, RingAxis(6, pose)));
        // Width and height bars just outside the right and top edges.
        Vector2 shape = getShape != null ? getShape() : Vector2.zero;
        _handles[7].SetPositionAndRotation(pose.position + pose.rotation * Vector3.right * (shape.x * 0.5f + 0.03f), pose.rotation);
        _handles[8].SetPositionAndRotation(pose.position + DragDirection(8, pose) * (shape.y * 0.5f + 0.03f), pose.rotation);
    }

    /// <summary>Shows or hides all handles.</summary>
    /// <param name="visible">True to show.</param>
    private void SetVisible(bool visible)
    {
        for (int i = 0; i < Count; i++)
            if (_handles[i] != null) _handles[i].gameObject.SetActive(visible && (i < 7 || ShapeHandlesOn));
    }

    /// <summary>Colours the handles: hovered or held brighter.</summary>
    /// <param name="hovered">Hovered handle or -1.</param>
    /// <param name="held">Held handle or -1.</param>
    private void Colour(int hovered, int held)
    {
        for (int i = 0; i < Count; i++)
        {
            if (_renderers[i] == null) continue;
            Color colour = Colours[i];
            if (i == hovered || i == held) colour = Color.Lerp(colour, Color.white, 0.45f);
            _block.SetColor("_BaseColor", colour);
            foreach (Renderer r in _handles[i].GetComponentsInChildren<Renderer>())
                r.SetPropertyBlock(_block);
        }
    }

    /// <summary>Readable name of a handle, for the action log.</summary>
    /// <param name="i">Handle index.</param>
    /// <returns>The name.</returns>
    private static string HandleName(int i) =>
        new[] { "X arrow", "Y arrow", "Z arrow", "turn ring", "size cube", "tilt ring", "roll ring", "width bar", "height bar" }[i];

    /// <summary>
    /// Makes one arrow: a thin shaft and a box head at the end, pointing along local +z.
    /// </summary>
    /// <param name="i">0 x, 1 y, 2 z.</param>
    /// <returns>The arrow's root.</returns>
    private Transform MakeArrow(int i)
    {
        var root = new GameObject(name + " Gizmo " + "XYZ"[i]).transform;
        root.SetParent(transform, false);
        Transform shaft = MakeBox("Shaft", new Vector3(0.006f, 0.006f, reach), root);
        shaft.localPosition = new Vector3(0f, 0f, reach * 0.5f);
        Transform head = MakeBox("Head", new Vector3(0.018f, 0.018f, 0.025f), root);
        head.localPosition = new Vector3(0f, 0f, reach);
        head.localRotation = Quaternion.Euler(0f, 0f, 45f);
        return root;
    }

    /// <summary>Makes a ring: 24 small boxes in a flat circle (flat side facing local up).</summary>
    /// <param name="radius">Ring radius in metres.</param>
    /// <returns>The ring's root.</returns>
    private Transform MakeRing(float radius)
    {
        var root = new GameObject(name + " Gizmo Ring").transform;
        root.SetParent(transform, false);
        const int Segments = 24;
        for (int k = 0; k < Segments; k++)
        {
            float angle = k * 360f / Segments;
            Transform piece = MakeBox("Ring", new Vector3(2f * Mathf.PI * radius / Segments, 0.005f, 0.005f), root);
            piece.localRotation = Quaternion.Euler(0f, angle, 0f);
            piece.localPosition = piece.localRotation * new Vector3(0f, 0f, radius);
        }
        return root;
    }

    /// <summary>
    /// Makes one box (no collider).
    /// </summary>
    /// <param name="boxName">Object name.</param>
    /// <param name="size">Size in metres.</param>
    /// <param name="parent">Parent (this object when null).</param>
    /// <returns>The box's transform.</returns>
    private Transform MakeBox(string boxName, Vector3 size, Transform parent = null)
    {
        GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        box.name = boxName;
        Destroy(box.GetComponent<Collider>());
        box.transform.SetParent(parent != null ? parent : transform, false);
        box.transform.localScale = size;
        Renderer renderer = box.GetComponent<Renderer>();
        if (handleMaterial != null) renderer.sharedMaterial = handleMaterial;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return box.transform;
    }

    /// <summary>Lets go when disabled.</summary>
    private void OnDisable()
    {
        if (_holder == this) _holder = null;
        _held = -1;
    }
}
