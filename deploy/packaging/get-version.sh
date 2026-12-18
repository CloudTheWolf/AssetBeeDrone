#!/usr/bin/env sh
# Prints a SemVer-compatible version for packaging.
# Priority: VERSION env, git tag (v*), Jenkins BUILD_NUMBER+13 → 1.0.N,
# GITHUB_RUN_NUMBER → 1.0.N, git commit count, fallback 1.0.0
set -eu

if [ -n "${VERSION:-}" ]; then
  printf '%s\n' "$VERSION"
  exit 0
fi

# GitHub Actions tag builds (refs/tags/v1.2.3)
ref="${GITHUB_REF:-}"
if [ -n "$ref" ] && [ "${ref#refs/tags/v}" != "$ref" ]; then
  printf '%s\n' "${ref#refs/tags/v}"
  exit 0
fi

# Jenkins: package version patch = BUILD_NUMBER + 13 (lab numbering offset).
if [ -n "${BUILD_NUMBER:-}" ] && [ "${BUILD_NUMBER}" -eq "${BUILD_NUMBER}" ] 2>/dev/null; then
  printf '1.0.%s\n' "$((BUILD_NUMBER + 13))"
  exit 0
fi

if [ -n "${GITHUB_RUN_NUMBER:-}" ] && [ "${GITHUB_RUN_NUMBER}" -eq "${GITHUB_RUN_NUMBER}" ] 2>/dev/null; then
  printf '1.0.%s\n' "${GITHUB_RUN_NUMBER}"
  exit 0
fi

script_dir="$(CDPATH= cd -- "$(dirname "$0")" && pwd)"
repo_root="$(CDPATH= cd -- "$script_dir/../.." && pwd)"

if command -v git >/dev/null 2>&1 && git -C "$repo_root" rev-parse --git-dir >/dev/null 2>&1; then
  # Prefer an exact tag on HEAD when present.
  tag="$(git -C "$repo_root" describe --tags --exact-match 2>/dev/null || true)"
  case "$tag" in
    v*)
      printf '%s\n' "${tag#v}"
      exit 0
      ;;
  esac

  count="$(git -C "$repo_root" rev-list --count HEAD 2>/dev/null || true)"
  if [ -n "$count" ] && [ "$count" -gt 0 ]; then
    printf '1.0.%s\n' "$count"
    exit 0
  fi
fi

printf '1.0.0\n'
