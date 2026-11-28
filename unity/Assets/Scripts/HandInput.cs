// -----------------------------------------------------------------------------
// HandInput.cs
//
// What this file is for:
//   One place that turns hand tracking into "where is the hand pointing, and is
//   it pinching", for HandPointer (mouse), LaserPointer (the visible ray) and
//   ScreenMover (grab bar / resize corner).
//
// Why it computes the ray itself: Meta's ready-made aim ray (XR Hands'
// MetaAimHand) stayed at position (0,0,0) on a Quest 2 (2026-11-27,
// logged by HandPointer's diagnostics), so pointing never hit anything. The
// joint positions do arrive, so the ray is built from them the way Meta's own
// system pointer works:
//   - origin: halfway between the index and thumb knuckles (these hardly move
//     while the fingertips pinch, so a click does not nudge the pointer);
//   - direction: from an estimated shoulder point through that origin.
//   FINGER POINTER (2026-11-27, the user points with the index finger): when the
//   index finger is stretched out and the middle finger curled, the ray goes from
//   the eye through the index fingertip (what the fingertip covers is the target;
//   lightly smoothed), and the "click"
//   is the thumb pressed against the side of the middle finger (like a trigger),
//   because pinching would bend the pointing finger. The shoulder-to-knuckles ray
//   pointed down at the keyboard whenever the hands rested on it, so pinches
//   never reached the screen.
//   - pinch: thumb tip and index tip closer than 2 cm; released again only
//     above 3.5 cm, so jitter does not make double clicks. Same for the middle
//     finger (scrolling).
// If the joints are missing but Meta's aim ray does have data, that is used.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.Hands;

/// <summary>
/// Per-frame pointing and pinching state for both hands, computed once per frame.
/// </summary>
public static class HandInput
{
    /// <summary>What one hand is doing this frame.</summary>
    public struct State
    {
        /// <summary>True when the hand is tracked and Ray is meaningful.</summary>
        public bool tracked;
        /// <summary>The pointing ray (world space; the camera has no parent, so tracking space = world).</summary>
        public Ray ray;
        /// <summary>Index finger and thumb pinched (click / grab).</summary>
        public bool indexPinch;
        /// <summary>Middle finger and thumb pinched (scroll).</summary>
        public bool middlePinch;
        /// <summary>Where the pinch happens (between thumb tip and index tip).</summary>
        public Vector3 pinchPoint;
        /// <summary>Where the data came from: "joints", "aim" or "none" (for the diagnostics log).</summary>
        public string source;
        /// <summary>True when the joint data below is valid (source "joints").</summary>
        public bool hasJoints;
        /// <summary>Index fingertip, for poking buttons (MenuPanel.cs).</summary>
        public Vector3 indexTip;
        /// <summary>Palm pose: forward runs along the fingers, up points out of the back of the hand.</summary>
        public Pose palm;
        /// <summary>Wrist position, for the menu's wrist button.</summary>
        public Vector3 wrist;
        /// <summary>True in the finger-pointer pose (index out, middle curled): ray along the index finger.</summary>
        public bool fingerPointing;
        /// <summary>True when all four fingertips (index to little) are stretched away from the palm (open hand).</summary>
        public bool fingersOpen;
    }

    /// <summary>Distances for pinch start and end, in metres (see the file header).</summary>
    private const float PinchOn = 0.02f, PinchOff = 0.035f;

    /// <summary>Frame the cached states belong to.</summary>
    private static int _frame = -1;

    /// <summary>Cached states: [0] left, [1] right.</summary>
    private static readonly State[] _states = new State[2];

    /// <summary>Finger pointer: smoothed pointing direction per hand, and whether the thumb "trigger" is held.</summary>
    private static readonly Vector3[] _fingerDirection = new Vector3[2];
    private static readonly bool[] _triggerHeld = new bool[2];

    /// <summary>Pinch memory for the hysteresis: [hand] index / middle.</summary>
    private static readonly bool[] _indexHeld = new bool[2], _middleHeld = new bool[2];

    /// <summary>The hand subsystem, found on first use.</summary>
    private static XRHandSubsystem _hands;

    /// <summary>Index pinch state of the previous frame, per hand, for PinchStarted.</summary>
    private static readonly bool[] _previousPinch = new bool[2], _currentPinch = new bool[2];

    /// <summary>
    /// True only in the frame a hand's index pinch begins. Handles (screen bar,
    /// prop bars, menu) grab only on this, so sweeping an already-pinching hand
    /// over a handle (for example while doing the menu gesture) never grabs it.
    /// </summary>
    /// <param name="right">True for the right hand.</param>
    /// <returns>True when the pinch started this frame.</returns>
    public static bool PinchStarted(bool right)
    {
        Get(right);
        int i = right ? 1 : 0;
        return _currentPinch[i] && !_previousPinch[i];
    }

    /// <summary>
    /// True when the hand's palm faces the head (the Quest's menu gesture pose).
    /// Handles ignore such a hand so opening the menu never moves anything.
    /// </summary>
    /// <param name="right">True for the right hand.</param>
    /// <returns>True when the palm faces the face.</returns>
    public static bool PalmTowardsFace(bool right)
    {
        State state = Get(right);
        if (!state.hasJoints || Camera.main == null) return false;
        Vector3 palmNormal = -(state.palm.rotation * Vector3.up);
        Vector3 toHead = (Camera.main.transform.position - state.palm.position).normalized;
        return Vector3.Dot(palmNormal, toHead) > 0.5f;
    }

    /// <summary>
    /// Gets one hand's state for this frame.
    /// </summary>
    /// <param name="right">True for the right hand.</param>
    /// <returns>The state (tracked = false when nothing is known).</returns>
    public static State Get(bool right)
    {
        if (_frame != Time.frameCount)
        {
            _frame = Time.frameCount;
            _previousPinch[0] = _currentPinch[0];
            _previousPinch[1] = _currentPinch[1];
            _states[0] = Compute(false);
            _states[1] = Compute(true);
            _currentPinch[0] = _states[0].indexPinch;
            _currentPinch[1] = _states[1].indexPinch;
        }
        return _states[right ? 1 : 0];
    }

    /// <summary>
    /// Works out one hand's state from joints (preferred) or Meta's aim ray.
    /// </summary>
    /// <param name="right">True for the right hand.</param>
    /// <returns>The state.</returns>
    private static State Compute(bool right)
    {
        int i = right ? 1 : 0;
        var state = new State { source = "none" };

        if (FindHands())
        {
            XRHand hand = right ? _hands.rightHand : _hands.leftHand;
            if (hand.isTracked
                && hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out Pose thumbTip)
                && hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out Pose indexTip)
                && hand.GetJoint(XRHandJointID.MiddleTip).TryGetPose(out Pose middleTip)
                && hand.GetJoint(XRHandJointID.IndexProximal).TryGetPose(out Pose indexKnuckle)
                && hand.GetJoint(XRHandJointID.ThumbProximal).TryGetPose(out Pose thumbKnuckle)
                && hand.GetJoint(XRHandJointID.Palm).TryGetPose(out Pose palm)
                && hand.GetJoint(XRHandJointID.Wrist).TryGetPose(out Pose wrist))
            {
                Vector3 origin = (indexKnuckle.position + thumbKnuckle.position) * 0.5f;
                Vector3 shoulder = EstimateShoulder(right);
                Vector3 direction = origin - shoulder;
                if (direction.sqrMagnitude > 0.0001f)
                {
                    float indexGap = Vector3.Distance(thumbTip.position, indexTip.position);
                    float middleGap = Vector3.Distance(thumbTip.position, middleTip.position);
                    _indexHeld[i] = _indexHeld[i] ? indexGap < PinchOff : indexGap < PinchOn;
                    // Also accept Meta's own pinch signal (tuned for this, fires earlier than
                    // the 2 cm joint distance; 2026-11-27: pinch-clicks were late and often missed).
                    MetaAimHand metaPinch = right ? MetaAimHand.right : MetaAimHand.left;
                    if (metaPinch != null)
                    {
                        float strength = metaPinch.pinchStrengthIndex.ReadValue();
                        _indexHeld[i] = _indexHeld[i] ? (_indexHeld[i] && (indexGap < PinchOff || strength > 0.6f)) : (indexGap < PinchOn || strength > 0.9f);
                    }
                    _middleHeld[i] = _middleHeld[i] ? middleGap < PinchOff : middleGap < PinchOn;
                    state.tracked = true;
                    state.ray = new Ray(origin, direction.normalized);
                    state.indexPinch = _indexHeld[i];

                    // Finger pointer: index stretched (tip far from the palm), middle curled.
                    bool indexOut = Vector3.Distance(indexTip.position, palm.position) > 0.075f;
                    bool middleIn = Vector3.Distance(middleTip.position, palm.position) < 0.07f;
                    if (indexOut && middleIn
                        && hand.GetJoint(XRHandJointID.IndexIntermediate).TryGetPose(out Pose indexMiddleJoint)
                        && hand.GetJoint(XRHandJointID.MiddleIntermediate).TryGetPose(out Pose middleSide))
                    {
                        // Aim from the eye through the fingertip: whatever the fingertip covers in
                        // view is the target. (Along the finger pointed too low: a fingertip curves
                        // down, logged 2026-11-27.) The finger joints only decide the pose.
                        Vector3 along = Camera.main != null ? indexTip.position - Camera.main.transform.position
                            : (indexTip.position - indexMiddleJoint.position);
                        if (along.sqrMagnitude > 0.000001f)
                        {
                            along.Normalize();
                            // Light smoothing against tremor (follows ~60 % of the change per frame).
                            _fingerDirection[i] = _fingerDirection[i] == Vector3.zero ? along : Vector3.Slerp(_fingerDirection[i], along, 0.6f);
                            state.ray = new Ray(indexTip.position, _fingerDirection[i]);
                            state.fingerPointing = true;
                            // Click: thumb tip against the side of the middle finger.
                            float trigger = Vector3.Distance(thumbTip.position, middleSide.position);
                            _triggerHeld[i] = _triggerHeld[i] ? trigger < 0.045f : trigger < 0.028f;
                            _indexHeld[i] = _triggerHeld[i];
                            state.indexPinch = _triggerHeld[i];
                        }
                    }
                    else
                    {
                        _fingerDirection[i] = Vector3.zero;
                        _triggerHeld[i] = false;
                    }
                    state.middlePinch = _middleHeld[i] && !_indexHeld[i];
                    state.pinchPoint = (thumbTip.position + indexTip.position) * 0.5f;
                    state.source = "joints";
                    state.hasJoints = true;
                    state.indexTip = indexTip.position;
                    state.palm = palm;
                    state.wrist = wrist.position;
                    // Open hand: every fingertip more than 7.5 cm from the palm (HandGestures.cs swipes).
                    state.fingersOpen = Vector3.Distance(indexTip.position, palm.position) > 0.075f
                        && Vector3.Distance(middleTip.position, palm.position) > 0.075f
                        && hand.GetJoint(XRHandJointID.RingTip).TryGetPose(out Pose ringTip) && Vector3.Distance(ringTip.position, palm.position) > 0.075f
                        && hand.GetJoint(XRHandJointID.LittleTip).TryGetPose(out Pose littleTip) && Vector3.Distance(littleTip.position, palm.position) > 0.065f;
                    return state;
                }
            }
        }

        // Fallback: Meta's aim ray, if it has real data (not stuck at the origin).
        MetaAimHand aim = right ? MetaAimHand.right : MetaAimHand.left;
        if (aim != null && ((ulong)aim.aimFlags.ReadValue() & (ulong)MetaAimFlags.Valid) != 0)
        {
            Vector3 position = aim.devicePosition.ReadValue();
            if (position.sqrMagnitude > 1e-6f)
            {
                state.tracked = true;
                state.ray = new Ray(position, aim.deviceRotation.ReadValue() * Vector3.forward);
                state.indexPinch = aim.indexPressed.isPressed;
                state.middlePinch = aim.middlePressed.isPressed && !state.indexPinch;
                state.pinchPoint = position;
                state.source = "aim";
            }
        }
        _indexHeld[i] = state.indexPinch;
        _middleHeld[i] = state.middlePinch;
        return state;
    }

    /// <summary>
    /// One line about joint tracking for the diagnostics log: whether the hand
    /// subsystem runs, and per hand whether it is tracked and how many of its
    /// joints have a pose this frame.
    /// </summary>
    /// <returns>For example "subsystem=True left(tracked=True joints=26) right(tracked=False joints=0)".</returns>
    public static string JointStatus()
    {
        if (!FindHands())
            return "subsystem=False";
        string Describe(XRHand hand)
        {
            int valid = 0;
            for (int i = XRHandJointID.BeginMarker.ToIndex(); i < XRHandJointID.EndMarker.ToIndex(); i++)
                if (hand.GetJoint(XRHandJointIDUtility.FromIndex(i)).TryGetPose(out _)) valid++;
            return "tracked=" + hand.isTracked + " joints=" + valid;
        }
        return "subsystem=True left(" + Describe(_hands.leftHand) + ") right(" + Describe(_hands.rightHand) + ")";
    }

    /// <summary>
    /// Guesses the shoulder position from the head: 18 cm down and 17 cm to the
    /// side, using the head's heading only (looking around does not move it).
    /// </summary>
    /// <param name="right">True for the right shoulder.</param>
    /// <returns>World position.</returns>
    private static Vector3 EstimateShoulder(bool right)
    {
        Camera cam = Camera.main;
        if (cam == null)
            return Vector3.zero;
        Vector3 forward = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
        if (forward.sqrMagnitude < 0.0001f)
            forward = Vector3.forward;
        Vector3 side = Vector3.Cross(Vector3.up, forward.normalized);
        return cam.transform.position + Vector3.down * 0.18f + side * (right ? 0.17f : -0.17f);
    }

    /// <summary>
    /// Finds the running hand subsystem.
    /// </summary>
    /// <returns>True when one is running.</returns>
    private static bool FindHands()
    {
        if (_hands != null && _hands.running)
            return true;
        var list = new List<XRHandSubsystem>();
        SubsystemManager.GetSubsystems(list);
        _hands = list.Find(subsystem => subsystem.running);
        return _hands != null;
    }
}
