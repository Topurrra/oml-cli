#!/bin/bash
# Build a local framework-dependent archive for the Mac running this script.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname -s) == Darwin ]] || { echo "Build on macOS." >&2; exit 1; }
case $(uname -m) in
    arm64) arch=arm64 ;;
    x86_64) arch=x64 ;;
    *) exit 2 ;;
esac
app=${OML_STUDIO_APP:-/Applications/ServiceStudio.app}
if [[ -z ${OML_STUDIO_APP:-} && ! -d $app ]]; then app="$HOME/Applications/ServiceStudio.app"; fi
export OML_STUDIO_APP="$app"
studio="$app/Contents/Resources/app/ServiceStudio.app"
codesign --verify --strict -R='identifier "com.outsystems.servicestudio" and anchor apple generic and certificate leaf[subject.OU] = "S25XN959HW"' "$studio"
lipo "$studio/Contents/MacOS/libcoreclr.dylib" -verify_arch "$(uname -m)"
mkdir -p dist
stage=$(mktemp -d "$PWD/dist/mac.XXXXXXXX")
trap 'rm -rf "$stage"' EXIT
dotnet publish src/OmlCli.csproj -c Release --no-self-contained -o "$stage/bin"
lipo "$stage/bin/oml" -verify_arch "$(uname -m)"
test -s "$stage/bin/studio/ServiceStudioBridge.Hook.dll"
test -s "$stage/bin/studio/ServiceStudioBridge.dll"
cp LICENSE THIRD-PARTY-NOTICES.md docs/tech/macos.md "$stage/"
cp -R licenses prompts skill speckit "$stage/"
mkdir "$stage/codemode"
rsync -a --exclude '__pycache__' --exclude '*.pyc' --exclude 'tests/' codemode/ "$stage/codemode/"
test -s "$stage/codemode/engine/sandbox_runner.py"
export LOCALAPPDATA="$stage/state"
"$stage/bin/oml" version
"$stage/bin/oml" inspect tests/golden/fixtures/a.oml --stats --own >/dev/null
"$stage/bin/oml" query tests/golden/fixtures/a.oml 'Root { Entities { Name } }' | grep -q '"Customer"'
"$stage/bin/oml" warm stop >/dev/null
name="oml-osx-$arch.tar.gz"
tar -czf "$stage/$name" -C "$stage" bin LICENSE THIRD-PARTY-NOTICES.md licenses prompts skill speckit codemode macos.md
mv "$stage/$name" dist/
(cd dist && shasum -a 256 "$name" > "$name.sha256")
echo "Built dist/$name"
