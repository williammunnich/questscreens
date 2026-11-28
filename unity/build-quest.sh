#!/bin/bash
# @file build-quest.sh
# Builds the Quest Screens headset app from the terminal and, if asked, installs it on the
# Quest over USB. Runs the three Editor scripts in Assets/Editor in batch mode (no Editor
# window), each with its own log in ../tmp/.
# @project Quest Screens
# @usage ./build-quest.sh            setup + scene + build  (writes Build/questscreens.apk)
#        ./build-quest.sh install    the same, then install, set up adb reverse, and start the app
#        ./build-quest.sh deploy     install the APK that is already built (no Unity run)
#        ./build-quest.sh logs       show the headset app's log (Ctrl-C to stop)
# @exit 0 ok; 1 when a Unity step or the install failed (the step's log is printed)
# @author Claude (Anthropic), made with Claude Code for the Quest Screens project
# @date Last edited 2026-11-27
set -euo pipefail
cd "$(dirname "$0")"

# The editor version the project was made with. Installed with the Unity CLI:
#   ~/.unity/bin/unity install 6000.6.10f1 --module android
UNITY="/Applications/Unity/Hub/Editor/6000.6.10f1/Unity.app/Contents/MacOS/Unity"
PACKAGE="com.example.questscreens"
LOGS="../tmp"
mkdir -p "$LOGS"

# adb from PATH (Homebrew). Unity's own copy is the same version (37.0.1) and uses the same
# key in ~/.android, so either works. Every Unity build ends with "Killing ADB server"
# (see ../tmp/build.log); after that restart the headset asks "Allow USB debugging?" again
# unless "Always allow from this computer" was ticked. install() waits for that.
ADB="adb"

#
# Runs one Editor method in batch mode and stops the script if it fails.
# @param $1 method, e.g. QuestProjectSetup.SetupAndroidXR
# @param $2 short name for the log file
# @return 0, or exits 1 after printing the log's errors
#
run_unity() {
  local method="$1" name="$2"
  echo "== $method"
  if ! "$UNITY" -batchmode -quit -projectPath . -executeMethod "$method" -logFile "$LOGS/$name.log"; then
    echo "FAILED: $method. Errors from $LOGS/$name.log:" >&2
    grep -E "error CS|Exception|Error|FAILED|\[(QuestProjectSetup|MakeTestScene|BuildQuest)\]" "$LOGS/$name.log" | sort -u | head -40 >&2
    exit 1
  fi
  grep -E "\[(QuestProjectSetup|MakeTestScene|BuildQuest)\]" "$LOGS/$name.log" | grep -v "^\s*$" | sort -u | tail -8
}

#
# Builds the APK: project setup, scene, Android build.
#
build() {
  run_unity QuestProjectSetup.SetupAndroidXR setup
  run_unity MakeTestScene.CreateMainScene scene
  run_unity BuildQuest.BuildFromCommandLine build
  ls -lh Build/questscreens.apk
}

#
# Waits up to 3 minutes until the headset is connected and has allowed USB debugging.
# @return 0 when ready; exits 1 on timeout
#
wait_for_headset() {
  local state told=0
  for _ in $(seq 1 90); do
    # With a phone also plugged in, adb needs to be told which device; pick the Quest.
    if [ -z "${ANDROID_SERIAL:-}" ]; then
      ANDROID_SERIAL=$("$ADB" devices -l 2>/dev/null | awk '/model:Quest/ {print $1; exit}')
      [ -n "$ANDROID_SERIAL" ] && export ANDROID_SERIAL
    fi
    state=$("$ADB" get-state 2>&1 || true)
    if [ "$state" = "device" ]; then return 0; fi
    if [ $told -eq 0 ]; then
      echo "Waiting for the headset ($state). Put it on and accept \"Allow USB debugging\" (tick \"Always allow\")."
      told=1
    fi
    sleep 2
  done
  echo "The headset did not become ready in 3 minutes." >&2
  exit 1
}

#
# Installs the APK, maps ports 9944-9947 back to the Mac over USB, and restarts the app.
#
install() {
  wait_for_headset
  "$ADB" install -r Build/questscreens.apk
  # Hand tracking: the headset gates hand data behind the app-op INTERNAL_ACCESS_HAND_TRACKING.
  # For a sideloaded app it stays "default", which falls back to a system-only permission, so
  # the app gets no hand data ("HAND_TRACKER ... does not have access (app ops or VR focus)"
  # in logcat). Allowing the app-op fixed it (2026-11-27). Done on every install in case it resets.
  "$ADB" shell cmd appops set "$PACKAGE" INTERNAL_ACCESS_HAND_TRACKING allow
  # Dictation (Dictation.cs) records the microphone; grant it so no prompt is needed.
  "$ADB" shell pm grant "$PACKAGE" android.permission.RECORD_AUDIO || true
  # 9944 screen video, 9945 Desk View keyboard camera, 9946 hand control (headset -> Mac),
  # 9947 USB camera video (e.g. Insta360 X5 in webcam mode), 9948 dictation audio (headset -> Mac).
  # 9949-9956 extra desktops 1-8 (multi-screen).
  for port in $(seq 9944 9956); do "$ADB" reverse tcp:$port tcp:$port >/dev/null; done
  "$ADB" shell am force-stop "$PACKAGE"
  "$ADB" shell monkey -p "$PACKAGE" -c android.intent.category.LAUNCHER 1 >/dev/null
  echo "Installed and started. Logs: ./build-quest.sh logs"
}

case "${1:-build}" in
  build)   build ;;
  install) build; install ;;
  deploy)  install ;;
  logs)    "$ADB" logcat -s Unity QuestScreens ;;
  *)       echo "usage: $0 [build|install|deploy|logs]" >&2; exit 1 ;;
esac
