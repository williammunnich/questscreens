#!/bin/bash
# @file quest-session.sh
# Development session recorder for the headset app: one folder per session with
#   actions.log  one line per user action / app decision (QSLog.cs, logcat tag "QSLog"),
#                each with the headset's date and time, e.g.
#                "11-27 16:02:11.345 I/QSLog(1234): menu button pressed: cal_keyboard"
#   shots/       a screenshot about once a second while the headset is worn
#                (tools/quest-screenshots.sh), file names start with the Mac's time
#   README.txt   when the session started and how to read it
# Line up an action with what was on screen by its time: the screenshot whose name starts
# with the same HHMMSS (Mac and headset clocks are both network-synced).
#
# @project Quest Screens
# @usage tools/quest-session.sh [seconds between screenshots]   record until Ctrl-C
#        Default: no screenshots (0). The Quest shows a capture notice for every screenshot,
#        which the user found annoying (2026-11-27); pass e.g. 15 to take one every 15 s.
# @author Claude (Anthropic), made with Claude Code for the Quest Screens project
# @date Last edited 2026-11-27
set -uo pipefail
cd "$(dirname "$0")/.."

if [ -z "${ANDROID_SERIAL:-}" ]; then
  ANDROID_SERIAL=$(adb devices -l | awk '/model:Quest/ {print $1; exit}')
  export ANDROID_SERIAL
fi
if [ -z "$ANDROID_SERIAL" ]; then
  echo "No Quest found over USB." >&2
  exit 1
fi

DIR="tmp/sessions/$(date +%Y%m%d-%H%M%S)"
mkdir -p "$DIR/shots"
cat > "$DIR/README.txt" <<EOF
Quest Screens development session, started $(date '+%Y-%m-%d %H:%M:%S') (Mac time).
actions.log: headset actions (QSLog), headset time "MM-DD HH:MM:SS.mmm".
shots/: screenshots while worn, named quest-YYYYMMDD-HHMMSS-... (Mac time).
EOF

# Actions: only the QSLog tag, with date and time. In a loop, because every Unity build
# restarts adb ("Killing ADB server"), which ends logcat; each restart continues from the
# moment it stopped, so no line is lost or repeated.
(
  since=$(date '+%m-%d %H:%M:%S.000')
  while true; do
    adb wait-for-device 2>/dev/null
    adb logcat -v time -T "$since" -s QSLog:I >> "$DIR/actions.log" 2>/dev/null
    since=$(date '+%m-%d %H:%M:%S.000')
    sleep 2
  done
) &
LOGCAT=$!
# Stop the logcat reader when this script ends.
trap 'kill $LOGCAT 2>/dev/null; pkill -P $LOGCAT 2>/dev/null' EXIT

SHOT_INTERVAL="${1:-0}"
echo "Recording session in $DIR (Ctrl-C to stop)."
if [ "$SHOT_INTERVAL" -gt 0 ]; then
  tools/quest-screenshots.sh "$DIR/shots" "$SHOT_INTERVAL"
else
  # Actions only: wait here until Ctrl-C (the trap stops the logcat reader).
  wait $LOGCAT
fi
