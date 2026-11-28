// -----------------------------------------------------------------------------
// KeyboardTrackingFeature.cs
//
// What this file is for:
//   Tracks the REAL keyboard (an Apple Magic Keyboard) with the Quest's
//   own cameras, so the virtual keyboard sits exactly on the real one and follows
//   it when it moves (2026-11-27). Uses Meta's OpenXR extension
//   XR_FB_keyboard_tracking directly, without Meta's SDK.
//
//   Status (2026-11-27): Meta marks this extension deprecated (its replacement,
//   the "generic keyboard tracker", is Quest 3/3S only). Whether the Quest 2's
//   runtime still offers it is checked at start and written to the action log:
//   "keyboard tracking: ...". The trackpad cannot be tracked (no Quest feature
//   for it); it keeps its calibrated place.
//
//   Headset setting needed: Settings > Physical Space (or Devices) > Keyboard >
//   Tracked keyboard > choose the Apple Magic Keyboard. The keyboard can stay
//   connected to the Mac ("remote" keyboard); both kinds are asked for.
//
//   How it works:
//     - Unity's OpenXR plugin asks for the extension (OpenxrExtensionStrings
//       below) and calls this feature when the instance, session and app space
//       exist; the extension's functions are fetched with xrGetInstanceProcAddr.
//     - Every 2 s until a keyboard is found: xrQuerySystemTrackedKeyboardFB.
//       Then xrCreateKeyboardSpaceFB once, and xrLocateSpace every frame against
//       the app's space (the XR Origin's tracking space).
//     - OpenXR is right-handed (z towards the viewer), Unity left-handed:
//       position (x, y, -z), rotation (-x, -y, z, w).
//   Constants and struct layouts: from the OpenXR headers in Unity's package
//   (Library/PackageCache/com.unity.xr.openxr*/.../openxr_reflection_full.h).
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
#if UNITY_EDITOR
using UnityEditor.XR.OpenXR.Features;
#endif

/// <summary>
/// OpenXR feature: tracked physical keyboard (XR_FB_keyboard_tracking).
/// </summary>
#if UNITY_EDITOR
[OpenXRFeature(UiName = "Quest Screens: Tracked Keyboard",
    BuildTargetGroups = new[] { UnityEditor.BuildTargetGroup.Android },
    Company = "Quest Screens",
    Desc = "Tracks the real keyboard (XR_FB_keyboard_tracking).",
    OpenxrExtensionStrings = ExtensionName,
    Version = "0.1.0",
    FeatureId = FeatureId)]
#endif
public class KeyboardTrackingFeature : OpenXRFeature
{
    /// <summary>The OpenXR extension, and this feature's id in the OpenXR settings.</summary>
    public const string ExtensionName = "XR_FB_keyboard_tracking";
    public const string FeatureId = "com.example.questscreens.keyboardtracking";

    // --- OpenXR numbers (openxr_reflection_full.h) --------------------------------
    private const int TypeKeyboardSpaceCreateInfo = 1000116009;
    private const int TypeKeyboardTrackingQuery = 1000116004;
    private const int TypeSpaceLocation = 42;                 // XR_TYPE_SPACE_LOCATION
    private const ulong QueryLocal = 0x2, QueryRemote = 0x4;  // XR_KEYBOARD_TRACKING_QUERY_*_BIT_FB
    private const ulong FlagExists = 0x1;                     // XR_KEYBOARD_TRACKING_EXISTS_BIT_FB
    private const ulong PositionValid = 0x2, OrientationValid = 0x1;   // XR_SPACE_LOCATION_*_VALID_BIT

    // --- Structs, laid out as in C (64-bit) --------------------------------------
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardTrackingQuery { public int type; public IntPtr next; public ulong flags; }

    /// <summary>
    /// XrKeyboardTrackingDescriptionFB is read from a 160-byte buffer: id (uint64) at 0,
    /// size (3 floats) at 8, flags (uint64) at 24, name (char[128]) at 32.
    /// </summary>
    private const int DescriptionBytes = 160;

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardSpaceCreateInfo { public int type; public IntPtr next; public ulong trackedKeyboardId; }

    /// <summary>XrSpaceLocation: type, next, flags, pose (orientation x y z w, position x y z).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SpaceLocation
    {
        public int type; public IntPtr next; public ulong locationFlags;
        public float qx, qy, qz, qw, px, py, pz;
    }

    // --- Function pointers ---------------------------------------------------------
    private delegate int GetProcAddrDelegate(ulong instance, [MarshalAs(UnmanagedType.LPStr)] string name, out IntPtr function);
    private delegate int QueryKeyboardDelegate(ulong session, ref KeyboardTrackingQuery query, IntPtr keyboard);
    private delegate int CreateKeyboardSpaceDelegate(ulong session, ref KeyboardSpaceCreateInfo info, out ulong space);
    private delegate int LocateSpaceDelegate(ulong space, ulong baseSpace, long time, ref SpaceLocation location);

    private static QueryKeyboardDelegate _query;
    private static CreateKeyboardSpaceDelegate _createSpace;
    private static LocateSpaceDelegate _locate;
    private static ulong _session, _appSpace, _keyboardSpace;

    /// <summary>True when the runtime turned the extension on (written to the log at start).</summary>
    public static bool Available { get; private set; }

    /// <summary>The tracked keyboard's name and size (metres) once found.</summary>
    public static string KeyboardName { get; private set; } = "";
    public static Vector3 KeyboardSize { get; private set; }

    /// <summary>When to ask for a keyboard again (until one is found).</summary>
    private static float _nextQuery;

    /// <summary>Gets the extension's functions once the OpenXR instance exists.</summary>
    /// <param name="xrInstance">The OpenXR instance.</param>
    /// <returns>Always true: the app runs without keyboard tracking too.</returns>
    protected override bool OnInstanceCreate(ulong xrInstance)
    {
        Available = OpenXRRuntime.IsExtensionEnabled(ExtensionName);
        Debug.Log("[QS keyboard tracking] extension " + ExtensionName + (Available ? " is ON" : " is NOT offered by this runtime"));
        // Which keyboard extensions this headset does offer (to tell "not offered" from "not asked for").
        var offered = new System.Collections.Generic.List<string>();
        foreach (string extension in OpenXRRuntime.GetAvailableExtensions())
            if (extension.ToLowerInvariant().Contains("keyboard")) offered.Add(extension);
        Debug.Log("[QS keyboard tracking] keyboard extensions offered: " + (offered.Count > 0 ? string.Join(", ", offered) : "none")
            + "; runtime " + OpenXRRuntime.name + " " + OpenXRRuntime.version);
        if (!Available) return true;
        var getProc = Marshal.GetDelegateForFunctionPointer<GetProcAddrDelegate>(xrGetInstanceProcAddr);
        _query = Load<QueryKeyboardDelegate>(getProc, xrInstance, "xrQuerySystemTrackedKeyboardFB");
        _createSpace = Load<CreateKeyboardSpaceDelegate>(getProc, xrInstance, "xrCreateKeyboardSpaceFB");
        _locate = Load<LocateSpaceDelegate>(getProc, xrInstance, "xrLocateSpace");
        Available = _query != null && _createSpace != null && _locate != null;
        return true;
    }

    /// <summary>
    /// Fetches one OpenXR function.
    /// </summary>
    /// <typeparam name="T">Its delegate type.</typeparam>
    /// <param name="getProc">xrGetInstanceProcAddr.</param>
    /// <param name="instance">The instance.</param>
    /// <param name="name">Function name.</param>
    /// <returns>The function, or null.</returns>
    private static T Load<T>(GetProcAddrDelegate getProc, ulong instance, string name) where T : Delegate
    {
        return getProc(instance, name, out IntPtr pointer) == 0 && pointer != IntPtr.Zero
            ? Marshal.GetDelegateForFunctionPointer<T>(pointer) : null;
    }

    /// <summary>Keeps the session.</summary>
    /// <param name="xrSession">The session.</param>
    protected override void OnSessionCreate(ulong xrSession) { _session = xrSession; _keyboardSpace = 0; }

    /// <summary>Keeps the app's reference space (poses are located against it).</summary>
    /// <param name="xrSpace">The space.</param>
    protected override void OnAppSpaceChange(ulong xrSpace) { _appSpace = xrSpace; }

    /// <summary>Forgets the session.</summary>
    /// <param name="xrSession">The session.</param>
    protected override void OnSessionDestroy(ulong xrSession) { _session = 0; _keyboardSpace = 0; }

    /// <summary>
    /// The keyboard's pose in the XR Origin's tracking space (Unity coordinates), if tracked now.
    /// Call once per frame. The first calls look for the keyboard (every 2 s).
    /// </summary>
    /// <param name="pose">Centre and orientation of the keyboard (tracking space).</param>
    /// <returns>True when the keyboard is tracked this frame.</returns>
    public static bool TryGetPose(out Pose pose)
    {
        pose = default;
        if (!Available || _session == 0 || _appSpace == 0) return false;
        if (_keyboardSpace == 0)
        {
            if (Time.realtimeSinceStartup < _nextQuery) return false;
            _nextQuery = Time.realtimeSinceStartup + 2f;
            var query = new KeyboardTrackingQuery { type = TypeKeyboardTrackingQuery, flags = QueryLocal | QueryRemote };
            IntPtr buffer = Marshal.AllocHGlobal(DescriptionBytes);
            ulong id, flags;
            int result;
            try
            {
                for (int i = 0; i < DescriptionBytes; i++) Marshal.WriteByte(buffer, i, 0);
                result = _query(_session, ref query, buffer);
                id = (ulong)Marshal.ReadInt64(buffer, 0);
                flags = (ulong)Marshal.ReadInt64(buffer, 24);
                var size = new float[3];
                Marshal.Copy(buffer + 8, size, 0, 3);
                KeyboardSize = new Vector3(size[0], size[1], size[2]);
                KeyboardName = Marshal.PtrToStringAnsi(buffer + 32) ?? "";
            }
            finally { Marshal.FreeHGlobal(buffer); }
            if (result != 0 || (flags & FlagExists) == 0)
            {
                LogOnce("no keyboard (result " + result + ", flags " + flags + "). Set one up: Settings > Physical Space > Keyboard > Tracked keyboard.");
                return false;
            }
            var info = new KeyboardSpaceCreateInfo { type = TypeKeyboardSpaceCreateInfo, trackedKeyboardId = id };
            result = _createSpace(_session, ref info, out _keyboardSpace);
            QSLog.Action("keyboard tracking: found \"" + KeyboardName + "\" " + QSLog.P(KeyboardSize) + " m, flags " + flags
                + (result == 0 ? ", tracking" : ", could not create its space (" + result + ")"));
            if (result != 0) { _keyboardSpace = 0; return false; }
        }
        var location = new SpaceLocation { type = TypeSpaceLocation };
        // XrTime on the Quest is the monotonic clock in nanoseconds; "now" is good enough here.
        long now = (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1e9 / System.Diagnostics.Stopwatch.Frequency));
        if (_locate(_keyboardSpace, _appSpace, now, ref location) != 0) return false;
        if ((location.locationFlags & (PositionValid | OrientationValid)) != (PositionValid | OrientationValid)) return false;
        pose = new Pose(new Vector3(location.px, location.py, -location.pz),
                        new Quaternion(-location.qx, -location.qy, location.qz, location.qw));
        return true;
    }

    /// <summary>Last message written by LogOnce (repeats are skipped).</summary>
    private static string _lastLog;

    /// <summary>
    /// Writes a keyboard-tracking line to the action log, unless it is the same as the last one.
    /// </summary>
    /// <param name="message">The message.</param>
    private static void LogOnce(string message)
    {
        if (message == _lastLog) return;
        _lastLog = message;
        QSLog.Action("keyboard tracking: " + message);
    }
}
