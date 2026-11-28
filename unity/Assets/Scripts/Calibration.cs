// -----------------------------------------------------------------------------
// Calibration.cs
//
// What this file is for:
//   Lines the virtual keyboard, trackpad, desk and screen up with the real
//   world, step by step, with a floating instruction above the view. Started
//   from the headset menu (MenuPanel.cs) or the Mac's "Calibrate keyboard".
//   A finished calibration places the part and LOCKS it (see the menu's Lock
//   buttons); starting one unlocks that part first.
//
//   Keyboard: press esc, then the right-arrow key, with the index finger. The
//     Mac reports which key went down (KeyboardProp.MacKey); both index
//     fingertips are recorded, and the pair whose spacing best matches the real
//     esc-to-arrow distance says which finger pressed (2026-11-27 fix: "the
//     lowest fingertip" picked the wrong hand). Two known keys on the model
//     (their centres come from KeyboardProp.KeyCentre) give position, turn and
//     height.
//   Trackpad: click near its top-left, top-right, bottom-right and bottom-left
//     corners with the index finger. Each real click (KeyboardProp.MacClick)
//     marks a fingertip point; the four points are fitted to the trackpad's
//     corners (1.5 cm in from the edges); the clicking finger is the fingertip
//     nearest the trackpad (or the previous click) with a least-squares turn + shift.
//   Desk: touch the front-left, front-right, back-right and back-left corners
//     and hold still (1 second) on each. Gives width, depth, turn and height.
//   Screen: touch (in the air) where its top-left and then its bottom-right
//     corner should be, holding still on each. Gives position, size and turn;
//     the height follows the picture's shape.
//
//   "Hold still" = the index fingertip stays within 8 mm for 1.5 seconds. A
//   ring around the fingertip fills while it is still and empties when it
//   moves; a beep sounds when the point is taken. The finger must then move
//   6 cm away before the next point can be taken. (Made slower and visible on
//   2026-11-27: one second without feedback was too fast.)
//
//   Each instruction is also spoken when Assets/Resources/Voice/<prompt id>.wav
//   exists (made by tools/make-voice-prompts.sh from Prompts.json).
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// The calibration steps and the floating instruction.
/// </summary>
public class Calibration : MonoBehaviour
{
    /// <summary>The calibration in the scene (for KeyboardProp's Mac command).</summary>
    public static Calibration Instance { get; private set; }

    /// <summary>True while a calibration runs (HandPointer does not click the Mac then).</summary>
    public static bool Active => Instance != null && Instance._mode != Mode.None;

    /// <summary>What is calibrated.</summary>
    public KeyboardProp keyboard;
    public ScreenStreamer screen;
    public ScreenMover screenMover;

    /// <summary>Unlit, alpha-clipped material showing Assets/Textures/PromptLabels.png.</summary>
    public Material promptMaterial;

    /// <summary>Material for the dark plate behind the instruction (colour set in code).</summary>
    public Material plateMaterial;

    /// <summary>Unlit material that uses vertex colours, for the hold-still ring.</summary>
    public Material ringMaterial;

    /// <summary>How long the fingertip must stay still (seconds) and how still (metres).</summary>
    public float holdSeconds = 1.5f, holdTolerance = 0.008f;

    /// <summary>The ring around the fingertip, the sound player, and the capture beep.</summary>
    private LineRenderer _ring;
    private AudioSource _audio;
    private AudioClip _beep;

    /// <summary>Where the fingertip has been holding still since, and since when.</summary>
    private Vector3 _holdAnchor;
    private float _holdStart = -1f;

    /// <summary>How far the fingertip joint sits above the surface it touches, in metres.</summary>
    public float fingertipAboveSurface = 0.008f;

    /// <summary>What is being calibrated.</summary>
    private enum Mode { None, Keyboard, Trackpad, Desk, Screen }
    private Mode _mode = Mode.None;

    /// <summary>Points taken so far (world space).</summary>
    private readonly List<Vector3> _points = new List<Vector3>();

    /// <summary>Keyboard calibration: both index fingertips at the esc press and at the arrow press.</summary>
    private Vector3[] _escTips, _arrowTips;

    /// <summary>The instruction: plate, text quad, its mesh, and the prompt ids in texture order.</summary>
    private Transform _prompt;
    private Mesh _promptMesh;
    private readonly List<string> _promptIds = new List<string>();
    /// <summary>When to hide a "done" or "keep your hand in view" message, or return to the step's prompt.</summary>
    private float _promptUntil;
    private string _stepPrompt;

    /// <summary>The last point taken (the finger must move away from it before the next).</summary>
    private Vector3 _lastTaken;
    private bool _needMoveAway;

    /// <summary>Prompt file classes (read with JsonUtility).</summary>
    [System.Serializable] private class PromptFile { public PromptItem[] items; }
    [System.Serializable] private class PromptItem { public string id; public string label; }

    /// <summary>Registers for Mac key and click events and builds the (hidden) instruction.</summary>
    private void Start()
    {
        Instance = this;
        KeyboardProp.MacKey += OnMacKey;
        KeyboardProp.MacClick += OnMacClick;

        var file = Resources.Load<TextAsset>("Prompts");
        PromptFile prompts = file != null ? JsonUtility.FromJson<PromptFile>(file.text) : null;
        if (prompts != null && prompts.items != null)
            foreach (PromptItem item in prompts.items) _promptIds.Add(item.id);
        BuildPrompt();
        BuildRing();
        _audio = gameObject.AddComponent<AudioSource>();
        _audio.playOnAwake = false;
        _beep = MakeBeep();
    }

    /// <summary>Unregisters from the Mac events.</summary>
    private void OnDestroy()
    {
        KeyboardProp.MacKey -= OnMacKey;
        KeyboardProp.MacClick -= OnMacClick;
    }

    // --- Starting -------------------------------------------------------------------

    /// <summary>Starts the keyboard calibration (esc, then right arrow).</summary>
    public void StartKeyboard() => Begin(Mode.Keyboard, "kb_esc");

    /// <summary>Starts the trackpad calibration (click its four corners).</summary>
    public void StartTrackpad() => Begin(Mode.Trackpad, "tp_1");

    /// <summary>Starts the desk calibration (touch its four corners).</summary>
    public void StartDesk() => Begin(Mode.Desk, "desk_1");

    /// <summary>Starts placing the screen (touch where its corners go).</summary>
    public void StartScreen() => Begin(Mode.Screen, "scr_1");

    /// <summary>
    /// Starts one calibration: unlocks that part, clears old points, shows the first instruction.
    /// </summary>
    /// <param name="mode">What to calibrate.</param>
    /// <param name="firstPrompt">The first instruction's id.</param>
    private void Begin(Mode mode, string firstPrompt)
    {
        _mode = mode;
        _points.Clear();
        _escTips = _arrowTips = null;
        _needMoveAway = false;
        _holdStart = -1f;
        if (mode == Mode.Keyboard) keyboard.KeyboardLocked = false;
        if (mode == Mode.Trackpad) keyboard.TrackpadLocked = false;
        if (mode == Mode.Desk) keyboard.DeskLocked = false;
        if (mode == Mode.Screen && screenMover != null) screenMover.locked = false;
        ShowStep(firstPrompt);
        QSLog.Action("calibration started: " + mode);
    }

    // --- Taking points ----------------------------------------------------------------

    /// <summary>
    /// A real key went down or up on the Mac: during the keyboard calibration,
    /// esc (53) and then right arrow (124) take the fingertip as that key's spot.
    /// </summary>
    /// <param name="code">macOS key code.</param>
    /// <param name="down">True on press.</param>
    private void OnMacKey(int code, bool down)
    {
        if (_mode != Mode.Keyboard || !down) return;
        QSLog.Action("calibration keyboard: Mac key " + code + " pressed");
        int wanted = _escTips == null ? 53 : 124;
        if (code != wanted) return;
        Vector3[] tips = BothTips();
        if (tips.Length == 0) { QSLog.Action("calibration: no fingertip tracked at that moment"); ShowBriefly("hands"); return; }
        if (_escTips == null)
        {
            _escTips = tips;
            ShowStep("kb_right");
            return;
        }
        _arrowTips = tips;
        // Which finger pressed which key: the pair of fingertips whose distance best
        // matches the real esc-to-arrow distance on the model (the other hand may be
        // resting anywhere, so "the lowest fingertip" was not reliable).
        keyboard.KeyCentre(53, out Vector3 escLocal);
        keyboard.KeyCentre(124, out Vector3 arrowLocal);
        float expected = Flat(arrowLocal - escLocal).magnitude, best = float.MaxValue;
        foreach (Vector3 esc in _escTips)
            foreach (Vector3 arrow in _arrowTips)
            {
                float error = Mathf.Abs(Flat(arrow - esc).magnitude - expected);
                if (error < best) { best = error; _points.Clear(); _points.Add(esc); _points.Add(arrow); }
            }
        FinishKeyboard();
    }

    /// <summary>
    /// A real trackpad click: during the trackpad calibration, takes the fingertip as the next corner.
    /// </summary>
    /// <param name="down">True on press.</param>
    private void OnMacClick(bool down)
    {
        if (_mode != Mode.Trackpad || !down) return;
        QSLog.Action("calibration trackpad: Mac click");
        Vector3[] tips = BothTips();
        if (tips.Length == 0) { QSLog.Action("calibration: no fingertip tracked at that moment"); ShowBriefly("hands"); return; }
        // The clicking finger: the fingertip nearest the trackpad's current place
        // (or nearest the previous click, once there is one).
        Vector3 near = _points.Count > 0 ? _points[_points.Count - 1] : keyboard.TrackpadCentre;
        Vector3 tip = tips[0];
        foreach (Vector3 candidate in tips)
            if (Vector3.Distance(candidate, near) < Vector3.Distance(tip, near)) tip = candidate;
        _points.Add(tip);
        if (_points.Count < 4) ShowStep("tp_" + (_points.Count + 1));
        else FinishTrackpad();
    }

    /// <summary>Every frame: hold-still points for desk and screen, and the instruction's place.</summary>
    private void Update()
    {
        if (_mode == Mode.Desk || _mode == Mode.Screen)
            TakeHoldStillPoint();
        else
            SetRing(false, Vector3.zero, 0f);
        UpdatePrompt();
    }

    /// <summary>
    /// Takes a point when the index fingertip has stayed still long enough,
    /// showing the filling ring meanwhile.
    /// </summary>
    private void TakeHoldStillPoint()
    {
        HandInput.State right = HandInput.Get(true), left = HandInput.Get(false);
        HandInput.State hand = right.hasJoints ? right : left;
        if (!hand.hasJoints) { _holdStart = -1f; SetRing(false, Vector3.zero, 0f); return; }
        Vector3 tip = hand.indexTip;

        if (_needMoveAway)
        {
            SetRing(false, tip, 0f);
            if (Vector3.Distance(tip, _lastTaken) > 0.06f) _needMoveAway = false;
            return;
        }

        // Restart the clock whenever the fingertip leaves the small still zone.
        if (_holdStart < 0f || Vector3.Distance(tip, _holdAnchor) > holdTolerance)
        {
            _holdAnchor = tip;
            _holdStart = Time.time;
        }
        float progress = Mathf.Clamp01((Time.time - _holdStart) / holdSeconds);
        SetRing(true, tip, progress);
        if (progress < 1f) return;

        _points.Add(_holdAnchor);
        _lastTaken = tip;
        _needMoveAway = true;
        _holdStart = -1f;
        _audio.PlayOneShot(_beep);
        QSLog.Action("calibration " + _mode + " point " + _points.Count + " taken at " + QSLog.P(_holdAnchor));

        if (_mode == Mode.Desk)
        {
            if (_points.Count < 4) ShowStep("desk_" + (_points.Count + 1));
            else FinishDesk();
        }
        else
        {
            if (_points.Count < 2) ShowStep("scr_2");
            else FinishScreen();
        }
    }

    /// <summary>
    /// Shows the ring around the fingertip, filled to "progress" (0..1), facing the eyes.
    /// Blue while filling, green when full.
    /// </summary>
    /// <param name="visible">False hides it.</param>
    /// <param name="centre">The fingertip.</param>
    /// <param name="progress">How full, 0..1.</param>
    private void SetRing(bool visible, Vector3 centre, float progress)
    {
        if (_ring == null) return;
        _ring.enabled = visible && progress > 0.02f;
        if (!_ring.enabled || Camera.main == null) return;
        Transform head = Camera.main.transform;
        Vector3 toEye = (head.position - centre).normalized;
        Vector3 up = Vector3.ProjectOnPlane(Vector3.up, toEye).normalized;
        Vector3 side = Vector3.Cross(toEye, up);
        const int Segments = 48;
        const float Radius = 0.022f;
        int count = Mathf.Max(2, Mathf.CeilToInt(Segments * progress) + 1);
        _ring.positionCount = count;
        for (int i = 0; i < count; i++)
        {
            // Clockwise from the top, like a progress ring; slightly towards the eye so it is not inside the finger.
            float angle = (float)i / Segments * 2f * Mathf.PI;
            _ring.SetPosition(i, centre + toEye * 0.01f + (up * Mathf.Cos(angle) + side * Mathf.Sin(angle)) * Radius);
        }
        Color colour = progress >= 1f ? new Color(0.35f, 0.9f, 0.45f) : new Color(0.35f, 0.65f, 1f);
        _ring.startColor = _ring.endColor = colour;
    }

    /// <summary>Makes the ring's line (hidden).</summary>
    private void BuildRing()
    {
        var ringObject = new GameObject("Hold Still Ring");
        ringObject.transform.SetParent(transform, false);
        _ring = ringObject.AddComponent<LineRenderer>();
        _ring.useWorldSpace = true;
        _ring.widthMultiplier = 0.004f;
        _ring.material = ringMaterial;
        _ring.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        _ring.enabled = false;
    }

    /// <summary>
    /// Makes a short, soft 880 Hz beep (0.12 s with a fade in and out) in code,
    /// so no sound file is needed.
    /// </summary>
    /// <returns>The clip.</returns>
    private static AudioClip MakeBeep()
    {
        const int Rate = 44100;
        int length = (int)(Rate * 0.12f);
        var samples = new float[length];
        for (int i = 0; i < length; i++)
        {
            float t = (float)i / Rate;
            float fade = Mathf.Min(1f, Mathf.Min(i, length - i) / (Rate * 0.01f));
            samples[i] = Mathf.Sin(2f * Mathf.PI * 880f * t) * 0.35f * fade;
        }
        AudioClip clip = AudioClip.Create("Beep", length, 1, Rate, false);
        clip.SetData(samples, 0);
        return clip;
    }

    /// <summary>
    /// Both index fingertips (only the tracked ones).
    /// </summary>
    /// <returns>Zero, one or two world positions.</returns>
    private static Vector3[] BothTips()
    {
        var tips = new List<Vector3>(2);
        HandInput.State right = HandInput.Get(true), left = HandInput.Get(false);
        if (right.hasJoints) tips.Add(right.indexTip);
        if (left.hasJoints) tips.Add(left.indexTip);
        return tips.ToArray();
    }

    // --- Working out the result --------------------------------------------------------

    /// <summary>Places and locks the keyboard from the esc and right-arrow fingertip points.</summary>
    private void FinishKeyboard()
    {
        if (!keyboard.KeyCentre(53, out Vector3 escLocal) || !keyboard.KeyCentre(124, out Vector3 arrowLocal))
        {
            Debug.LogError("[Calibration] esc or right arrow missing from the keyboard layout.");
            End();
            return;
        }
        Vector3 escWorld = _points[0], arrowWorld = _points[1];
        // Turn: the direction esc -> arrow on the model versus in the room.
        float yaw = Heading(arrowWorld - escWorld) - Heading(arrowLocal - escLocal);
        Quaternion rotation = Quaternion.Euler(0f, yaw, 0f);
        // Shift: average of what each key says the origin is; height from the key tops.
        Vector3 origin = ((escWorld - rotation * escLocal) + (arrowWorld - rotation * arrowLocal)) * 0.5f;
        origin.y = (escWorld.y + arrowWorld.y) * 0.5f - fingertipAboveSurface - KeyboardProp.KeyTopHeight;
        keyboard.SetKeyboardPose(origin, rotation);
        keyboard.KeyboardLocked = true;
        float measured = Flat(arrowWorld - escWorld).magnitude, expected = Flat(arrowLocal - escLocal).magnitude;
        QSLog.Action("calibration keyboard done: esc at " + QSLog.P(escWorld) + ", arrow at " + QSLog.P(arrowWorld)
            + "; placed at " + QSLog.P(origin) + ", turn " + yaw.ToString("F1") + " deg; esc-to-arrow "
            + measured.ToString("F3") + " m measured vs " + expected.ToString("F3") + " m on the model; locked");
        End();
    }

    /// <summary>Places and locks the trackpad from its four corner clicks.</summary>
    private void FinishTrackpad()
    {
        float w = KeyboardProp.TrackpadSize, d = KeyboardProp.PartDepth, inset = 0.015f;
        // Top = far edge (z = depth), in the order the clicks were asked for.
        var local = new[] { new Vector3(inset, 0, d - inset), new Vector3(w - inset, 0, d - inset),
                            new Vector3(w - inset, 0, inset), new Vector3(inset, 0, inset) };
        FitTurnAndShift(local, _points, out Quaternion rotation, out Vector3 origin);
        origin.y = Average(_points).y - fingertipAboveSurface - KeyboardProp.TrackpadTopHeight;
        keyboard.SetTrackpadPose(origin, rotation);
        keyboard.TrackpadLocked = true;
        QSLog.Action("calibration trackpad done: placed at " + QSLog.P(origin) + ", turn " + rotation.eulerAngles.y.ToString("F1") + " deg; locked");
        End();
    }

    /// <summary>Places, sizes and locks the desk from its four corners.</summary>
    private void FinishDesk()
    {
        Vector3 frontLeft = _points[0], frontRight = _points[1], backRight = _points[2], backLeft = _points[3];
        Vector3 across = Flat((frontRight - frontLeft) + (backRight - backLeft)) * 0.5f;
        Vector3 away = Flat((backLeft - frontLeft) + (backRight - frontRight)) * 0.5f;
        float width = across.magnitude, depth = away.magnitude;
        // Local +x is "across", so the turn is the heading of "across" minus 90 degrees.
        Quaternion rotation = Quaternion.Euler(0f, Heading(across) - 90f, 0f);
        // Front-left corner from the middle of all four, which averages out finger placement.
        Vector3 centre = Average(_points);
        Vector3 corner = centre - rotation * new Vector3(width * 0.5f, 0f, depth * 0.5f);
        corner.y = centre.y - fingertipAboveSurface;
        keyboard.SetDesk(corner, rotation, width, depth);
        keyboard.DeskLocked = true;
        QSLog.Action("calibration desk done: " + width.ToString("F2") + " x " + depth.ToString("F2") + " m at " + QSLog.P(corner) + "; locked");
        End();
    }

    /// <summary>Places, sizes and locks the screen from its top-left and bottom-right points.</summary>
    private void FinishScreen()
    {
        Vector3 topLeft = _points[0], bottomRight = _points[1];
        Vector3 right = Flat(bottomRight - topLeft);
        if (right.sqrMagnitude < 0.01f)
        {
            Debug.LogWarning("[Calibration] Screen corners too close together; try again.");
            Begin(Mode.Screen, "scr_1");
            return;
        }
        float width = right.magnitude;
        Vector3 away = Vector3.Cross(right.normalized, Vector3.up);
        Vector3 centre = (topLeft + bottomRight) * 0.5f;
        screen.SetWidth(width);
        screen.MoveTo(centre, Quaternion.LookRotation(away, Vector3.up));
        if (screenMover != null) screenMover.locked = true;
        QSLog.Action("calibration screen done: " + width.ToString("F2") + " m wide at " + QSLog.P(centre) + "; locked");
        End();
    }

    /// <summary>Ends the calibration and shows "done" for two seconds.</summary>
    private void End()
    {
        if (_mode != Mode.None && WorkspaceStore.Instance != null) WorkspaceStore.Instance.Save();
        SetRing(false, Vector3.zero, 0f);
        _mode = Mode.None;
        _stepPrompt = null;
        ShowBriefly("done");
    }

    // --- Small maths helpers ------------------------------------------------------------

    /// <summary>
    /// Least-squares turn (about the vertical) and shift that best map local points onto world points.
    /// </summary>
    /// <param name="local">Points in the part's local space.</param>
    /// <param name="world">The matching measured world points.</param>
    /// <param name="rotation">The turn.</param>
    /// <param name="origin">Where the local origin lands (world; y not set).</param>
    private static void FitTurnAndShift(IList<Vector3> local, IList<Vector3> world, out Quaternion rotation, out Vector3 origin)
    {
        Vector3 cl = Average(local), cw = Average(world);
        float a = 0f, b = 0f;
        for (int i = 0; i < local.Count; i++)
        {
            Vector3 l = local[i] - cl, w = world[i] - cw;
            // Unity's turn by yaw maps (x, z) to (x cos + z sin, -x sin + z cos); the best yaw
            // maximises the sum of dot products, which gives tan(yaw) = b / a.
            a += w.x * l.x + w.z * l.z;
            b += w.x * l.z - w.z * l.x;
        }
        rotation = Quaternion.Euler(0f, Mathf.Atan2(b, a) * Mathf.Rad2Deg, 0f);
        origin = cw - rotation * cl;
    }

    /// <summary>The heading of a direction in degrees, as Unity's yaw (0 = +z, 90 = +x).</summary>
    /// <param name="v">The direction.</param>
    /// <returns>Degrees.</returns>
    private static float Heading(Vector3 v) => Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;

    /// <summary>The vector with its height removed.</summary>
    /// <param name="v">The vector.</param>
    /// <returns>(x, 0, z).</returns>
    private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

    /// <summary>The average of some points.</summary>
    /// <param name="points">The points.</param>
    /// <returns>Their middle.</returns>
    private static Vector3 Average(IList<Vector3> points)
    {
        Vector3 sum = Vector3.zero;
        foreach (Vector3 p in points) sum += p;
        return points.Count > 0 ? sum / points.Count : Vector3.zero;
    }

    // --- The floating instruction --------------------------------------------------------

    /// <summary>Shows a step's instruction until the next step.</summary>
    /// <param name="id">Prompt id from Prompts.json.</param>
    private void ShowStep(string id)
    {
        _stepPrompt = id;
        _promptUntil = 0f;
        SetPromptText(id);
    }

    /// <summary>Shows a message for two seconds, then the current step's instruction (or nothing).</summary>
    /// <param name="id">Prompt id from Prompts.json.</param>
    private void ShowBriefly(string id)
    {
        _promptUntil = Time.time + 2f;
        SetPromptText(id);
    }

    /// <summary>
    /// Points the instruction quad at the prompt's strip in the texture and shows it.
    /// </summary>
    /// <param name="id">Prompt id.</param>
    private void SetPromptText(string id)
    {
        int index = _promptIds.IndexOf(id);
        if (index < 0 || _prompt == null) return;
        int count = _promptIds.Count;
        float vTop = 1f - (float)index / count, vBottom = 1f - (float)(index + 1) / count;
        _promptMesh.uv = new[] { new Vector2(0, vBottom), new Vector2(0, vTop), new Vector2(1, vTop), new Vector2(1, vBottom) };
        _prompt.gameObject.SetActive(true);
        // Speak it, if its voice file was made (tools/make-voice-prompts.sh).
        AudioClip voice = Resources.Load<AudioClip>("Voice/" + id);
        if (voice != null && _audio != null)
        {
            _audio.Stop();
            _audio.clip = voice;
            _audio.Play();
        }
    }

    /// <summary>
    /// Keeps the instruction 55 cm ahead and a little above eye level (so it does
    /// not cover the keyboard), following the head gently; hides or restores it
    /// when a brief message runs out.
    /// </summary>
    private void UpdatePrompt()
    {
        if (_prompt == null) return;
        if (_promptUntil > 0f && Time.time > _promptUntil)
        {
            _promptUntil = 0f;
            if (_stepPrompt != null) SetPromptText(_stepPrompt);
            else _prompt.gameObject.SetActive(false);
        }
        if (!_prompt.gameObject.activeSelf || Camera.main == null) return;
        Transform head = Camera.main.transform;
        Vector3 forward = Flat(head.forward);
        if (forward.sqrMagnitude < 0.0001f) return;
        forward.Normalize();
        Vector3 target = head.position + forward * 0.55f + Vector3.up * 0.12f;
        _prompt.position = Vector3.Lerp(_prompt.position, target, 1f - Mathf.Exp(-Time.deltaTime * 4f));
        _prompt.rotation = Quaternion.LookRotation(forward, Vector3.up);
    }

    /// <summary>Builds the instruction: a dark plate with a text quad in front (hidden).</summary>
    private void BuildPrompt()
    {
        _prompt = new GameObject("Calibration Prompt").transform;
        _prompt.SetParent(transform, false);
        float width = 0.36f, height = width * 192f / 1024f;

        GameObject plate = GameObject.CreatePrimitive(PrimitiveType.Cube);
        plate.name = "Prompt Plate";
        Destroy(plate.GetComponent<Collider>());
        plate.transform.SetParent(_prompt, false);
        plate.transform.localScale = new Vector3(width + 0.02f, height + 0.01f, 0.004f);
        plate.transform.localPosition = new Vector3(0f, 0f, 0.003f);
        Renderer plateRenderer = plate.GetComponent<Renderer>();
        if (plateMaterial != null) plateRenderer.sharedMaterial = plateMaterial;
        var block = new MaterialPropertyBlock();
        block.SetColor("_BaseColor", new Color(0.1f, 0.11f, 0.13f));
        plateRenderer.SetPropertyBlock(block);

        _promptMesh = new Mesh { name = "Prompt Text" };
        float hw = width * 0.5f, hh = height * 0.5f;
        _promptMesh.vertices = new[] { new Vector3(-hw, -hh, 0), new Vector3(-hw, hh, 0), new Vector3(hw, hh, 0), new Vector3(hw, -hh, 0) };
        _promptMesh.uv = new Vector2[4];
        _promptMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        _promptMesh.RecalculateNormals();
        _promptMesh.RecalculateBounds();
        var text = new GameObject("Prompt Text");
        text.transform.SetParent(_prompt, false);
        text.AddComponent<MeshFilter>().sharedMesh = _promptMesh;
        text.AddComponent<MeshRenderer>().sharedMaterial = promptMaterial;
        _prompt.gameObject.SetActive(false);
    }
}
