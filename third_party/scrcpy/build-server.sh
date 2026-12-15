#!/usr/bin/env bash
# Rebuilds third_party/scrcpy/scrcpy-server: scrcpy v5.0.1 with camera-controls.patch, compiled without Gradle (like the
# upstream server/build_without_gradle.sh, adapted to Git Bash on Windows).
#
# Needs a JDK (17 or newer) and the Android SDK with build-tools 36.0.0 and platforms;android-36:
#   JAVA_HOME and ANDROID_HOME, or by default %LOCALAPPDATA%\acam-toolchain\{jdk-*,sdk}.
# Usage: bash third_party/scrcpy/build-server.sh
set -euo pipefail

HERE=$(cd "$(dirname "$0")" && pwd)
COMMIT=a60891aea193d92e7e5c3942700eca63f9d19a5f # tag v5.0.1
TOOLCHAIN="${LOCALAPPDATA:-}/acam-toolchain"
JAVA_HOME="${JAVA_HOME:-$(ls -d "$TOOLCHAIN"/jdk-* 2>/dev/null | head -1)}"
ANDROID_HOME="${ANDROID_HOME:-$TOOLCHAIN/sdk}"
export PATH="$JAVA_HOME/bin:$PATH"
BT="$ANDROID_HOME/build-tools/36.0.0"
PLAT="$ANDROID_HOME/platforms/android-36"
W() { cygpath -w "$1"; }

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
git -c advice.detachedHead=false clone -q --depth 1 --branch v5.0.1 https://github.com/Genymobile/scrcpy.git "$WORK/src"
[ "$(git -C "$WORK/src" rev-parse HEAD)" = "$COMMIT" ] || { echo "v5.0.1 is not $COMMIT"; exit 1; }
git -C "$WORK/src" apply --whitespace=nowarn "$HERE/camera-controls.patch"

B="$WORK/build"
mkdir -p "$B/classes" "$B/gen/com/genymobile/scrcpy"
cat > "$B/gen/com/genymobile/scrcpy/BuildConfig.java" <<EOT
package com.genymobile.scrcpy;
public final class BuildConfig {
  public static final boolean DEBUG = false;
  public static final String VERSION_NAME = "5.0.1";
}
EOT
A="$WORK/src/server/src/main/aidl"
"$BT/aidl" -o"$(W "$B/gen")" -I"$(W "$A")" "$(W "$A/android/content/IOnPrimaryClipChangedListener.aidl")"
"$BT/aidl" -o"$(W "$B/gen")" -I"$(W "$A")" -p"$(W "$PLAT/framework.aidl")" "$(W "$A/android/view/IDisplayWindowListener.aidl")"

cd "$WORK/src/server/src/main/java"
# The generated AIDL sources are compiled implicitly from the classpath.
javac -nowarn -encoding UTF-8 -bootclasspath "$(W "$PLAT/android.jar")" -cp "$(W "$BT/core-lambda-stubs.jar");$(W "$B/gen")" \
    -d "$(W "$B/classes")" -source 1.8 -target 1.8 -Xlint:-options \
    android/content/*.java com/genymobile/scrcpy/*.java \
    com/genymobile/scrcpy/{audio,control,device,display,model,opengl,util,video,wrappers}/*.java

cd "$B/classes"
"$BT/d8.bat" --release --min-api 21 --classpath "$(W "$PLAT/android.jar")" --output "$(W "$B/classes.zip")" \
    $(find . -name "*.class" | sed 's#^\./##')
mv "$B/classes.zip" "$HERE/scrcpy-server"
sha256sum "$HERE/scrcpy-server"
