// -----------------------------------------------------------------------------
// PropHandles.cs
//
// What this file is for:
//   Clear handles to move and resize the keyboard, the trackpad and the desk
//   (KeyboardProp.cs adds one PropHandles to each), the same idea as the bar and
//   corner under the screen (ScreenMover.cs):
//     - a white BAR floating just in front of the front edge: grab it to move
//       the part; the part keeps its front edge towards the user;
//     - a white BALL at a corner: grab it to resize. The desk's ball sits on its
//       back-right corner and sets width and depth (the front-left corner stays);
//       the keyboard's and trackpad's balls sit on their front-right corner and
//       scale them evenly (for matching the real size).
//   "Grab" = point at the handle and pinch, or pinch with the fingers on it.
//   Handles turn blue while pointed at or held. Only the handles move things,
//   so typing never moves the keyboard by accident.
//
//   While a hand is on a handle, PropHandles.HandBusy keeps HandPointer.cs from
//   clicking the Mac.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using UnityEngine;

/// <summary>
/// Move and resize handles for one prop. The prop's root has its origin at the
/// front-left corner on the desk surface (x right, y up, z away from the user).
/// </summary>
[DefaultExecutionOrder(-9)]
public class PropHandles : MonoBehaviour
{
    /// <summary>True this frame when any hand is on any prop handle.</summary>
    public static bool HandBusy => _busyFrame == Time.frameCount;
    private static int _busyFrame = -1;

    /// <summary>Only one handle is held at a time across all props.</summary>
    private static PropHandles _holder;

    /// <summary>What kind of prop: decides what the corner ball does.</summary>
    public enum Kind { Keyboard, Trackpad, Desk }

    /// <summary>Set by KeyboardProp after AddComponent.</summary>
    public Kind kind;

    /// <summary>The prop's size in metres before any scaling: width (x), depth (z), and its top height (y).</summary>
    public float width, depth, top;

    /// <summary>Material for the handles (URP Lit; colour set per state).</summary>
    public Material handleMaterial;

    /// <summary>
    /// When true the handles are hidden and ignore hands, so the prop cannot be
    /// moved (the menu's Lock buttons; calibration locks what it lined up).
    /// </summary>
    public bool locked;

    /// <summary>Called with the new width and depth when the desk is resized (KeyboardProp rebuilds the slab).</summary>
    public System.Action<float, float> onDeskResized;

    /// <summary>The two handles and their renderers.</summary>
    private Transform _bar, _ball;
    private Renderer _barRenderer, _ballRenderer;
    private MaterialPropertyBlock _block;

    /// <summary>What is held: 0 none, 1 bar (move), 2 ball (resize); which hand; and whether by ray or by fingers.</summary>
    private int _holding;
    private bool _holdRight, _holdByRay;
    /// <summary>Move: distance along the ray, and the prop's front-middle offset from the grab point.</summary>
    private float _rayDistance;
    private Vector3 _offset;

    /// <summary>Makes the two handles.</summary>
    private void Start()
    {
        _block = new MaterialPropertyBlock();
        _bar = MakeHandle("Move Bar", PrimitiveType.Cube, out _barRenderer);
        _ball = MakeHandle("Resize Ball", PrimitiveType.Sphere, out _ballRenderer);
        PlaceHandles();
    }

    /// <summary>Hover, grab, move or resize, every frame.</summary>
    private void Update()
    {
        if (_bar == null) return;
        // Hidden while locked, and in edit mode (the gizmo is used then, TransformGizmo.cs).
        bool hidden = locked || TransformGizmo.EditMode;
        _bar.gameObject.SetActive(!hidden);
        _ball.gameObject.SetActive(!hidden);
        if (hidden)
        {
            if (_holder == this) _holder = null;
            _holding = 0;
            return;
        }
        PlaceHandles();
        if (_holding != 0)
        {
            Hold();
            Colour(_holding == 1, _holding == 2);
            return;
        }

        bool overBar = false, overBall = false;
        foreach (bool right in new[] { true, false })
        {
            HandInput.State hand = HandInput.Get(right);
            if (!hand.tracked || (_holder != null && _holder != this) || HandInput.PalmTowardsFace(right))
                continue;
            float barRadius = 0.04f, ballRadius = 0.035f;
            bool ballByFinger = Vector3.Distance(hand.pinchPoint, _ball.position) < ballRadius;
            bool barByFinger = Vector3.Distance(hand.pinchPoint, _bar.position) < barRadius + _bar.lossyScale.x * 0.5f;
            bool ballByRay = DistanceToRay(hand.ray, _ball.position, out float ballDistance) < ballRadius;
            bool barByRay = DistanceToRay(hand.ray, _bar.position, out float barDistance) < barRadius;
            bool onBall = ballByFinger || ballByRay, onBar = !onBall && (barByFinger || barByRay);
            overBall |= onBall;
            overBar |= onBar;
            if (!onBall && !onBar)
                continue;
            _busyFrame = Time.frameCount;
            // Grab only when the pinch starts here (not by sweeping a pinching hand over it).
            if (HandInput.PinchStarted(right) && _holder == null)
            {
                _holder = this;
                _holding = onBall ? 2 : 1;
                _holdRight = right;
                _holdByRay = onBall ? !ballByFinger : !barByFinger;
                _rayDistance = onBall ? ballDistance : barDistance;
                _offset = FrontMiddle() - GrabPoint(hand);
                QSLog.Action(name + (onBall ? " resize" : " move") + " grabbed (" + (_holdByRay ? "pointing" : "fingers") + ", " + (right ? "right" : "left") + " hand) at " + QSLog.P(transform.position));
                return;
            }
        }
        Colour(overBar, overBall);
    }

    /// <summary>Follows the holding hand until its pinch ends.</summary>
    private void Hold()
    {
        _busyFrame = Time.frameCount;
        HandInput.State hand = HandInput.Get(_holdRight);
        if (!hand.tracked || !hand.indexPinch)
        {
            QSLog.Action(name + " let go at " + QSLog.P(transform.position) + ", turn " + transform.eulerAngles.y.ToString("F0")
                + " deg, scale " + transform.localScale.x.ToString("F2") + (kind == Kind.Desk ? ", size " + width.ToString("F2") + " x " + depth.ToString("F2") : ""));
            _holding = 0;
            _holder = null;
            if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
            return;
        }
        Vector3 point = GrabPoint(hand);

        if (_holding == 1)
        {
            // Move: the front middle follows the hand; the prop turns (about the
            // vertical only) so its front edge faces the user.
            Vector3 middle = point + _offset;
            Quaternion rotation = transform.rotation;
            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector3 away = middle - cam.transform.position;
                away.y = 0f;
                if (away.sqrMagnitude > 0.0001f)
                    rotation = Quaternion.LookRotation(away.normalized, Vector3.up);
            }
            Vector3 halfWidth = rotation * new Vector3(width * transform.localScale.x * 0.5f, 0f, 0f);
            transform.SetPositionAndRotation(middle - halfWidth, rotation);
            return;
        }

        // Resize: where the hand is, measured on the prop's top surface.
        Vector3 local = transform.InverseTransformPoint(OnTopPlane(hand, point));
        if (kind == Kind.Desk)
        {
            float newWidth = Mathf.Clamp(local.x, 0.3f, 3f);
            float newDepth = Mathf.Clamp(local.z, 0.2f, 2f);
            width = newWidth;
            depth = newDepth;
            onDeskResized?.Invoke(newWidth, newDepth);
        }
        else
        {
            // local.x is in unscaled units; the ball sits at x = width.
            float scale = Mathf.Clamp(transform.localScale.x * local.x / width, 0.5f, 2f);
            transform.localScale = Vector3.one * scale;
        }
    }

    /// <summary>
    /// Where the hand "is" for grabbing: along the ray (same distance as at the
    /// start) when grabbed by pointing, else the pinch point.
    /// </summary>
    /// <param name="hand">The hand.</param>
    /// <returns>World point.</returns>
    private Vector3 GrabPoint(HandInput.State hand)
    {
        return _holdByRay ? hand.ray.GetPoint(_rayDistance) : hand.pinchPoint;
    }

    /// <summary>The middle of the prop's front edge, on its base (world).</summary>
    /// <returns>World point.</returns>
    private Vector3 FrontMiddle() => transform.TransformPoint(new Vector3(width * 0.5f, 0f, 0f));

    /// <summary>
    /// For resizing by pointing: where the ray meets the prop's top surface;
    /// by fingers: the pinch point.
    /// </summary>
    /// <param name="hand">The hand.</param>
    /// <param name="fallback">Point to use when the ray misses the plane.</param>
    /// <returns>World point.</returns>
    private Vector3 OnTopPlane(HandInput.State hand, Vector3 fallback)
    {
        if (!_holdByRay)
            return hand.pinchPoint;
        var plane = new Plane(transform.up, transform.TransformPoint(new Vector3(0f, top, 0f)));
        return plane.Raycast(hand.ray, out float distance) && distance > 0f ? hand.ray.GetPoint(distance) : fallback;
    }

    /// <summary>
    /// Keeps the handles on the prop: the bar 3 cm in front of the middle of the
    /// front edge, the ball on its corner, both 1.5 cm above the top. Their size
    /// stays the same whatever the prop's scale.
    /// </summary>
    private void PlaceHandles()
    {
        if (_bar == null) return;
        float s = Mathf.Max(0.01f, transform.localScale.x);
        _bar.localPosition = new Vector3(width * 0.5f, top + 0.015f / s, -0.03f / s);
        _bar.localScale = new Vector3(0.12f, 0.012f, 0.012f) / s;
        float ballZ = kind == Kind.Desk ? depth : 0f;
        _ball.localPosition = new Vector3(width, top + 0.015f / s, ballZ);
        _ball.localScale = Vector3.one * 0.022f / s;
    }

    /// <summary>
    /// Makes one handle object (no collider).
    /// </summary>
    /// <param name="handleName">Object name.</param>
    /// <param name="shape">Cube for the bar, sphere for the ball.</param>
    /// <param name="handleRenderer">Its renderer.</param>
    /// <returns>Its transform.</returns>
    private Transform MakeHandle(string handleName, PrimitiveType shape, out Renderer handleRenderer)
    {
        GameObject handle = GameObject.CreatePrimitive(shape);
        handle.name = name + " " + handleName;
        Destroy(handle.GetComponent<Collider>());
        handle.transform.SetParent(transform, false);
        handleRenderer = handle.GetComponent<Renderer>();
        if (handleMaterial != null) handleRenderer.sharedMaterial = handleMaterial;
        handleRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        return handle.transform;
    }

    /// <summary>
    /// Blue while pointed at or held, light grey otherwise.
    /// </summary>
    /// <param name="bar">Highlight the bar.</param>
    /// <param name="ball">Highlight the ball.</param>
    private void Colour(bool bar, bool ball)
    {
        Color active = new Color(0.35f, 0.65f, 1f), idle = new Color(0.88f, 0.88f, 0.9f);
        foreach (var (target, on) in new[] { (_barRenderer, bar), (_ballRenderer, ball) })
        {
            if (target == null) continue;
            target.GetPropertyBlock(_block);
            _block.SetColor("_BaseColor", on ? active : idle);
            target.SetPropertyBlock(_block);
        }
    }

    /// <summary>
    /// Distance from a point to a ray (only in front of the ray's start).
    /// </summary>
    /// <param name="ray">The ray.</param>
    /// <param name="point">The point.</param>
    /// <param name="along">How far along the ray the closest point is.</param>
    /// <returns>The distance, or infinity when the point is behind the ray.</returns>
    private static float DistanceToRay(Ray ray, Vector3 point, out float along)
    {
        along = Vector3.Dot(point - ray.origin, ray.direction);
        if (along <= 0f) return float.PositiveInfinity;
        return Vector3.Distance(ray.origin + ray.direction * along, point);
    }

    /// <summary>Lets go if the prop is hidden or removed while held.</summary>
    private void OnDisable()
    {
        if (_holder == this) _holder = null;
        _holding = 0;
    }
}
