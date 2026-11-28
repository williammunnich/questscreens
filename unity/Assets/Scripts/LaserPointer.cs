// -----------------------------------------------------------------------------
// LaserPointer.cs
//
// What this file is for:
//   Draws the "laser pointer": a thin line from each hand along its pointing
//   ray (HandInput.cs; the same ray HandPointer.cs uses to move the Mac pointer), and
//   a small dot where it hits the screen. The line ends at the screen when it
//   hits it, otherwise after maxLengthMetres. It is hidden while the hand is
//   used as a touchscreen (HandTouch.Active) or is not tracked, and turns blue
//   while pinching (= mouse button down / grabbing).
//
//   The screens are drawn behind the app's 3D content (negative layer order,
//   see MakeTestScene.cs), so the line and dot show on top of the screen.
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using UnityEngine;
using UnityEngine.XR.Hands;

/// <summary>
/// One laser line and hit dot per hand.
/// </summary>
public class LaserPointer : MonoBehaviour
{
    /// <summary>The screen the dot is drawn on.</summary>
    public ScreenStreamer screen;

    /// <summary>Further screens (multi-screen): the dot goes on the nearest screen the ray hits.</summary>
    public ScreenStreamer[] extraScreens = new ScreenStreamer[0];

    /// <summary>Unlit material for line and dot (its colour is changed per state).</summary>
    public Material laserMaterial;

    /// <summary>Line length when nothing is hit, in metres.</summary>
    public float maxLengthMetres = 1.5f;

    /// <summary>Colours: idle and pinching.</summary>
    public Color idleColour = new Color(0.9f, 0.95f, 1f, 1f);
    public Color pressColour = new Color(0.3f, 0.6f, 1f, 1f);

    /// <summary>Line and dot for the left [0] and right [1] hand.</summary>
    private LineRenderer[] _lines;
    private Transform[] _dots;

    /// <summary>Makes the two lines and dots.</summary>
    private void Start()
    {
        _lines = new LineRenderer[2];
        _dots = new Transform[2];
        for (int i = 0; i < 2; i++)
        {
            var lineObject = new GameObject(i == 0 ? "Laser Left" : "Laser Right");
            lineObject.transform.SetParent(transform, false);
            LineRenderer line = lineObject.AddComponent<LineRenderer>();
            line.positionCount = 2;
            line.useWorldSpace = true;
            line.startWidth = 0.003f;
            line.endWidth = 0.001f;
            line.material = laserMaterial;
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            line.enabled = false;
            _lines[i] = line;

            GameObject dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            dot.name = i == 0 ? "Laser Dot Left" : "Laser Dot Right";
            Destroy(dot.GetComponent<Collider>());
            dot.transform.SetParent(transform, false);
            dot.transform.localScale = Vector3.one * 0.012f;
            dot.GetComponent<MeshRenderer>().sharedMaterial = laserMaterial;
            dot.SetActive(false);
            _dots[i] = dot.transform;
        }
    }

    /// <summary>Hides lines and dots when the laser is switched off (menu).</summary>
    private void OnDisable()
    {
        if (_lines == null) return;
        for (int i = 0; i < 2; i++)
        {
            _lines[i].enabled = false;
            _dots[i].gameObject.SetActive(false);
        }
    }

    /// <summary>Updates both lines every frame.</summary>
    private void LateUpdate()
    {
        if (_lines == null)
            return;
        UpdateHand(HandInput.Get(false), 0);
        UpdateHand(HandInput.Get(true), 1);
    }

    /// <summary>
    /// Places one hand's line and dot.
    /// </summary>
    /// <param name="hand">The hand's state this frame (HandInput.cs).</param>
    /// <param name="i">0 = left, 1 = right.</param>
    private void UpdateHand(HandInput.State hand, int i)
    {
        if (!hand.tracked || HandTouch.Active)
        {
            _lines[i].enabled = false;
            _dots[i].gameObject.SetActive(false);
            return;
        }

        Vector3 origin = hand.ray.origin;
        Vector3 direction = hand.ray.direction;
        Vector3 end = origin + direction * maxLengthMetres;
        bool hit = false;

        float nearest = float.MaxValue;
        for (int index = 0; index <= extraScreens.Length; index++)
        {
            ScreenStreamer target = index == 0 ? screen : extraScreens[index - 1];
            Transform surface = target != null && target.Live ? target.ScreenTransform : null;
            if (surface == null) continue;
            var plane = new Plane(surface.forward, surface.position);
            if (plane.Raycast(new Ray(origin, direction), out float distance) && distance > 0f && distance < nearest)
            {
                Vector3 point = origin + direction * distance;
                Vector3 local = surface.InverseTransformPoint(point);
                Vector2 size = target.ScreenSize;
                if (Mathf.Abs(local.x) <= size.x * 0.5f && Mathf.Abs(local.y) <= size.y * 0.5f)
                {
                    // Stop just in front of the surface so the dot is not hidden by it.
                    end = point - surface.forward * 0.003f;
                    hit = true;
                    nearest = distance;
                }
            }
        }

        Color colour = hand.indexPinch ? pressColour : idleColour;
        _lines[i].startColor = colour;
        _lines[i].endColor = new Color(colour.r, colour.g, colour.b, 0.6f);
        _lines[i].SetPosition(0, origin);
        _lines[i].SetPosition(1, end);
        _lines[i].enabled = true;

        _dots[i].gameObject.SetActive(hit);
        if (hit)
            _dots[i].position = end;
    }
}
