#!/bin/bash
# @file quest-screenshots.sh
# Development helper: takes a screenshot of what the Quest shows, about once a second, and
# copies it over the USB cable to this Mac, so the headset view can be looked at (by a person
# or by Claude/OpenCode) without wearing the headset.
#
# How: Android's normal `screencap` returns an empty picture for VR apps, so this uses the
# Quest's own screenshot service (the one behind its camera button):
#   adb shell am startservice -n com.oculus.metacam/.capture.CaptureService -a TAKE_SCREENSHOT
# which writes a 1440 x 1440 JPEG of one eye to /sdcard/Oculus/Screenshots. Each new file is
# pulled to the output folder and deleted on the headset so its storage does not fill up.
# Screenshots that were already on the headset when the script started are never touched
# (the first version moved an old one off the headset; fixed the same day).
# Only while the headset is being worn: the Quest reports "mWakefulness=Awake" in
# `dumpsys power` when worn and "Asleep" soon after it is taken off; otherwise the
# screenshots are just black (the user's request, 2026-11-27).
# (Verified 2026-11-27 on a Quest 2.) Passthrough (the room) may show as black: Meta keeps
# camera images out of screenshots.
#
# @project Quest Screens
# @usage tools/quest-screenshots.sh [output folder] [seconds between shots]
#        defaults: tmp/shots and 1. Stop with Ctrl-C.
# @author Claude (Anthropic), made with Claude Code for the Quest Screens project
# @date Last edited 2026-11-27
set -uo pipefail
cd "$(dirname "$0")/.."

OUT="${1:-tmp/shots}"
INTERVAL="${2:-1}"
REMOTE="/sdcard/Oculus/Screenshots"
mkdir -p "$OUT"

# Pick the Quest when a phone is plugged in too.
if [ -z "${ANDROID_SERIAL:-}" ]; then
  ANDROID_SERIAL=$(adb devices -l | awk '/model:Quest/ {print $1; exit}')
  export ANDROID_SERIAL
fi
if [ -z "$ANDROID_SERIAL" ]; then
  echo "No Quest found over USB." >&2
  exit 1
fi
# Remember what is already there; those files belong to the user and are left alone.
EXISTING=$(adb shell ls "$REMOTE" 2>/dev/null | tr -d '\r')
echo "Saving Quest screenshots to $OUT every ${INTERVAL}s (Ctrl-C to stop)."

paused=0
while true; do
  if ! adb shell dumpsys power 2>/dev/null | grep -q "mWakefulness=Awake"; then
    if [ $paused -eq 0 ]; then echo "$(date +%H:%M:%S) headset not worn: paused"; paused=1; fi
    sleep 2
    continue
  fi
  if [ $paused -eq 1 ]; then echo "$(date +%H:%M:%S) headset worn: capturing"; paused=0; fi
  adb shell am startservice -n com.oculus.metacam/.capture.CaptureService -a TAKE_SCREENSHOT >/dev/null 2>&1
  sleep "$INTERVAL"
  # Pull and remove every screenshot the service has written so far (usually one).
  for file in $(adb shell ls "$REMOTE" 2>/dev/null | tr -d '\r' | grep -E '\.jpg$'); do
    if printf '%s\n' "$EXISTING" | grep -qxF "$file"; then continue; fi
    stamp=$(date +%Y%m%d-%H%M%S)
    if adb pull "$REMOTE/$file" "$OUT/quest-$stamp-$file" >/dev/null 2>&1; then
      adb shell rm "$REMOTE/$file" >/dev/null 2>&1
    fi
  done
done
