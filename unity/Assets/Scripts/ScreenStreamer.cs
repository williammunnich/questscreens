// -----------------------------------------------------------------------------
// ScreenStreamer.cs
//
// What this file is for:
//   Shows the Mac's screen in the headset. It
//     1. creates an OpenXR quad composition layer whose picture comes from an
//        Android Surface (not from a Unity texture),
//     2. places that layer in front of the user once head tracking is running,
//     3. hands the layer's Surface to the Java class ScreenStreamClient
//        (Assets/Plugins/Android/ScreenStreamClient.java), which connects to the
//        Mac host app and decodes the H.264 stream straight onto it.
//
//   Why a composition layer: the headset's compositor samples the decoded video
//   directly, once, at full resolution. Text stays sharp and there is no copy
//   through Unity's renderer. The cost is that the layer is drawn on top of the
//   3D scene (Order 1), so nothing in the scene can be in front of it.
//
//   The layer is created from code at run time instead of being saved in the
//   scene, so the scene file stays simple and this file is the one place to read.
//
//   The same component shows any QS1 stream: the Mac screen (port 9944) and the
//   Desk View keyboard camera (port 9945) are two ScreenStreamer objects with
//   different port, size, aspect and placement (see MakeTestScene.cs).
//   HandPointer.cs reads ScreenTransform and ScreenSize to aim at the screen.
//
// Requirements (set by Assets/Editor/QuestProjectSetup.cs and BuildQuest.cs):
//   - package com.unity.xr.compositionlayers (Packages/manifest.json)
//   - OpenXR feature "Composition Layers Support" enabled for Android
//   - INTERNET permission in the APK
//
// Connecting: over USB run `adb reverse tcp:9944 tcp:9944` on the Mac and keep
// macHost at 127.0.0.1. Over Wi-Fi set macHost to the Mac's LAN address.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using Unity.XR.CompositionLayers;
using Unity.XR.CompositionLayers.Extensions;
using Unity.XR.CompositionLayers.Layers;
using Unity.XR.CompositionLayers.Services;
using UnityEngine;
using UnityEngine.XR;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.XR.OpenXR.CompositionLayers;
#endif

/// <summary>
/// Creates the floating "Mac screen" and keeps the stream client running while
/// the app is in the foreground. Put it on an empty GameObject in the scene;
/// it builds everything else itself.
/// </summary>
public class ScreenStreamer : MonoBehaviour
{
    /// <summary>The two shapes a stream can be shown on.</summary>
    public enum Shape
    {
        /// <summary>A flat rectangle (the Mac screen, the keyboard camera).</summary>
        Quad,
        /// <summary>
        /// A full 360-degree cylinder around the user, for the eye-level band of a
        /// 360 camera's panorama (the Mac sends only that band, see CameraStream.swift).
        /// </summary>
        Cylinder360,
    }

    /// <summary>Which shape this stream is shown on.</summary>
    public Shape shape = Shape.Quad;

    /// <summary>Cylinder360 only: distance from the eyes to the cylinder wall, in metres.</summary>
    public float cylinderRadiusMetres = 3f;

    /// <summary>Mac address. 127.0.0.1 works over USB with adb reverse.</summary>
    [Tooltip("Mac address. 127.0.0.1 over USB (with adb reverse), otherwise the Mac's LAN IP.")]
    public string macHost = "127.0.0.1";

    /// <summary>Mac TCP port; must match StreamProtocol.port in the Mac app.</summary>
    public int macPort = 9944;

    /// <summary>Screen width in metres. Height follows from <see cref="aspect"/>.</summary>
    [Tooltip("Width of the virtual screen in metres.")]
    public float screenWidthMetres = 1.6f;

    /// <summary>Width divided by height of the picture: 16:9 for the screen, 4:3 for Desk View.</summary>
    public float aspect = 16f / 9f;

    /// <summary>How far in front of the eyes the screen is placed, in metres.</summary>
    public float distanceMetres = 1.5f;

    /// <summary>How far above (positive) or below (negative) eye height the centre goes, in metres.</summary>
    public float heightOffsetMetres = 0f;

    /// <summary>How far right (positive) or left (negative) of straight ahead the centre goes, in metres.</summary>
    public float sideOffsetMetres = 0f;

    /// <summary>Turn about the vertical axis in degrees, so a side panel can face the user.</summary>
    public float yawDegrees = 0f;

    /// <summary>
    /// When true, the panel's shape follows the picture size the Mac announces
    /// (used for the USB camera, whose size is not known in advance).
    /// </summary>
    public bool matchStreamAspect = false;

    /// <summary>
    /// Extra desktops: hide this screen while its Mac stream is not running (the Mac may run
    /// fewer extra desktops than the headset has screens; menu "Add screen"). Hidden = the layer
    /// shrunk to a speck, because switching the layer off would destroy its Android Surface.
    /// </summary>
    public bool hideWhenDisconnected = false;

    /// <summary>False while hidden (closed, or hideWhenDisconnected and no stream); hand control skips it then.</summary>
    public bool Live { get; private set; } = true;

    /// <summary>
    /// Which Mac desktop this is: 0 = the main screen, n = extra desktop n (port 9948 + n).
    /// Closing an extra desktop's screen asks the Mac to remove that desktop; closing the main
    /// screen only hides it here (it is the Mac's real display). Menu "Add screen" reopens.
    /// </summary>
    public int desktopNumber = 0;

    /// <summary>True after the close button hid the main screen (extra screens close on the Mac instead).</summary>
    public bool userClosed;

    /// <summary>Every screen, for the menu's "Add screen" (reopens the main screen first).</summary>
    public static readonly System.Collections.Generic.List<ScreenStreamer> All = new System.Collections.Generic.List<ScreenStreamer>();

    /// <summary>Registers in All.</summary>
    private void Awake() { All.Add(this); _homeWidth = screenWidthMetres; }

    /// <summary>
    /// Material for the screen's invisible window in the 3D picture (HolePunch.shader), so the
    /// screen stays visible when the lake room (LakeView.cs) is drawn around it.
    /// </summary>
    public Material holeMaterial;

    /// <summary>The window quad (child of the layer object), made on first use.</summary>
    private Transform _hole;

    /// <summary>Keeps the window quad the screen's size, and off while the screen is hidden.</summary>
    private void LateUpdate()
    {
        if (_screenObject == null || holeMaterial == null) return;
        if (_hole == null)
        {
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = name + " Window";
            Destroy(quad.GetComponent<Collider>());
            quad.GetComponent<Renderer>().sharedMaterial = holeMaterial;
            quad.GetComponent<Renderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _hole = quad.transform;
            _hole.SetParent(_screenObject.transform, false);
        }
        _hole.gameObject.SetActive(Live);
        Vector2 size = ScreenSize;
        _hole.localScale = new Vector3(size.x, size.y, 1f);
    }

    /// <summary>The width set in the scene, for "Reset to home".</summary>
    private float _homeWidth;

    /// <summary>
    /// Sets width and shape together (the gizmo's width/height bars on an extra desktop; the
    /// Mac then gives that desktop the same shape, see ScreenMover).
    /// </summary>
    /// <param name="width">Width in metres.</param>
    /// <param name="newAspect">Width / height.</param>
    public void SetShape(float width, float newAspect)
    {
        aspect = Mathf.Clamp(newAspect, 0.25f, 4f);
        SetWidth(width);
    }

    /// <summary>Menu "Reset to home": the scene's width and place in front of the user (closed main screen reopens).</summary>
    public void ResetHome()
    {
        userClosed = false;
        SetWidth(_homeWidth);
        BringToFront();
    }

    /// <summary>
    /// Shows (full size) or hides (a speck) the screen.
    /// </summary>
    /// <param name="live">True to show.</param>
    private void SetLive(bool live)
    {
        Live = live;
        if (_layer != null && _layer.LayerData is QuadLayerData quad)
            quad.Size = live ? ScreenSize : new Vector2(0.001f, 0.001f);
    }

    /// <summary>Close button (ScreenMover): hides this screen; for an extra desktop the Mac removes the desktop.</summary>
    public void Close()
    {
        if (desktopNumber > 0)
        {
            if (HandPointer.Instance != null)
                HandPointer.Instance.Send("{\"type\":\"close_screen\",\"screen\":" + desktopNumber + "}");
        }
        else userClosed = true;
        SetLive(false);
        QSLog.Action(name + " closed");
    }

    /// <summary>
    /// Tilt back in degrees: 0 = upright like a monitor, 90 = lying flat like a desk.
    /// The keyboard camera uses a large tilt so it lies roughly where the real keyboard is.
    /// </summary>
    public float tiltDegrees = 0f;

    /// <summary>Layer order: higher numbers are drawn over lower ones (all are over the 3D scene).</summary>
    public int layerOrder = 1;

    /// <summary>
    /// True once the user has moved this screen by hand (ScreenMover). Such a
    /// screen stays where it was put when the headset is taken off and on again;
    /// recentering still brings every screen back in front of the user.
    /// </summary>
    private bool _userPlaced;

    /// <summary>
    /// Moves the screen (used by ScreenMover while the user drags it).
    /// </summary>
    /// <param name="position">New centre, world space.</param>
    /// <param name="rotation">New rotation, world space.</param>
    public void MoveTo(Vector3 position, Quaternion rotation)
    {
        if (_screenObject == null)
            return;
        _screenObject.transform.SetPositionAndRotation(position, rotation);
        _userPlaced = true;
    }

    /// <summary>
    /// Changes the screen's width (the height follows the aspect), for resizing by hand.
    /// </summary>
    /// <param name="width">New width in metres, kept between 0.3 and 4.</param>
    public void SetWidth(float width)
    {
        screenWidthMetres = Mathf.Clamp(width, 0.3f, 4f);
        if (_layer != null && _layer.LayerData is QuadLayerData quad && Live)
            quad.Size = ScreenSize;
        _userPlaced = true;
    }

    /// <summary>Menu action: put the screen back in front of the user.</summary>
    public void BringToFront()
    {
        _userPlaced = false;
        if (_screenObject != null && isActiveAndEnabled)
            StartCoroutine(PlaceAfterTracking());
    }

    /// <summary>The floating screen's transform (null until Start has run). Used by HandPointer.</summary>
    public Transform ScreenTransform => _screenObject != null ? _screenObject.transform : null;

    /// <summary>The floating screen's size in metres (width, height).</summary>
    public Vector2 ScreenSize => new Vector2(screenWidthMetres, screenWidthMetres / aspect);

    /// <summary>
    /// Pixel size of the Android Surface. The decoder writes the Mac's picture
    /// into it; matching the default stream size (1920x1080) avoids scaling.
    /// </summary>
    public Vector2 surfaceResolution = new Vector2(1920, 1080);

    /// <summary>The layer's GameObject (child of this one).</summary>
    private GameObject _screenObject;

    /// <summary>The composition layer component on <see cref="_screenObject"/>.</summary>
    private CompositionLayer _layer;

#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>The Java ScreenStreamClient, or null before the Surface exists.</summary>
    private AndroidJavaObject _client;

    /// <summary>The Surface as a JNI global reference, kept for restarts after a pause.</summary>
    private IntPtr _surface = IntPtr.Zero;
#endif

    /// <summary>
    /// Unity entry point. Builds the layer, waits for tracking and for the
    /// Surface, then starts the stream client.
    /// </summary>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator Start()
    {
        CreateScreenLayer();
#if UNITY_ANDROID && !UNITY_EDITOR
        // Only on the headset: that is where Meta's passthrough layer exists.
        if (layerOrder < 0)
            StartCoroutine(MakeRoomBelow());
#endif

        // Wait for real head tracking so the screen lands in front of the user,
        // not in front of where the camera was before the first pose arrived.
        yield return WaitForHeadPose();
        PlaceInFrontOfHead();

#if UNITY_ANDROID && !UNITY_EDITOR
        // The OpenXR plug-in creates the Surface a frame or more after the
        // layer is enabled, so ask until it exists (give up after 10 s).
        float deadline = Time.realtimeSinceStartup + 10f;
        IntPtr surface = IntPtr.Zero;
        while (surface == IntPtr.Zero && Time.realtimeSinceStartup < deadline)
        {
            if (CompositionLayerManager.TryGetLayerId(_layer, out int layerId))
                surface = OpenXRLayerUtility.GetLayerAndroidSurfaceObject(layerId);
            if (surface == IntPtr.Zero)
                yield return null;
        }

        if (surface == IntPtr.Zero)
        {
            Debug.LogError("[ScreenStreamer] No Android Surface for the screen layer. "
                + "Is the OpenXR 'Composition Layers Support' feature enabled for Android?");
            yield break;
        }

        _surface = AndroidJNI.NewGlobalRef(surface);
        StartClient();
        StartCoroutine(LogStatusEvery(5f));
        if (matchStreamAspect)
            StartCoroutine(MatchAspectWhenConnected());
        StartCoroutine(HideWhileDisconnected());
#else
        Debug.Log("[ScreenStreamer] Streaming only runs on the headset (Android build).");
#endif
    }

    // --- Re-placing the screen ------------------------------------------------
    // The screen is put in front of wherever the headset faces. If the app starts
    // while the headset lies on the desk, that is a useless spot, so the screen is
    // placed again (2026-11-27):
    //   - when the app resumes (the headset is put on again, or the user comes
    //     back from another app), and
    //   - when the user recenters (Quest gesture: look at the palm, pinch and hold;
    //     or hold the Meta button on a controller), which fires trackingOriginUpdated.

    /// <summary>The XR input subsystems we listen to for recentering.</summary>
    private readonly List<XRInputSubsystem> _inputSubsystems = new List<XRInputSubsystem>();

    /// <summary>Subscribes to recenter events of every running XR input subsystem.</summary>
    private void OnEnable()
    {
        SubsystemManager.GetSubsystems(_inputSubsystems);
        foreach (XRInputSubsystem subsystem in _inputSubsystems)
            subsystem.trackingOriginUpdated += OnRecentered;
    }

    /// <summary>Unsubscribes from the recenter events.</summary>
    private void OnDisable()
    {
        foreach (XRInputSubsystem subsystem in _inputSubsystems)
            subsystem.trackingOriginUpdated -= OnRecentered;
        _inputSubsystems.Clear();
    }

    /// <summary>
    /// Called by the XR input subsystem after the user recentered.
    /// </summary>
    /// <param name="subsystem">The subsystem that changed its origin.</param>
    private void OnRecentered(XRInputSubsystem subsystem)
    {
        // With a saved layout, WorkspaceStore puts the screens back from the room anchor.
        if (WorkspaceStore.HasLayout) return;
        _userPlaced = false;
        if (_screenObject != null && isActiveAndEnabled)
            StartCoroutine(PlaceAfterTracking());
    }

    /// <summary>
    /// Waits two frames so the camera has the new head pose, then places the screen.
    /// </summary>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator PlaceAfterTracking()
    {
        yield return null;
        yield return null;
        PlaceInFrontOfHead();
    }

    /// <summary>
    /// Unity calls this with false when the app comes back to the front (for
    /// example when the headset is put on). The screen is then placed again.
    /// </summary>
    /// <param name="paused">True when going to the background.</param>
    private void OnApplicationPause(bool paused)
    {
        if (!paused && !_userPlaced && _screenObject != null && isActiveAndEnabled)
            StartCoroutine(PlaceAfterTracking());
#if UNITY_ANDROID && !UNITY_EDITOR
        PauseClient(paused);
#endif
    }

    /// <summary>
    /// Makes the child GameObject with a quad composition layer whose source is
    /// an Android Surface. Everything is configured while the object is
    /// inactive, because the native layer is created when it becomes active.
    /// </summary>
    private void CreateScreenLayer()
    {
        _screenObject = new GameObject(name + " Layer");
        _screenObject.SetActive(false);
        _screenObject.transform.SetParent(transform, false);

        _layer = _screenObject.AddComponent<CompositionLayer>();
        if (shape == Shape.Cylinder360)
        {
            _layer.ChangeLayerDataType<CylinderLayerData>();
            var cylinder = (CylinderLayerData)_layer.LayerData;
            cylinder.Radius = cylinderRadiusMetres;
            // Just under a full circle: the layer accepts angles below 2 pi only.
            cylinder.CentralAngleInDegrees = 359.9f;
            // Width of the wall (radius x angle) divided by its height = the picture's shape.
            cylinder.MaintainAspectRatio = true;
            cylinder.AspectRatio = aspect;
            cylinder.ApplyTransformScale = false;
        }
        else
        {
            _layer.ChangeLayerDataType<QuadLayerData>();
            var quad = (QuadLayerData)_layer.LayerData;
            quad.Size = ScreenSize;
            quad.ApplyTransformScale = false;
        }
        // Order 1 or more: drawn over the 3D scene (the scene itself is order 0).
        _layer.Order = layerOrder;

        TexturesExtension textures = _screenObject.AddComponent<TexturesExtension>();
        textures.sourceTexture = TexturesExtension.SourceTextureEnum.AndroidSurface;
        textures.Resolution = surfaceResolution;

        _screenObject.SetActive(true);
    }

    /// <summary>
    /// Waits until the main camera has moved away from the origin (a sign the
    /// headset pose is being applied), or 3 seconds, whichever comes first.
    /// </summary>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator WaitForHeadPose()
    {
        float deadline = Time.realtimeSinceStartup + 3f;
        while (Time.realtimeSinceStartup < deadline)
        {
            Camera cam = Camera.main;
            if (cam != null && cam.transform.localPosition != Vector3.zero)
                yield break;
            yield return null;
        }
    }

    /// <summary>
    /// Puts the screen <see cref="distanceMetres"/> ahead of the eyes and
    /// <see cref="heightOffsetMetres"/> above eye height, level (ignores head
    /// tilt), turned to face the user and then tilted back by <see cref="tiltDegrees"/>.
    /// </summary>
    private void PlaceInFrontOfHead()
    {
        Camera cam = Camera.main;
        if (cam == null)
        {
            Debug.LogWarning("[ScreenStreamer] No MainCamera; screen left at the origin.");
            return;
        }

        Transform head = cam.transform;
        Vector3 forward = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.0001f)
            forward = Vector3.forward;
        forward.Normalize();

        if (shape == Shape.Cylinder360)
        {
            // The cylinder is centred on the eyes, upright, with the middle of the
            // panorama (the camera's front lens) straight ahead. Recentering turns it
            // with the user, so it can be lined up again if the camera's view drifts.
            _screenObject.transform.position = head.position + Vector3.up * heightOffsetMetres;
            _screenObject.transform.rotation = Quaternion.LookRotation(forward, Vector3.up) * Quaternion.Euler(0f, yawDegrees, 0f);
            Debug.Log("[ScreenStreamer] " + name + " (360 cylinder) centred at " + _screenObject.transform.position);
            return;
        }

        Vector3 right = Vector3.Cross(Vector3.up, forward);
        _screenObject.transform.position = head.position + forward * distanceMetres
            + Vector3.up * heightOffsetMetres + right * sideOffsetMetres;
        // Same convention as a Unity Quad or UI canvas: the layer's forward axis
        // points away from the viewer. Tilting back is a rotation about the
        // screen's own horizontal (right) axis.
        Quaternion facing = Quaternion.LookRotation(forward, Vector3.up);
        _screenObject.transform.rotation = facing * Quaternion.Euler(tiltDegrees, yawDegrees, 0f);
        QSLog.Action(name + " placed in front of the user at " + QSLog.P(_screenObject.transform.position));
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>Creates (if needed) and starts the Java stream client.</summary>
    private void StartClient()
    {
        if (_surface == IntPtr.Zero)
            return;

        if (_client == null)
        {
            // AndroidJavaObject cannot pass a raw jobject as a constructor
            // argument, so the constructor is called through JNI directly.
            IntPtr cls = AndroidJNI.FindClass("com/example/questscreens/ScreenStreamClient");
            IntPtr ctor = AndroidJNI.GetMethodID(cls, "<init>", "(Ljava/lang/Object;Ljava/lang/String;I)V");
            IntPtr hostString = AndroidJNI.NewStringUTF(macHost);
            jvalue[] args = new jvalue[3];
            args[0].l = _surface;
            args[1].l = hostString;
            args[2].i = macPort;
            IntPtr obj = AndroidJNI.NewObject(cls, ctor, args);
            AndroidJNI.DeleteLocalRef(hostString);
            AndroidJNI.DeleteLocalRef(cls);
            if (obj == IntPtr.Zero)
            {
                Debug.LogError("[ScreenStreamer] Could not create ScreenStreamClient (see logcat for the Java exception).");
                AndroidJNI.ExceptionClear();
                return;
            }
            _client = new AndroidJavaObject(obj);
            AndroidJNI.DeleteLocalRef(obj);
        }

        _client.Call("start");
        Debug.Log("[ScreenStreamer] Stream client started for " + macHost + ":" + macPort);
    }

    /// <summary>
    /// For a layer behind the 3D scene (negative order): Meta's passthrough layer
    /// is also at order -1 and is created a little after start. This moves any
    /// other layer at our order one step further back, so the order is:
    /// passthrough (grey room), then this layer (the colour band), then the app's
    /// 3D objects (keyboard model, grab bars), then the screens. Keeps checking
    /// for 10 seconds because the passthrough layer appears late.
    /// </summary>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator MakeRoomBelow()
    {
        // Every half second, for as long as the app runs: any layer that is not a screen (the
        // passthrough) and sits at or above the lowest screen's order is put just below it.
        // (Was: each screen moved only a layer with its own order, for 10 s; with 3+ screens the
        // passthrough ended up tied with screen 3 and covered it, 2026-11-27.)
        var wait = new WaitForSecondsRealtime(0.5f);
        var screenLayers = new System.Collections.Generic.HashSet<CompositionLayer>();
        while (true)
        {
            if (_layer != null && _layer.Order != layerOrder)
                _layer.Order = layerOrder;
            screenLayers.Clear();
            int lowest = int.MaxValue;
            foreach (ScreenStreamer streamer in All)
            {
                if (streamer == null || streamer._layer == null) continue;
                screenLayers.Add(streamer._layer);
                lowest = Mathf.Min(lowest, streamer.layerOrder);
            }
            if (lowest != int.MaxValue)
            {
                foreach (CompositionLayer other in FindObjectsByType<CompositionLayer>(FindObjectsSortMode.None))
                {
                    if (screenLayers.Contains(other) || other.Order > 0 || other.Order < lowest) continue;
                    other.Order = lowest - 1;
                    Debug.Log("[ScreenStreamer] Moved layer '" + other.name + "' to order " + (lowest - 1) + " so every screen sits above it.");
                }
            }
            yield return wait;
        }
    }

    /// <summary>
    /// Every half second: show the screen while its stream is connected, hide it otherwise
    /// (see hideWhenDisconnected).
    /// </summary>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator HideWhileDisconnected()
    {
        var wait = new WaitForSecondsRealtime(0.5f);
        if (hideWhenDisconnected) SetLive(false);
        while (_client != null)
        {
            bool visible = !userClosed && (!hideWhenDisconnected || _client.Call<bool>("isConnected"));
            if (visible != Live)
            {
                SetLive(visible);
                QSLog.Action(name + (visible ? " shown" : " hidden") + (userClosed ? " (closed)" : hideWhenDisconnected ? " (Mac desktop " + (visible ? "running)" : "not running)") : ""));
            }
            yield return wait;
        }
    }

    /// <summary>
    /// Waits until the Mac has announced the picture size, then reshapes the
    /// panel to that aspect (keeping its width).
    /// </summary>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator MatchAspectWhenConnected()
    {
        // Keeps watching: when the Mac changes the picture size (a reshaped desktop), follow it.
        var wait = new WaitForSecondsRealtime(0.5f);
        int lastWidth = 0, lastHeight = 0;
        while (_client != null)
        {
            int width = _client.Call<int>("getVideoWidth");
            int height = _client.Call<int>("getVideoHeight");
            if (width > 0 && height > 0 && (width != lastWidth || height != lastHeight))
            {
                lastWidth = width;
                lastHeight = height;
                aspect = (float)width / height;
                if (_layer.LayerData is CylinderLayerData cylinder)
                    cylinder.AspectRatio = aspect;
                else if (_layer.LayerData is QuadLayerData quad && Live)
                    quad.Size = ScreenSize;
                Debug.Log("[ScreenStreamer] " + name + " shaped to " + width + "x" + height);
                // keep watching
            }
            yield return wait;
        }
    }

    /// <summary>
    /// Writes the client's status to the log now and then, so `adb logcat -s Unity QuestScreens`
    /// shows what is happening without a UI in the headset.
    /// </summary>
    /// <param name="seconds">Interval between log lines.</param>
    /// <returns>Coroutine steps.</returns>
    private IEnumerator LogStatusEvery(float seconds)
    {
        var wait = new WaitForSecondsRealtime(seconds);
        while (true)
        {
            yield return wait;
            if (_client != null)
                Debug.Log("[ScreenStreamer] " + name + ": " + _client.Call<string>("getStatus"));
        }
    }

    /// <summary>
    /// Stops streaming while the app is in the background (headset off or another
    /// app in front) and starts again when it comes back. Called from OnApplicationPause.
    /// </summary>
    /// <param name="paused">True when going to the background.</param>
    private void PauseClient(bool paused)
    {
        if (_client == null)
            return;
        if (paused)
            _client.Call("stop");
        else
            _client.Call("start");
    }

    /// <summary>Stops the client and frees the JNI references.</summary>
    private void OnDestroy()
    {
        if (_client != null)
        {
            _client.Call("stop");
            _client.Dispose();
            _client = null;
        }
        if (_surface != IntPtr.Zero)
        {
            AndroidJNI.DeleteGlobalRef(_surface);
            _surface = IntPtr.Zero;
        }
    }
#endif
}
