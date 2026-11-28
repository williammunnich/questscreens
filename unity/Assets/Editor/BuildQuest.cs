// -----------------------------------------------------------------------------
// BuildQuest.cs
//
// What this file is for:
//   Builds the Android APK for the "Quest Screens" Unity project (Meta Quest 2)
//   without opening the Unity Editor window, so a script or a person can run it
//   from a terminal:
//
//     Unity -batchmode -quit -projectPath <project> \
//           -executeMethod BuildQuest.BuildFromCommandLine -logFile -
//
//   The class has no namespace on purpose: -executeMethod needs the short name
//   "BuildQuest.BuildFromCommandLine", not "Some.Namespace.BuildQuest....".
//
// What it does, in order:
//   1. Switches the active build target to Android (needed before Android
//      player settings can be written reliably).
//   2. Writes the Quest player settings (product name, package id, SDK levels,
//      ARM64 only, IL2CPP, .NET Standard, Linear colour space, Vulkan only,
//      landscape, multi-threaded rendering).
//   3. Makes sure Assets/Scenes/Main.unity is in the build settings.
//   4. Builds Build/questscreens.apk (release, not a development build).
//   5. Prints the result and size, and returns a non-zero exit code when the
//      build fails so a wrapper script can tell the difference.
//
// Project: Quest Screens
// @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
//         (INTERNET permission added by Claude (Anthropic))
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Batch-mode Android build for the Quest Screens project.
/// Only the static entry point <see cref="BuildFromCommandLine"/> is meant to be
/// called from outside; the other methods are small steps kept separate so each
/// one can be read and changed on its own.
/// </summary>
public static class BuildQuest
{
    /// <summary>The scene the build must contain (created by MakeTestScene.cs).</summary>
    private const string MainScenePath = "Assets/Scenes/Main.unity";

    /// <summary>
    /// Full path of the APK this script produces: the project folder's Build/questscreens.apk
    /// (Application.dataPath is the project's Assets folder, so this works wherever the project lives).
    /// </summary>
    private static string ApkPath => Path.Combine(Path.GetDirectoryName(Application.dataPath), "Build", "questscreens.apk");

    /// <summary>Android package id (must match the user's app on the device / store).</summary>
    private const string PackageId = "com.example.questscreens";

    /// <summary>Shown as the app name on the headset.</summary>
    private const string ProductName = "Quest Screens";

    /// <summary>Shown as the company in the Android manifest.</summary>
    private const string CompanyName = "Quest Screens";

    /// <summary>
    /// Entry point for "-executeMethod BuildQuest.BuildFromCommandLine".
    /// Configures the project, builds the APK and exits with a non-zero code on
    /// failure so a calling shell script can stop on the error.
    /// </summary>
    public static void BuildFromCommandLine()
    {
        Debug.Log("[BuildQuest] Starting Android build of the Quest Screens project.");

        if (!SwitchToAndroid())
        {
            Fail("Could not switch the active build target to Android. "
                + "Is the Android build support module installed for this editor?");
            return;
        }

        ConfigurePlayerSettings();
        EnsureMainSceneInBuildSettings();

        BuildReport report = BuildApk();

        if (report == null)
        {
            Fail("BuildPipeline.BuildPlayer returned no report; the build did not run.");
            return;
        }

        // The result is the only reliable signal: the process exit code from
        // Unity itself is 0 even when a build fails.
        Debug.Log("[BuildQuest] Build result: " + report.summary.result);
        Debug.Log("[BuildQuest] Total size: " + report.summary.totalSize + " bytes ("
            + (report.summary.totalSize / (1024f * 1024f)).ToString("F1") + " MB)");
        Debug.Log("[BuildQuest] Errors: " + report.summary.totalErrors
            + ", warnings: " + report.summary.totalWarnings);

        if (report.summary.result != BuildResult.Succeeded)
        {
            Fail("Build did not succeed (result: " + report.summary.result + "). See the log above for the errors.");
            return;
        }

        Debug.Log("[BuildQuest] APK written to " + ApkPath);
    }

    /// <summary>
    /// Switches the editor to the Android platform.
    /// This is done first because the Android player settings and the build
    /// itself are only valid while Android is the active target.
    /// </summary>
    /// <returns>True when the switch succeeded (or Android was already active).</returns>
    private static bool SwitchToAndroid()
    {
        if (EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android)
        {
            Debug.Log("[BuildQuest] Active build target is already Android.");
            return true;
        }

        // SwitchActiveBuildTarget returns false when the platform module is
        // missing or the switch was refused; it does not throw.
        bool switched = EditorUserBuildSettings.SwitchActiveBuildTarget(
            BuildTargetGroup.Android, BuildTarget.Android);

        Debug.Log("[BuildQuest] SwitchActiveBuildTarget(Android) returned " + switched + ".");
        return switched;
    }

    /// <summary>
    /// Writes every player setting the Quest 2 build depends on, and logs each
    /// value it changed so the log shows the real state of the project.
    /// All Android-specific settings are written for BuildTargetGroup.Android
    /// explicitly, so they are correct even if the active target changes later.
    /// </summary>
    private static void ConfigurePlayerSettings()
    {
        // --- Names and package id -------------------------------------------
        PlayerSettings.productName = ProductName;
        LogSetting("PlayerSettings.productName", PlayerSettings.productName);

        PlayerSettings.companyName = CompanyName;
        LogSetting("PlayerSettings.companyName", PlayerSettings.companyName);

        PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, PackageId);
        LogSetting("Android applicationIdentifier",
            PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android));

        // --- Android SDK levels ---------------------------------------------
        // 32 is the minimum Quest 2 accepts for a sideloaded build and the
        // target level the Quest store expects for a new app.
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
        LogSetting("Android minSdkVersion", PlayerSettings.Android.minSdkVersion);

        PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
        LogSetting("Android targetSdkVersion", PlayerSettings.Android.targetSdkVersion);

        // --- CPU architecture ------------------------------------------------
        // Quest 2 is ARM64 only; shipping ARMv7 as well would double the APK
        // size for no benefit.
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        LogSetting("Android targetArchitectures", PlayerSettings.Android.targetArchitectures);

        // --- Scripting -------------------------------------------------------
        // IL2CPP is required for 64-bit Android builds.
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
        LogSetting("Android scriptingBackend",
            PlayerSettings.GetScriptingBackend(BuildTargetGroup.Android));

        // Unity 6 names the ".NET Standard 2.1" profile just NET_Standard;
        // there is no NET_Standard_2_1 member in this version (checked in
        // UnityEditor.CoreModule.xml of 6000.6.10f1).
        PlayerSettings.SetApiCompatibilityLevel(BuildTargetGroup.Android, ApiCompatibilityLevel.NET_Standard);
        LogSetting("Android apiCompatibilityLevel",
            PlayerSettings.GetApiCompatibilityLevel(BuildTargetGroup.Android));

        // --- Rendering -------------------------------------------------------
        // Linear colour space is what the Quest expects and what URP is tuned for.
        PlayerSettings.colorSpace = ColorSpace.Linear;
        LogSetting("PlayerSettings.colorSpace", PlayerSettings.colorSpace);

        // "Auto Graphics API" is the same switch as SetUseDefaultGraphicsAPIs in
        // Unity 6 (the old PlayerSettings.autoGraphicsAPI property no longer
        // exists). Turning it off and listing Vulkan means the APK only ever
        // asks for Vulkan, which is what the Quest 2 renders with.
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
        LogSetting("Android useDefaultGraphicsAPIs",
            PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.Android));

        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan });
        LogSetting("Android graphicsAPIs",
            string.Join(", ", PlayerSettings.GetGraphicsAPIs(BuildTarget.Android)));

        // Multi-threaded rendering: the Quest 2 is a multi-core device and the
        // render thread work is a large part of the frame time.
        PlayerSettings.SetMobileMTRendering(BuildTargetGroup.Android, true);
        LogSetting("Android mobileMTRendering",
            PlayerSettings.GetMobileMTRendering(BuildTargetGroup.Android));

        // --- Orientation -----------------------------------------------------
        // A headset app never shows a rotating 2D window; landscape is the
        // setting the Quest store wants and avoids portrait letterboxing.
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
        LogSetting("PlayerSettings.defaultInterfaceOrientation", PlayerSettings.defaultInterfaceOrientation);

        // --- Network ---------------------------------------------------------
        // The stream client (ScreenStreamClient.java) opens a TCP socket to the Mac.
        // Unity only adds INTERNET by itself when C# uses its own networking APIs,
        // which this app does not, so it is forced on here.
        PlayerSettings.Android.forceInternetPermission = true;
        LogSetting("Android forceInternetPermission", PlayerSettings.Android.forceInternetPermission);

        // Player settings are written into ProjectSettings.asset in memory and
        // Unity flushes that file to disk when it saves the project, so the
        // build below already uses these values. SaveAssets only covers assets
        // that were made dirty, but it is cheap and keeps the project tidy.
        AssetDatabase.SaveAssets();
    }

    /// <summary>
    /// Puts Assets/Scenes/Main.unity into the build settings if it is missing.
    /// Existing entries are kept, so a project that already lists other scenes
    /// is not silently changed; the main scene is only added when absent.
    /// </summary>
    private static void EnsureMainSceneInBuildSettings()
    {
        var scenes = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);

        if (scenes.Exists(scene => scene.path == MainScenePath))
        {
            Debug.Log("[BuildQuest] " + MainScenePath + " is already in the build settings.");
            return;
        }

        if (!File.Exists(MainScenePath))
        {
            Debug.LogWarning("[BuildQuest] " + MainScenePath
                + " does not exist yet; adding it to the build settings anyway. "
                + "Run MakeTestScene.CreateMainScene first, or the build will have no scene.");
        }

        scenes.Insert(0, new EditorBuildSettingsScene(MainScenePath, true));
        EditorBuildSettings.scenes = scenes.ToArray();
        Debug.Log("[BuildQuest] Added " + MainScenePath + " as the first scene in the build settings.");
    }

    /// <summary>
    /// Builds the release APK into <see cref="ApkPath"/>.
    /// </summary>
    /// <returns>The build report, or null when the build could not be started.</returns>
    private static BuildReport BuildApk()
    {
        // Build/ is not part of the project, so it is not created by Unity.
        string buildFolder = Path.GetDirectoryName(ApkPath);
        if (!Directory.Exists(buildFolder))
        {
            Directory.CreateDirectory(buildFolder);
            Debug.Log("[BuildQuest] Created build folder " + buildFolder);
        }

        var options = new BuildPlayerOptions
        {
            scenes = new[] { MainScenePath },
            locationPathName = ApkPath,
            target = BuildTarget.Android,
            targetGroup = BuildTargetGroup.Android,
            // BuildOptions.None means a release build: no development flag, no
            // profiler connection, no debug symbols in the APK.
            options = BuildOptions.None,
        };

        Debug.Log("[BuildQuest] Building " + ApkPath + " ...");
        return BuildPipeline.BuildPlayer(options);
    }

    /// <summary>
    /// Logs one setting and the value it now has, so the build log can be read
    /// as a checklist of what this script changed.
    /// </summary>
    /// <param name="name">Human readable name of the setting.</param>
    /// <param name="value">The value read back after writing it.</param>
    private static void LogSetting(string name, object value)
    {
        Debug.Log("[BuildQuest] " + name + " = " + value);
    }

    /// <summary>
    /// Ends the build with an error.
    /// In batch mode the editor is closed with exit code 1, which is what makes
    /// a calling shell script stop; when the method is run from the editor menu
    /// an exception is thrown instead so the message is not lost in a closing
    /// editor.
    /// </summary>
    /// <param name="message">What went wrong, in plain words.</param>
    private static void Fail(string message)
    {
        Debug.LogError("[BuildQuest] " + message);

        if (Application.isBatchMode)
        {
            EditorApplication.Exit(1);
            return;
        }

        throw new Exception(message);
    }
}
