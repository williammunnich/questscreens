// -----------------------------------------------------------------------------
// WorkspaceStore.cs
//
// What this file is for:
//   Remembers where the keyboard, trackpad, desk and screen are, across app
//   sessions, so they come back to the same real-world spot next time.
//
// Why an anchor: the Quest starts a new coordinate system every session (around
//   where the headset is at start), so saving plain coordinates would put things
//   in the wrong place. A persistent spatial anchor is a point in the room the
//   Quest itself saves and finds again; positions are stored RELATIVE to it.
//   (AR Foundation ARAnchorManager + Meta OpenXR "Anchors" feature; the anchor
//   manager needs the XR Origin that MakeTestScene.cs puts in the scene.)
//
//   Saving: Save() is called after a calibration, a move/resize by handle, a
//   lock change and the menu's screen buttons. The first time, an anchor is made
//   at the keyboard and saved on the headset; its id goes into PlayerPrefs
//   ("workspace.anchor") together with each part's pose relative to it
//   ("workspace.layout", JSON), the desk size, the screen width and the locks.
//
//   Good layout (2026-11-27): besides the automatic saves, the menu's "Save as good
//   layout" stores a known-good copy ("workspace.good"), and "Reset to good layout"
//   puts everything back to it. The first restored layout becomes the good one if none
//   is set yet.
//
//   Recentering (Quest gesture, easily triggered by accident) changes the coordinates;
//   once a layout exists, the parts are put back from the anchor afterwards instead of
//   being moved in front of the user (22 accidental recenters skewed everything once).
//
//   Restoring: on start, if an anchor id is saved, the anchor is loaded; once the
//   Quest tracks it, every part is put back and the locks are restored. If the
//   anchor cannot be found (other room, boundary reset), nothing is moved and the
//   log says so; recalibrating then makes a new anchor.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

/// <summary>
/// Saves and restores the workspace layout relative to a persistent spatial anchor.
/// </summary>
public class WorkspaceStore : MonoBehaviour
{
    /// <summary>The store in the scene (other scripts call WorkspaceStore.Instance?.Save()).</summary>
    public static WorkspaceStore Instance { get; private set; }

    /// <summary>What is saved and restored.</summary>
    public KeyboardProp keyboard;
    public ScreenStreamer screen;
    public ScreenMover screenMover;
    /// <summary>The second floating screen (multi-screen), saved the same way.</summary>
    /// <summary>
    /// The extra desktops' screens ("Mac Screen 2".."Mac Screen 5") and their movers, saved the
    /// same way as the first screen (Layout.extra, one entry per screen; older saves used the
    /// fields screen2/screen3, still read).
    /// </summary>
    public ScreenStreamer[] extraScreens = new ScreenStreamer[0];
    public ScreenMover[] extraMovers = new ScreenMover[0];

    /// <summary>The anchor manager (on the XR Origin).</summary>
    public ARAnchorManager anchorManager;

    /// <summary>One extra screen's saved place, width and lock.</summary>
    [System.Serializable]
    private class ExtraScreen
    {
        public RelativePose pose;
        public float width;
        public bool locked;
    }

    /// <summary>PlayerPrefs keys.</summary>
    private const string AnchorKey = "workspace.anchor", LayoutKey = "workspace.layout", GoodKey = "workspace.good";

    /// <summary>True once a saved layout is in force (restored or saved), so recentering re-applies it.</summary>
    public static bool HasLayout => Instance != null && Instance._anchor != null && PlayerPrefs.HasKey(LayoutKey);

    /// <summary>The workspace anchor, once made or loaded.</summary>
    private ARAnchor _anchor;

    /// <summary>True while a save is running (saves are asynchronous), and whether another was asked for meanwhile.</summary>
    private bool _saving, _saveAgain;

    /// <summary>One part's pose relative to the anchor.</summary>
    [Serializable] private class RelativePose { public Vector3 position; public Quaternion rotation; }

    /// <summary>Everything that is saved (JSON in PlayerPrefs).</summary>
    [Serializable]
    private class Layout
    {
        public RelativePose keyboard, trackpad, desk, screen;
        public Vector2 deskSize;
        public float screenWidth;
        public bool keyboardLocked, trackpadLocked, deskLocked, screenLocked;
        public RelativePose screen2;
        public float screen2Width;
        public bool screen2Locked;
        public RelativePose screen3;
        public float screen3Width;
        public bool screen3Locked;
        /// <summary>Extra screens 1..n (index 0 = "Mac Screen 2"); replaces screen2/screen3 above.</summary>
        public ExtraScreen[] extra;
    }

    /// <summary>Registers the instance and starts restoring, if something was saved.</summary>
    private async void Start()
    {
        Instance = this;
        string id = PlayerPrefs.GetString(AnchorKey, "");
        string json = PlayerPrefs.GetString(LayoutKey, "");
        if (id.Length == 0 || json.Length == 0 || anchorManager == null)
            return;
        if (!TryParseGuid(id, out SerializableGuid guid))
            return;

        // Wait a moment so the AR session and the parts exist.
        await Awaitable.WaitForSecondsAsync(1.5f);
        var result = await anchorManager.TryLoadAnchorAsync(guid);
        if (!result.status.IsSuccess() || result.value == null)
        {
            QSLog.Action("workspace: saved anchor not found (" + result.status + "); layout not restored");
            return;
        }
        _anchor = result.value;

        // The anchor needs a moment until the Quest has found it in the room.
        float until = Time.time + 20f;
        while (_anchor.trackingState != TrackingState.Tracking && Time.time < until)
            await Awaitable.NextFrameAsync();
        if (_anchor.trackingState != TrackingState.Tracking)
        {
            QSLog.Action("workspace: anchor loaded but not found in the room within 20 s; layout not restored");
            return;
        }
        Restore(JsonUtility.FromJson<Layout>(json));
        if (!PlayerPrefs.HasKey(GoodKey))
        {
            PlayerPrefs.SetString(GoodKey, json);
            PlayerPrefs.Save();
            QSLog.Action("workspace: restored layout kept as the good layout");
        }
    }

    /// <summary>XR input subsystems we listen to for recentering.</summary>
    private readonly System.Collections.Generic.List<UnityEngine.XR.XRInputSubsystem> _inputs = new System.Collections.Generic.List<UnityEngine.XR.XRInputSubsystem>();

    /// <summary>Subscribes to recenter events.</summary>
    private void OnEnable()
    {
        SubsystemManager.GetSubsystems(_inputs);
        foreach (var input in _inputs) input.trackingOriginUpdated += OnRecentered;
    }

    /// <summary>Unsubscribes.</summary>
    private void OnDisable()
    {
        foreach (var input in _inputs) input.trackingOriginUpdated -= OnRecentered;
        _inputs.Clear();
    }

    /// <summary>
    /// After a recenter, puts the saved layout back from the anchor (the anchor stays where
    /// it is in the room; only the coordinates changed).
    /// </summary>
    /// <param name="subsystem">The subsystem that changed its origin.</param>
    private async void OnRecentered(UnityEngine.XR.XRInputSubsystem subsystem)
    {
        if (!HasLayout) return;
        await Awaitable.WaitForSecondsAsync(0.3f);
        RestoreSaved();
        QSLog.Action("workspace: recenter, saved layout put back");
    }

    /// <summary>Puts the last automatically saved layout back (menu/recenter).</summary>
    public void RestoreSaved()
    {
        string json = PlayerPrefs.GetString(LayoutKey, "");
        if (_anchor != null && json.Length > 0) Restore(JsonUtility.FromJson<Layout>(json));
    }

    /// <summary>
    /// Tells the Mac where every visible extra screen sits relative to the main screen, so it
    /// arranges its displays the same way and the mouse crosses between screens the way they
    /// are placed (above = move up). Positions are in metres in the main screen's plane:
    /// x right, y up, from the main screen's centre. Sent with every save (after each move).
    /// Message: {"type":"arrangement","main":[w,h],"screens":[[n,x,y,w,h],...]}.
    /// </summary>
    private void SendArrangement()
    {
        if (screen == null || screen.ScreenTransform == null || HandPointer.Instance == null) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        Transform main = screen.ScreenTransform;
        var json = new System.Text.StringBuilder();
        json.Append("{\"type\":\"arrangement\",\"main\":[" + screen.ScreenSize.x.ToString("F3", inv) + "," + screen.ScreenSize.y.ToString("F3", inv) + "],\"screens\":[");
        bool first = true;
        foreach (ScreenStreamer extra in extraScreens)
        {
            if (extra == null || extra.ScreenTransform == null || !extra.Live || extra.desktopNumber <= 0) continue;
            Vector3 local = main.InverseTransformPoint(extra.ScreenTransform.position);
            json.Append((first ? "" : ",") + "[" + extra.desktopNumber + "," + local.x.ToString("F3", inv) + "," + local.y.ToString("F3", inv)
                + "," + extra.ScreenSize.x.ToString("F3", inv) + "," + extra.ScreenSize.y.ToString("F3", inv) + "]");
            first = false;
        }
        json.Append("]}");
        HandPointer.Instance.Send(json.ToString());
    }

    /// <summary>Menu: store the current arrangement as the known-good layout.</summary>
    public async void SaveGood()
    {
        Save();
        // Save is asynchronous the first time (it makes the anchor); wait until it is done.
        float until = Time.time + 10f;
        while ((_saving || _anchor == null) && Time.time < until) await Awaitable.NextFrameAsync();
        if (_anchor == null) { QSLog.Action("workspace: no anchor, good layout not saved"); return; }
        PlayerPrefs.SetString(GoodKey, JsonUtility.ToJson(MakeLayout()));
        PlayerPrefs.Save();
        QSLog.Action("workspace: good layout saved");
    }

    /// <summary>Menu: put everything back to the known-good layout (and make it the current save).</summary>
    public void ResetToGood()
    {
        string json = PlayerPrefs.GetString(GoodKey, "");
        if (_anchor == null || json.Length == 0) { QSLog.Action("workspace: no good layout to reset to"); return; }
        Restore(JsonUtility.FromJson<Layout>(json));
        PlayerPrefs.SetString(LayoutKey, json);
        PlayerPrefs.Save();
        QSLog.Action("workspace: reset to the good layout");
    }

    /// <summary>
    /// Puts every part back where the layout says, relative to the anchor.
    /// </summary>
    /// <param name="layout">The saved layout.</param>
    private void Restore(Layout layout)
    {
        Pose anchor = new Pose(_anchor.transform.position, _anchor.transform.rotation);
        Pose Abs(RelativePose r) => new Pose(anchor.position + anchor.rotation * r.position, anchor.rotation * r.rotation);

        Pose keyboardPose = Abs(layout.keyboard);
        keyboard.SetKeyboardPose(keyboardPose.position, keyboardPose.rotation);
        Pose trackpadPose = Abs(layout.trackpad);
        keyboard.SetTrackpadPose(trackpadPose.position, trackpadPose.rotation);
        Pose deskPose = Abs(layout.desk);
        keyboard.SetDesk(deskPose.position, deskPose.rotation, layout.deskSize.x, layout.deskSize.y);
        keyboard.KeyboardLocked = layout.keyboardLocked;
        keyboard.TrackpadLocked = layout.trackpadLocked;
        keyboard.DeskLocked = layout.deskLocked;

        if (screen != null && layout.screenWidth > 0f)
        {
            Pose screenPose = Abs(layout.screen);
            screen.SetWidth(layout.screenWidth);
            screen.MoveTo(screenPose.position, screenPose.rotation);
            if (screenMover != null) screenMover.locked = layout.screenLocked;
        }
        // Older saves: screen2/screen3 fields; newer: the extra array.
        ExtraScreen[] extra = layout.extra;
        if (extra == null || extra.Length == 0)
            extra = new[]
            {
                new ExtraScreen { pose = layout.screen2, width = layout.screen2Width, locked = layout.screen2Locked },
                new ExtraScreen { pose = layout.screen3, width = layout.screen3Width, locked = layout.screen3Locked },
            };
        for (int n = 0; n < extraScreens.Length && n < extra.Length; n++)
        {
            if (extraScreens[n] == null || extra[n] == null || extra[n].width <= 0f) continue;
            Pose pose = Abs(extra[n].pose);
            extraScreens[n].SetWidth(extra[n].width);
            extraScreens[n].MoveTo(pose.position, pose.rotation);
            if (n < extraMovers.Length && extraMovers[n] != null) extraMovers[n].locked = extra[n].locked;
        }
        QSLog.Action("workspace: layout restored from the saved anchor at " + QSLog.P(anchor.position));
    }

    /// <summary>
    /// Saves the current layout (makes and saves the anchor first if there is none).
    /// Safe to call often: saves run one at a time, and a request during a save
    /// causes one more save afterwards.
    /// </summary>
    public async void Save()
    {
        SendArrangement();
        if (anchorManager == null || keyboard == null || keyboard.KeyboardRoot == null) return;
        if (_saving) { _saveAgain = true; return; }
        _saving = true;
        try
        {
            if (_anchor == null)
            {
                // Make the workspace anchor at the keyboard, level.
                Transform k = keyboard.KeyboardRoot;
                var added = await anchorManager.TryAddAnchorAsync(new Pose(k.position, Quaternion.Euler(0f, k.eulerAngles.y, 0f)));
                if (!added.status.IsSuccess() || added.value == null)
                {
                    QSLog.Action("workspace: could not make an anchor (" + added.status + ")");
                    return;
                }
                var saved = await anchorManager.TrySaveAnchorAsync(added.value);
                if (!saved.status.IsSuccess())
                {
                    QSLog.Action("workspace: could not save the anchor (" + saved.status + ")");
                    return;
                }
                _anchor = added.value;
                // guid.ToString() is the standard "xxxxxxxx-xxxx-..." text that TryParseGuid reads back
                // (SerializableGuid.ToString() uses another format).
                PlayerPrefs.SetString(AnchorKey, saved.value.guid.ToString());
                QSLog.Action("workspace: new anchor saved at " + QSLog.P(_anchor.transform.position));
            }
            PlayerPrefs.SetString(LayoutKey, JsonUtility.ToJson(MakeLayout()));
            PlayerPrefs.Save();
            QSLog.Action("workspace: layout saved");
        }
        finally
        {
            _saving = false;
            if (_saveAgain) { _saveAgain = false; Save(); }
        }
    }

    /// <summary>Menu action: forget the saved layout (the next save makes a new anchor).</summary>
    public void Forget()
    {
        PlayerPrefs.DeleteKey(AnchorKey);
        PlayerPrefs.DeleteKey(LayoutKey);
        PlayerPrefs.Save();
        _anchor = null;
        QSLog.Action("workspace: saved layout forgotten");
    }

    /// <summary>
    /// Builds the layout from the parts' current poses, relative to the anchor.
    /// </summary>
    /// <returns>The layout.</returns>
    private Layout MakeLayout()
    {
        Quaternion inverse = Quaternion.Inverse(_anchor.transform.rotation);
        Vector3 origin = _anchor.transform.position;
        RelativePose Rel(Transform t) => new RelativePose { position = inverse * (t.position - origin), rotation = inverse * t.rotation };
        var layout = new Layout
        {
            keyboard = Rel(keyboard.KeyboardRoot),
            trackpad = Rel(keyboard.TrackpadRoot),
            desk = Rel(keyboard.DeskRoot),
            deskSize = new Vector2(keyboard.deskSize.x, keyboard.deskSize.z),
            keyboardLocked = keyboard.KeyboardLocked,
            trackpadLocked = keyboard.TrackpadLocked,
            deskLocked = keyboard.DeskLocked,
        };
        if (screen != null && screen.ScreenTransform != null)
        {
            layout.screen = Rel(screen.ScreenTransform);
            layout.screenWidth = screen.screenWidthMetres;
            layout.screenLocked = screenMover != null && screenMover.locked;
        }
        layout.extra = new ExtraScreen[extraScreens.Length];
        for (int n = 0; n < extraScreens.Length; n++)
        {
            ScreenStreamer extra = extraScreens[n];
            if (extra == null || extra.ScreenTransform == null) continue;
            layout.extra[n] = new ExtraScreen
            {
                pose = Rel(extra.ScreenTransform),
                width = extra.screenWidthMetres,
                locked = n < extraMovers.Length && extraMovers[n] != null && extraMovers[n].locked,
            };
        }
        return layout;
    }

    /// <summary>
    /// Reads a SerializableGuid back from its ToString() text ("xxxxxxxx-xxxx-...").
    /// </summary>
    /// <param name="text">The saved text.</param>
    /// <param name="guid">The id.</param>
    /// <returns>True when the text was a valid id.</returns>
    private static bool TryParseGuid(string text, out SerializableGuid guid)
    {
        guid = default;
        if (!Guid.TryParse(text, out Guid parsed)) return false;
        guid = new SerializableGuid(parsed);
        return true;
    }
}
