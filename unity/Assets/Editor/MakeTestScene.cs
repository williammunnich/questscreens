// -----------------------------------------------------------------------------
// MakeTestScene.cs
//
// What this file is for:
//   Creates Assets/Scenes/Main.unity for the "Quest Screens" Unity project: the
//   user's room (Meta passthrough) with the Mac's screen floating in it.
//   Run it from a terminal:
//
//     Unity -batchmode -quit -projectPath <project> \
//           -executeMethod MakeTestScene.CreateMainScene -logFile -
//
//   The class has no namespace on purpose: -executeMethod needs the short name
//   "MakeTestScene.CreateMainScene".
//
// What ends up in the scene:
//   - "Mac Screen", an empty object with ScreenStreamer (Assets/Scripts), which
//     makes the floating screen and connects to the Mac when the app runs, and
//     HandPointer, which lets the hands point, click, drag and scroll on it.
//   - "Keyboard Prop": a 3D Magic Keyboard + Magic Trackpad lined up with the
//     real ones (KeyboardProp), and HandModel, which draws virtual hands.
//   - Mac Screen also gets ScreenMover: a grab bar under it to move it by hand.
//   - (Left out since 2026-11-27, see CreateMacScreen:) "Colour Camera", a ScreenStreamer for a USB 360 camera on the Mac
//     (port 9947; an Insta360 X5 in 360 webcam mode), shown as a 360-degree
//     colour band around the user.
//   - "Main Camera", tagged MainCamera, with the Input System's
//     TrackedPoseDriver so the camera follows the headset pose
//     (<XRHMD>/centerEyePosition and <XRHMD>/centerEyeRotation).
//     The camera also has ARCameraManager and a fully transparent background:
//     that is what turns on Meta passthrough (the room is drawn behind
//     everything the camera renders). See the Meta OpenXR package docs,
//     "Configure Passthrough".
//   - "AR Session", which starts AR Foundation (passthrough is an AR Foundation
//     camera feature on Quest).
//   - A directional light (kept for anything 3D added later and for the editor).
//
// The checkered test quad of 2026-11-19 was removed on 2026-11-27: with
// passthrough the room itself shows that tracking works.
//
// Running it again is safe: the scene file is overwritten.
//
// Project: Quest Screens
// @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
//         ("Mac Screen" object and passthrough added by Claude (Anthropic))
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.SceneManagement;
using UnityEngine.XR.ARFoundation;
using Unity.XR.CoreUtils;

/// <summary>
/// Builds the Quest Screens test scene from code, so the scene can be recreated
/// at any time without clicking through the editor.
/// </summary>
public static class MakeTestScene
{
    /// <summary>Folder that holds the scene.</summary>
    private const string SceneFolder = "Assets/Scenes";

    /// <summary>Scene file this script creates.</summary>
    private const string ScenePath = "Assets/Scenes/Main.unity";

    /// <summary>Entry point for "-executeMethod MakeTestScene.CreateMainScene".</summary>
    public static void CreateMainScene()
    {
        Debug.Log("[MakeTestScene] Creating " + ScenePath);

        EnsureSceneFolder();

        // A fresh, empty scene replaces whatever is open. Empty means no default
        // camera and no default light: this script adds exactly what it wants.
        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        CreateCamera();
        CreateArSession();
        CreateDirectionalLight();
        CreateMacScreen();

        if (!EditorSceneManager.SaveScene(scene, ScenePath))
        {
            Debug.LogError("[MakeTestScene] Could not save " + ScenePath);
            if (Application.isBatchMode)
                EditorApplication.Exit(1);
            return;
        }

        Debug.Log("[MakeTestScene] Saved " + ScenePath);

        // The scene is the only scene in the build: this is a one-scene test app.
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        Debug.Log("[MakeTestScene] " + ScenePath + " is now the only enabled scene in the build settings.");
    }

    /// <summary>
    /// Creates Assets/Scenes if it is missing, so the script also works on a
    /// project that has never had a scene folder.
    /// </summary>
    private static void EnsureSceneFolder()
    {
        if (AssetDatabase.IsValidFolder(SceneFolder))
            return;

        AssetDatabase.CreateFolder("Assets", "Scenes");
        Debug.Log("[MakeTestScene] Created folder " + SceneFolder);
    }

    /// <summary>
    /// Creates the main camera with a TrackedPoseDriver that reads the headset
    /// pose from the Input System, and places it at the world origin.
    /// </summary>
    private static void CreateCamera()
    {
        GameObject cameraObject = new GameObject("Main Camera");
        // The MainCamera tag is what most scripts and Unity itself look for.
        cameraObject.tag = "MainCamera";
        cameraObject.transform.position = Vector3.zero;
        cameraObject.transform.rotation = Quaternion.identity;

        Camera camera = cameraObject.AddComponent<Camera>();
        camera.clearFlags = CameraClearFlags.SolidColor;
        // Alpha 0 is required for passthrough: the compositor shows the room
        // wherever the camera image is transparent.
        camera.backgroundColor = new Color(0f, 0f, 0f, 0f);
        // Near plane close enough to see the pattern 2 m away comfortably, far
        // plane short because this is a small test scene.
        camera.nearClipPlane = 0.05f;
        camera.farClipPlane = 100f;

        TrackedPoseDriver driver = cameraObject.AddComponent<TrackedPoseDriver>();
        // RotationAndPosition: the camera follows both where the head is and
        // which way it looks (position only would keep it at the origin).
        driver.trackingType = TrackedPoseDriver.TrackingType.RotationAndPosition;

        // The actions are defined inline (not from an .inputactions asset) so
        // the scene is self-contained. TrackedPoseDriver enables and disables
        // inline actions itself, which is why no extra wiring is needed.
        InputAction positionAction = new InputAction(
            name: "hmdPosition",
            type: InputActionType.Value,
            binding: "<XRHMD>/centerEyePosition",
            expectedControlType: "Vector3");
        InputAction rotationAction = new InputAction(
            name: "hmdRotation",
            type: InputActionType.Value,
            binding: "<XRHMD>/centerEyeRotation",
            expectedControlType: "Quaternion");

        driver.positionInput = new InputActionProperty(positionAction);
        driver.rotationInput = new InputActionProperty(rotationAction);

        // Enabling ARCameraManager is what switches Meta passthrough on.
        cameraObject.AddComponent<ARCameraManager>();

        Debug.Log("[MakeTestScene] Camera created with TrackedPoseDriver (RotationAndPosition) and ARCameraManager.");

        // XR Origin (2026-11-27): needed by ARAnchorManager, which saves the workspace
        // anchor (WorkspaceStore.cs). Floor mode with no camera offset, so the camera,
        // the hands and everything else stay in the same raw tracking coordinates as
        // before (the scripts rely on "world = tracking space").
        var origin = new GameObject("XR Origin");
        var offset = new GameObject("Camera Offset");
        offset.transform.SetParent(origin.transform, false);
        cameraObject.transform.SetParent(offset.transform, false);
        XROrigin xrOrigin = origin.AddComponent<XROrigin>();
        xrOrigin.Camera = camera;
        xrOrigin.CameraFloorOffsetObject = offset;
        xrOrigin.RequestedTrackingOriginMode = XROrigin.TrackingOriginMode.Floor;
        xrOrigin.CameraYOffset = 0f;
        origin.AddComponent<ARAnchorManager>();
        Debug.Log("[MakeTestScene] XR Origin (floor, no offset) with ARAnchorManager created.");
    }

    /// <summary>
    /// Creates one directional light so the scene is lit like a normal scene.
    /// The test quad uses an unlit material, so this light is not what makes the
    /// pattern visible.
    /// </summary>
    private static void CreateDirectionalLight()
    {
        GameObject lightObject = new GameObject("Directional Light");
        lightObject.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

        Light light = lightObject.AddComponent<Light>();
        light.type = LightType.Directional;
        light.color = Color.white;
        light.intensity = 1f;
        // No shadows: moving hand spheres threw odd moving shadows over the
        // keyboard and desk (2026-11-27), and shadows cost GPU time.
        light.shadows = LightShadows.None;

        Debug.Log("[MakeTestScene] Directional light created.");
    }

    /// <summary>Folder for the materials this script makes.</summary>
    private const string MaterialFolder = "Assets/Materials";

    /// <summary>
    /// Adds the Mac screen (with hand pointer and grab bar), the 360 colour band,
    /// the virtual keyboard and the hand cut-outs. ScreenStreamer builds each
    /// composition layer itself at run time, so only components, their settings
    /// and their materials are added here.
    /// The Desk View "Keyboard Camera" panel (port 9945) was removed on
    /// 2026-11-27 in favour of the virtual keyboard (KeyboardProp).
    /// </summary>
    private static void CreateMacScreen()
    {
        Material white = MakeLitMaterial("PropWhite", new Color(0.95f, 0.95f, 0.96f));
        Material silver = MakeLitMaterial("PropSilver", new Color(0.78f, 0.79f, 0.81f));
        Material handColour = MakeHandMaterial();
        Material desk = MakeLitMaterial("PropDesk", new Color(0.36f, 0.26f, 0.19f));
        Material aluminium = MakeLitMaterial("PropAluminium", new Color(0.80f, 0.81f, 0.83f));
        aluminium.SetFloat("_Metallic", 0.6f);
        aluminium.SetFloat("_Smoothness", 0.55f);
        Material glass = MakeLitMaterial("PropTrackpad", new Color(0.95f, 0.95f, 0.96f));
        glass.SetFloat("_Smoothness", 0.75f);
        Material keyCaps = MakeLitMaterial("PropKeyCap", new Color(0.97f, 0.97f, 0.975f));
        keyCaps.EnableKeyword("_EMISSION");
        keyCaps.SetColor("_EmissionColor", Color.black);
        Material legends = MakeLegendMaterial();
        // Particles/Unlit uses the per-vertex colour, which LaserPointer sets for idle/pinch.
        Material laser = LoadOrCreateMaterial("Laser", "Universal Render Pipeline/Particles/Unlit");
        laser.SetColor("_BaseColor", Color.white);
        EditorUtility.SetDirty(laser);
        AssetDatabase.SaveAssets();

        GameObject screenObject = new GameObject("Mac Screen");
        ScreenStreamer screen = screenObject.AddComponent<ScreenStreamer>();
        // Order -1: BEHIND the app's 3D content (laser, fingertip touch, grab bar,
        // keyboard), which is drawn on top of it; ScreenStreamer moves Meta's grey
        // passthrough layer to -2 so the screen stays in front of the room.
        screen.layerOrder = -1;
        // Take the Mac's picture shape (the Mac streams at the display's own shape, e.g.
        // about 3:2 on a MacBook), so laser clicks land exactly where the dot is.
        screen.matchStreamAspect = true;
        HandPointer pointer = screenObject.AddComponent<HandPointer>();
        pointer.screen = screen;
        HandTouch touch = screenObject.AddComponent<HandTouch>();
        touch.screen = screen;
        touch.pointer = pointer;
        LaserPointer laserPointer = screenObject.AddComponent<LaserPointer>();
        laserPointer.screen = screen;
        laserPointer.laserMaterial = laser;
        ScreenMover mover = screenObject.AddComponent<ScreenMover>();
        mover.barMaterial = white;

        // Extra desktops (2026-11-27): "Mac Screen 2".."Mac Screen 9" show the Mac's empty
        // virtual desktops 1..8 (ports 9949..9956; Mac menu "Extra desktops", or this app's
        // menu "Add screen" / "Remove screen" / each screen's red close button). Each is hidden
        // while its desktop isn't running. Placed in an arc around the main screen (right, left,
        // further right, further left), a second row above for 5-8, turned towards the user.
        // Orders -2..-9: behind the first screen where they overlap; the grey passthrough is
        // pushed below them (ScreenStreamer.MakeRoomBelow).
        const int ExtraCount = 8;
        float[] sides = { 1.15f, -1.15f, 2.15f, -2.15f };
        float[] yaws = { 25f, -25f, 55f, -55f };
        var extraScreens = new ScreenStreamer[ExtraCount];
        var extraMovers = new ScreenMover[ExtraCount];
        for (int n = 0; n < ExtraCount; n++)
        {
            GameObject extraObject = new GameObject("Mac Screen " + (n + 2));
            ScreenStreamer extra = extraObject.AddComponent<ScreenStreamer>();
            extra.macPort = 9949 + n;
            extra.desktopNumber = n + 1;
            extra.layerOrder = -2 - n;
            extra.matchStreamAspect = true;
            extra.hideWhenDisconnected = true;
            extra.sideOffsetMetres = n < 4 ? sides[n] : (n % 2 == 0 ? 0.6f : -0.6f) * (n < 6 ? 1f : 2.6f);
            extra.yawDegrees = n < 4 ? yaws[n] : (n % 2 == 0 ? 12f : -12f) * (n < 6 ? 1f : 3.5f);
            extra.heightOffsetMetres = n < 4 ? 0f : 0.95f;
            ScreenMover extraMover = extraObject.AddComponent<ScreenMover>();
            extraMover.barMaterial = white;
            extraScreens[n] = extra;
            extraMovers[n] = extraMover;
        }

        // Invisible windows for the screens (HolePunch.shader), needed by the lake room.
        Material hole = LoadOrCreateMaterial("HolePunch", "QuestScreens/HolePunch");
        screen.holeMaterial = hole;
        foreach (ScreenStreamer extra in extraScreens) extra.holeMaterial = hole;

        pointer.extraScreens = extraScreens;
        touch.extraScreens = extraScreens;
        laserPointer.extraScreens = extraScreens;
        Debug.Log("[MakeTestScene] Mac Screen object created with ScreenStreamer, HandPointer, HandTouch, LaserPointer and ScreenMover.");

        // The 360 colour band (Insta360 X5 on port 9947, ScreenStreamer.Shape.Cylinder360)
        // is left out for now (2026-11-27: the user put keyboard and hands first). To bring
        // it back, add a ScreenStreamer with macPort 9947, shape Cylinder360,
        // cylinderRadiusMetres 3, aspect 2880/560, matchStreamAspect true, and an order
        // below the screen's (for example -2), and tick "Show USB camera" in the Mac app.

        GameObject keyboardObject = new GameObject("Keyboard Prop");
        KeyboardProp keyboard = keyboardObject.AddComponent<KeyboardProp>();
        keyboard.keyMaterial = keyCaps;
        keyboard.legendMaterial = legends;
        keyboard.bodyMaterial = aluminium;
        keyboard.trackpadMaterial = glass;
        keyboard.handleMaterial = white;
        keyboard.deskMaterial = desk;
        HandModel hands = keyboardObject.AddComponent<HandModel>();
        hands.handMaterial = handColour;
        hands.ghostMaterial = MakeGhostMaterial();
        hands.keyboard = keyboard;
        pointer.keyboard = keyboard;
        // Open-hand swipes = the trackpad's three-finger swipes (HandGestures.cs).
        HandGestures gestures = keyboardObject.AddComponent<HandGestures>();
        gestures.pointer = pointer;
        gestures.keyboard = keyboard;
        Debug.Log("[MakeTestScene] Keyboard Prop created with KeyboardProp and HandModel.");

        // The in-headset menu (MenuPanel): opened from the left wrist button or the
        // left palm-pinch gesture; its buttons switch the parts above on and off.
        GameObject menuObject = new GameObject("Menu");
        MenuPanel menu = menuObject.AddComponent<MenuPanel>();
        menu.keyboard = keyboard;
        menu.hands = hands;
        menu.laser = laserPointer;
        menu.touch = touch;
        menu.pointer = pointer;
        menu.screen = screen;

        // Lake view (LakeView.cs): the room with the lake window, and its sky material.
        MakeLakeSkyMaterial();
        LakeView environment = menuObject.AddComponent<LakeView>();
        environment.headCamera = Camera.main;
        environment.screen = screen;
        environment.roomMaterial = MakeLitMaterial("RoomPart", Color.white);
        menu.panelMaterial = white;
        menu.buttonMaterial = white;
        menu.labelMaterial = MakeMenuLabelMaterial();
        menu.screenMover = mover;

        // Calibration: lines keyboard, trackpad, desk and screen up with the real
        // world (key presses, trackpad clicks, fingertip touches) and locks them.
        Calibration calibration = menuObject.AddComponent<Calibration>();
        calibration.keyboard = keyboard;
        calibration.screen = screen;
        calibration.screenMover = mover;
        calibration.promptMaterial = MakeLabelMaterial("PromptLabels", "Assets/Textures/PromptLabels.png");
        calibration.plateMaterial = white;
        calibration.ringMaterial = laser;
        menu.calibration = calibration;

        // Saved layout across sessions, relative to a persistent spatial anchor.
        WorkspaceStore store = menuObject.AddComponent<WorkspaceStore>();
        store.keyboard = keyboard;
        store.screen = screen;
        store.screenMover = mover;
        store.extraScreens = extraScreens;
        store.extraMovers = extraMovers;
        store.anchorManager = Object.FindFirstObjectByType<ARAnchorManager>();

        // Dictation: left fist = talk; the Mac types what was said (Dictation.cs).
        Dictation dictation = menuObject.AddComponent<Dictation>();
        dictation.dotMaterial = white;
        Debug.Log("[MakeTestScene] Menu created.");
    }

    /// <summary>
    /// Makes (or updates) a plain URP Lit material saved in Assets/Materials, so
    /// the build includes its shader.
    /// </summary>
    /// <param name="name">File name without extension.</param>
    /// <param name="colour">Base colour.</param>
    /// <returns>The material asset.</returns>
    private static Material MakeLitMaterial(string name, Color colour)
    {
        Material material = LoadOrCreateMaterial(name, "Universal Render Pipeline/Lit");
        material.SetColor("_BaseColor", colour);
        material.SetFloat("_Smoothness", 0.4f);
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();
        return material;
    }

    /// <summary>Legend texture made by tools/make-key-legends.swift.</summary>
    private const string LegendTexturePath = "Assets/Textures/KeyLegends.png";

    /// <summary>
    /// Makes the key-top material: URP Lit showing the legend texture, with
    /// emission on (black by default) so KeyboardProp can make pressed keys glow.
    /// Also sets the texture's import options: no wrapping (each key shows only
    /// its own patch) and full 2320-pixel width (the default 2048 limit would blur it).
    /// </summary>
    /// <returns>The material asset.</returns>
    private static Material MakeLegendMaterial()
    {
        var importer = AssetImporter.GetAtPath(LegendTexturePath) as TextureImporter;
        if (importer != null)
        {
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.maxTextureSize = 4096;
            importer.anisoLevel = 4;
            importer.SaveAndReimport();
        }
        else
        {
            Debug.LogError("[MakeTestScene] " + LegendTexturePath + " missing: run 'swift tools/make-key-legends.swift' from the repo root.");
        }

        Material material = LoadOrCreateMaterial("PropKeyLegends", "Universal Render Pipeline/Lit");
        material.SetTexture("_BaseMap", AssetDatabase.LoadAssetAtPath<Texture2D>(LegendTexturePath));
        material.SetColor("_BaseColor", Color.white);
        material.SetFloat("_Smoothness", 0.35f);
        material.EnableKeyword("_EMISSION");
        material.SetColor("_EmissionColor", Color.black);
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();
        return material;
    }

    /// <summary>Menu label texture made by tools/make-menu-labels.swift.</summary>
    private const string MenuLabelTexturePath = "Assets/Textures/MenuLabels.png";

    /// <summary>
    /// Makes the menu label material: URP Unlit showing the label texture with
    /// alpha clipping, so only the white letters are drawn on top of the buttons.
    /// </summary>
    /// <returns>The material asset.</returns>
    private static Material MakeMenuLabelMaterial() => MakeLabelMaterial("MenuLabels", MenuLabelTexturePath);

    /// <summary>
    /// Makes an unlit, alpha-clipped material for a texture of white labels
    /// (menu buttons, calibration prompts), and sets the texture's import options.
    /// </summary>
    /// <param name="materialName">Material file name (in Assets/Materials).</param>
    /// <param name="texturePath">The label texture.</param>
    /// <returns>The material asset.</returns>
    private static Material MakeLabelMaterial(string materialName, string texturePath)
    {
        var importer = AssetImporter.GetAtPath(texturePath) as TextureImporter;
        if (importer != null)
        {
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.alphaIsTransparency = true;
            importer.maxTextureSize = 4096;
            importer.SaveAndReimport();
        }
        else
        {
            Debug.LogError("[MakeTestScene] " + texturePath + " missing: run 'swift tools/make-menu-labels.swift' from the repo root.");
        }
        Material material = LoadOrCreateMaterial(materialName, "Universal Render Pipeline/Unlit");
        material.SetTexture("_BaseMap", AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath));
        material.SetColor("_BaseColor", Color.white);
        material.SetFloat("_AlphaClip", 1f);
        material.SetFloat("_Cutoff", 0.5f);
        material.EnableKeyword("_ALPHATEST_ON");
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();
        return material;
    }

    /// <summary>
    /// Makes the "ghost hand" material for Meta's hand mesh, with the project's
    /// GhostHand shader (Assets/Shaders/GhostHand.shader): see-through, rim-lit,
    /// and always drawn on top so nothing hides the hands.
    /// </summary>
    /// <returns>The material asset.</returns>
    private static Material MakeGhostMaterial()
    {
        // QuestScreens/GhostHand: translucent body with a bright rim, always drawn on top.
        Material material = LoadOrCreateMaterial("GhostHand", "QuestScreens/GhostHand");
        material.SetColor("_BaseColor", new Color(0.62f, 0.74f, 1f, 0.28f));
        material.SetColor("_RimColor", new Color(0.85f, 0.92f, 1f, 0.85f));
        material.SetFloat("_RimPower", 2.5f);
        material.SetFloat("_HiddenFade", 0.45f);
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();
        return material;
    }

    /// <summary>
    /// Makes the material for HandModel: URP Lit in a soft white-blue, with GPU
    /// instancing on (HandModel draws all hand spheres in one instanced call).
    /// </summary>
    /// <returns>The material asset.</returns>
    private static Material MakeHandMaterial()
    {
        Material material = MakeLitMaterial("PropHand", new Color(0.86f, 0.89f, 0.95f));
        material.enableInstancing = true;
        EditorUtility.SetDirty(material);
        AssetDatabase.SaveAssets();
        return material;
    }

    /// <summary>
    /// Makes Resources/Environment/LakeSky.mat: the lake photo (LakeOverlook.jpg, 4096 x 2048,
    /// Poly Haven "Cayley Lookout", CC0) on Unity's panoramic sky shader. In Resources so the
    /// build includes it and LakeView.cs can load it by name.
    /// </summary>
    private static void MakeLakeSkyMaterial()
    {
        const string texturePath = "Assets/Resources/Environment/LakeOverlook.jpg";
        const string materialPath = "Assets/Resources/Environment/LakeSky.mat";
        var importer = AssetImporter.GetAtPath(texturePath) as TextureImporter;
        if (importer != null)
        {
            importer.maxTextureSize = 4096;
            importer.mipmapEnabled = false;
            importer.wrapModeU = TextureWrapMode.Repeat;
            importer.wrapModeV = TextureWrapMode.Clamp;
            importer.SaveAndReimport();
        }
        Material sky = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
        if (sky == null)
        {
            sky = new Material(Shader.Find("Skybox/Panoramic"));
            AssetDatabase.CreateAsset(sky, materialPath);
        }
        sky.SetTexture("_MainTex", AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath));
        sky.SetFloat("_Mapping", 1f);       // latitude-longitude layout
        sky.SetFloat("_ImageType", 0f);     // 360 degrees
        EditorUtility.SetDirty(sky);

        // Plain daylight sky for an optional custom house model (its scenery has its own ground).
        const string houseSkyPath = "Assets/Resources/Environment/HouseSky.mat";
        Material houseSky = AssetDatabase.LoadAssetAtPath<Material>(houseSkyPath);
        if (houseSky == null)
        {
            houseSky = new Material(Shader.Find("Skybox/Procedural"));
            AssetDatabase.CreateAsset(houseSky, houseSkyPath);
        }
        houseSky.SetFloat("_SunSize", 0.03f);
        houseSky.SetFloat("_AtmosphereThickness", 0.9f);
        houseSky.SetFloat("_Exposure", 1.2f);
        EditorUtility.SetDirty(houseSky);

        // Optional custom house model (Resources/House/House.fbx, not included): no cameras, lights or colliders.
        var house = AssetImporter.GetAtPath("Assets/Resources/House/House.fbx") as ModelImporter;
        if (house != null)
        {
            house.importCameras = false;
            house.importLights = false;
            house.addCollider = false;
            house.isReadable = false;
            house.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
            house.SaveAndReimport();
        }
    }

    /// <summary>
    /// Loads Assets/Materials/name.mat, or creates it with the given shader.
    /// </summary>
    /// <param name="name">File name without extension.</param>
    /// <param name="shaderName">Shader to use.</param>
    /// <returns>The material asset.</returns>
    private static Material LoadOrCreateMaterial(string name, string shaderName)
    {
        if (!AssetDatabase.IsValidFolder(MaterialFolder))
            AssetDatabase.CreateFolder("Assets", "Materials");
        string path = MaterialFolder + "/" + name + ".mat";
        Shader shader = Shader.Find(shaderName);
        if (shader == null)
            Debug.LogError("[MakeTestScene] Shader '" + shaderName + "' not found.");
        Material material = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (material == null)
        {
            material = new Material(shader);
            AssetDatabase.CreateAsset(material, path);
        }
        else if (shader != null)
        {
            material.shader = shader;
        }
        return material;
    }

    /// <summary>
    /// Adds the AR Session object. AR Foundation's subsystems, including the
    /// Meta passthrough camera, only run while an ARSession is enabled.
    /// </summary>
    private static void CreateArSession()
    {
        GameObject session = new GameObject("AR Session");
        session.AddComponent<ARSession>();
        Debug.Log("[MakeTestScene] AR Session created.");
    }
}
