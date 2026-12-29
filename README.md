# MikanXR Unity Client

A Unity package that mirrors a running [MikanXR](https://github.com/MikanXR/MikanXR) editor into a Unity scene and renders back into it. The editor's scenes, stages, anchors, stencils and cameras appear as GameObjects under a client root; each Mikan camera renders the Unity scene with the editor's calibrated intrinsics and publishes color and depth to the editor through Spout on Windows and Syphon on macOS, where the compositor layers them over the video.

The package is managed code only. It talks to the editor over the websocket client protocol with `System.Net.WebSockets` and writes its shared textures through [KlakSpout](https://github.com/keijiro/KlakSpout) on Windows and [KlakSyphon](https://github.com/keijiro/KlakSyphon) on macOS, so a host application loads one assembly and no native Mikan DLL. The same package is what the [VNyan plugin](https://github.com/MikanXR/MikanXR_VNyan) compiles into its DLL.

## Layout

- `Packages/com.mikanxr.unity/`: the package
	- `Runtime/Bindings/`: the MikanXR C# bindings, copied from a client SDK by `FetchMikan.bat` or `FetchMikan.sh` and never edited here. `Native/` within it is host-optional (see Hosts).
	- `Runtime/Scripts/`: the client, the data store, the scene mirror, the camera, the Spout and Syphon writers behind `MikanRenderTargetWriter`, the avatar recorder. `FileSystem/` within it is host-optional.
	- `Runtime/Shaders/`: the depth packing shader
	- `Runtime/Resources/MikanXR/`: the KlakSpout resources asset the senders need at runtime
	- `Editor/`: the test scene setup menu
	- `Tests/Runtime/`: play mode tests, some of which run against a live editor
	- `Tests/Editor/`: an edit mode test that keeps the runtime compilable in a sandboxed host
- `PackagesURP/com.mikanxr.unity.universal/`: the Universal Render Pipeline package (see Universal Render Pipeline). It sits outside `Packages/` so the 2022.3 test project, which has no URP 17, does not load it.
- `Assets/`: the test project around the package (the `MikanTestScene` scene, a sample character)

## Requirements

- Unity 2022.3.62f3 or later and the built-in render pipeline, or Unity 6 and the Universal Render Pipeline with the `com.mikanxr.unity.universal` package
- On Windows, Direct3D 11 or 12 (KlakSpout supports no other API)
- On macOS, Metal on Apple silicon, and the `jp.keijiro.klak.syphon` package (1.0.x) in the project manifest beside the package's own dependencies
- A MikanXR editor on the same machine, listening on the default client port (8080)
- The Keijiro scoped registry in the project manifest for `jp.keijiro.klak.spout`, and `com.unity.nuget.newtonsoft-json`

## Universal Render Pipeline

A URP project on Unity 6 adds `com.mikanxr.unity.universal` beside `com.mikanxr.unity`. Nothing else is set up: while URP is the active pipeline, a client no host set a render path on renders through `MikanUniversalRenderPath`, and three shaders resolve to their URP forms.

- A Mikan camera renders at once through a single camera render request, so a frame renders and publishes in the same `LateUpdate` as under the built-in pipeline.
- The depth pack is a render graph pass after the camera's rendering that reads the camera depth texture. A Mikan camera asks URP for that texture only while the client publishes depth.
- The stencil holdout has `DepthOnly` and `DepthNormals` passes, so a holdout reaches the published depth when the renderer builds its depth texture in a prepass, as it does with ambient occlusion on.
- The shadow catcher reads the main light's shadow. The unshadowed render turns shadows off on the camera's own data, not in the quality settings.
- A Mikan camera renders without the host's post-processing and anti-aliasing.
- The editor's spot lights are additional lights. A Forward renderer lights each object with at most the pipeline asset's per object limit of them, so a stage with many fixtures wants a Forward+ renderer.

The package needs URP 17 or later, which is Unity 6.0. Its play mode tests need no editor and switch a project on another pipeline to URP for their length. The package's hooks are `MikanClient.DefaultRenderPathFactory` and `MikanShaderLibrary.ShaderNameResolver`, both of which step aside under any other pipeline. A host's own `SetRenderPath` still wins.

## Updating the bindings

The bindings come from a MikanXR client SDK: `dist/ClientSDK/Win64` of a MikanXR build, or an unpacked `Mikan_<version>_Win64_ClientSDK.zip` release asset. From the package folder:

```bat
FetchMikan.bat D:\path\to\ClientSDK\Win64
```

or set `MIKAN_CLIENT_SDK` and run it bare. It replaces `Runtime/Bindings` and records the SDK version beside it. On macOS `./FetchMikan.sh <MikanXR>/dist/ClientSDK/MacArm64` does the same.

## macOS

KlakSyphon is not a dependency of the package, since a Windows host such as VNyan compiles the runtime with KlakSpout alone. A macOS project adds `jp.keijiro.klak.syphon` to its manifest, which defines `MIKAN_KLAK_SYPHON` for the package's assembly and turns `MikanSyphonRenderTargetWriter` on. Without it a macOS client connects and logs that it cannot publish.

The Syphon writer makes one Syphon server per buffer per camera, named as the Spout senders are. It drives KlakSyphon's plugin objects itself, with no `SyphonServer` component: each camera's buffers are copied into the servers right after that camera renders, and the servers announce the frame when it is published. A server's texture is BGRA, and sRGB in a linear project. Color is drawn through a target of that encoding and arrives sRGB encoded as on Windows. Depth and shadow are drawn through a linear BGRA target and arrive byte for byte, so the `SrgbRawBytes` staging is not used there.

`MikanXR/Build Test Player` and `MikanXR/Build Shader Bundle` build for the platform the editor runs on. In batch mode on macOS:

```sh
/Applications/Unity/Hub/Editor/2022.3.62f3/Unity.app/Contents/MacOS/Unity -batchmode -quit -projectPath . -buildTarget StandaloneOSX -executeMethod MikanXR.Unity.Editor.MikanTestPlayerBuild.BuildTestPlayer -logFile unity_build.log
```

## Using the client

Add a `MikanClient` component to an empty GameObject (the `MikanXR/Add Client To Open Scene` menu does this). Its transform is where the Mikan world sits in the Unity scene. On play it connects, mirrors the editor, and keeps the mirror current from the editor's property updates.

- Stages carry the editor's tracking spaces. Move a stage object in the Unity scene and call `PinHere` on it (or set a placement in the settings) and the client keeps that placement over the editor's transform for a stage of that name.
- Cameras sit under their stage. Each has a disabled render camera driven by the editor's frame pacing, a frustum helper, and a `MikanSpout camera<N>` object holding its senders. The camera the current scene is shot through draws a yellow frustum from 0.1 m to 2 m, as the editor draws a camera it has selected. Every other camera draws a light gray pyramid with the camera's field of view, half a Unity unit long at any world scale. The editor draws a camera it has not selected as a stub a couple of icons long on screen, and a fixed length in the host's units stands in for that.
- World scale: the editor works in meters and its scenes are tabletop sized. `World Scale` on the client sets Unity units per Mikan meter and scales the whole mirrored scene, cameras and clip planes included, under the client root; the root's own transform stays yours.
- Layers: the Mikan cameras render every layer but Unity's UI layer. The frustum helpers and the stencil previews are ordinary scene objects that hide themselves around each Mikan render, so your own cameras see them (`Show Camera Frustums`, `Show Stencils`, `Show Light Cones`, `Show Pixel Grids`) and the published frames never do. A host's spare layers are never assumed to render.
- Lights: a scene's lighting probe (its light environment) lights the renders of the camera the scene is shot through, as the scene's ambient probe and, when its directionality is confident, a directional key light, both under `Apply Light Environment`. Your own cameras keep the scene's lighting. The editor's RGB spot lights become Unity spot lights under `Apply Spot Lights`, lit from the live DMX channels the client subscribes to. `Light Intensity Scale` multiplies both. The editor's RGB pixel grids become panels of pixel boxes in their live colors under `Show Pixel Grids`. They cast no light and only your own cameras see them, since the real panel is in the video.
- Settings persist through an `IMikanSettingsProvider`. The default is none; `Persist Settings To Json` on the client writes a file under the persistent data path, and a host supplies its own store.

## Hosts

A host that loads the client as a plugin rather than building it into a project supplies two things before the client starts:

- a settings store, through `MikanClient.SettingsProvider` (an `IMikanSettingsProvider`)
- the package's shaders and assets, which its build never saw, through `MikanShaderLibrary.SetBundle` for an AssetBundle or `MikanShaderLibrary.SetAssetSource` for any other `IMikanAssetSource`, which is handed the package's Resources-relative paths

More hooks are optional:

- `MikanClient.SetRenderPath` installs an `IMikanRenderPath` for a host on a scriptable render pipeline. The path decides when a Mikan camera's frame renders, how its cameras render, how the depth pack rides on the color render, and how shadows turn off for the unshadowed render. The default, `MikanBuiltinRenderPath`, is the built-in pipeline's. Set it before the client starts. The Warudo mod's URP path is an example for a URP before the render graph, and `MikanUniversalRenderPath` for Unity 6.
- `MikanClient.SetRenderCullingMask` names the layers the Mikan cameras render, for a host with its own layer scheme. The default is every layer but UI.
- `MikanClient.CameraRenderStarting` and `CameraRenderFinished` bracket each Mikan camera's renders inside the frame, for a host that changes something of its own for those renders alone, such as hiding its own lights.
- `MikanSceneAnnouncer` raises `SceneAnnounced` with the editor's current scene id and name, once the scene's values have arrived, for a host that reacts per scene.

A sandboxed host that forbids `System.IO`, `System.Reflection` and P/Invoke, such as a Warudo plugin mod, compiles `Runtime/` from source without two folders:

- `Runtime/Bindings/Native/`, the P/Invoke transport and writer and the native `MikanAPI()` constructor. The client runs on the managed websocket transport either way.
- `Runtime/Scripts/FileSystem/`, the JSON file settings provider and the client's default that creates it. Without it the default is no persistence.

The edit mode test compiles exactly that subset and scans it against the Warudo mod tools' rules, so a change that reaches for a forbidden API fails here rather than at a mod export.

Conventions: Mikan space is right handed with -Z forward and Unity's is left handed with +Z forward, so the package mirrors Z once, in `MikanMath`. Camera poses on the wire are relative to the camera's stage. Depth is published as the editor's `PACK_DEPTH_RGBA` encoding.

## Recording avatars

The editor's take recorder writes a take as a folder of shots, and a client can add its avatars' performance to each shot. The package does this for every avatar a host marks. The MikanXR_Blender add-on then rebuilds the avatar in the shot from its model file and the recorded poses.

Mark an avatar by adding a `MikanRecordableAvatar` component to its root GameObject. Nothing else is needed: `MikanClient` owns a `MikanAvatarRecorder` that follows the editor's recording events.

- `ModelPath` is the absolute path of the model file the avatar was loaded from, such as its `.vrm`. The component reads the file once through a `file://` request and takes its SHA-256. `SetModel(path, sha256)` skips the read for a host that knows the hash. `ModelState` and `ModelSha256` report the result.
- `RecordingEnabled` takes the avatar out of recordings without removing the component. A disabled component or an inactive GameObject does the same.
- `AvatarName` names the avatar in the recording. Empty takes the GameObject's name.
- `RefreshStructure()` reads the hierarchy again after a change the component cannot see, such as a renamed transform or a mesh with other blend shapes. Transforms that are added or destroyed are noticed without it.

What is recorded, for each render of the shot's camera:

- Joints: every transform under the root, parents before children, named by the transform's name. The root itself is not a joint. Each joint is a rotation and a translation relative to the avatar's root, in meters, with scale dropped.
- The root transform: the avatar root's place in the stage of the shot's camera, with the root's own scale kept. The client root, the world scale and a pinned stage placement do not show in it.
- Morph targets: the union of the blend shape names of the skinned meshes under the root. A weight is the blend shape weight over 100, held between 0 and 1. A name several meshes share takes the largest weight.
- The rest pose, once per avatar: from the bind pose of a skinned mesh that uses the transform as a bone, else from the skeleton of the Animator's avatar where it lists the transform, else from the transform's local pose when the joints were read. A bone several meshes share takes the first mesh's bind pose. The log names how many joints took each source.

The poses are in the avatar's model space: right handed, +Y up, the same Z mirror as the rest of the package. A pose is sampled right after the Mikan camera renders, so it shows what the picture shows. Each render takes the next client frame index of its camera from `MikanClient.ClientFrameCounter`. The publish carries that index and the poses are written under it, which is how the editor joins a pose to a plate frame in either pacing mode. `MikanClient.CameraRendered` is raised at the same moment for a host that samples something of its own.

A recording runs like this:

- A shot starts: the recorder opens a buffer for the shot and registers every enabled avatar. An avatar keeps one id for the whole recording.
- While the shot runs: the set of avatars is followed frame by frame. An avatar that appears registers. One that goes away, or is switched off, unregisters. One whose model or joints change registers again as another avatar.
- The recording stops: the recorder uploads every shot's poses in one request, then each distinct model file once.
- The editor goes away mid shot: the buffer closes and nothing uploads.

The model path and what happens without one:

- With a path, the file travels with the take under its hash, and the Blender add-on builds the avatar from it.
- Without a path, or when the file cannot be read, the poses still record and the log says so once per recording. The add-on skips an avatar with no model.
- A path set while its file is still being hashed keeps the avatar out of the recording until the hash is known. Set the path when the avatar loads, not when a recording starts.
- A path changed during a recording starts the avatar again as another avatar with the other model.

Limits:

- The add-on matches joints to bones by name and morph targets to shape keys by name. A model whose file uses other names than its Unity hierarchy does not line up. UniVRM keeps the glTF node names.
- A rest pose that differs from the model file's shows as a fixed offset on that bone. The skeleton of a humanoid avatar Unity imported from an FBX is its enforced T-pose, which is not the file's own pose, so a joint no mesh is skinned to can carry such an offset.
- Poses are held in memory until the recording stops, about 4 KB per avatar per frame for a 150 joint avatar.
- The model file is read whole into memory to hash it, and again to upload it.
- Only the pictures of the shot's camera carry poses. A client that does not render that camera records the registrations alone.
- Windows is the tested platform.

## Testing against the editor

Start the editor with a project loaded, then run the play mode tests in the Test Runner, or from a shell:

```bat
"C:\Program Files\Unity\Hub\Editor\2022.3.62f3\Editor\Unity.exe" -batchmode -projectPath . -runTests -testPlatform PlayMode -testResults TestResults.xml -logFile unity_tests.log
```

The tests connect, check that every component the editor reports has an object under the root, that a property written through the API patches the cached values, that model stencils carry their geometry, and, while the editor's compositor runs a camera, that frames render and publish. Without an editor they are ignored rather than failed. The property test nudges a stage's bounds and puts them back.

Two of them record a take with one of the test project's characters marked as a recordable avatar, once with no model and once with a small file as its model, and check the shot folder: the avatar track, `avatars.json`, the client's frame indices in `frames.json`, and the model in the recording's shared folder. They start and stop the project's take recorder output through the editor's automation server, so they need an editor started with `-automationServer` and a project with a take recorder output, and are ignored otherwise. Each leaves a take of about three seconds in the project's recordings folder.

`MikanAvatarRecordingTests` needs no editor. It checks the joints, the mirror, each rest pose source, the root transform, the morph targets, the client frame index and the recorder's calls.

The edit mode test needs no editor:

```bat
"C:\Program Files\Unity\Hub\Editor\2022.3.62f3\Editor\Unity.exe" -batchmode -projectPath . -runTests -testPlatform EditMode -testResults TestResults.xml -logFile unity_tests.log
```

## Stencils, knockout and shadows

`Render Shadows` (on by default) and `Render Depth` (off by default) choose which of the extra buffers the cameras publish beside color. The knockout alone covers occlusion by real geometry, so depth is only for a compositor graph that keys on it; the editor's render target is allocated without it until it is turned on.

With `Render Stencils` on (the default) every stencil renders into the Mikan cameras twice. In the color pass it is a holdout: it writes depth and no color, so it cuts the character out where real geometry stands in front and leaves the alpha clear for the video. In the shadow pass it is a catcher: the scene renders once with shadows and once without into white targets, and the shadow buffer is their ratio, so only the stencils' shadows survive and the host's own materials are never touched. `Shadow Strength` sets how dark a fully shadowed point gets. The editor's `unity_client_shadow_graph.compgraph` composites the three buffers: video, then the shadow buffer multiplied, then the color buffer over it. The editor's per-stencil cull axis and disabled flag are honored per camera. With `Render Stencils` off the Mikan cameras hide the stencils for their renders.

A model stencil's mesh is a GLB the client fetches with `UnityWebRequest` from the editor's HTTP server at the stencil's `geometry_url`, and fetches again whenever that url changes. `MikanGlbReader` decodes it without a glTF package, so a host that ships none (VNyan) needs nothing extra. A stencil whose model carries a texture, a depth proxy's captured frame or an occlusion mesh's atlas, shows that texture on its host-view preview, opaque and unlit so it sits in the depth buffer like scene geometry, instead of the translucent tint. The pass materials ignore it.

The shadows come from the scene's shadow casting lights, which include the Mikan key light while it is on. Color space: the published color buffer is sRGB encoded in either Unity color space (a linear project's render texture encodes on write, a gamma project's shaders write display values) and the editor decodes it, while the depth and shadow textures are created linear so their packed depth and shadow ratio travel as raw numbers. KlakSpout's sender copies its source into a buffer of its own, which a linear project makes sRGB, so there the depth and shadow go out through sRGB staging textures (`MikanXR/SrgbRawBytes` writes the exact sRGB decode of each byte) and arrive byte for byte. The package's shaders live in `Runtime/Resources/MikanXR/Shaders` so a player build keeps them; `MikanXR/Build Shader Bundle` packs them, with the Spout resources, into `mikanxr_shaders.bundle` for a host that loads the client as a plugin.

## Stencils in edit mode

With `MikanXR/Mirror Stencils In Edit Mode` checked (the default) each `MikanClient` in an open scene mirrors the editor's stencils while Unity is in edit mode, so a scene can be laid out against them without entering play mode. They stand under the client's root where they stand when the scene plays, with the scenes, stages and anchors that place them; cameras and lights are left to the running client, and nothing is rendered or published. A stencil of a Mikan scene that is not the current one is inactive, as in play mode. The mirror connects under the client's name with `_Edit` appended, so a compositor's client texture source never takes it for the running client.

The mirrored objects carry `HideFlags.DontSave` and `NotEditable`: they are drawn and can be snapped to, and they are not written to the scene or marked as a change to it. `MikanEditModeMirror` takes them down before play mode, before a script reload and before their scene closes, and starts again after. It does not run in batch mode. `MikanClient.StartEditModeMirror`, `TickEditModeMirror` and `StopEditModeMirror` are what it drives, for a host with an editor loop of its own.

## Lights

The light environment's coefficients are a radiance environment in the space of its scene's stage. A spherical function cannot be mirrored into Unity's frame by rewriting its coefficients, so `MikanAmbientProbe.Project` samples the environment over the sphere, clamped at zero, converts and rotates each sample direction like any other direction (the stage's world rotation included, so a rotated root or stage stays right), and projects the samples onto Unity's ambient probe. A Mikan camera sets the probe as the scene's ambient and turns the key light on just before its renders, and puts the scene's own ambient back and the key light off just after, so a host that rewrites its ambient every frame (Warudo does) cannot undo it, and your own views never see it. The editor parents a probe to its scene, one per scene, and the scene names both its camera (`camera_id`) and its probe (`light_environment_id`). A camera uses the probe of the scene shot through it: the current scene first, then the lowest component id among the other scenes that draw. A camera no drawn scene is shot through renders under the Unity scene's own lighting rather than another scene's, which may be another room. The key light follows the Unreal plugin's rule: hidden while `directionality` is below 0.25, since the direction is noise in a near-ambient scene.

A spot light's color is its three DMX channels and its output is the fixture's wattage times the channels' mean fraction times its lumens per watt, as in the Unreal plugin. The output becomes the fixture's on-axis candela, lumens over the cone's solid angle, so a narrow fixture is as bright as it is, and the render path turns candela into its pipeline's intensity (`IMikanRenderPath.GetSpotLightIntensity`). The built-in pipeline's intensity has no unit and its spot lights fall off against their own range, so there 5 candela map to an intensity of one. URP's spot lights fall off with the square of the distance, and an intensity of one lights a surface one unit away as a directional light of one does, so there the intensity is the candela times the square of the world scale over 500: a surface the fixture lights to 500 lux reads as one. `Light Intensity Scale` tunes the whole set under either. The built-in spot lights are forced to per-pixel rendering, since the directional lights would otherwise take the forward renderer's few per-pixel slots and leave the cones as vertex lighting. Only the rendering camera's key light is on during a render. The cone opens along the fixture's +Z, its range scales with the world scale, and `Show Light Cones` draws its outline in the light's color for your own cameras, cut to half a Unity unit as the camera helpers are, hidden from the Mikan cameras like the other helpers.

A pixel grid is one mesh of a box per pixel, laid out as the editor lays it out: columns along the grid's +X and rows down its -Y, centred on its origin, each box `pixel_size_mm` and the centres `pixel_separation_mm` apart. A pixel reads its red, green and blue bytes at the place its wiring gives it in the grid's DMX stream (`MikanPixelGridLayout.GetPixelWireIndex`: the `origin_pixel` corner fixes where the wiring starts, and `zig_zag` runs every other row backwards), and a stream longer than what is left of its universe continues at channel 1 of the next one. The bytes are shown as display values, unlit.

## Status

Milestones 1 to 3 of the Unity client: connection, the mirrored scene, the camera path with color and packed depth, stencil knockout and the shadow buffer, the editor's lights, and the VNyan plugin that consumes this package.
