# Quest Screens

Your Mac's screens floating in a Meta Quest 2, over a USB-C cable: the main display plus up to
eight extra desktops, used with your hands (point and pinch to click, touch to tap), your real
keyboard and trackpad, and dictation. A 3D model of an Apple Magic Keyboard, Magic Trackpad and
desk lines up with the real ones, so you can see where your hands are while typing.

**Made with [Claude Code](https://claude.com/claude-code)** (Anthropic's Claude): the code,
comments and documentation were written by Claude, prompted and tested by a person wearing the
headset. Every source file says so in its header. MIT licensed (see `LICENSE`).

Status: a working personal project, not a product. It runs on a Mac with Apple silicon (macOS 14+)
and a Quest 2. Some features listed below are built but less tested; see "Status".

## What it does

- **Screens:** the Mac's main display and up to 8 extra desktops (virtual displays) as floating
  screens. Drag windows between desktops and move the mouse across them like real monitors; the
  Mac arranges its displays the way the screens are placed in the headset (a screen above = move
  the mouse up).
- **Hands:** a laser from each hand is the mouse; pinch to click and drag; touch a screen to
  tap; ghost hands that stay visible (see-through) when behind things and snap to a typing pose
  near the keyboard. Optional open-hand swipes = three-finger swipes; palm flipped up and down
  four times = Return.
- **Keyboard and trackpad:** a 3D Magic Keyboard (keys light up when pressed on the real one),
  Magic Trackpad and desk, calibrated to the real ones by touching them; locks per part.
- **Dictation:** hold a left fist and speak; the Mac types what you say.
- **Layout:** move, turn (turn, tilt, roll) and resize everything with an edit-mode gizmo; any
  rectangle for extra desktops (the Mac changes that desktop's resolution to match); layout saved
  against a spatial anchor and restored after a recenter; "good layout" save and reset.
- **Lake view:** instead of your room (passthrough), sit in a simple bright room with a window
  onto a lake (a 360° photo). An optional custom 3D model can be used instead (see `LakeView.cs`).
- **Recording:** "Record video" in the headset menu saves what you see to `~/Downloads`.

## How the pieces fit

```
 Mac (Quest Screens.app)                       USB-C, adb reverse          Quest 2 (com.example.questscreens)
 main display ─ ScreenCaptureKit ─ H.264 ─ :9944 ─────────────────────────▶ "Mac Screen"
 extra desktops 1..8 (virtual displays) ─ :9949..9956 ────────────────────▶ "Mac Screen 2..9"
 InputServer (mouse, keys, commands) ◀──── :9946 ◀────────────────────────── hands, menu, gestures
                                     ────▶ :9946 key presses, clicks ──────▶ keyboard model, menu
 DictationServer (Speech) ◀─────────────── :9948 ◀─ microphone audio ─────── left fist
 HeadsetRecorder ── adb screenrecord ─▶ ~/Downloads
```

| Port | Direction | What |
|---|---|---|
| 9944 | Mac → headset | main screen video (QS1: JSON header, then length-prefixed H.264) |
| 9946 | both | hand input and commands (QSI1, JSON lines) |
| 9948 | headset → Mac | dictation audio (QSA1) |
| 9949–9956 | Mac → headset | extra desktops 1–8 |

Every port is mapped over USB with `adb reverse tcp:N tcp:N`; the headset always connects to
`127.0.0.1`. Protocols are documented at the top of `Sources/AppLogic.swift` and
`Sources/InputLogic.swift`.

Design choices, briefly: screens are OpenXR composition layers fed directly by Android's
MediaCodec (sharp text, no copy through the renderer); H.264 Baseline with no frame delay and a
steady 60 fps (low latency); the laser is the mouse (the pointer follows it); extra desktops use
macOS's **private** `CGVirtualDisplay` API (declared in `Sources/CGVirtualDisplay.h`), which may
change with any macOS update.

## Requirements

- Mac with Apple silicon, macOS 14 or later, Xcode command-line tools (`swiftc`), `adb`
  (Android platform tools), optional `ffmpeg` (crops recordings to one eye).
- Meta Quest 2 in developer mode, connected by USB, USB debugging allowed.
- Unity 6000.6.10f1 with Android build support (for the headset app).

## Build and run

Mac app (`Sources/`, built with `swiftc`, no Xcode project):

```sh
./build.sh test        # logic tests
./build.sh             # builds "Quest Screens.app"
./build.sh run
```

Grant it Screen Recording, Accessibility, Input Monitoring and Speech Recognition in System
Settings › Privacy & Security. macOS ties these to the app's signature; an ad-hoc signature
changes with every build, so set `SIGN_IDENTITY` to your own code-signing certificate (name or
SHA-1 from `security find-identity -v -p codesigning`) to keep them across rebuilds.

Headset app (`unity/`, generated from code; no clicking in the editor):

```sh
cd unity
./build-quest.sh install   # set up XR, generate the scene, build the APK, install and start it
adb logcat -s QSLog        # what the user did and what the app decided
```

The package id is `com.example.questscreens`; to change it, search the repo for it (build
scripts, `BuildQuest.cs`, `HeadsetLauncher.swift`, the Java plugin's package line and
`ScreenStreamer.cs`).

## Using it

1. Start the Mac app (menu bar icon). It starts streaming after two seconds.
2. Menu bar › "Open app in headset" (maps the ports, grants hand tracking and microphone, starts
   the headset app).
3. In the headset: open the menu with a left palm-up pinch. Calibrate the keyboard (press Esc,
   then →), the trackpad (click its four corners) and the desk (touch its four corners).
4. Point at a screen and pinch to click. Hold a left fist to dictate. "Add screen" for more
   desktops; the red square under a screen closes it.

## Files

Mac (`Sources/`): `main.swift` (window, menu bar, extra desktops), `AppLogic.swift` (stream
protocol), `CaptureEngine.swift` (capture + encoder), `StreamServer.swift`, `InputLogic.swift` +
`InputServer.swift` (hand input → mouse/keys), `KeyWatcher.swift`, `DictationServer.swift`,
`VirtualDisplay.swift`, `DisplayArrangement.swift`, `HeadsetRecorder.swift`,
`HeadsetLauncher.swift`, `StreamLog.swift` (`~/Library/Logs/QuestScreens/stream.log`).

Headset (`unity/Assets/`): `Scripts/ScreenStreamer.cs` + `Plugins/Android/ScreenStreamClient.java`
(one screen), `HandInput.cs`, `HandPointer.cs`, `LaserPointer.cs`, `HandTouch.cs`, `HandModel.cs`,
`HandGestures.cs`, `KeyboardProp.cs`, `Calibration.cs`, `ScreenMover.cs`, `TransformGizmo.cs`,
`MenuPanel.cs`, `WorkspaceStore.cs`, `LakeView.cs`, `Dictation.cs`, `KeyboardTrackingFeature.cs`,
`QSLog.cs`; `Editor/` builds the project, scene and APK; `Shaders/` ghost hands and screen windows.

Tools (`tools/`): label and key-legend texture generators, a development session logger.

## Status

Working: streaming, passthrough, clicking with the laser, dictation, saving the layout, extra
desktops, closing and adding screens, swipes.

Built, less tested: palm-flip Return, recording, lake view, reshaping desktops, display
arrangement, tilt/roll.

Not possible on a Quest 2: tracking the real keyboard. Meta's `XR_FB_keyboard_tracking` is not
offered by the Quest 2 runtime (v210); the code (`KeyboardTrackingFeature.cs`) is kept in case
it is. The keyboard and trackpad are placed by calibration instead.

## Credits

- Lake photo: "Cayley Lookout" by Poly Haven, CC0 (https://polyhaven.com/a/cayley_lookout).
- Written with Claude Code by Anthropic.
