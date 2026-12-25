#!/usr/bin/env bash
# Small recycled pool of warm Poly git worktrees, one task per slot.
#
# Why: a fresh worktree pays a cold ~36s solution build (or ~12s targeted test build)
# and ~0.6 GiB of bin/obj; 197 one-off worktrees cost ~72 GiB on home-mini. A fixed pool
# resets a warm slot to origin/master while keeping ignored bin/obj, so the next task
# starts with a ~1s no-change build while still isolating concurrent tasks and exact commits.
#
# Usage:
#   scripts/worktree-pool.sh acquire              # prints the acquired slot path; keeps its lock
#   scripts/worktree-pool.sh release <slot|path>  # releases the lock, keeping the worktree warm
#   scripts/worktree-pool.sh status               # lists slots, lock state and HEAD
#   scripts/worktree-pool.sh prewarm              # creates/updates every slot and builds Poly.slnx
#
# Environment:
#   POLY_WORKTREE_POOL_ROOT   default: $HOME/.t3/worktrees/Poly/warm-pool
#   POLY_WORKTREE_POOL_SLOTS  default: 4
#   POLY_WORKTREE_POOL_BASE   default: origin/master
set -euo pipefail

root=${POLY_WORKTREE_POOL_ROOT:-$HOME/.t3/worktrees/Poly/warm-pool}
slots=${POLY_WORKTREE_POOL_SLOTS:-4}
base=${POLY_WORKTREE_POOL_BASE:-origin/master}

usage() {
  sed -n '8,18p' "$0" | sed 's/^# \{0,1\}//' >&2
  exit 2
}

if ! [[ "$slots" =~ ^[1-9][0-9]*$ ]]; then
  echo "error: POLY_WORKTREE_POOL_SLOTS must be a positive integer: $slots" >&2
  exit 2
fi

slot_path() { printf '%s/slot-%s\n' "$root" "$1"; }
lock_path() { printf '%s/.lock-%s\n' "$root" "$1"; }

ensure_slot() {
  local index=$1 slot lock
  slot=$(slot_path "$index")
  lock=$(lock_path "$index")
  mkdir -p "$root"
  if ! git rev-parse --verify --quiet "$base" >/dev/null; then
    echo "error: base ref '$base' does not exist (fetch or set POLY_WORKTREE_POOL_BASE)" >&2
    return 1
  fi
  if [ -e "$slot/.git" ]; then
    git -C "$slot" checkout --detach --quiet "$base"
    git -C "$slot" reset --hard --quiet "$base"
    # Remove untracked task files but keep ignored bin/obj warm.
    git -C "$slot" clean -fd --quiet
  else
    mkdir -p "$(dirname "$slot")"
    git worktree add --detach "$slot" "$base" >&2
  fi
}

acquire_slot() {
  local i slot lock
  mkdir -p "$root"
  for ((i = 1; i <= slots; i++)); do
    lock=$(lock_path "$i")
    if mkdir "$lock" 2>/dev/null; then
      printf '%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$lock/acquired"
      if ! ensure_slot "$i"; then
        rm -rf "$lock"
        return 1
      fi
      slot_path "$i"
      return 0
    fi
  done
  echo "error: no free pool slot in $root (all $slots busy); release one with: $0 release <slot|path>" >&2
  return 1
}

release_slot() {
  local arg=${1:-}
  if [ -z "$arg" ]; then
    echo "error: release needs a slot path or number" >&2
    return 2
  fi
  local index=""
  if [[ "$arg" =~ ^[1-9][0-9]*$ ]]; then
    index=$arg
  else
    local resolved
    resolved=$(cd "$arg" 2>/dev/null && pwd -P || printf '%s' "$arg")
    case "$resolved" in
      "$root"/slot-*) index=${resolved##*/slot-} ;;
      *)
        local real_root
        real_root=$(cd "$root" 2>/dev/null && pwd -P || printf '%s' "$root")
        case "$resolved" in
          "$real_root"/slot-*) index=${resolved##*/slot-} ;;
        esac
        ;;
    esac
  fi
  if ! [[ "$index" =~ ^[1-9][0-9]*$ ]] || [ "$index" -gt "$slots" ]; then
    echo "error: '$arg' is not a pool slot under $root" >&2
    return 2
  fi
  rm -rf "$(lock_path "$index")"
}

command=${1:-}
case "$command" in
  acquire)
    acquire_slot
    ;;
  release)
    release_slot "${2:-}"
    ;;
  status)
    mkdir -p "$root"
    printf 'root=%s base=%s slots=%s\n' "$root" "$base" "$slots"
    for ((i = 1; i <= slots; i++)); do
      slot=$(slot_path "$i")
      lock=$(lock_path "$i")
      state=free
      [ -d "$lock" ] && state=busy
      if [ -e "$slot/.git" ]; then
        head=$(git -C "$slot" rev-parse --short HEAD 2>/dev/null || printf '?')
      else
        head=missing
      fi
      printf 'slot-%s %s head=%s path=%s\n' "$i" "$state" "$head" "$slot"
    done
    ;;
  prewarm)
    for ((i = 1; i <= slots; i++)); do
      if mkdir "$(lock_path "$i")" 2>/dev/null; then
        printf '%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$(lock_path "$i")/acquired"
        slot=$(slot_path "$i")
        ensure_slot "$i"
        (cd "$slot" && dotnet build Poly.slnx --nologo -p:NuGetAudit=false)
        rm -rf "$(lock_path "$i")"
      else
        echo "slot-$i busy; skipped" >&2
      fi
    done
    ;;
  *)
    usage
    ;;
esac
