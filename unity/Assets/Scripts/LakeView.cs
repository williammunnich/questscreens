// -----------------------------------------------------------------------------
// LakeView.cs
//
// What this file is for:
//   "Lake view" (2026-11-27: a scenic overlook of a lake): instead of the real room
//   (passthrough), the user sits in a simple bright room - wooden floor, white
//   side and back walls, a ceiling - whose front is one big window onto a
//   lake valley. The view is a 360 degree photo, Poly Haven "Cayley Lookout"
//   (CC0, polyhaven.com/a/cayley_lookout, downloaded 2026-11-27), shown as the
//   sky (Resources/Environment/LakeOverlook.jpg via the material
//   Resources/Environment/LakeSky.mat, shader Skybox/Panoramic).
//
//   OPTIONAL CUSTOM HOUSE: if Resources/House/House.fbx exists (not included),
//   lake view puts the user inside that model instead of the simple room. The
//   model needs two empty objects: "QS_Seat" (on the floor where the user
//   sits) and "QS_Look" (the direction to put behind the screens). The sky is
//   then Resources/Environment/HouseSky.mat (Skybox/Procedural). "Turn view"
//   turns the model about the seat.
//
//   Menu "Lake view" switches between lake and passthrough; "Turn view" turns
//   the photo by 45 degrees (to put the lake behind the screens). Both are
//   remembered (PlayerPrefs "lakeView", "lakeTurn").
//
//   How the screens stay visible: they are drawn behind the 3D picture
//   (underlays), so each screen gets an invisible window (HolePunch.shader) in
//   the 3D picture; see ScreenStreamer.UpdateHole.
//
//   The room is built in code around the main screen's direction when lake view
//   turns on: window wall 1 m behind the main screen, floor at the floor (the XR
//   origin is on the floor).
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using UnityEngine;
using UnityEngine.XR.ARFoundation;

/// <summary>
/// Switches between passthrough and the lake room.
/// </summary>
public class LakeView : MonoBehaviour
{
    /// <summary>The one LakeView (menu access).</summary>
    public static LakeView Instance { get; private set; }

    /// <summary>The headset camera (its background and ARCameraManager are switched).</summary>
    public Camera headCamera;

    /// <summary>The main screen (the room faces its direction).</summary>
    public ScreenStreamer screen;

    /// <summary>Lit material used for the room's parts (colour set per part).</summary>
    public Material roomMaterial;

    /// <summary>True while the lake room is shown (remembered).</summary>
    public bool LakeOn { get; private set; }

    /// <summary>The room's parts (built the first time), and the sky material.</summary>
    private GameObject _room;
    private Material _sky;

    /// <summary>Optional custom house model (Resources/House/House.fbx, not included), or null; its sky.</summary>
    private GameObject _housePrefab;
    private Material _houseSky;

    /// <summary>Registers and applies the remembered choice once the screen is placed.</summary>
    private void Start()
    {
        Instance = this;
        _sky = Resources.Load<Material>("Environment/LakeSky");
        _housePrefab = Resources.Load<GameObject>("House/House");
        _houseSky = Resources.Load<Material>("Environment/HouseSky");
        if (PlayerPrefs.GetInt("lakeView", 0) == 1)
            Invoke(nameof(TurnOnLater), 3f);
    }

    /// <summary>Turns lake view on after start-up (the main screen is placed by then).</summary>
    private void TurnOnLater() => SetLake(true);

    /// <summary>Menu "Lake view": switch.</summary>
    public void Toggle() => SetLake(!LakeOn);

    /// <summary>
    /// Shows the lake room (passthrough off) or the real room (passthrough on).
    /// </summary>
    /// <param name="on">True for the lake.</param>
    public void SetLake(bool on)
    {
        LakeOn = on;
        PlayerPrefs.SetInt("lakeView", on ? 1 : 0);
        PlayerPrefs.Save();
        if (headCamera == null) headCamera = Camera.main;
        ARCameraManager passthrough = headCamera != null ? headCamera.GetComponent<ARCameraManager>() : null;
        if (passthrough != null) passthrough.enabled = !on;
        if (on && _housePrefab != null && _houseSky != null)
        {
            RenderSettings.skybox = _houseSky;
            headCamera.clearFlags = CameraClearFlags.Skybox;
            BuildHouse();
        }
        else if (on && _sky != null)
        {
            _sky.SetFloat("_Rotation", PlayerPrefs.GetFloat("lakeTurn", 0f));
            RenderSettings.skybox = _sky;
            headCamera.clearFlags = CameraClearFlags.Skybox;
            BuildRoom();
        }
        else if (headCamera != null)
        {
            // Passthrough needs a fully see-through background.
            headCamera.clearFlags = CameraClearFlags.SolidColor;
            headCamera.backgroundColor = new Color(0f, 0f, 0f, 0f);
        }
        if (_room != null) _room.SetActive(on);
        QSLog.Action(on ? "lake view on" : "lake view off (passthrough)");
    }

    /// <summary>Menu "Turn view": turns the photo by 45 degrees.</summary>
    public void Turn()
    {
        float turn = (PlayerPrefs.GetFloat("lakeTurn", 0f) + 45f) % 360f;
        PlayerPrefs.SetFloat("lakeTurn", turn);
        PlayerPrefs.Save();
        if (_housePrefab != null && LakeOn) BuildHouse();
        else if (_sky != null) _sky.SetFloat("_Rotation", turn);
        QSLog.Action("lake view turned to " + turn + " deg");
    }

    /// <summary>
    /// Builds (or re-aims) the room: facing the main screen's direction, centred on the user.
    /// Sizes in metres: 7 wide, 3 high; window wall 1 m behind the main screen.
    /// </summary>
    private void BuildRoom()
    {
        Transform head = headCamera != null ? headCamera.transform : null;
        Transform main = screen != null ? screen.ScreenTransform : null;
        Vector3 user = head != null ? head.position : Vector3.zero;
        Vector3 forward = main != null ? main.position - user : Vector3.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.01f) forward = Vector3.forward;
        float front = Mathf.Max(1.5f, forward.magnitude + 1f);
        if (_room == null)
        {
            _room = new GameObject("Lake Room");
            Color wood = new Color(0.55f, 0.38f, 0.24f), wall = new Color(0.93f, 0.92f, 0.89f), frame = new Color(0.18f, 0.17f, 0.16f);
            // Floor and ceiling (local z = towards the window).
            Part("Floor", new Vector3(0f, -0.01f, 0f), new Vector3(7f, 0.02f, 7f), wood);
            Part("Ceiling", new Vector3(0f, 3f, 0f), new Vector3(7f, 0.05f, 7f), wall);
            Part("Left Wall", new Vector3(-3.5f, 1.5f, 0f), new Vector3(0.1f, 3f, 7f), wall);
            Part("Right Wall", new Vector3(3.5f, 1.5f, 0f), new Vector3(0.1f, 3f, 7f), wall);
            Part("Back Wall", new Vector3(0f, 1.5f, -3.5f), new Vector3(7f, 3f, 0.1f), wall);
            // Window wall: sill, head, and slim mullions every 1.4 m (no glass: the view is the sky photo).
            Part("Sill", new Vector3(0f, 0.2f, 3.5f), new Vector3(7f, 0.4f, 0.15f), frame);
            Part("Window Head", new Vector3(0f, 2.9f, 3.5f), new Vector3(7f, 0.2f, 0.15f), frame);
            for (int i = -2; i <= 2; i++)
                Part("Mullion", new Vector3(i * 1.4f, 1.55f, 3.5f), new Vector3(0.06f, 2.5f, 0.08f), frame);
        }
        // Window wall "front" metres ahead of the user; room 7 m deep, so the user stands 3.5 - front from its centre.
        Quaternion facing = Quaternion.LookRotation(forward.normalized, Vector3.up);
        _room.transform.SetPositionAndRotation(new Vector3(user.x, 0f, user.z) + facing * new Vector3(0f, 0f, front - 3.5f), facing);
    }

    /// <summary>
    /// Places the custom house model: the seat marker under the user's head on the real floor, the
    /// lake marker in the main screen's direction (plus the "Turn view" angle). Made the first
    /// time (shadows off, to keep the Quest 2 fast).
    /// </summary>
    private void BuildHouse()
    {
        if (_room == null)
        {
            _room = Instantiate(_housePrefab);
            _room.name = "Custom House";
            foreach (Renderer r in _room.GetComponentsInChildren<Renderer>())
            {
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
            Bounds bounds = new Bounds(_room.transform.position, Vector3.zero);
            foreach (Renderer r in _room.GetComponentsInChildren<Renderer>()) bounds.Encapsulate(r.bounds);
            QSLog.Action("house loaded: " + _room.GetComponentsInChildren<Renderer>().Length + " parts, size " + QSLog.P(bounds.size) + " m");
        }
        Transform seat = FindDeep(_room.transform, "QS_Seat"), look = FindDeep(_room.transform, "QS_Look");
        if (seat == null || look == null) { QSLog.Action("house: markers QS_Seat/QS_Look missing"); return; }

        // Where the user is and which way the screens are.
        Transform head = headCamera != null ? headCamera.transform : null;
        Transform main = screen != null ? screen.ScreenTransform : null;
        Vector3 user = head != null ? head.position : Vector3.zero;
        Vector3 forward = main != null ? main.position - user : Vector3.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.01f) forward = Vector3.forward;

        // Seat and lake direction in the house's own space.
        _room.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        Vector3 seatLocal = seat.position, toLake = look.position - seat.position;
        toLake.y = 0f;
        float yaw = Vector3.SignedAngle(toLake, forward, Vector3.up) + PlayerPrefs.GetFloat("lakeTurn", 0f);
        Quaternion turn = Quaternion.Euler(0f, yaw, 0f);
        _room.transform.SetPositionAndRotation(new Vector3(user.x, 0f, user.z) - turn * seatLocal, turn);
        QSLog.Action("house placed: seat under the user, lake " + yaw.ToString("F0") + " deg turned");
    }

    /// <summary>
    /// Finds a child at any depth by name.
    /// </summary>
    /// <param name="parent">Where to search.</param>
    /// <param name="childName">The name.</param>
    /// <returns>The child, or null.</returns>
    private static Transform FindDeep(Transform parent, string childName)
    {
        foreach (Transform child in parent.GetComponentsInChildren<Transform>(true))
            if (child.name == childName) return child;
        return null;
    }

    /// <summary>
    /// Adds one box to the room.
    /// </summary>
    /// <param name="partName">Object name.</param>
    /// <param name="centre">Centre in room space (metres).</param>
    /// <param name="size">Size (metres).</param>
    /// <param name="colour">Colour.</param>
    private void Part(string partName, Vector3 centre, Vector3 size, Color colour)
    {
        GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        box.name = partName;
        Destroy(box.GetComponent<Collider>());
        box.transform.SetParent(_room.transform, false);
        box.transform.localPosition = centre;
        box.transform.localScale = size;
        Renderer renderer = box.GetComponent<Renderer>();
        if (roomMaterial != null) renderer.sharedMaterial = roomMaterial;
        var block = new MaterialPropertyBlock();
        block.SetColor("_BaseColor", colour);
        renderer.SetPropertyBlock(block);
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
    }
}
