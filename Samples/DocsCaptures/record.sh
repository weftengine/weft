#!/usr/bin/env bash
# Records one scene of game/packages/captures/scenes as an animated GIF with the runtime's --record and ffmpeg.
#   ./record.sh <scene> <out.gif> <start seconds> <length seconds> [WxH] [fps]
# The game runs at 60 frames a second whatever the machine does; frames before <start> let the scene settle, so that the loop starts in a steady state.
# Set WEFT_RUNTIME to the runtime to run (default: the one `dotnet build Source/Weft.Runtime -c Release` makes) and WEFT_GPU to a GPU name (default: the first).
set -euo pipefail
scene=$1 out=$2 start=$3 length=$4 size=${5:-720x450} fps=${6:-15}
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
runtime=${WEFT_RUNTIME:-$root/Bin/Weft.Runtime/Release/net10.0/Weft.Runtime}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

mkdir -p "$work/user"
printf '<settings version="1"><value key="captures.scene">%s</value></settings>' "$scene" > "$work/user/settings.xml"
every=$((60 / fps))
frames=$(awk -v s="$start" -v l="$length" 'BEGIN { printf "%d", (s + l) * 60 }')
first=$(awk -v s="$start" -v f="$fps" 'BEGIN { printf "%d", s * f }')
"$runtime" --game "$here/game" --user "$work/user" --headless --size "$size" --frames "$frames" --record "$work/frames" --record-every "$every" ${WEFT_GPU:+--gpu "$WEFT_GPU"}

# Two passes: a palette made for these frames, then the frames dithered with it.
filters="select='gte(n\,$first)',setpts=N/($fps*TB)"
ffmpeg -loglevel error -y -framerate "$fps" -i "$work/frames/frame-%06d.png" -vf "$filters,palettegen=stats_mode=diff" "$work/palette.png"
ffmpeg -loglevel error -y -framerate "$fps" -i "$work/frames/frame-%06d.png" -i "$work/palette.png" \
  -lavfi "$filters [x]; [x][1:v] paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle" -loop 0 "$out"
ls -l "$out"
