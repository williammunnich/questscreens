// QuestProjectSetup.cs
// Turns on XR Plug-in Management and OpenXR for the Android (Quest 2) build
// target of the Quest Screens Unity project, entirely from a script so the
// project can be configured in batch mode without clicking in the Editor.
// It also turns on Meta passthrough (AR Session + Camera features) and sets the
// URP options Meta recommends for passthrough (no HDR, no post-processing).
//
// Project: Quest Screens
// @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
//         (composition layers, passthrough and URP settings added by Claude (Anthropic))
// @date Last edited 2026-11-27

using System.IO;
using UnityEditor;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features.Interactions;
using UnityEngine.XR.OpenXR.Features.MetaQuestSupport;
using UnityEngine.XR.OpenXR.Features.CompositionLayers;
using UnityEngine.XR.OpenXR.Features.Meta;
using UnityEngine.XR.Hands.OpenXR;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Editor entry points that configure the project for Meta Quest 2 (OpenXR).
/// Call <see cref="SetupAndroidXR"/> with -executeMethod.
/// </summary>
public static class QuestProjectSetup
{
    /// <summary>Where Unity's XR Plug-in Management keeps its per-build-target settings asset.</summary>
    private const string XRSettingsAssetPath = "Assets/XR/XRGeneralSettingsPerBuildTarget.asset";

    /// <summary>
    /// Configures XR Plug-in Management and OpenXR for Android, enables the
    /// Meta Quest support feature and the Quest 2 Touch controller profile,
    /// and saves the assets. Safe to run more than once.
    /// </summary>
    public static void SetupAndroidXR()
    {
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
        {
            if (!EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android))
            {
                Debug.LogError("[QuestProjectSetup] Could not switch the active build target to Android.");
                EditorApplication.Exit(1);
                return;
            }
        }

        XRGeneralSettingsPerBuildTarget perBuildTarget = LoadOrCreatePerBuildTargetSettings();
        if (perBuildTarget == null)
        {
            Debug.LogError("[QuestProjectSetup] XR Plug-in Management settings asset could not be created.");
            EditorApplication.Exit(1);
            return;
        }

        // Create the Android entry and its manager list if this is the first run.
        if (!perBuildTarget.HasSettingsForBuildTarget(BuildTargetGroup.Android))
            perBuildTarget.CreateDefaultSettingsForBuildTarget(BuildTargetGroup.Android);
        if (!perBuildTarget.HasManagerSettingsForBuildTarget(BuildTargetGroup.Android))
            perBuildTarget.CreateDefaultManagerSettingsForBuildTarget(BuildTargetGroup.Android);

        XRGeneralSettings generalSettings = perBuildTarget.SettingsForBuildTarget(BuildTargetGroup.Android);
        generalSettings.InitManagerOnStart = true;

        // AssignLoader creates the loader ScriptableObject asset and appends it
        // to the manager; the type name is the one OpenXR's own UI uses.
        bool assigned = XRPackageMetadataStore.AssignLoader(
            generalSettings.Manager,
            "UnityEngine.XR.OpenXR.OpenXRLoader",
            BuildTargetGroup.Android);
        if (!assigned)
        {
            Debug.LogError("[QuestProjectSetup] Failed to assign the OpenXR loader to Android.");
            EditorApplication.Exit(1);
            return;
        }

        // RefreshFeatures also creates the OpenXR package settings asset on the
        // first run, which GetSettingsForBuildTargetGroup needs before it can
        // return anything.
        FeatureHelpers.RefreshFeatures(BuildTargetGroup.Android);
        OpenXRSettings openXRSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
        if (openXRSettings == null)
        {
            Debug.LogError("[QuestProjectSetup] OpenXR settings for Android were not found after refresh.");
            EditorApplication.Exit(1);
            return;
        }

        // One pass per eye is the required mode for Meta Quest builds and the
        // cheapest option for the XR2 GPU.
        openXRSettings.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;

        EnableFeature<MetaQuestFeature>(openXRSettings, "Meta Quest support");
        EnableFeature<OculusTouchControllerProfile>(openXRSettings, "Oculus Touch controller profile");
        // Composition layers: ScreenStreamer.cs shows the Mac's screen on a quad layer fed by an
        // Android Surface, which needs this feature (it turns on XR_KHR_android_surface_swapchain).
        EnableFeature<OpenXRCompositionLayersFeature>(openXRSettings, "Composition Layers Support");
        // Passthrough (seeing the room) is an AR Foundation camera feature on Quest.
        // The session feature is what lets AR Foundation subsystems start at all.
        EnableFeature<ARSessionFeature>(openXRSettings, "Meta Quest: Session");
        EnableFeature<ARCameraFeature>(openXRSettings, "Meta Quest: Camera (Passthrough)");
        // Persistent spatial anchors: the saved workspace layout (WorkspaceStore.cs).
        EnableFeature<ARAnchorFeature>(openXRSettings, "Meta Quest: Anchors");
        // Hand control (HandPointer.cs): joint tracking, and Meta's aim ray + pinch flags.
        EnableFeature<HandTracking>(openXRSettings, "Hand Tracking Subsystem");
        EnableFeature<MetaHandTrackingAim>(openXRSettings, "Meta Hand Tracking Aim");
        // Meta's own hand mesh, drawn as translucent "ghost" hands by HandModel.cs.
        EnableFeature<MetaOpenXRHandMeshData>(openXRSettings, "Meta Quest: Hand Mesh Data");
        // The real keyboard tracked by the headset (KeyboardTrackingFeature.cs, XR_FB_keyboard_tracking).
        EnableFeature<KeyboardTrackingFeature>(openXRSettings, "Quest Screens: Tracked Keyboard");

        ConfigureUrpForPassthrough();

        EditorUtility.SetDirty(perBuildTarget);
        EditorUtility.SetDirty(openXRSettings);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        Debug.Log("[QuestProjectSetup] Android XR is configured: OpenXR loader, Meta Quest support, Touch profile, composition layers, passthrough, hand tracking.");
    }

    /// <summary>
    /// Loads the XR Plug-in Management settings asset, creating it and
    /// registering it with EditorBuildSettings when the project has none.
    /// </summary>
    /// <returns>The settings asset, or null when creation failed.</returns>
    private static XRGeneralSettingsPerBuildTarget LoadOrCreatePerBuildTargetSettings()
    {
        XRGeneralSettingsPerBuildTarget existing =
            AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>(XRSettingsAssetPath);
        if (existing != null)
        {
            EditorBuildSettings.AddConfigObject(XRGeneralSettings.settingsKey, existing, true);
            return existing;
        }

        // The package normally creates this asset from its own UI; we copy the
        // same steps so batch mode produces an identical project.
        Directory.CreateDirectory(Path.GetDirectoryName(XRSettingsAssetPath));
        XRGeneralSettingsPerBuildTarget created =
            ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
        AssetDatabase.CreateAsset(created, XRSettingsAssetPath);
        EditorBuildSettings.AddConfigObject(XRGeneralSettings.settingsKey, created, true);
        AssetDatabase.SaveAssets();
        return created;
    }

    /// <summary>
    /// Enables one OpenXR feature by type and logs whether it was found, so a
    /// renamed or missing feature is visible in the batch-mode log.
    /// </summary>
    /// <typeparam name="TFeature">OpenXR feature type to enable.</typeparam>
    /// <param name="settings">OpenXR settings for the Android target.</param>
    /// <param name="label">Human-readable name used in the log line.</param>
    private static void EnableFeature<TFeature>(OpenXRSettings settings, string label)
        where TFeature : UnityEngine.XR.OpenXR.Features.OpenXRFeature
    {
        TFeature feature = settings.GetFeature<TFeature>();
        if (feature == null)
        {
            Debug.LogWarning($"[QuestProjectSetup] {label} feature was not found; leaving it off.");
            return;
        }

        feature.enabled = true;
        Debug.Log($"[QuestProjectSetup] Enabled {label}.");
    }

    /// <summary>URP asset used by the "Mobile" quality level, which is Android's default.</summary>
    private const string MobileUrpAssetPath = "Assets/Settings/Mobile_RPAsset.asset";

    /// <summary>
    /// Applies Meta's recommended URP settings for passthrough (Meta OpenXR docs,
    /// "Optimize graphics settings"): HDR off and terrain holes off on the URP
    /// asset, post-processing off on its renderers. With HDR or post-processing
    /// on, the camera's transparent background can turn opaque and hide the room.
    /// Intermediate Texture is already "Auto" (the default) in this project.
    /// </summary>
    private static void ConfigureUrpForPassthrough()
    {
        var urp = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(MobileUrpAssetPath);
        if (urp == null)
        {
            Debug.LogWarning("[QuestProjectSetup] " + MobileUrpAssetPath + " not found; URP passthrough settings skipped.");
            return;
        }

        urp.supportsHDR = false;
        // supportsTerrainHoles has no public setter, so the serialized field is written directly.
        var serialized = new SerializedObject(urp);
        SerializedProperty terrainHoles = serialized.FindProperty("m_SupportsTerrainHoles");
        if (terrainHoles != null)
        {
            terrainHoles.boolValue = false;
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
        EditorUtility.SetDirty(urp);

        // Every renderer the asset lists gets post-processing removed. In URP,
        // "Post-processing: Enabled" in the inspector is the same as postProcessData being set.
        SerializedProperty renderers = serialized.FindProperty("m_RendererDataList");
        for (int i = 0; renderers != null && i < renderers.arraySize; i++)
        {
            var data = renderers.GetArrayElementAtIndex(i).objectReferenceValue as UniversalRendererData;
            if (data == null)
                continue;
            data.postProcessData = null;
            EditorUtility.SetDirty(data);
        }

        Debug.Log("[QuestProjectSetup] URP set for passthrough: HDR off, terrain holes off, post-processing off.");
    }
}
