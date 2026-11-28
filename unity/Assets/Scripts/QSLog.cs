// -----------------------------------------------------------------------------
// QSLog.cs
//
// What this file is for:
//   One short, readable line per thing the user does or the app decides, for
//   development: "menu opened", "pressed Calibrate keyboard", "keyboard placed at
//   ... and locked", "desk moved to ...", "pinch click down". On the headset each
//   line goes to logcat under its own tag "QSLog" (no Unity stack trace), so
//   tools/quest-session.sh can record just these lines, with logcat's
//   timestamps, next to the screenshots of the same session.
//
//   Read live:  adb logcat -v time -s QSLog
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using UnityEngine;

/// <summary>
/// Writes action lines to logcat (tag "QSLog") on the headset, or to the Unity console in the editor.
/// </summary>
public static class QSLog
{
#if UNITY_ANDROID && !UNITY_EDITOR
    /// <summary>android.util.Log, looked up once.</summary>
    private static AndroidJavaClass _log;
#endif

    /// <summary>
    /// Logs one action line.
    /// </summary>
    /// <param name="message">What happened, in a few words (positions with 2 decimals are fine).</param>
    public static void Action(string message)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            if (_log == null) _log = new AndroidJavaClass("android.util.Log");
            _log.CallStatic<int>("i", "QSLog", message);
        }
        catch (System.Exception)
        {
            Debug.Log("[QSLog] " + message);
        }
#else
        Debug.Log("[QSLog] " + message);
#endif
    }

    /// <summary>
    /// A position as short text, e.g. "(0.12, 0.75, 0.40)".
    /// </summary>
    /// <param name="v">The position.</param>
    /// <returns>The text.</returns>
    public static string P(Vector3 v) => v.ToString("F2");
}
