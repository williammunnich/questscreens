// -----------------------------------------------------------------------------
// ScreenMover.cs
//
// What this file is for:
//   Lets the hands move a floating screen, the same way windows are moved in
//   the Quest's own menus: a small bar sits under the screen; point at it,
//   pinch (index finger + thumb) and move the hand, and the screen follows.
//   Moving the hand towards or away from the body pulls or pushes the screen.
//   The screen keeps facing the user. Let go to drop it.
//
//   Resizing: a small square sits at the screen's bottom-right corner. Point at
//   it, pinch and move the hand: the screen grows or shrinks (it keeps its
//   shape; the top-left corner stays where it is).
//
//   Closing: a small red square right of the bar. Point and pinch: the screen
//   closes (ScreenStreamer.Close); the headset menu's "Add screen" brings it back.
//
//   While a hand points at a bar or holds a screen, HandPointer.cs does not
//   send mouse input (ScreenMover.HandBusy), so moving never clicks the Mac.
//
//   Put it on the same object as a quad ScreenStreamer.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using UnityEngine;
using UnityEngine.XR.Hands;

/// <summary>
/// The grab bar under one screen, and moving the screen with it.
/// Runs before HandPointer (execution order -10) so HandBusy is current when HandPointer reads it.
/// </summary>
[DefaultExecutionOrder(-10)]
[RequireComponent(typeof(ScreenStreamer))]
public class ScreenMover : MonoBehaviour
{
    /// <summary>True this frame when any hand points at a grab bar or holds a screen.</summary>
    public static bool HandBusy => _busyFrame == Time.frameCount;

    /// <summary>The frame in which a mover last reported a busy hand.</summary>
    private static int _busyFrame = -1;

    /// <summary>The hand currently holding any screen: 1 = right, 0 = left, -1 = none (one screen moves at a time).</summary>
    private static int _globalGrabber = -1;

    /// <summary>Material for the bar (white). Its colour is brightened while pointed at.</summary>
    public Material barMaterial;

    /// <summary>Bar size in metres, and its gap below the screen's bottom edge.</summary>
    public Vector3 barSize = new Vector3(0.24f, 0.018f, 0.01f);
    public float barGap = 0.06f;

    /// <summary>When true the bar and corner are hidden and the screen cannot be moved or resized (menu's Lock screen).</summary>
    public bool locked;

    /// <summary>How strongly moving the hand towards/away from the body pulls/pushes the screen.</summary>
    public float pushPullStrength = 3f;

    /// <summary>Every screen's mover, for the menu's "Lock all screens".</summary>
    public static readonly System.Collections.Generic.List<ScreenMover> All = new System.Collections.Generic.List<ScreenMover>();

    /// <summary>The screen this bar moves.</summary>
    private ScreenStreamer _screen;

    /// <summary>The bar object (child of the screen's layer object).</summary>
    private Transform _bar;

    /// <summary>The resize handle at the bottom-right corner, its renderer, and its size in metres.</summary>
    private Transform _corner;
    private MeshRenderer _cornerRenderer;
    private const float CornerSize = 0.05f;

    /// <summary>The close button right of the bar, and its renderer.</summary>
    private Transform _close;
    private MeshRenderer _closeRenderer;
    private const float CloseSize = 0.035f;

    /// <summary>True while the holding hand resizes (corner) rather than moves (bar).</summary>
    private bool _resizing;

    /// <summary>At resize start: the top-left corner (world) that stays put.</summary>
    private Vector3 _resizeAnchor;

    /// <summary>The bar's renderer and colour block, for the hover highlight.</summary>
    private MeshRenderer _barRenderer;
    private MaterialPropertyBlock _block;

    /// <summary>The hand holding this screen: 1 = right, 0 = left, -1 = none.</summary>
    private int _grabber = -1;

    /// <summary>At grab start: ray distance to the bar, screen offset from the hit point, hand-to-head distance.</summary>
    private float _grabDistance;
    private Vector3 _grabOffset;
    private float _grabHandToHead;

    /// <summary>Finds the screen and gives it a move/rotate/size gizmo (TransformGizmo.cs).</summary>
    private void Awake()
    {
        _screen = GetComponent<ScreenStreamer>();
        All.Add(this);
        _block = new MaterialPropertyBlock();
        TransformGizmo gizmo = gameObject.AddComponent<TransformGizmo>();
        gizmo.handleMaterial = barMaterial;
        gizmo.reach = 0.2f;
        // No gizmo on a hidden screen (closed, or an extra desktop the Mac isn't running): those
        // showed as gizmos floating on nothing in edit mode (2026-11-27).
        gizmo.isLocked = () => locked || !_screen.Live;
        gizmo.getPose = () => _screen.ScreenTransform != null
            ? new Pose(_screen.ScreenTransform.position, _screen.ScreenTransform.rotation) : new Pose(transform.position, transform.rotation);
        gizmo.setPose = pose => _screen.MoveTo(pose.position, pose.rotation);
        gizmo.getSize = () => _screen.screenWidthMetres;
        gizmo.setSize = width => _screen.SetWidth(width);
        // Any rectangle, for extra desktops only (the main screen mirrors the real display's shape).
        if (_screen.desktopNumber > 0)
        {
            gizmo.getShape = () => _screen.ScreenSize;
            gizmo.setShape = size => _screen.SetShape(size.x, size.x / size.y);
            gizmo.onShapeDone = () =>
            {
                if (HandPointer.Instance == null) return;
                HandPointer.Instance.Send("{\"type\":\"reshape\",\"screen\":" + _screen.desktopNumber
                    + ",\"aspect\":" + _screen.aspect.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "}");
                QSLog.Action(name + " reshaped to aspect " + _screen.aspect.ToString("F2"));
            };
        }
    }

    /// <summary>Makes the bar once the screen exists, then handles pointing and moving.</summary>
    private void Update()
    {
        Transform screen = _screen.ScreenTransform;
        if (screen == null)
            return;
        if (_bar == null)
            CreateBar(screen);
        // Hidden while locked, and in edit mode (the gizmo is used then, TransformGizmo.cs).
        // Also hidden while the screen itself is (an extra desktop the Mac isn't running).
        bool hidden = locked || TransformGizmo.EditMode || !_screen.Live;
        _bar.gameObject.SetActive(!hidden);
        _corner.gameObject.SetActive(!hidden);
        _close.gameObject.SetActive(!hidden);
        if (hidden)
        {
            if (_grabber >= 0) { _grabber = -1; _globalGrabber = -1; }
            return;
        }
        PlaceCorner();
        // Follow size changes made elsewhere (the menu's bigger/smaller buttons).
        _bar.localPosition = new Vector3(0f, -(_screen.ScreenSize.y * 0.5f + barGap), 0f);
        _close.localPosition = _bar.localPosition + new Vector3(barSize.x * 0.5f + 0.05f, 0f, 0f);

        if (_grabber >= 0)
        {
            if (_resizing) Resize(screen); else Move(screen);
            return;
        }

        // Is a hand pointing at the bar or the corner? (The right hand wins when both do.)
        int pointing = -1;
        bool onCorner = false, onClose = false;
        Vector3 hit = default;
        float distance = 0f;
        foreach (int hand in new[] { 1, 0 })
        {
            if (hand == _globalGrabber || HandInput.PalmTowardsFace(hand == 1))
                continue;
            if (TryHit(hand, screen, _close.localPosition, new Vector2(CloseSize, CloseSize), 0.015f, out hit, out distance))
            {
                pointing = hand;
                onClose = true;
                break;
            }
            if (TryHit(hand, screen, _corner.localPosition, new Vector2(CornerSize, CornerSize), 0.02f, out hit, out distance))
            {
                pointing = hand;
                onCorner = true;
                break;
            }
            if (TryHit(hand, screen, _bar.localPosition, new Vector2(barSize.x, barSize.y), 0.03f, out hit, out distance))
            {
                pointing = hand;
                break;
            }
        }
        SetHighlight(pointing >= 0 && !onCorner && !onClose, pointing >= 0 && onCorner);
        SetCloseHighlight(pointing >= 0 && onClose);
        if (pointing < 0)
            return;

        _busyFrame = Time.frameCount;
        if (onClose)
        {
            if (HandInput.PinchStarted(pointing == 1) && _globalGrabber < 0)
            {
                _screen.Close();
                if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
            }
            return;
        }
        // Grab only when the pinch starts here (not by sweeping a pinching hand over it).
        if (HandInput.PinchStarted(pointing == 1) && _globalGrabber < 0)
        {
            _grabber = pointing;
            _globalGrabber = pointing;
            _resizing = onCorner;
            QSLog.Action("screen " + (onCorner ? "resize" : "move") + " grabbed (" + (pointing == 1 ? "right" : "left") + " hand)");
            _grabDistance = distance;
            _grabOffset = screen.position - hit;
            _grabHandToHead = HandToHead(pointing);
            Vector2 size = _screen.ScreenSize;
            _resizeAnchor = screen.TransformPoint(new Vector3(-size.x * 0.5f, size.y * 0.5f, 0f));
        }
    }

    /// <summary>
    /// Resizes while the corner is held: the hand's ray, in the screen's plane,
    /// sets the new bottom-right corner; the top-left corner stays fixed.
    /// </summary>
    /// <param name="screen">The screen's transform.</param>
    private void Resize(Transform screen)
    {
        _busyFrame = Time.frameCount;
        if (!Held())
        {
            _grabber = -1;
            _globalGrabber = -1;
            _resizing = false;
            SetHighlight(false, false);
            QSLog.Action("screen resized to " + _screen.ScreenSize.x.ToString("F2") + " m wide");
            if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
            return;
        }
        Ray ray = HandInput.Get(_grabber == 1).ray;
        var plane = new Plane(screen.forward, screen.position);
        if (!plane.Raycast(ray, out float distance) || distance <= 0f)
            return;
        Vector3 corner = ray.GetPoint(distance);
        // Width from the diagonal's horizontal part, height follows the aspect.
        Vector3 diagonal = screen.InverseTransformVector(corner - _resizeAnchor);
        float aspect = _screen.aspect;
        float width = Mathf.Max(diagonal.x, -diagonal.y * aspect);
        _screen.SetWidth(width);
        Vector2 size = _screen.ScreenSize;
        // Keep the top-left corner where it was.
        Vector3 centre = _resizeAnchor + screen.right * (size.x * 0.5f) - screen.up * (size.y * 0.5f);
        _screen.MoveTo(centre, screen.rotation);
        _bar.localPosition = new Vector3(0f, -(size.y * 0.5f + barGap), 0f);
    }

    /// <summary>Keeps the resize square on the screen's bottom-right corner (just outside it).</summary>
    private void PlaceCorner()
    {
        if (_corner == null)
            return;
        Vector2 size = _screen.ScreenSize;
        _corner.localPosition = new Vector3(size.x * 0.5f + CornerSize * 0.3f, -size.y * 0.5f - CornerSize * 0.3f, 0f);
    }

    /// <summary>
    /// Follows the holding hand; drops the screen when the pinch ends.
    /// </summary>
    /// <param name="screen">The screen's transform.</param>
    private void Move(Transform screen)
    {
        _busyFrame = Time.frameCount;
        if (!Held())
        {
            _grabber = -1;
            _globalGrabber = -1;
            SetHighlight(false, false);
            QSLog.Action("screen moved to " + QSLog.P(screen.position));
            if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
            return;
        }

        // Push/pull: the ray length grows when the hand moves away from the head.
        float ratio = Mathf.Max(0.05f, HandToHead(_grabber) / Mathf.Max(0.05f, _grabHandToHead));
        float length = Mathf.Clamp(_grabDistance * Mathf.Pow(ratio, pushPullStrength), 0.3f, 8f);
        Ray handRay = HandInput.Get(_grabber == 1).ray;
        Vector3 origin = handRay.origin;
        Vector3 direction = handRay.direction;
        Vector3 position = origin + direction * length + _grabOffset;

        // Keep facing the user (level), like the screen's first placement.
        Camera cam = Camera.main;
        Vector3 facing = cam != null ? position - cam.transform.position : screen.forward;
        facing.y = 0f;
        if (facing.sqrMagnitude < 0.0001f)
            facing = screen.forward;
        _screen.MoveTo(position, Quaternion.LookRotation(facing.normalized, Vector3.up) * Quaternion.Euler(_screen.tiltDegrees, 0f, 0f));
    }

    /// <summary>
    /// Casts a hand's aim ray at a rectangle in the screen's plane (the bar or the corner).
    /// </summary>
    /// <param name="hand">The hand: 1 = right, 0 = left.</param>
    /// <param name="screen">The screen's transform.</param>
    /// <param name="centre">The rectangle's centre in the screen's local space.</param>
    /// <param name="size">The rectangle's width and height in metres.</param>
    /// <param name="slack">Extra room around it, in metres, so it is easy to aim at.</param>
    /// <param name="hit">Where the ray meets the screen plane (world).</param>
    /// <param name="distance">Ray length to that point.</param>
    /// <returns>True when the ray hits the rectangle.</returns>
    private bool TryHit(int hand, Transform screen, Vector3 centre, Vector2 size, float slack, out Vector3 hit, out float distance)
    {
        hit = default;
        distance = 0f;
        HandInput.State state = HandInput.Get(hand == 1);
        if (!state.tracked)
            return false;
        Ray ray = state.ray;
        var plane = new Plane(screen.forward, screen.position);
        if (!plane.Raycast(ray, out distance) || distance <= 0f)
            return false;
        hit = ray.GetPoint(distance);
        Vector3 local = screen.InverseTransformPoint(hit) - centre;
        return Mathf.Abs(local.x) < size.x * 0.5f + slack && Mathf.Abs(local.y) < size.y * 0.5f + slack;
    }

    /// <summary>
    /// Makes the bar under the screen (a flat white box, no collider).
    /// </summary>
    /// <param name="screen">The screen's transform.</param>
    private void CreateBar(Transform screen)
    {
        GameObject bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
        bar.name = name + " Grab Bar";
        Destroy(bar.GetComponent<Collider>());
        bar.transform.SetParent(screen, false);
        bar.transform.localPosition = new Vector3(0f, -(_screen.ScreenSize.y * 0.5f + barGap), 0f);
        bar.transform.localScale = barSize;
        _barRenderer = bar.GetComponent<MeshRenderer>();
        if (barMaterial != null)
            _barRenderer.sharedMaterial = barMaterial;
        _bar = bar.transform;

        GameObject corner = GameObject.CreatePrimitive(PrimitiveType.Cube);
        corner.name = name + " Resize Corner";
        Destroy(corner.GetComponent<Collider>());
        corner.transform.SetParent(screen, false);
        corner.transform.localScale = new Vector3(CornerSize, CornerSize, 0.01f);
        _cornerRenderer = corner.GetComponent<MeshRenderer>();
        if (barMaterial != null)
            _cornerRenderer.sharedMaterial = barMaterial;
        _corner = corner.transform;
        PlaceCorner();

        GameObject close = GameObject.CreatePrimitive(PrimitiveType.Cube);
        close.name = name + " Close Button";
        Destroy(close.GetComponent<Collider>());
        close.transform.SetParent(screen, false);
        close.transform.localScale = new Vector3(CloseSize, CloseSize, 0.01f);
        _closeRenderer = close.GetComponent<MeshRenderer>();
        if (barMaterial != null)
            _closeRenderer.sharedMaterial = barMaterial;
        _close = close.transform;
        SetHighlight(false, false);
        SetCloseHighlight(false);
    }

    /// <summary>
    /// Makes the close button brighter red while pointed at.
    /// </summary>
    /// <param name="pointed">True while a hand points at it.</param>
    private void SetCloseHighlight(bool pointed)
    {
        if (_closeRenderer == null) return;
        _block.SetColor("_BaseColor", pointed ? new Color(1f, 0.35f, 0.3f, 1f) : new Color(0.8f, 0.2f, 0.2f, 1f));
        _closeRenderer.SetPropertyBlock(_block);
    }

    /// <summary>
    /// Makes the bar or corner blue while pointed at or held, light grey otherwise.
    /// </summary>
    /// <param name="bar">True to highlight the bar.</param>
    /// <param name="corner">True to highlight the corner.</param>
    private void SetHighlight(bool bar, bool corner)
    {
        Color active = new Color(0.35f, 0.65f, 1f, 1f), idle = new Color(0.85f, 0.85f, 0.88f, 1f);
        bool holdingBar = _grabber >= 0 && !_resizing, holdingCorner = _grabber >= 0 && _resizing;
        if (_barRenderer != null)
        {
            _block.SetColor("_BaseColor", bar || holdingBar ? active : idle);
            _barRenderer.SetPropertyBlock(_block);
        }
        if (_cornerRenderer != null)
        {
            _block.SetColor("_BaseColor", corner || holdingCorner ? active : idle);
            _cornerRenderer.SetPropertyBlock(_block);
        }
    }

    /// <summary>
    /// Distance from the head to the hand's aim origin.
    /// </summary>
    /// <param name="hand">The hand: 1 = right, 0 = left.</param>
    /// <returns>Metres (1 if there is no camera).</returns>
    private static float HandToHead(int hand)
    {
        Camera cam = Camera.main;
        return cam == null ? 1f : Vector3.Distance(cam.transform.position, HandInput.Get(hand == 1).ray.origin);
    }

    /// <summary>
    /// Whether the holding hand is still tracked and pinching.
    /// </summary>
    /// <returns>True while the grab continues.</returns>
    private bool Held()
    {
        HandInput.State state = HandInput.Get(_grabber == 1);
        return state.tracked && state.indexPinch;
    }
}
