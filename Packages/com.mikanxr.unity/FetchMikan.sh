#!/bin/bash
# Copies the C# binding sources into Runtime/Bindings from an installed MikanXR client SDK
# (dist/ClientSDK/MacArm64 or dist/ClientSDK/Linux64 of a MikanXR checkout, or an unpacked
# client SDK archive). The SDK path comes from the first argument or from MIKAN_CLIENT_SDK.
# Nothing native is copied: the Unity client runs on the managed websocket transport and
# writes its shared texture senders itself.
set -e

SDK="${1:-${MIKAN_CLIENT_SDK}}"
if [ -z "${SDK}" ]; then
	echo "usage: FetchMikan.sh <path to ClientSDK/MacArm64>  (or set MIKAN_CLIENT_SDK)"
	exit 1
fi
if [ ! -f "${SDK}/bindings/csharp/src/MikanAPI.cs" ]; then
	echo "No C# binding sources under \"${SDK}/bindings/csharp/src\""
	exit 1
fi

DEST="$(cd "$(dirname "$0")" && pwd)/Runtime/Bindings"
# The sources are replaced whole. Their .meta files stay, so each keeps its asset id.
mkdir -p "${DEST}"
find "${DEST}" -name '*.cs' -delete
(cd "${SDK}/bindings/csharp/src" && find . -name '*.cs' -print0 | while IFS= read -r -d '' file; do
	mkdir -p "${DEST}/$(dirname "${file}")"
	cp "${file}" "${DEST}/${file}"
done)
cp "${SDK}/version.txt" "${DEST}/version.txt"
echo "Copied the C# bindings from \"${SDK}\""
