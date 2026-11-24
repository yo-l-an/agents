#!/bin/bash
# Links every skill in this repo's .agents/skills into Claude Code's skills folder, so edits
# here are live everywhere. Safe to re-run: links already in place are kept.
#   bash <repo>/bin/install-skills.sh [--force] [--target <folder>]
# Links are symbolic links with absolute paths, so the repo can stay anywhere on disk.
# Without --force, a skill folder or link that already exists under another source is reported and left alone.
# With --force, it is moved to <target>/.trash (a folder) or replaced (a link), then linked here.
set -euo pipefail

target="$HOME/.claude/skills"
force=false
while [ $# -gt 0 ]; do
    case "$1" in
        --force) force=true ;;
        --target) target="${2:?--target needs a folder}"; shift ;;
        *) echo "Unknown option: $1" >&2; echo "Usage: $0 [--force] [--target <folder>]" >&2; exit 2 ;;
    esac
    shift
done

source_dir="$(cd "$(dirname "$0")/.." && pwd)/.agents/skills"
mkdir -p "$target"
stamp="$(date +%Y%m%d-%H%M%S)"
linked=0; kept=0; skipped=0

for skill_dir in "$source_dir"/*/; do
    skill_dir="${skill_dir%/}"
    [ -f "$skill_dir/SKILL.md" ] || continue
    name="$(basename "$skill_dir")"
    link="$target/$name"
    if [ -L "$link" ] || [ -e "$link" ]; then
        if [ -L "$link" ]; then
            current="$(readlink "$link")"
            if [ "$current" = "$skill_dir" ]; then kept=$((kept + 1)); continue; fi
            what="a link to $current"
        else
            what="a folder"
        fi
        if [ "$force" != true ]; then
            echo "warning: $name: $link is $what. Re-run with --force to replace it." >&2
            skipped=$((skipped + 1)); continue
        fi
        if [ -L "$link" ]; then
            rm "$link"  # removes the link only, never what it points to
        else
            mkdir -p "$target/.trash"
            mv "$link" "$target/.trash/$name-$stamp"
            echo "$name: old folder moved to $target/.trash"
        fi
    fi
    ln -s "$skill_dir" "$link"
    echo "linked $name"
    linked=$((linked + 1))
done

printf '\n%s linked, %s already linked, %s skipped. Target: %s\n' "$linked" "$kept" "$skipped" "$target"
