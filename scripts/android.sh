#!/bin/sh
# Build the Android panel, install it on a connected device and start it — the one command for trying a panel
# change on the phone:  tools/android.sh [debug|release] [--no-launch]
#
# debug is the default and is signed with the debug key; release falls back to the debug key too when no release
# keystore is configured (see android/app/build.gradle.kts), so either variant installs over the other. The panel
# talks to the agent over USB, so the agent should be running on this computer before you judge what you see.
set -eu

variant=debug
launch=1
for arg in "$@"; do
    case "$arg" in
        debug|release) variant="$arg" ;;
        --no-launch) launch=0 ;;
        *) echo "usage: $0 [debug|release] [--no-launch]" >&2; exit 2 ;;
    esac
done

cd "$(dirname "$0")/../android"

# adb: PATH first, then the usual SDK homes, then what local.properties points at.
adb=""
for candidate in "$(command -v adb 2>/dev/null || true)" \
                 "${ANDROID_HOME:-}/platform-tools/adb" "${ANDROID_SDK_ROOT:-}/platform-tools/adb" \
                 "$HOME/Library/Android/sdk/platform-tools/adb"; do
    if [ -n "$candidate" ] && [ -x "$candidate" ]; then adb="$candidate"; break; fi
done
if [ -z "$adb" ] && [ -f local.properties ]; then
    sdk_dir=$(sed -n 's/^sdk\.dir=//p' local.properties | sed 's/\\:/:/g')
    [ -x "$sdk_dir/platform-tools/adb" ] && adb="$sdk_dir/platform-tools/adb"
fi
if [ -z "$adb" ]; then
    echo "adb not found: install the Android SDK platform-tools, or set ANDROID_HOME" >&2
    exit 1
fi

# One device is used as found; several need the usual ANDROID_SERIAL pick.
devices=$("$adb" devices | sed -n 's/^\([^[:space:]][^[:space:]]*\)[[:space:]][[:space:]]*device$/\1/p')
count=$(printf '%s\n' "$devices" | grep -c . || true)
if [ -n "${ANDROID_SERIAL:-}" ]; then
    serial="$ANDROID_SERIAL"
elif [ "$count" -eq 1 ]; then
    serial="$devices"
elif [ "$count" -eq 0 ]; then
    echo "no device: check the USB connection and the debugging authorization" >&2
    "$adb" devices -l >&2
    exit 1
else
    echo "several devices: run with ANDROID_SERIAL=<id> from this list" >&2
    "$adb" devices -l >&2
    exit 1
fi

# Gradle wants Java 17+: the Android Studio runtime is the fallback when JAVA_HOME is not set.
if [ -z "${JAVA_HOME:-}" ] && [ -d "/Applications/Android Studio.app/Contents/jbr/Contents/Home" ]; then
    JAVA_HOME="/Applications/Android Studio.app/Contents/jbr/Contents/Home"
    export JAVA_HOME
fi

echo ">> ./gradlew assemble$variant"
./gradlew --console=plain "assemble$variant"

apk="app/build/outputs/apk/$variant/app-$variant.apk"
if [ ! -f "$apk" ]; then
    apk="app/build/outputs/apk/$variant/app-$variant-universal.apk"
fi
if [ ! -f "$apk" ]; then
    echo "built APK not found under app/build/outputs/apk/$variant/" >&2
    exit 1
fi

echo ">> adb -s $serial install -r $apk"
install_log=$("$adb" -s "$serial" install -r "$apk" 2>&1) || {
    echo "$install_log" >&2
    case "$install_log" in
        *INCOMPATIBLE*|*MISMATCH*) echo "signature differs from the installed app: uninstall the old one first" >&2 ;;
    esac
    exit 1
}
echo "$install_log"

if [ "$launch" -eq 1 ]; then
    echo ">> adb -s $serial shell am start"
    "$adb" -s "$serial" shell am start -n net.oxog.phonebox.deskpanel/.MainActivity
fi
echo "done: $variant installed on $serial"
