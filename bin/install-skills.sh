#!/bin/bash
set -euo pipefail

targets=("$HOME/.agents/skills" "$HOME/.claude/skills")
force=false
while [ $# -gt 0 ]; do
    case "$1" in
        --force) force=true ;;
        --target) targets=("${2:?--target needs a folder}"); shift ;;
        *) echo "Unknown option: $1" >&2; echo "Usage: $0 [--force] [--target <folder>]" >&2; exit 2 ;;
    esac
    shift
done

source_dir="$(cd "$(dirname "$0")/.." && pwd)/.agents/skills"
[ -d "$source_dir" ] || { echo "Missing skills directory: $source_dir" >&2; exit 1; }
stamp="$(date +%Y%m%d-%H%M%S)"

for target in "${targets[@]}"; do
    mkdir -p "$target"
    linked=0; kept=0; skipped=0; removed=0

    # readlink preserves the destination of a dangling link.
    for link in "$target"/*; do
        [ -L "$link" ] || continue
        name="${link##*/}"
        [ "$(readlink "$link")" = "$source_dir/$name" ] || continue
        [ ! -f "$source_dir/$name/SKILL.md" ] || continue
        rm "$link"
        echo "removed $name"
        removed=$((removed + 1))
    done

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
        # Git Bash otherwise copies directories when asked to create a symlink.
        MSYS=winsymlinks:nativestrict ln -s "$skill_dir" "$link"
        if [ ! -L "$link" ]; then
            echo "Failed to create a symbolic link at $link" >&2
            exit 1
        fi
        echo "linked $name"
        linked=$((linked + 1))
    done

    printf '\n%s linked, %s already linked, %s skipped, %s removed. Target: %s\n' "$linked" "$kept" "$skipped" "$removed" "$target"
done
