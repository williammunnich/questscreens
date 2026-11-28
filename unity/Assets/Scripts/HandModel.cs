// -----------------------------------------------------------------------------
// HandModel.cs
//
// What this file is for:
//   Draws virtual hands: every frame, soft white spheres along the tracked hand
//   joints, so the hands are visible on top of the virtual keyboard and in front
//   of the screens. Spheres sit on each joint and three times in between
//   neighbouring joints, so each finger looks like a smooth string of beads.
//   All spheres are drawn in one instanced call (the material needs GPU
//   instancing on).
//
//   Meta's own hand (2026-11-27): when the headset supplies its hand mesh (the
//   same hand shape the Quest draws itself, via XR_FB_hand_tracking_mesh and
//   Unity's "Meta Quest: Hand Mesh Data" feature), it is drawn instead, as a
//   translucent "ghost" hand (ghostMaterial), skinned to the tracked joints
//   every frame. The bead hands are only the fallback when no mesh arrives.
//
//   Until 2026-11-27 this was HandHoles.cs, which cut "holes" so the grey
//   passthrough hands showed through instead; the user preferred virtual hands.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Hands.Meshing;

/// <summary>
/// Draws the tracked hands as strings of spheres.
/// </summary>
public class HandModel : MonoBehaviour
{
    /// <summary>Material for the hands (URP Lit, light colour), with GPU instancing on.</summary>
    public Material handMaterial;

    /// <summary>The keyboard, for snapping hands into typing position over it.</summary>
    public KeyboardProp keyboard;

    /// <summary>Per hand: how much of the typing snap is applied (0..1, eased in and out), its height shift, and smoothed joints.</summary>
    private readonly float[] _snapWeight = new float[2];
    private readonly float[] _snapShift = new float[2];
    private readonly Vector3[][] _smoothed = new Vector3[2][];

    /// <summary>Translucent material for Meta's hand mesh (the "ghost" hands).</summary>
    public Material ghostMaterial;

    /// <summary>Meta hand mesh renderers [0] left, [1] right, and their 26 bone transforms; null until the mesh arrives.</summary>
    private readonly SkinnedMeshRenderer[] _ghost = new SkinnedMeshRenderer[2];
    private readonly Transform[][] _ghostBones = new Transform[2][];

    /// <summary>When to ask the headset for the hand mesh again.</summary>
    private float _nextMeshTry;

    /// <summary>Sphere radius on finger joints, in metres (a little wider than a finger).</summary>
    public float fingerRadius = 0.009f;

    /// <summary>Sphere radius on the wrist and palm, in metres.</summary>
    public float palmRadius = 0.028f;

    /// <summary>Finger chains from the wrist outwards; spheres are added between neighbours.</summary>
    private static readonly XRHandJointID[][] Chains =
    {
        new[] { XRHandJointID.Wrist, XRHandJointID.ThumbMetacarpal, XRHandJointID.ThumbProximal, XRHandJointID.ThumbDistal, XRHandJointID.ThumbTip },
        new[] { XRHandJointID.Wrist, XRHandJointID.IndexMetacarpal, XRHandJointID.IndexProximal, XRHandJointID.IndexIntermediate, XRHandJointID.IndexDistal, XRHandJointID.IndexTip },
        new[] { XRHandJointID.Wrist, XRHandJointID.MiddleMetacarpal, XRHandJointID.MiddleProximal, XRHandJointID.MiddleIntermediate, XRHandJointID.MiddleDistal, XRHandJointID.MiddleTip },
        new[] { XRHandJointID.Wrist, XRHandJointID.RingMetacarpal, XRHandJointID.RingProximal, XRHandJointID.RingIntermediate, XRHandJointID.RingDistal, XRHandJointID.RingTip },
        new[] { XRHandJointID.Wrist, XRHandJointID.LittleMetacarpal, XRHandJointID.LittleProximal, XRHandJointID.LittleIntermediate, XRHandJointID.LittleDistal, XRHandJointID.LittleTip },
    };

    /// <summary>The sphere mesh (Unity's built-in sphere, 1 m across).</summary>
    private Mesh _sphere;

    /// <summary>Sphere placements for this frame (reused to avoid garbage).</summary>
    private readonly List<Matrix4x4> _matrices = new List<Matrix4x4>(512);

    /// <summary>The hand subsystem, found on first use.</summary>
    private XRHandSubsystem _hands;

    /// <summary>Gets the sphere mesh from a temporary primitive.</summary>
    private void Start()
    {
        GameObject temporary = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        _sphere = temporary.GetComponent<MeshFilter>().sharedMesh;
        Destroy(temporary);
    }

    /// <summary>Collects sphere positions for both hands and draws them.</summary>
    private void Update()
    {
        if (handMaterial == null || _sphere == null || !FindHands())
            return;

        // Meta's hand mesh when available; the beads below are the fallback.
        TryBuildGhost();
        if (_ghost[0] != null || _ghost[1] != null)
        {
            PoseGhost(0, _hands.leftHand);
            PoseGhost(1, _hands.rightHand);
            if (_ghost[0] != null && _ghost[1] != null)
                return;
        }

        _matrices.Clear();
        AddHand(_hands.leftHand);
        AddHand(_hands.rightHand);
        if (_matrices.Count > 0)
            Graphics.DrawMeshInstanced(_sphere, 0, handMaterial, _matrices, null,
                UnityEngine.Rendering.ShadowCastingMode.Off, false);
    }

    /// <summary>Hides the ghost hands when hands are switched off (menu).</summary>
    private void OnDisable()
    {
        foreach (SkinnedMeshRenderer ghost in _ghost)
            if (ghost != null) ghost.enabled = false;
    }

    /// <summary>
    /// Asks the headset (at most once a second) for Meta's hand mesh, and builds a
    /// skinned mesh for each hand it gets: vertices, triangles, bone weights and
    /// bind poses come from the headset; the 26 bones are moved to the tracked
    /// joints every frame (PoseGhost).
    /// </summary>
    private void TryBuildGhost()
    {
        if (ghostMaterial == null || (_ghost[0] != null && _ghost[1] != null) || Time.time < _nextMeshTry)
            return;
        _nextMeshTry = Time.time + 1f;
        var query = new XRHandMeshDataQueryParams { allocator = Allocator.Temp };
        if (!_hands.TryGetMeshData(out XRHandMeshDataQueryResult result, ref query))
            return;
        if (_ghost[0] == null) _ghost[0] = BuildGhost(result.leftHand, 0);
        if (_ghost[1] == null) _ghost[1] = BuildGhost(result.rightHand, 1);
        result.Dispose();
        if (_ghost[0] != null && _ghost[1] != null)
            Debug.Log("[HandModel] Using Meta's hand mesh for both hands.");
    }

    /// <summary>
    /// Builds one hand's skinned mesh from the headset's mesh data.
    /// </summary>
    /// <param name="data">The hand's mesh data.</param>
    /// <param name="side">0 = left, 1 = right.</param>
    /// <returns>The renderer, or null when the data is incomplete.</returns>
    private SkinnedMeshRenderer BuildGhost(XRHandMeshData data, int side)
    {
        if (!data.positions.IsCreated || !data.indices.IsCreated || !data.boneWeights.IsCreated || !data.bonesPerVertex.IsCreated
            || data.positions.Length == 0)
            return null;
        int jointCount = XRHandJointID.EndMarker.ToIndex();
        var mesh = new Mesh { name = side == 0 ? "Meta Left Hand" : "Meta Right Hand" };
        mesh.SetVertices(data.positions);
        if (data.normals.IsCreated && data.normals.Length == data.positions.Length) mesh.SetNormals(data.normals);
        if (data.uvs.IsCreated && data.uvs.Length == data.positions.Length) mesh.SetUVs(0, data.uvs);
        mesh.SetIndices(data.indices, MeshTopology.Triangles, 0);
        // Unity needs each vertex's weights strongest first; the converted Meta data
        // keeps the headset's order, so they are sorted here.
        var weights = new NativeArray<BoneWeight1>(data.boneWeights, Allocator.Temp);
        int offset = 0;
        for (int v = 0; v < data.bonesPerVertex.Length; v++)
        {
            int count = data.bonesPerVertex[v];
            for (int a = offset; a < offset + count; a++)
                for (int b = a + 1; b < offset + count; b++)
                    if (weights[b].weight > weights[a].weight) { BoneWeight1 t = weights[a]; weights[a] = weights[b]; weights[b] = t; }
            offset += count;
        }
        mesh.SetBoneWeights(data.bonesPerVertex, weights);
        weights.Dispose();
        // The headset gives each joint's bind pose as the joint's own position and
        // rotation (Unity's OpenXR package builds it with SetTRS); Unity's skinning
        // wants the inverse (mesh space -> bone space). Without .inverse the hands
        // came out badly distorted (2026-11-27).
        var bindposes = new Matrix4x4[jointCount];
        for (int i = 0; i < jointCount; i++)
            bindposes[i] = data.TryGetJointBindPoseMatrix(out Matrix4x4 bind, XRHandJointIDUtility.FromIndex(i)) ? bind.inverse : Matrix4x4.identity;
        mesh.bindposes = bindposes;
        mesh.RecalculateBounds();

        var root = new GameObject(mesh.name);
        root.transform.SetParent(transform, false);
        var bones = new Transform[jointCount];
        for (int i = 0; i < jointCount; i++)
        {
            bones[i] = new GameObject(XRHandJointIDUtility.FromIndex(i).ToString()).transform;
            bones[i].SetParent(root.transform, false);
        }
        SkinnedMeshRenderer renderer = root.AddComponent<SkinnedMeshRenderer>();
        renderer.sharedMesh = mesh;
        renderer.bones = bones;
        renderer.rootBone = bones[XRHandJointID.Wrist.ToIndex()];
        renderer.sharedMaterial = ghostMaterial;
        renderer.updateWhenOffscreen = true;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        _ghostBones[side] = bones;
        Debug.Log("[HandModel] Built Meta hand mesh " + mesh.name + ": " + mesh.vertexCount + " vertices.");
        return renderer;
    }

    /// <summary>
    /// Moves one ghost hand's bones to the tracked joints, or hides it when the hand is not tracked.
    /// </summary>
    /// <param name="side">0 = left, 1 = right.</param>
    /// <param name="hand">The tracked hand.</param>
    private void PoseGhost(int side, XRHand hand)
    {
        SkinnedMeshRenderer ghost = _ghost[side];
        if (ghost == null) return;
        ghost.enabled = hand.isTracked;
        if (!hand.isTracked) return;
        Transform[] bones = _ghostBones[side];
        UpdateTypingSnap(side, hand);
        float weight = _snapWeight[side];
        if (_smoothed[side] == null || _smoothed[side].Length != bones.Length) _smoothed[side] = new Vector3[bones.Length];
        for (int i = 0; i < bones.Length; i++)
        {
            if (!hand.GetJoint(XRHandJointIDUtility.FromIndex(i)).TryGetPose(out Pose pose)) continue;
            // Over the keyboard: shift the hand so the lowest fingertip rests on the keys,
            // and smooth the joints (tracking jitters near a desk). Eased by weight.
            Vector3 target = pose.position + Vector3.up * (_snapShift[side] * weight);
            Vector3 previous = _smoothed[side][i];
            float follow = Mathf.Lerp(1f, 0.35f, weight);
            _smoothed[side][i] = previous == Vector3.zero ? target : Vector3.Lerp(previous, target, follow);
            bones[i].SetPositionAndRotation(_smoothed[side][i], pose.rotation);
        }
    }

    /// <summary>
    /// Typing snap (user request, 2026-11-27: "when close to the keyboard snap hands to
    /// typing position"). When the palm is over the keyboard/trackpad and within
    /// 12 cm of the keys, the hand is shifted up or down so its lowest fingertip
    /// rests on the key tops (fingers neither sink into the keys nor float), at
    /// most 5 cm. The effect eases in and out over about a fifth of a second.
    /// </summary>
    /// <param name="side">0 = left, 1 = right.</param>
    /// <param name="hand">The tracked hand.</param>
    private void UpdateTypingSnap(int side, XRHand hand)
    {
        bool near = false;
        float shift = 0f;
        if (keyboard != null && hand.GetJoint(XRHandJointID.Palm).TryGetPose(out Pose palm)
            && keyboard.OverKeys(palm.position, out float keyTopY))
        {
            float lowest = float.MaxValue;
            foreach (XRHandJointID tip in new[] { XRHandJointID.ThumbTip, XRHandJointID.IndexTip, XRHandJointID.MiddleTip,
                                                  XRHandJointID.RingTip, XRHandJointID.LittleTip })
                if (hand.GetJoint(tip).TryGetPose(out Pose tipPose)) lowest = Mathf.Min(lowest, tipPose.position.y);
            if (lowest < float.MaxValue)
            {
                // Fingertip joints sit about 7 mm above the skin that touches the key.
                shift = Mathf.Clamp(keyTopY + 0.007f - lowest, -0.05f, 0.05f);
                near = true;
            }
        }
        _snapWeight[side] = Mathf.MoveTowards(_snapWeight[side], near ? 1f : 0f, Time.deltaTime * 5f);
        if (near) _snapShift[side] = Mathf.Lerp(_snapShift[side], shift, 0.3f);
    }

    /// <summary>
    /// Finds the running hand subsystem.
    /// </summary>
    /// <returns>True when one is running.</returns>
    private bool FindHands()
    {
        if (_hands != null && _hands.running)
            return true;
        var list = new List<XRHandSubsystem>();
        SubsystemManager.GetSubsystems(list);
        _hands = list.Find(subsystem => subsystem.running);
        return _hands != null;
    }

    /// <summary>
    /// Adds the spheres for one hand, if it is tracked.
    /// </summary>
    /// <param name="hand">The hand.</param>
    private void AddHand(XRHand hand)
    {
        if (!hand.isTracked)
            return;

        if (hand.GetJoint(XRHandJointID.Palm).TryGetPose(out Pose palm))
            AddSphere(palm.position, palmRadius);

        foreach (XRHandJointID[] chain in Chains)
        {
            bool havePrevious = false;
            Vector3 previous = default;
            for (int i = 0; i < chain.Length; i++)
            {
                if (!hand.GetJoint(chain[i]).TryGetPose(out Pose pose))
                {
                    havePrevious = false;
                    continue;
                }
                // The wrist-to-knuckle part is the back of the hand: wider spheres there.
                float radius = i <= 1 ? palmRadius * 0.7f : fingerRadius;
                AddSphere(pose.position, radius);
                if (havePrevious)
                {
                    for (int step = 1; step <= 3; step++)
                        AddSphere(Vector3.Lerp(previous, pose.position, step / 4f), radius);
                }
                previous = pose.position;
                havePrevious = true;
            }
        }
    }

    /// <summary>
    /// Adds one sphere (the mesh is 1 m across, so the scale is the diameter).
    /// </summary>
    /// <param name="centre">Centre in world space (the camera has no parent, so tracking space = world).</param>
    /// <param name="radius">Radius in metres.</param>
    private void AddSphere(Vector3 centre, float radius)
    {
        if (_matrices.Count < 1023)
            _matrices.Add(Matrix4x4.TRS(centre, Quaternion.identity, Vector3.one * (radius * 2f)));
    }
}
