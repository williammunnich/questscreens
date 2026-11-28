#!/bin/bash
# @file make-voice-prompts.sh
# Makes the spoken calibration instructions for the headset app: for every prompt in
# unity/Assets/Resources/Prompts.json it speaks the "voice" sentence with macOS's built-in
# `say`, converts it with `afconvert` to a small 22 kHz WAV, and writes it to
# unity/Assets/Resources/Voice/<id>.wav. Calibration.cs plays the file when that prompt
# appears. Run from anywhere after changing Prompts.json; the build does not run it.
#
# @project Quest Screens
# @usage tools/make-voice-prompts.sh [voice name]   (default: the system voice; list: say -v '?')
# @author Claude (Anthropic), made with Claude Code for the Quest Screens project
# @date Last edited 2026-11-27
set -euo pipefail
cd "$(dirname "$0")/.."
OUT="unity/Assets/Resources/Voice"
mkdir -p "$OUT"
VOICE_ARGS=()
[ -n "${1:-}" ] && VOICE_ARGS=(-v "$1")
TMP=$(mktemp -d)
python3 -c '
import json,sys
for item in json.load(open("unity/Assets/Resources/Prompts.json"))["items"]:
    print(item["id"] + "\t" + item.get("voice", item["label"]))
' | while IFS=$'\t' read -r id text; do
  # </dev/null: otherwise say/afconvert read the loop's input and the loop stalls.
  say ${VOICE_ARGS[@]+"${VOICE_ARGS[@]}"} -o "$TMP/$id.aiff" "$text" </dev/null
  afconvert -f WAVE -d LEI16@22050 -c 1 "$TMP/$id.aiff" "$OUT/$id.wav" </dev/null
  echo "wrote $OUT/$id.wav"
done
rm -rf "$TMP"
