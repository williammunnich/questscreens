// -----------------------------------------------------------------------------
// MenuPanel.cs
//
// What this file is for:
//   The in-headset menu: a small floating panel with buttons that switch the
//   app's parts on and off and run its actions, so the Mac window is not needed
//   for them. The buttons and their order come from
//   Assets/Resources/MenuLayout.json; their labels are a texture drawn from the
//   same file by tools/make-menu-labels.swift.
//
//   Opening and closing:
//     - tap the small round button on the back of the LEFT wrist with the right
//       index finger, or
//     - look at the left palm (palm towards the face) and pinch with the left hand
//       (detected from the hand joints, or from Meta's own "menu pressed" flag,
//       which still arrives when the joints drop out), or
//     - press "Open menu" in the Mac window.
//   It opens 45 cm in front of the eyes, a little below eye level, facing you.
//
//   Using it: poke a button with a fingertip, or point at it and pinch.
//   Moving it: pinch the bar above the panel and move the hand.
//   Toggle buttons are blue when on and grey when off.
//
//   While a hand points at or holds the panel, MenuPanel.HandBusy keeps
//   HandPointer.cs from clicking the Mac.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Builds the menu panel and the wrist button, and runs the buttons.
/// Runs before HandPointer (order -8) so HandBusy is current when it reads it.
/// </summary>
[DefaultExecutionOrder(-8)]
public class MenuPanel : MonoBehaviour
{
    /// <summary>The menu in the scene, so KeyboardProp can pass on the Mac's "toggle_menu" command.</summary>
    public static MenuPanel Instance { get; private set; }

    /// <summary>True while the menu is open, and when it was last closed (HandPointer waits after that).</summary>
    public static bool IsOpen => Instance != null && Instance._panel != null && Instance._panel.gameObject.activeSelf;
    public static float LastClosedTime { get; private set; } = -10f;

    /// <summary>
    /// Buttons ignore input until this time: 0.6 s after opening (the menu opens
    /// right where the hand is, which pressed buttons by accident) and 0.4 s after
    /// each press (one poke counted twice). Seen in the session log 2026-11-27.
    /// </summary>
    private float _ignoreUntil;

    /// <summary>Saves the layout after things have been placed (Reset to home).</summary>
    /// <returns>Coroutine steps.</returns>
    private System.Collections.IEnumerator SaveSoon()
    {
        yield return new WaitForSeconds(2f);
        if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
    }

    /// <summary>True while a video recording was asked for (the Record button shows blue).</summary>
    private bool _recording;

    /// <summary>Meta's "menu pressed" flag last frame, to act only when it turns on.</summary>
    private bool _wasMenuPressed;

    /// <summary>True this frame when a hand points at, pokes or holds the menu.</summary>
    public static bool HandBusy => _busyFrame == Time.frameCount;
    private static int _busyFrame = -1;

    [Header("What the buttons control")]
    public KeyboardProp keyboard;
    public HandModel hands;
    public LaserPointer laser;
    public HandTouch touch;
    public HandPointer pointer;
    public ScreenStreamer screen;
    public ScreenMover screenMover;
    public Calibration calibration;

    [Header("Materials")]
    /// <summary>Panel background (dark grey).</summary>
    public Material panelMaterial;
    /// <summary>Buttons and the grab bar (URP Lit; colour is set per button).</summary>
    public Material buttonMaterial;
    /// <summary>Labels: unlit, alpha-clipped, showing Assets/Textures/MenuLabels.png.</summary>
    public Material labelMaterial;

    /// <summary>Button size and spacing, in metres.</summary>
    private const float ButtonWidth = 0.135f, ButtonHeight = 0.034f, ButtonDepth = 0.012f, Spacing = 0.01f;
    /// <summary>Panel thickness and border, in metres.</summary>
    private const float PanelDepth = 0.006f, Border = 0.015f;

    /// <summary>Menu file classes (read with JsonUtility).</summary>
    [System.Serializable] private class MenuFile { public MenuItem[] items; }
    [System.Serializable] private class MenuItem { public string id; public string label; }

    /// <summary>One button: its id, objects, rectangle on the panel (local x/y) and poke state.</summary>
    private class Button
    {
        public string id;
        public Transform body;
        public Renderer renderer;
        public Rect rect;
        public bool pokeArmed = true;
    }

    /// <summary>All buttons in menu order.</summary>
    private readonly List<Button> _buttons = new List<Button>();

    /// <summary>The panel root (local axes: x right, y up, forward away from the user).</summary>
    private Transform _panel;

    /// <summary>The grab bar and the wrist button.</summary>
    private Transform _bar;
    private Transform _wristButton;

    /// <summary>Panel size, set when built.</summary>
    private Vector2 _panelSize;

    /// <summary>Front face of the buttons (local z; negative = towards the user).</summary>
    private float _buttonFrontZ;

    /// <summary>Pinch state last frame per hand ([0] left, [1] right), to act on the start of a pinch only.</summary>
    private readonly bool[] _wasPinching = new bool[2];

    /// <summary>The hand holding the bar (-1 none, 0 left, 1 right) and its offset.</summary>
    private int _holding = -1;
    private Vector3 _holdOffset;

    /// <summary>Wrist button and palm gesture: re-armed when the finger leaves / after a pause.</summary>
    private bool _wristArmed = true;
    private float _gestureReadyAt;

    /// <summary>Colour block reused for button colours.</summary>
    private MaterialPropertyBlock _block;

    /// <summary>Builds the panel (hidden) and the wrist button.</summary>
    private void Start()
    {
        Instance = this;
        _block = new MaterialPropertyBlock();
        BuildPanel();
        _panel.gameObject.SetActive(false);

        _wristButton = GameObject.CreatePrimitive(PrimitiveType.Sphere).transform;
        _wristButton.name = "Menu Wrist Button";
        Destroy(_wristButton.GetComponent<Collider>());
        _wristButton.SetParent(transform, false);
        _wristButton.localScale = Vector3.one * 0.022f;
        _wristButton.GetComponent<Renderer>().sharedMaterial = buttonMaterial;
        SetColour(_wristButton.GetComponent<Renderer>(), new Color(0.3f, 0.55f, 1f));
        _wristButton.gameObject.SetActive(false);
    }

    /// <summary>Every frame: wrist button, palm gesture, moving, and the buttons.</summary>
    private void Update()
    {
        UpdateWristButton();
        UpdatePalmGesture();
        if (_panel != null && _panel.gameObject.activeSelf)
        {
            UpdateHolding();
            UpdateButtons();
            RefreshColours();
        }
        // Remember the pinches for next frame (so only the start of a pinch acts).
        _wasPinching[0] = HandInput.Get(false).indexPinch;
        _wasPinching[1] = HandInput.Get(true).indexPinch;
    }

    // --- Opening ---------------------------------------------------------------

    /// <summary>
    /// Keeps the wrist button on the back of the left wrist and toggles the menu
    /// when the right index fingertip touches it.
    /// </summary>
    private void UpdateWristButton()
    {
        HandInput.State left = HandInput.Get(false);
        if (!left.hasJoints)
        {
            _wristButton.gameObject.SetActive(false);
            return;
        }
        _wristButton.gameObject.SetActive(true);
        // 2.5 cm out of the back of the hand, just above the wrist.
        _wristButton.position = left.wrist + left.palm.rotation * Vector3.up * 0.025f;

        HandInput.State right = HandInput.Get(true);
        if (!right.hasJoints)
            return;
        float distance = Vector3.Distance(right.indexTip, _wristButton.position);
        if (_wristArmed && distance < 0.022f)
        {
            _wristArmed = false;
            Toggle();
        }
        else if (distance > 0.05f)
        {
            _wristArmed = true;
        }
    }

    /// <summary>
    /// The Quest's usual "menu" gesture: left palm towards the face, then a left pinch.
    /// </summary>
    private void UpdatePalmGesture()
    {
        // Meta's own flag for the left-hand menu gesture (works without joints).
        UnityEngine.XR.Hands.MetaAimHand aim = UnityEngine.XR.Hands.MetaAimHand.left;
        bool menuPressed = aim != null && ((ulong)aim.aimFlags.ReadValue() & (ulong)UnityEngine.XR.Hands.MetaAimFlags.MenuPressed) != 0;
        if (menuPressed && !_wasMenuPressed && Time.time >= _gestureReadyAt)
        {
            _gestureReadyAt = Time.time + 0.6f;
            Toggle();
        }
        _wasMenuPressed = menuPressed;

        HandInput.State left = HandInput.Get(false);
        bool pinchStart = left.indexPinch && !_wasPinching[0];
        if (!pinchStart || !left.hasJoints || Time.time < _gestureReadyAt || Camera.main == null)
            return;
        // The palm faces where its "up" (out of the back of the hand) points away from.
        Vector3 palmNormal = -(left.palm.rotation * Vector3.up);
        Vector3 toHead = (Camera.main.transform.position - left.palm.position).normalized;
        if (Vector3.Dot(palmNormal, toHead) > 0.6f)
        {
            _gestureReadyAt = Time.time + 0.6f;
            Toggle();
        }
    }

    /// <summary>Opens the menu in front of the user, or closes it.</summary>
    public void Toggle()
    {
        bool open = !_panel.gameObject.activeSelf;
        _panel.gameObject.SetActive(open);
        if (open)
        {
            PlaceInFront();
            _ignoreUntil = Time.time + 0.6f;
        }
        else
        {
            LastClosedTime = Time.time;
        }
        QSLog.Action("menu " + (open ? "opened at " + QSLog.P(_panel.position) : "closed"));
    }

    /// <summary>Puts the panel 45 cm ahead and 12 cm below the eyes, facing the user.</summary>
    private void PlaceInFront()
    {
        Camera cam = Camera.main;
        if (cam == null) return;
        Vector3 forward = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
        forward.Normalize();
        _panel.position = cam.transform.position + forward * 0.45f + Vector3.down * 0.12f;
        _panel.rotation = Quaternion.LookRotation(forward, Vector3.up);
    }

    // --- Moving ------------------------------------------------------------------

    /// <summary>Pinching the bar above the panel moves it; it keeps facing the user.</summary>
    private void UpdateHolding()
    {
        if (_holding >= 0)
        {
            HandInput.State hand = HandInput.Get(_holding == 1);
            if (!hand.tracked || !hand.indexPinch)
            {
                _holding = -1;
                return;
            }
            _busyFrame = Time.frameCount;
            Vector3 position = hand.pinchPoint + _holdOffset;
            Camera cam = Camera.main;
            Vector3 facing = cam != null ? position - cam.transform.position : _panel.forward;
            facing.y = 0f;
            if (facing.sqrMagnitude > 0.0001f)
                _panel.rotation = Quaternion.LookRotation(facing.normalized, Vector3.up);
            _panel.position = position;
            return;
        }

        foreach (int i in new[] { 1, 0 })
        {
            HandInput.State hand = HandInput.Get(i == 1);
            if (!hand.tracked || !hand.indexPinch || _wasPinching[i])
                continue;
            Vector3 local = _panel.InverseTransformPoint(hand.pinchPoint) - _bar.localPosition;
            if (Mathf.Abs(local.x) < _bar.localScale.x * 0.5f + 0.03f && Mathf.Abs(local.y) < 0.035f && Mathf.Abs(local.z) < 0.06f)
            {
                _holding = i;
                _holdOffset = _panel.position - hand.pinchPoint;
                _busyFrame = Time.frameCount;
            }
        }
    }

    // --- Buttons -----------------------------------------------------------------

    /// <summary>Pokes (fingertip pushes into a button) and point-and-pinch on buttons.</summary>
    private void UpdateButtons()
    {
        for (int i = 0; i < 2; i++)
        {
            HandInput.State hand = HandInput.Get(i == 1);

            // Poke: the index fingertip reaches the button's front face.
            if (hand.hasJoints)
            {
                Vector3 tip = _panel.InverseTransformPoint(hand.indexTip);
                foreach (Button button in _buttons)
                {
                    bool over = button.rect.Contains(new Vector2(tip.x, tip.y));
                    if (over && tip.z > _buttonFrontZ - 0.002f && tip.z < 0.02f)
                    {
                        _busyFrame = Time.frameCount;
                        if (button.pokeArmed)
                        {
                            button.pokeArmed = false;
                            Press(button.id);
                        }
                    }
                    else if (!over || tip.z < _buttonFrontZ - 0.02f)
                    {
                        button.pokeArmed = true;
                    }
                }
            }

            // Point and pinch.
            if (hand.tracked)
            {
                var plane = new Plane(_panel.forward, _panel.position);
                if (plane.Raycast(hand.ray, out float distance) && distance > 0f)
                {
                    Vector3 local = _panel.InverseTransformPoint(hand.ray.GetPoint(distance));
                    if (Mathf.Abs(local.x) <= _panelSize.x * 0.5f && Mathf.Abs(local.y) <= _panelSize.y * 0.5f)
                    {
                        _busyFrame = Time.frameCount;
                        if (hand.indexPinch && !_wasPinching[i])
                        {
                            foreach (Button button in _buttons)
                                if (button.rect.Contains(new Vector2(local.x, local.y)))
                                    Press(button.id);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Runs one button's action.
    /// </summary>
    /// <param name="id">The button id from MenuLayout.json.</param>
    private void Press(string id)
    {
        if (Time.time < _ignoreUntil) return;
        _ignoreUntil = Time.time + 0.4f;
        QSLog.Action("menu button pressed: " + id);
        switch (id)
        {
            // Calibrations close the menu so the instruction and the part are in view.
            case "cal_keyboard": calibration.StartKeyboard(); _panel.gameObject.SetActive(false); LastClosedTime = Time.time; break;
            case "cal_trackpad": calibration.StartTrackpad(); _panel.gameObject.SetActive(false); LastClosedTime = Time.time; break;
            case "cal_desk": calibration.StartDesk(); _panel.gameObject.SetActive(false); LastClosedTime = Time.time; break;
            case "cal_screen": calibration.StartScreen(); _panel.gameObject.SetActive(false); LastClosedTime = Time.time; break;
            case "lock_keyboard": keyboard.KeyboardLocked = !keyboard.KeyboardLocked; break;
            case "lock_trackpad": keyboard.TrackpadLocked = !keyboard.TrackpadLocked; break;
            case "lock_desk": keyboard.DeskLocked = !keyboard.DeskLocked; break;
            case "lock_screen": if (screenMover != null) screenMover.locked = !screenMover.locked; break;
            // Lock all screens: locks every screen if any is unlocked, else unlocks them all.
            case "lock_all":
                bool lockAll = ScreenMover.All.Exists(m => !m.locked);
                foreach (ScreenMover m in ScreenMover.All) m.locked = lockAll;
                if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
                break;
            case "swipes": HandGestures.On = !HandGestures.On; break;
            case "lake": if (LakeView.Instance != null) LakeView.Instance.Toggle(); break;
            case "turn_view": if (LakeView.Instance != null) LakeView.Instance.Turn(); break;
            case "reset_keyboard": if (keyboard != null) keyboard.ResetLayout(); break;
            case "edit": TransformGizmo.EditMode = !TransformGizmo.EditMode; break;
            // The Mac makes or removes an extra desktop; its headset screen appears/disappears by itself.
            case "add_screen":
                // A closed main screen comes back first; otherwise the Mac starts one more desktop.
                ScreenStreamer closed = ScreenStreamer.All.Find(s => s.userClosed);
                if (closed != null) { closed.userClosed = false; QSLog.Action(closed.name + " reopened"); }
                else if (pointer != null) pointer.Send("{\"type\":\"add_screen\"}");
                break;
            case "remove_screen": if (pointer != null) pointer.Send("{\"type\":\"remove_screen\"}"); break;
            case "save_good": if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.SaveGood(); break;
            // Every screen back to its home spot and size in front of the user, keyboard/trackpad/desk
            // too (unlocked); saved a moment later once everything is placed.
            case "reset_home":
                foreach (ScreenStreamer s in ScreenStreamer.All) s.ResetHome();
                if (keyboard != null) keyboard.ResetLayout();
                StartCoroutine(SaveSoon());
                QSLog.Action("reset to home layout");
                break;
            case "reset_good": if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.ResetToGood(); break;
            // Recording runs on the Mac (it drives the Quest's own recorder over USB and copies
            // the video to ~/Downloads); the headset only asks for it.
            case "record": if (pointer != null) { pointer.Send("{\"type\":\"record\"}"); _recording = !_recording; } break;
            case "keyboard": if (keyboard != null) keyboard.KeyboardVisible = !keyboard.KeyboardVisible; break;
            case "desk": if (keyboard != null) keyboard.DeskVisible = !keyboard.DeskVisible; break;
            case "hands": if (hands != null) hands.enabled = !hands.enabled; break;
            case "laser": if (laser != null) laser.enabled = !laser.enabled; break;
            case "touch": if (touch != null) touch.enabled = !touch.enabled; break;
            case "pinch": if (pointer != null) pointer.pinchClickEnabled = !pointer.pinchClickEnabled; break;
            case "screen_here": if (screen != null) screen.BringToFront(); break;
            case "screen_bigger": if (screen != null) screen.SetWidth(screen.screenWidthMetres * 1.15f); break;
            case "screen_smaller": if (screen != null) screen.SetWidth(screen.screenWidthMetres / 1.15f); break;
            case "close": _panel.gameObject.SetActive(false); LastClosedTime = Time.time; break;
        }
        // Locks and screen changes are part of the saved layout (WorkspaceStore.cs).
        if (id.StartsWith("lock_") || id.StartsWith("screen_"))
            StartCoroutine(SaveNextFrame());
    }

    /// <summary>Saves the layout one frame later (after the screen has moved).</summary>
    /// <returns>Coroutine steps.</returns>
    private System.Collections.IEnumerator SaveNextFrame()
    {
        yield return null;
        yield return null;
        if (WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
    }

    /// <summary>
    /// Whether a button is a switch that is on (true), a switch that is off
    /// (false), or an action (null).
    /// </summary>
    /// <param name="id">The button id.</param>
    /// <returns>The switch state, or null for actions.</returns>
    private bool? StateOf(string id)
    {
        switch (id)
        {
            case "lock_keyboard": return keyboard != null && keyboard.KeyboardLocked;
            case "lock_trackpad": return keyboard != null && keyboard.TrackpadLocked;
            case "lock_desk": return keyboard != null && keyboard.DeskLocked;
            case "lock_screen": return screenMover != null && screenMover.locked;
            case "lock_all": return ScreenMover.All.Count > 0 && !ScreenMover.All.Exists(m => !m.locked);
            case "swipes": return HandGestures.On;
            case "lake": return LakeView.Instance != null && LakeView.Instance.LakeOn;
            case "edit": return TransformGizmo.EditMode;
            case "record": return _recording;
            case "keyboard": return keyboard != null && keyboard.KeyboardVisible;
            case "desk": return keyboard != null && keyboard.DeskVisible;
            case "hands": return hands != null && hands.enabled;
            case "laser": return laser != null && laser.enabled;
            case "touch": return touch != null && touch.enabled;
            case "pinch": return pointer != null && pointer.pinchClickEnabled;
            default: return null;
        }
    }

    /// <summary>Colours the buttons: blue = on, dark grey = off, mid grey = action.</summary>
    private void RefreshColours()
    {
        foreach (Button button in _buttons)
        {
            bool? state = StateOf(button.id);
            Color colour = state == null ? new Color(0.42f, 0.44f, 0.48f)
                : state.Value ? new Color(0.22f, 0.48f, 0.95f) : new Color(0.24f, 0.25f, 0.28f);
            SetColour(button.renderer, colour);
        }
    }

    // --- Building ----------------------------------------------------------------

    /// <summary>
    /// Builds the panel, its buttons (two per row, in MenuLayout.json order) and the grab bar.
    /// </summary>
    private void BuildPanel()
    {
        var file = Resources.Load<TextAsset>("MenuLayout");
        MenuFile menu = file != null ? JsonUtility.FromJson<MenuFile>(file.text) : null;
        MenuItem[] items = menu != null && menu.items != null ? menu.items : new MenuItem[0];
        int rows = (items.Length + 1) / 2;

        _panel = new GameObject("Menu Panel").transform;
        _panel.SetParent(transform, false);
        _panelSize = new Vector2(2 * ButtonWidth + Spacing + 2 * Border, rows * ButtonHeight + (rows - 1) * Spacing + 2 * Border);

        Transform background = AddBox(_panel, "Menu Background", panelMaterial, Vector3.zero, new Vector3(_panelSize.x, _panelSize.y, PanelDepth));
        SetColour(background.GetComponent<Renderer>(), new Color(0.12f, 0.13f, 0.15f));
        _buttonFrontZ = -(PanelDepth * 0.5f + ButtonDepth);

        for (int i = 0; i < items.Length; i++)
        {
            int row = i / 2, column = i % 2;
            float x = -_panelSize.x * 0.5f + Border + column * (ButtonWidth + Spacing) + ButtonWidth * 0.5f;
            float y = _panelSize.y * 0.5f - Border - row * (ButtonHeight + Spacing) - ButtonHeight * 0.5f;
            Transform body = AddBox(_panel, "Button " + items[i].id, buttonMaterial,
                new Vector3(x, y, -(PanelDepth * 0.5f + ButtonDepth * 0.5f)), new Vector3(ButtonWidth, ButtonHeight, ButtonDepth));
            AddLabel(_panel, i, items.Length, new Vector3(x, y, _buttonFrontZ - 0.0005f));
            _buttons.Add(new Button
            {
                id = items[i].id,
                body = body,
                renderer = body.GetComponent<Renderer>(),
                rect = new Rect(x - ButtonWidth * 0.5f, y - ButtonHeight * 0.5f, ButtonWidth, ButtonHeight),
            });
        }

        _bar = AddBox(_panel, "Menu Grab Bar", buttonMaterial,
            new Vector3(0f, _panelSize.y * 0.5f + 0.025f, 0f), new Vector3(0.12f, 0.012f, 0.01f));
        SetColour(_bar.GetComponent<Renderer>(), new Color(0.85f, 0.86f, 0.9f));
    }

    /// <summary>
    /// Adds the label of button i: a quad showing strip i of the label texture
    /// (strips run top to bottom in menu order), facing the user.
    /// </summary>
    /// <param name="parent">The panel.</param>
    /// <param name="index">Button index.</param>
    /// <param name="count">Number of buttons (= strips in the texture).</param>
    /// <param name="centre">Where the label goes (just in front of the button).</param>
    private void AddLabel(Transform parent, int index, int count, Vector3 centre)
    {
        float hw = ButtonWidth * 0.5f, hh = ButtonHeight * 0.5f;
        float vTop = 1f - (float)index / count, vBottom = 1f - (float)(index + 1) / count;
        var mesh = new Mesh { name = "Menu Label " + index };
        // Facing -z (towards the user): vertices clockwise as seen from the user.
        mesh.vertices = new[] { new Vector3(-hw, -hh, 0), new Vector3(-hw, hh, 0), new Vector3(hw, hh, 0), new Vector3(hw, -hh, 0) };
        mesh.uv = new[] { new Vector2(0, vBottom), new Vector2(0, vTop), new Vector2(1, vTop), new Vector2(1, vBottom) };
        mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        var label = new GameObject("Menu Label " + index);
        label.transform.SetParent(parent, false);
        label.transform.localPosition = centre;
        label.AddComponent<MeshFilter>().sharedMesh = mesh;
        label.AddComponent<MeshRenderer>().sharedMaterial = labelMaterial;
    }

    /// <summary>
    /// Adds a box (scaled cube, no collider).
    /// </summary>
    /// <param name="parent">Parent.</param>
    /// <param name="name">Object name.</param>
    /// <param name="material">Material.</param>
    /// <param name="centre">Local centre.</param>
    /// <param name="size">Size in metres.</param>
    /// <returns>The box's transform.</returns>
    private static Transform AddBox(Transform parent, string name, Material material, Vector3 centre, Vector3 size)
    {
        GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        box.name = name;
        Destroy(box.GetComponent<Collider>());
        box.transform.SetParent(parent, false);
        box.transform.localPosition = centre;
        box.transform.localScale = size;
        if (material != null) box.GetComponent<Renderer>().sharedMaterial = material;
        return box.transform;
    }

    /// <summary>
    /// Sets a renderer's colour without copying its material.
    /// </summary>
    /// <param name="renderer">The renderer.</param>
    /// <param name="colour">The colour.</param>
    private void SetColour(Renderer renderer, Color colour)
    {
        if (_block == null) _block = new MaterialPropertyBlock();
        renderer.GetPropertyBlock(_block);
        _block.SetColor("_BaseColor", colour);
        renderer.SetPropertyBlock(_block);
    }
}
