// -----------------------------------------------------------------------------
// HandGestures.cs
//
// What this file is for:
//   Whole-hand swipes in the air, like the trackpad's three-finger swipes
//   (2026-11-27):
//     open hand swipe LEFT  -> next desktop       (Mac: Control + Right arrow)
//     open hand swipe RIGHT -> previous desktop   (Mac: Control + Left arrow)
//     open hand swipe UP    -> Mission Control    (Mac: Control + Up arrow)
//     open hand swipe DOWN  -> App Expose         (Mac: Control + Down arrow)
//   The headset sends {"type":"swipe","dir":"left|right|up|down"} over the
//   hand-control connection; the Mac (InputServer.swift) presses the shortcut.
//
//   A swipe = all four fingers stretched (tips more than 8 cm from the palm),
//   palm facing away from the face, and the palm travelling at least 15 cm in
//   one main direction within 0.35 s. Not while the hand is low over the
//   keyboard (typing), and at most one swipe every 0.8 s, so one movement never
//   counts twice.
//
//   Palm flip = RETURN key (2026-11-27): turn either hand palm up,
//   palm down, up, down ... four times (7 flips or more within 3 s). Always on
//   (not affected by the swipe switch), but not while the hand is low over the
//   keyboard. Sends {"type":"enter"}; the Mac presses Return.
//
//   Swipes are off unless switched on in the menu ("Swipe gestures"; the user found them
//   annoying, 2026-11-27); the choice is remembered (PlayerPrefs "swipes").
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Detects open-hand swipes and sends them to the Mac.
/// </summary>
public class HandGestures : MonoBehaviour
{
    /// <summary>Where swipes are sent (its connection to the Mac).</summary>
    public HandPointer pointer;

    /// <summary>The keyboard: no swipes while a hand is low over it.</summary>
    public KeyboardProp keyboard;

    /// <summary>Swipe distance (metres), time window (seconds) and pause between swipes (seconds).</summary>
    public float minDistance = 0.15f, window = 0.35f, cooldown = 0.8f;

    /// <summary>Recent palm positions per hand ([0] left, [1] right), only while the hand is open.</summary>
    private readonly List<(float time, Vector3 palm)>[] _trail = { new List<(float, Vector3)>(), new List<(float, Vector3)>() };

    /// <summary>Menu toggle: swipes on or off (remembered; off by default).</summary>
    public static bool On
    {
        get => PlayerPrefs.GetInt("swipes", 0) == 1;
        set { PlayerPrefs.SetInt("swipes", value ? 1 : 0); PlayerPrefs.Save(); }
    }

    /// <summary>Per hand: whether the palm was last up (true), down (false) or neither yet (null), and when it flipped.</summary>
    private readonly bool?[] _palmUp = new bool?[2];
    private readonly List<float>[] _flips = { new List<float>(), new List<float>() };

    /// <summary>No new palm-flip Return before this time.</summary>
    private float _enterReadyAt;

    /// <summary>No new swipe before this time.</summary>
    private float _readyAt;

    /// <summary>Checks both hands every frame.</summary>
    private void Update()
    {
        CheckPalmFlips();
        if (!On) { _trail[0].Clear(); _trail[1].Clear(); return; }
        for (int i = 0; i < 2; i++)
        {
            HandInput.State hand = HandInput.Get(i == 1);
            if (!IsOpenAndFacingAway(hand) || NearKeys(hand))
            {
                _trail[i].Clear();
                continue;
            }
            float now = Time.time;
            _trail[i].Add((now, hand.palm.position));
            _trail[i].RemoveAll(sample => now - sample.time > window);
            if (now < _readyAt || _trail[i].Count < 3) continue;

            // The movement over the window, in the user's frame (right / up as seen from the head).
            Vector3 move = hand.palm.position - _trail[i][0].palm;
            Transform head = Camera.main != null ? Camera.main.transform : null;
            Vector3 right = head != null ? Vector3.ProjectOnPlane(head.right, Vector3.up).normalized : Vector3.right;
            float sideways = Vector3.Dot(move, right), vertical = move.y;
            string direction = null;
            if (Mathf.Abs(sideways) >= minDistance && Mathf.Abs(sideways) > Mathf.Abs(vertical) * 1.5f)
                direction = sideways > 0f ? "right" : "left";
            else if (Mathf.Abs(vertical) >= minDistance && Mathf.Abs(vertical) > Mathf.Abs(sideways) * 1.5f)
                direction = vertical > 0f ? "up" : "down";
            if (direction == null) continue;

            _readyAt = now + cooldown;
            _trail[0].Clear();
            _trail[1].Clear();
            if (pointer != null) pointer.Send("{\"type\":\"swipe\",\"dir\":\"" + direction + "\"}");
            QSLog.Action("hand swipe " + direction + " (" + (i == 1 ? "right" : "left") + " hand)");
        }
    }

    /// <summary>
    /// Palm flip detection (see the file header): counts palm up/down changes per hand over
    /// the last 3 seconds; 7 or more = Return.
    /// </summary>
    private void CheckPalmFlips()
    {
        float now = Time.time;
        for (int i = 0; i < 2; i++)
        {
            HandInput.State hand = HandInput.Get(i == 1);
            if (!hand.hasJoints || NearKeys(hand)) { _palmUp[i] = null; _flips[i].Clear(); continue; }
            // The palm faces opposite the palm joint's "up" (which points out of the back of the hand).
            float facingUp = -(hand.palm.rotation * Vector3.up).y;
            bool? state = facingUp > 0.5f ? true : facingUp < -0.5f ? false : (bool?)null;
            if (state == null) continue;   // in between: keep the last state
            if (_palmUp[i] != null && _palmUp[i] != state) _flips[i].Add(now);
            _palmUp[i] = state;
            _flips[i].RemoveAll(time => now - time > 3f);
            if (_flips[i].Count >= 7 && now >= _enterReadyAt)
            {
                _enterReadyAt = now + 1.5f;
                _flips[0].Clear();
                _flips[1].Clear();
                if (pointer != null) pointer.Send("{\"type\":\"enter\"}");
                QSLog.Action("palm flips: Return (" + (i == 1 ? "right" : "left") + " hand)");
            }
        }
    }

    /// <summary>
    /// Whether all four fingers are stretched out and the palm faces away from the face.
    /// </summary>
    /// <param name="hand">The hand.</param>
    /// <returns>True for an open hand held up towards the screens.</returns>
    private static bool IsOpenAndFacingAway(HandInput.State hand)
    {
        if (!hand.hasJoints || Camera.main == null || hand.indexPinch || hand.fingerPointing || !hand.fingersOpen) return false;
        Vector3 palmNormal = -(hand.palm.rotation * Vector3.up);
        Vector3 toHead = (Camera.main.transform.position - hand.palm.position).normalized;
        return Vector3.Dot(palmNormal, toHead) < -0.2f;
    }

    /// <summary>
    /// Whether the hand is low over the keyboard (typing): no swipes then.
    /// </summary>
    /// <param name="hand">The hand.</param>
    /// <returns>True when typing.</returns>
    private bool NearKeys(HandInput.State hand)
    {
        return keyboard != null && keyboard.OverKeys(hand.palm.position, out float keyTop) && hand.palm.position.y - keyTop < 0.08f;
    }
}
