#!/bin/bash
# Build the fnOS .fpk for PhoneBox from THIS tree: publish the Linux agent from source, add the small password proxy.
#
#   ./build.sh                          # both architectures (x86, arm)
#   PHONEBOX_VERSION=0.11.1 ./build.sh  # override the package version (default: agent/PhoneBox.Agent/*.csproj)
#   ./build.sh --sign                   # signed build (needs `fnpack cert import` first)
#
# Unsigned packages install fine from 应用中心 › 手动安装; they just cannot be submitted to the store.
# Unlike the upstream-repackage flavour, nothing comes from GitHub here: the agent is published from the working
# tree, so uncommitted local changes are in the package.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
proj="$repo/agent/PhoneBox.Agent"
version="${PHONEBOX_VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$proj/PhoneBox.Agent.csproj" | head -n1)}"
[ -n "$version" ] || { echo "Could not read the version from PhoneBox.Agent.csproj" >&2; exit 1; }
sign=0
want_x86=0
want_arm=0
for a in "$@"; do
  case "$a" in
    --sign) sign=1 ;;
    x86) want_x86=1 ;;
    arm) want_arm=1 ;;
    *) echo "usage: $0 [x86] [arm] [--sign]" >&2; exit 1 ;;
  esac
done
if [ "$want_x86$want_arm" = 00 ]; then want_x86=1; want_arm=1; fi

tools="$here/.tools"
work="$here/.build"
dist="$here/dist"
mkdir -p "$tools" "$work" "$dist"

# ---- fnpack ---------------------------------------------------------------------------------------------------
case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) fpk_name=fnpack-1.3.4-darwin-arm64 ;;
  Darwin-x86_64) fpk_name=fnpack-1.3.4-darwin-amd64 ;;
  Linux-x86_64) fpk_name=fnpack-1.3.4-linux-amd64 ;;
  Linux-aarch64 | Linux-arm64) fpk_name=fnpack-1.3.4-linux-arm ;;
  *)
    echo "unsupported build host: $(uname -s) $(uname -m)" >&2
    exit 1
    ;;
esac
fnpack="${FNPACK:-$tools/fnpack}"
if [ ! -x "$fnpack" ]; then
  echo "==> downloading $fpk_name"
  curl -fsSL -o "$fnpack" "https://static2.fnnas.com/fnpack/$fpk_name"
  chmod +x "$fnpack"
fi
command -v dotnet >/dev/null || { echo "The .NET SDK is missing: https://dotnet.microsoft.com/download" >&2; exit 1; }
command -v go >/dev/null || { echo "go is required to build the proxy" >&2; exit 1; }

# ---- one package per architecture (the bundled .NET runtime is arch specific, so platform=all is not allowed) --
assemble() {
  local platform="$1" rid="$2" goarch="$3"
  local d="$work/$platform" pub="$work/publish-$platform"
  rm -rf "$d" "$pub"
  mkdir -p "$d" "$pub"
  cp -R "$here/src/." "$d/"

  python3 - "$d" "$platform" "$version" "$proj/phonebox.ico" <<'PY'
import sys
from PIL import Image

d, platform, version, ico = sys.argv[1:5]
with open(f"{d}/manifest", encoding="utf-8") as f:
    text = f.read().replace("@PLATFORM@", platform).replace("@VERSION@", version)
with open(f"{d}/manifest", "w", encoding="utf-8") as f:
    f.write(text)

im = Image.open(ico)
for size, name in ((64, "ICON.PNG"), (256, "ICON_256.PNG")):
    im.ico.getimage((size, size)).convert("RGBA").save(f"{d}/{name}", format="PNG")
im.ico.getimage((64, 64)).convert("RGBA").save(f"{d}/app/ui/images/icon_64.png", format="PNG")
im.ico.getimage((256, 256)).convert("RGBA").save(f"{d}/app/ui/images/icon_256.png", format="PNG")
PY

  echo "==> publishing the agent for linux/$goarch ($rid)"
  # Same switches as .github/workflows/release.yml and scripts/build.sh: self-contained, single file, loose natives.
  dotnet publish "$proj" -c Release -f net10.0 -r "$rid" --self-contained true -p:PublishSingleFile=true \
    -o "$pub" --nologo -v q --disable-build-servers
  cp -R "$pub/." "$d/app/"
  rm -f "$d/app/PhoneBoxAgent.pdb"
  # Building on a Mac pulls the macOS pasteboard helper into any publish (csproj keys off the host OS); a Linux
  # package has no use for it and the official linux zips do not ship one either.
  rm -f "$d/app"/*.dylib
  chmod +x "$d/app/PhoneBoxAgent" "$d"/cmd/*

  echo "==> building proxy for linux/$goarch"
  ( cd "$here/proxy" && CGO_ENABLED=0 GOOS=linux GOARCH="$goarch" \
      go build -trimpath -ldflags "-s -w" -o "$d/app/phonebox-proxy" . )
  chmod +x "$d/app/phonebox-proxy"

  echo "==> fnpack build ($platform)"
  rm -f "$d"/*.fpk
  # fnpack writes <appname>.fpk into the working directory, so run it inside the package tree.
  if [ "$sign" = 1 ]; then
    ( cd "$d" && "$fnpack" build )
  else
    ( cd "$d" && "$fnpack" build --nosign )
  fi
  local produced="$d/phonebox.fpk" target
  [ -f "$produced" ] || { echo "fnpack did not produce $produced" >&2; exit 1; }
  target="$dist/phonebox-$version-fnos-$platform.fpk"
  cp -f "$produced" "$target"
  echo "    -> dist/$(basename "$target")"
}

if [ "$want_x86" = 1 ]; then assemble x86 linux-x64 amd64; fi
if [ "$want_arm" = 1 ]; then assemble arm linux-arm64 arm64; fi

echo
echo "==> done"
( cd "$dist" && ls -lh ./*.fpk && shasum -a 256 ./*.fpk )
