using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MikanXR.Unity.Tests
{
	// Runs against a live MikanXR editor on the default port with a project loaded. The tests
	// are skipped, not failed, when no editor answers, so the suite is safe to run anywhere; with
	// an editor up they check the mirror end to end: connection, the component mirror, and, when
	// the editor's compositor runs a camera, allocation, rendering and publishing.
	public class MikanLiveEditorTests
	{
		private const float k_connectTimeoutSeconds = 10f;
		private const float k_mirrorSettleSeconds = 3f;
		private const float k_renderTimeoutSeconds = 15f;

		private GameObject _root;
		private MikanClient _client;
		private readonly System.Collections.Generic.List<GameObject> _props = new System.Collections.Generic.List<GameObject>();

		[UnitySetUp]
		public IEnumerator SetUp()
		{
			_root = new GameObject("MikanClient (test)");
			_root.SetActive(false);
			_client = _root.AddComponent<MikanClient>();
			_root.SetActive(true);

			float deadline = Time.realtimeSinceStartup + k_connectTimeoutSeconds;
			while (!_client.IsClientInitialized && Time.realtimeSinceStartup < deadline)
			{
				yield return null;
			}

			if (!_client.IsClientInitialized)
			{
				Object.Destroy(_root);
				_root = null;
				Assert.Ignore("No MikanXR editor answered on the default port");
			}
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			if (_root != null)
			{
				Object.Destroy(_root);
				_root = null;
			}

			foreach (GameObject prop in _props)
			{
				Object.Destroy(prop);
			}
			_props.Clear();

			yield return null;
		}

		// The test runner's scene is empty, so the buffer test furnishes it: a shadow casting
		// light and a cube at the origin, where the editor's stencils and camera are aimed
		private void SpawnTestProps()
		{
			var lightObject = new GameObject("Test Light");
			Light light = lightObject.AddComponent<Light>();
			light.type = LightType.Directional;
			light.shadows = LightShadows.Soft;
			light.intensity = 1f;
			// Nearly straight down, so the caster's shadow lands on the catcher right under it
			lightObject.transform.rotation = Quaternion.Euler(80f, 0f, 0f);
			_props.Add(lightObject);

			GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
			cube.name = "Test Caster";
			// Floating above the catcher, so its shadow is not hidden under it
			cube.transform.position = new Vector3(0f, 0.5f, 0f);
			cube.transform.localScale = Vector3.one * 0.3f;
			_props.Add(cube);

			// A catcher of the test's own under the cube, on the stencil layer, so the shadow pass
			// is checked without depending on where the editor's stencils happen to sit
			GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Quad);
			floor.name = "Test Catcher";
			floor.transform.position = Vector3.zero;
			floor.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
			floor.transform.localScale = Vector3.one * 2f;
			Material catcher = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.ShadowCatcher);
			if (catcher != null)
			{
				catcher.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
				floor.GetComponent<MeshRenderer>().sharedMaterial = catcher;
			}
			floor.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
			_props.Add(floor);
		}

		[UnityTest]
		public IEnumerator MirrorsTheEditorsComponents()
		{
			yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

			int objectCount = _client.SceneMirror.Objects.Count;
			int cameraCount = _client.DataStore.GetComponents(MikanSystemNames.CameraSystem).Count;
			int stageCount = _client.DataStore.GetComponents(MikanSystemNames.StageSystem).Count;

			Debug.Log($"[MikanXR test] mirrored {objectCount} objects: {cameraCount} cameras, {stageCount} stages");

			Assert.That(objectCount, Is.GreaterThan(0), "no components were mirrored from the editor");
			Assert.That(objectCount, Is.EqualTo(CountCachedComponents()), "every cached component has an object");

			foreach (MikanTransformObject mikanObject in _client.SceneMirror.Objects.Values)
			{
				Assert.That(mikanObject.transform.IsChildOf(_root.transform), $"{mikanObject.name} is not under the client root");
			}

			foreach (MikanCameraObject camera in _client.SceneMirror.FindAll<MikanCameraObject>())
			{
				int stageId = camera.CameraValues.stage_id;
				if (stageId != (int)MikanConstants.InvalidMikanID && _client.SceneMirror.Find(stageId) != null)
				{
					Assert.That(camera.transform.parent, Is.EqualTo(_client.SceneMirror.Find(stageId).transform),
						$"camera {camera.ComponentId} is not under its stage");
				}
			}
		}

		// The DMX fixtures of the editor's project: each spot light and pixel grid has an object
		// under its stage, and a grid's mesh holds a box per pixel
		[UnityTest]
		public IEnumerator MirrorsTheEditorsFixtures()
		{
			yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

			var spotLights = new System.Collections.Generic.List<MikanRGBSpotLightObject>(
				_client.SceneMirror.FindAll<MikanRGBSpotLightObject>());
			var pixelGrids = new System.Collections.Generic.List<MikanRGBPixelGridObject>(
				_client.SceneMirror.FindAll<MikanRGBPixelGridObject>());

			Debug.Log($"[MikanXR test] mirrored {spotLights.Count} spot lights and {pixelGrids.Count} pixel grids");

			Assert.That(spotLights.Count,
				Is.EqualTo(_client.DataStore.GetComponents(MikanSystemNames.RGBSpotLightSystem).Count),
				"every cached spot light has an object");
			Assert.That(pixelGrids.Count,
				Is.EqualTo(_client.DataStore.GetComponents(MikanSystemNames.RGBPixelGridSystem).Count),
				"every cached pixel grid has an object");

			foreach (MikanRGBSpotLightObject spotLight in spotLights)
			{
				AssertUnderItsStage(spotLight, spotLight.SpotLightValues.stage_id);
			}

			foreach (MikanRGBPixelGridObject pixelGrid in pixelGrids)
			{
				MikanRGBPixelGridComponentValues values = pixelGrid.PixelGridValues;
				AssertUnderItsStage(pixelGrid, values.stage_id);
				Assert.That(pixelGrid.PixelMesh.vertexCount,
					Is.EqualTo(values.grid_columns * values.grid_rows * MikanPixelGridLayout.k_boxCornerCount),
					$"pixel grid {pixelGrid.ComponentId} has a box per pixel");
			}
		}

		private void AssertUnderItsStage(MikanTransformObject fixture, int stageId)
		{
			if (stageId != (int)MikanConstants.InvalidMikanID && _client.SceneMirror.Find(stageId) != null)
			{
				Assert.That(fixture.transform.parent, Is.EqualTo(_client.SceneMirror.Find(stageId).transform),
					$"fixture {fixture.ComponentId} is not under its stage");
			}
		}

		// A property written through the API comes back to every client as an update event, which
		// the data store applies to its cached values by wire field name. The stage's bounds are
		// nudged and then put back.
		[UnityTest]
		public IEnumerator FollowsAPropertyUpdate()
		{
			yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

			var stages = _client.DataStore.GetComponents(MikanSystemNames.StageSystem);
			if (stages.Count == 0)
			{
				Assert.Ignore("The editor's project has no stage");
			}

			int stageId = -1;
			foreach (int id in stages.Keys)
			{
				stageId = id;
				break;
			}

			MikanVector3f original = ((MikanStageComponentValues)stages[stageId]).stage_bounds_max;
			var nudged = new MikanVector3f() { x = original.x, y = original.y + 0.01f, z = original.z };

			bool applied = false;
			yield return SetStageBoundsMax(stageId, nudged, () => applied = true);
			Assert.That(applied, "the nudged stage bounds never reached the data store");

			var patched = (MikanStageComponentValues)_client.DataStore.GetComponents(MikanSystemNames.StageSystem)[stageId];
			Assert.That(patched.stage_bounds_max.y, Is.EqualTo(nudged.y).Within(1e-5f), "the data store holds the wrong value");

			bool restored = false;
			yield return SetStageBoundsMax(stageId, original, () => restored = true);
			Assert.That(restored, "the original stage bounds never reached the data store");
		}

		// Sets the stage's stage_bounds_max and waits for the data store to report the change
		private IEnumerator SetStageBoundsMax(int stageId, MikanVector3f value, System.Action onApplied)
		{
			bool changed = false;
			System.Action<string, int, string, MikanComponentValues> onChanged = (systemName, componentId, fieldName, values) =>
			{
				if (systemName == MikanSystemNames.StageSystem && componentId == stageId && fieldName == "stage_bounds_max" &&
					Mathf.Abs(((MikanStageComponentValues)values).stage_bounds_max.y - value.y) < 1e-5f)
				{
					changed = true;
				}
			};
			_client.DataStore.ComponentChanged += onChanged;

			MikanAPIResult result = MikanAPIResult.Uninitialized;
			_client.SendRequest(
				new PropertySetValueRequest()
				{
					ownerSystem = MikanSystemNames.StageSystem,
					componentId = stageId,
					fieldName = "stage_bounds_max",
					fieldValue = new MikanVariant()
					{
						value_type = MikanVariantType.VECTOR3F_TYPE,
						value_ptr = new PolymorphicObject(new MikanVector3fValue() { value = value })
					}
				},
				response => result = response.resultCode);

			float deadline = Time.realtimeSinceStartup + k_connectTimeoutSeconds;
			while (!changed && Time.realtimeSinceStartup < deadline)
			{
				yield return null;
			}

			_client.DataStore.ComponentChanged -= onChanged;
			Assert.That(result, Is.EqualTo(MikanAPIResult.Success).Or.EqualTo(MikanAPIResult.Uninitialized),
				"the editor refused the property write");

			if (changed)
			{
				onApplied();
			}
		}

		[UnityTest]
		public IEnumerator ModelStencilsCarryGeometry()
		{
			yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

			int modelStencils = 0;
			foreach (MikanModelStencilObject stencil in _client.SceneMirror.FindAll<MikanModelStencilObject>())
			{
				++modelStencils;
				MeshFilter meshFilter = stencil.GetComponent<MeshFilter>();
				Assert.That(meshFilter != null && meshFilter.sharedMesh != null, $"stencil {stencil.ComponentId} has no mesh");
				Assert.That(meshFilter.sharedMesh.vertexCount, Is.GreaterThan(0), $"stencil {stencil.ComponentId} mesh is empty");
				string texture = stencil.Texture != null ? $"{stencil.Texture.width}x{stencil.Texture.height} texture" : "no texture";
				Debug.Log($"[MikanXR test] model stencil {stencil.ComponentId}: {meshFilter.sharedMesh.vertexCount} vertices, {texture}");
			}

			if (modelStencils == 0)
			{
				Assert.Ignore("The editor's project has no model stencil");
			}
		}

		[UnityTest]
		public IEnumerator RendersAndPublishesWhileTheCompositorRuns()
		{
			yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

			MikanCameraObject activeCamera = null;
			float deadline = Time.realtimeSinceStartup + k_renderTimeoutSeconds;
			while (activeCamera == null && Time.realtimeSinceStartup < deadline)
			{
				foreach (MikanCameraObject camera in _client.SceneMirror.FindAll<MikanCameraObject>())
				{
					if (camera.RenderCount > 0)
					{
						activeCamera = camera;
						break;
					}
				}

				yield return null;
			}

			if (activeCamera == null)
			{
				Assert.Ignore("No camera rendered: the editor's compositor is not running a camera this client can serve");
			}

			Assert.That(activeCamera.IsAllocated, "the rendering camera never allocated its render targets");
			Assert.That(activeCamera.ColorTexture, Is.Not.Null);
			Assert.That(activeCamera.ColorTexture.width, Is.EqualTo(activeCamera.PixelSize.x));
			if (_client.RenderDepth)
			{
				Assert.That(activeCamera.DepthTexture, Is.Not.Null, "depth is on but no packed depth texture was created");
			}
			else
			{
				Assert.That(activeCamera.DepthTexture, Is.Null, "depth is off but a depth texture was created");
			}
			if (_client.RenderStencils && _client.RenderShadows)
			{
				Assert.That(activeCamera.ShadowTexture, Is.Not.Null, "stencils render but no shadow texture was created");
			}

			long publishesBefore = _client.FramePublisher.PublishCount;
			yield return new WaitForSecondsRealtime(2f);
			Debug.Log($"[MikanXR test] camera {activeCamera.ComponentId} rendered {activeCamera.RenderCount} frames, published {_client.FramePublisher.PublishCount}");
			Assert.That(_client.FramePublisher.PublishCount, Is.GreaterThan(publishesBefore), "no frames were published");
		}

		// Reads the rendered buffers back: with a stencil in the editor's scene and a shadow casting
		// light in the Unity scene, the shadow buffer must hold shadowed pixels, and the color buffer
		// must hold both covered and clear pixels. Skipped when the editor's scene has no stencil.
		[UnityTest]
		public IEnumerator ShadowAndColorBuffersCarryTheStencilPasses()
		{
			// The editor's own lights would compete with the test light for the shadow pass, so
			// only the test light casts here
			_client.SetApplyLightEnvironment(false);
			_client.SetApplySpotLights(false);
			SpawnTestProps();
			yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

			int stencilCount = 0;
			foreach (MikanStencilObject stencil in _client.SceneMirror.FindAll<MikanStencilObject>())
			{
				++stencilCount;
			}
			Debug.Log($"[MikanXR test] {stencilCount} stencils mirrored, render stencils: {_client.RenderStencils}");

			if (stencilCount == 0 || !_client.RenderStencils || !_client.RenderShadows)
			{
				Assert.Ignore("The editor's project has no stencil, or stencil or shadow rendering is off");
			}

			MikanCameraObject activeCamera = null;
			float deadline = Time.realtimeSinceStartup + k_renderTimeoutSeconds;
			while (activeCamera == null && Time.realtimeSinceStartup < deadline)
			{
				foreach (MikanCameraObject camera in _client.SceneMirror.FindAll<MikanCameraObject>())
				{
					if (camera.RenderCount > 2 && camera.ShadowTexture != null)
					{
						activeCamera = camera;
						break;
					}
				}

				yield return null;
			}

			if (activeCamera == null)
			{
				Assert.Ignore("No camera rendered with a shadow buffer");
			}

			yield return null;

			var shadowStats = new PixelStats();
			yield return ReadPixels(activeCamera.ShadowTexture, shadowStats, "shadow");
			var shadowedStats = new PixelStats();
			yield return ReadPixels(activeCamera.ShadowedTexture, shadowedStats, "shadowed");
			var colorStats = new PixelStats();
			yield return ReadPixels(activeCamera.ColorTexture, colorStats, "color");

			Debug.Log($"[MikanXR test] shadow buffer: {shadowStats.darkPixels} of {shadowStats.totalPixels} pixels shadowed " +
				$"(shadowed render: {shadowedStats.darkPixels} dark, {shadowedStats.opaquePixels} opaque); " +
				$"color buffer: {colorStats.opaquePixels} covered, {colorStats.clearPixels} clear of {colorStats.totalPixels}");

			Assert.That(shadowStats.totalPixels, Is.GreaterThan(0), "shadow buffer readback failed");
			Assert.That(shadowStats.darkPixels, Is.GreaterThan(0), "nothing in the shadow buffer is shadowed");
			Assert.That(shadowStats.darkPixels, Is.LessThan(shadowStats.totalPixels), "the whole shadow buffer is shadowed");
			Assert.That(colorStats.opaquePixels, Is.GreaterThan(0), "nothing was rendered into the color buffer");
			Assert.That(colorStats.clearPixels, Is.GreaterThan(0), "the color buffer has no clear pixels for the video to show through");
		}

		private class PixelStats
		{
			public int totalPixels;
			public int darkPixels;
			public int opaquePixels;
			public int clearPixels;
		}

		// Reads a buffer back and keeps a PNG of it beside the persistent data, so a failing run
		// can be looked at
		private static IEnumerator ReadPixels(RenderTexture texture, PixelStats stats, string dumpName)
		{
			var request = UnityEngine.Rendering.AsyncGPUReadback.Request(texture, 0, TextureFormat.RGBA32);
			while (!request.done)
			{
				yield return null;
			}

			if (request.hasError)
			{
				yield break;
			}

			var pixels = request.GetData<Color32>();
			stats.totalPixels = pixels.Length;

			try
			{
				var dump = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false);
				dump.SetPixelData(pixels, 0);
				dump.Apply();
				string folder = System.IO.Path.Combine(Application.persistentDataPath, "MikanXRTest");
				System.IO.Directory.CreateDirectory(folder);
				string path = System.IO.Path.Combine(folder, dumpName + ".png");
				System.IO.File.WriteAllBytes(path, dump.EncodeToPNG());
				Object.Destroy(dump);
				Debug.Log($"[MikanXR test] wrote {path}");
			}
			catch (System.Exception e)
			{
				Debug.LogWarning($"[MikanXR test] could not dump {dumpName}: {e.Message}");
			}
			for (int index = 0; index < pixels.Length; ++index)
			{
				Color32 pixel = pixels[index];
				if (pixel.r < 230 || pixel.g < 230 || pixel.b < 230)
				{
					++stats.darkPixels;
				}

				if (pixel.a > 200)
				{
					++stats.opaquePixels;
				}
				else if (pixel.a < 20)
				{
					++stats.clearPixels;
				}
			}
		}

		// An avatar with no model file records its poses into a take the editor's take recorder
		// output writes. Needs the editor's automation server, which starts and stops the take.
		[UnityTest]
		public IEnumerator RecordsAnAvatarIntoATake()
		{
			yield return RecordTake(false);
		}

		// The same with a model file, which is hashed, named by the registration and uploaded
		[UnityTest]
		public IEnumerator RecordsAnAvatarAndItsModelIntoATake()
		{
			yield return RecordTake(true);
		}

		private IEnumerator RecordTake(bool withModel)
		{
			using (MikanAutomationTestClient automation = MikanAutomationTestClient.TryConnect())
			{
				if (automation == null)
				{
					Assert.Ignore("The editor's automation server is not listening");
				}

				string recorderId = FirstToken(automation.SendForLine("component list TakeRecorderOutputSystem"));
				if (!int.TryParse(recorderId, out _))
				{
					Assert.Ignore("The editor's project has no take recorder output");
				}

				string statusCommand = $"property get TakeRecorderOutputSystem {recorderId} take_recorder_status";
				if (!automation.SendForLine(statusCommand).StartsWith("idle"))
				{
					Assert.Ignore("The take recorder output is off or busy");
				}

				yield return new WaitForSecondsRealtime(k_mirrorSettleSeconds);

				MikanRecordableAvatar avatar = SpawnTestCharacter();
				if (withModel)
				{
					avatar.ModelPath = System.IO.Path.GetFullPath("Packages/com.mikanxr.unity/Tests/Runtime/Fixtures/model_geometry.glb.bytes");
					float modelDeadline = Time.realtimeSinceStartup + k_connectTimeoutSeconds;
					while (avatar.ModelState == MikanAvatarModelState.Reading && Time.realtimeSinceStartup < modelDeadline)
					{
						yield return null;
					}
					Assert.That(avatar.ModelState, Is.EqualTo(MikanAvatarModelState.Ready), "the model file was not hashed");
				}

				MikanCameraObject activeCamera = null;
				float deadline = Time.realtimeSinceStartup + k_renderTimeoutSeconds;
				while (activeCamera == null && Time.realtimeSinceStartup < deadline)
				{
					foreach (MikanCameraObject camera in _client.SceneMirror.FindAll<MikanCameraObject>())
					{
						if (camera.RenderCount > 0)
						{
							activeCamera = camera;
							break;
						}
					}

					yield return null;
				}

				if (activeCamera == null)
				{
					Assert.Ignore("No camera rendered: the editor's compositor is not running a camera this client can serve");
				}

				MikanAvatarRecorder recorder = _client.AvatarRecorder;
				automation.Send($"function invoke TakeRecorderOutputSystem {recorderId} start_recording");

				deadline = Time.realtimeSinceStartup + k_renderTimeoutSeconds;
				while (!recorder.IsShotOpen && Time.realtimeSinceStartup < deadline)
				{
					yield return null;
				}

				bool shotOpened = recorder.IsShotOpen;
				int shotCameraId = recorder.ShotCameraId;
				MikanCameraObject shotCamera = _client.SceneMirror.Find(shotCameraId) as MikanCameraObject;
				if (shotOpened)
				{
					yield return new WaitForSecondsRealtime(3f);
				}

				long posesWritten = recorder.ShotPoseCount;
				long lastClientFrame = _client.ClientFrameCounter.Last(shotCameraId);
				int jointCount = avatar.JointCount;
				MikanAvatarRestSources restSources = avatar.RestSources;

				// The take is stopped whatever the checks below say
				automation.Send($"function invoke TakeRecorderOutputSystem {recorderId} stop_recording");
				deadline = Time.realtimeSinceStartup + 120f;
				string status = automation.SendForLine(statusCommand);
				while (!status.StartsWith("idle") && Time.realtimeSinceStartup < deadline)
				{
					yield return new WaitForSecondsRealtime(0.25f);
					status = automation.SendForLine(statusCommand);
				}

				Assert.That(shotOpened, "the editor's shot started event never opened an avatar data buffer");
				Assert.That(status, Does.StartWith("idle"), "the take recorder never finished");
				Assert.That(posesWritten, Is.GreaterThan(0), "no pose was written while the shot ran");

				string recordingPath = automation.SendForLine($"property get TakeRecorderOutputSystem {recorderId} last_recording_path");
				if (!System.IO.Path.IsPathRooted(recordingPath))
				{
					string projectPath = "";
					foreach (string line in automation.Send("app info"))
					{
						if (line.StartsWith("project "))
						{
							projectPath = line.Substring("project ".Length);
						}
					}
					recordingPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(projectPath), recordingPath);
				}

				Debug.Log($"[MikanXR test] recording {recordingPath}: camera {shotCameraId} " +
					$"({(shotCamera != null && shotCamera.IsVideoFrameSynced ? "video frame synced" : "free running")}), " +
					$"{posesWritten} poses written, last client frame {lastClientFrame}, {jointCount} joints, " +
					$"rest pose from skeleton {restSources.fromSkeleton}, bind poses {restSources.fromBindPose}, as it stood {restSources.fromCurrentPose}");

				// The uploads follow the stop, and the shot joins them as they land
				Newtonsoft.Json.Linq.JObject shotAvatar = null;
				string shotFolder = null;
				deadline = Time.realtimeSinceStartup + 30f;
				while (Time.realtimeSinceStartup < deadline)
				{
					shotAvatar = FindShotAvatar(recordingPath, avatar.AvatarName, out shotFolder);
					if (shotAvatar != null && (!withModel || shotAvatar["model"] != null))
					{
						break;
					}

					yield return new WaitForSecondsRealtime(0.5f);
				}

				Assert.That(shotAvatar, Is.Not.Null, $"no shot of {recordingPath} lists the avatar in avatars.json");
				Debug.Log($"[MikanXR test] {shotFolder}/avatars.json: {shotAvatar["name"]}, {shotAvatar["record_count"]} records, " +
					$"{((Newtonsoft.Json.Linq.JArray)shotAvatar["joint_names"]).Count} joints, " +
					$"{((Newtonsoft.Json.Linq.JArray)shotAvatar["morph_target_names"]).Count} morph targets, model: {shotAvatar["model"] ?? "absent"}");

				Assert.That((string)shotAvatar["client_id"], Is.EqualTo(_client.API.GetClientUniqueID()));
				Assert.That((int)shotAvatar["record_count"], Is.GreaterThan(0), "no pose joined a plate frame");
				Assert.That(((Newtonsoft.Json.Linq.JArray)shotAvatar["joint_names"]).Count, Is.EqualTo(jointCount));
				Assert.That(System.IO.Directory.GetFiles(System.IO.Path.Combine(shotFolder, "avatars"), "*.mkavtrk"), Is.Not.Empty);

				// The join rides on the client frame index of each publish
				var frames = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(shotFolder, "frames.json")));
				var clientFrames = frames["client_frame_indices"]?[_client.API.GetClientUniqueID()] as Newtonsoft.Json.Linq.JArray;
				Assert.That(clientFrames, Is.Not.Null, "frames.json has no client frame indices for this client");
				int served = 0;
				long firstServed = -1;
				long lastServed = -1;
				foreach (Newtonsoft.Json.Linq.JToken entry in clientFrames)
				{
					long clientFrame = (long)entry;
					if (clientFrame >= 0)
					{
						firstServed = served == 0 ? clientFrame : firstServed;
						lastServed = clientFrame;
						++served;
					}
				}
				Debug.Log($"[MikanXR test] frames.json: {clientFrames.Count} records, {served} with a client frame, from {firstServed} to {lastServed}");
				Assert.That(served, Is.GreaterThan(0), "no composite of the shot took a frame from this client");
				Assert.That(lastServed, Is.LessThanOrEqualTo(lastClientFrame + 600), "the client frame indices are not this client's");

				if (withModel)
				{
					Assert.That((string)shotAvatar["model_sha256"], Is.EqualTo(avatar.ModelSha256));
					Assert.That(shotAvatar["model"], Is.Not.Null, "the model never reached the recording's shared folder");
					string modelFile = System.IO.Path.GetFullPath(System.IO.Path.Combine(shotFolder, (string)shotAvatar["model"]));
					Assert.That(System.IO.File.Exists(modelFile), modelFile + " is missing");
					Assert.That(new System.IO.FileInfo(modelFile).Length, Is.EqualTo(new System.IO.FileInfo(avatar.ModelPath).Length));
				}
				else
				{
					Assert.That((string)shotAvatar["model_sha256"], Is.Empty);
					Assert.That(shotAvatar["model"], Is.Null);
				}
			}
		}

		private static string FirstToken(string line)
		{
			int space = line.IndexOf(' ');
			return space >= 0 ? line.Substring(0, space) : line;
		}

		// The avatars.json entry of the named avatar in the first shot folder that lists it
		private static Newtonsoft.Json.Linq.JObject FindShotAvatar(string recordingPath, string avatarName, out string shotFolder)
		{
			shotFolder = null;
			if (!System.IO.Directory.Exists(recordingPath))
			{
				return null;
			}

			foreach (string folder in System.IO.Directory.GetDirectories(recordingPath))
			{
				string avatarsPath = System.IO.Path.Combine(folder, "avatars.json");
				if (!System.IO.File.Exists(avatarsPath))
				{
					continue;
				}

				try
				{
					var avatars = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(avatarsPath));
					foreach (Newtonsoft.Json.Linq.JToken entry in avatars["avatars"])
					{
						if ((string)entry["name"] == avatarName)
						{
							shotFolder = folder;
							return (Newtonsoft.Json.Linq.JObject)entry;
						}
					}
				}
				catch (System.Exception)
				{
					// The editor replaces the file as uploads land, so a read can meet it half written
				}
			}

			return null;
		}

		// One of the test project's humanoid characters at the origin, animated when its
		// controller is at hand, and a small built rig when the project has neither
		private MikanRecordableAvatar SpawnTestCharacter()
		{
			GameObject character = null;
#if UNITY_EDITOR
			var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>("Assets/deadbeatFBX/source/Sketchfab_2021_11_11_01_46_00.fbx");
			if (prefab != null)
			{
				character = Object.Instantiate(prefab);
				var controller = UnityEditor.AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(
					"Assets/deadbeatFBX/source/DeadbeatAnimationController.controller");
				Animator animator = character.GetComponentInChildren<Animator>();
				if (animator != null && controller != null)
				{
					animator.runtimeAnimatorController = controller;
				}
			}
#endif
			if (character == null)
			{
				character = new GameObject("Test Rig");
				var hips = new GameObject("Hips");
				hips.transform.SetParent(character.transform, false);
				hips.transform.localPosition = new Vector3(0f, 1f, 0f);
				var spine = new GameObject("Spine");
				spine.transform.SetParent(hips.transform, false);
				spine.transform.localPosition = new Vector3(0f, 0.3f, 0f);
			}

			character.name = "MikanTestCharacter";
			character.transform.position = Vector3.zero;
			_props.Add(character);

			return character.AddComponent<MikanRecordableAvatar>();
		}

		private int CountCachedComponents()
		{
			int count = 0;
			foreach (MikanDataStore.SystemEntry entry in MikanDataStore.MirroredSystems)
			{
				count += _client.DataStore.GetComponents(entry.SystemName).Count;
			}

			return count;
		}
	}
}
