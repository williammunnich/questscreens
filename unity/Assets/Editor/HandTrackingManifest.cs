// -----------------------------------------------------------------------------
// HandTrackingManifest.cs
//
// What this file is for:
//   Makes sure the Android manifest of the Quest Screens APK tells the Quest
//   that the app uses hand tracking. Without these entries the headset never
//   switches to hands inside the app, and HandPointer.cs gets no aim data:
//     <uses-permission android:name="com.oculus.permission.HAND_TRACKING"/>
//     <uses-feature android:name="oculus.software.handtracking" android:required="false"/>
//     <meta-data android:name="com.oculus.handtracking.frequency" android:value="HIGH"/>
//   (HIGH = hand tracking at the higher rate, which makes pointing steadier.)
//
//   It runs after Unity writes the Gradle project and adds only the entries
//   that are missing, so it is harmless if a package already adds them.
//   Check the result with:  aapt dump xmltree Build/questscreens.apk AndroidManifest.xml
//
// Project: Quest Screens
// @author Claude (Anthropic), made with Claude Code for the Quest Screens project
// @date Last edited 2026-11-27
// -----------------------------------------------------------------------------

using System.IO;
using System.Xml;
using UnityEditor.Android;
using UnityEngine;

/// <summary>
/// Gradle post-processor that adds the hand tracking entries to the
/// unityLibrary AndroidManifest.xml (merged into the final APK manifest).
/// </summary>
public class HandTrackingManifest : IPostGenerateGradleAndroidProject
{
    /// <summary>The Android XML namespace URI.</summary>
    private const string AndroidNs = "http://schemas.android.com/apk/res/android";

    /// <summary>Runs late, after other packages edited the manifest.</summary>
    public int callbackOrder => 1000;

    /// <summary>
    /// Called by Unity with the unityLibrary folder of the generated Gradle project.
    /// </summary>
    /// <param name="path">Path to the unityLibrary module.</param>
    public void OnPostGenerateGradleAndroidProject(string path)
    {
        string manifestPath = Path.Combine(path, "src", "main", "AndroidManifest.xml");
        if (!File.Exists(manifestPath))
        {
            Debug.LogWarning("[HandTrackingManifest] No manifest at " + manifestPath);
            return;
        }

        var doc = new XmlDocument();
        doc.Load(manifestPath);
        XmlElement manifest = doc.DocumentElement;
        XmlElement application = manifest["application"];

        AddIfMissing(doc, manifest, "uses-permission", "com.oculus.permission.HAND_TRACKING", null);
        // Spatial anchors (WorkspaceStore.cs saves the workspace layout with one).
        AddIfMissing(doc, manifest, "uses-permission", "com.oculus.permission.USE_ANCHOR_API", null);
        AddIfMissing(doc, manifest, "uses-feature", "oculus.software.handtracking", ("required", "false"));
        // Tracked physical keyboard (KeyboardTrackingFeature.cs); optional, as for hand tracking.
        AddIfMissing(doc, manifest, "uses-feature", "oculus.software.trackedkeyboard", ("required", "false"));
        if (application != null)
            AddIfMissing(doc, application, "meta-data", "com.oculus.handtracking.frequency", ("value", "HIGH"));

        doc.Save(manifestPath);
        Debug.Log("[HandTrackingManifest] Hand tracking entries present in " + manifestPath);
    }

    /// <summary>
    /// Adds &lt;tag android:name="name" .../&gt; under parent unless one with that name exists.
    /// </summary>
    /// <param name="doc">The manifest document.</param>
    /// <param name="parent">Element to add to (manifest or application).</param>
    /// <param name="tag">Element name, e.g. uses-permission.</param>
    /// <param name="name">Value of android:name.</param>
    /// <param name="extra">One more android: attribute (name, value), or null.</param>
    private static void AddIfMissing(XmlDocument doc, XmlElement parent, string tag, string name, (string, string)? extra)
    {
        foreach (XmlNode node in parent.ChildNodes)
        {
            if (node is XmlElement element && element.Name == tag
                && element.GetAttribute("name", AndroidNs) == name)
                return;
        }
        XmlElement added = doc.CreateElement(tag);
        added.SetAttribute("name", AndroidNs, name);
        if (extra.HasValue)
            added.SetAttribute(extra.Value.Item1, AndroidNs, extra.Value.Item2);
        parent.AppendChild(added);
    }
}
