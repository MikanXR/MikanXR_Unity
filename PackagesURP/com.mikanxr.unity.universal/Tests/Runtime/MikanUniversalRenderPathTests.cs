using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.TestTools;

namespace MikanXR.Unity.Universal.Tests
{
	// The URP render path and the URP shaders, with no editor: cameras set up as a Mikan camera
	// object sets its own, rendered through the path, and read back.
	public class MikanUniversalRenderPathTests
	{
		private const int k_size = 128;
		private const float k_near = 0.1f;
		private const float k_far = 20f;

		private readonly List<Object> _created = new List<Object>();
		private RenderPipelineAsset _previousDefaultPipeline;
		private RenderPipelineAsset _previousQualityPipeline;
		private MikanUniversalRenderPath _path;

		[UnitySetUp]
		public IEnumerator SetUp()
		{
			_previousDefaultPipeline = GraphicsSettings.defaultRenderPipeline;
			_previousQualityPipeline = QualitySettings.renderPipeline;

			// A project on another pipeline gets URP for the length of a test
			if (!MikanUniversalSetup.IsUniversalActive)
			{
				var rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
				UniversalRenderPipelineAsset pipelineAsset = UniversalRenderPipelineAsset.Create(rendererData);
				_created.Add(rendererData);
				_created.Add(pipelineAsset);
				QualitySettings.renderPipeline = null;
				GraphicsSettings.defaultRenderPipeline = pipelineAsset;
			}

			MikanUniversalSetup.Install();
			_path = new MikanUniversalRenderPath();

			// The pipeline instance exists once a frame has rendered under the asset
			yield return null;
			yield return null;
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			foreach (Object created in _created)
			{
				if (created != null)
				{
					Object.Destroy(created);
				}
			}
			_created.Clear();

			GraphicsSettings.defaultRenderPipeline = _previousDefaultPipeline;
			QualitySettings.renderPipeline = _previousQualityPipeline;
			yield return null;
		}

		[UnityTest]
		public IEnumerator AClientTakesTheUniversalPathAndShaders()
		{
			var clientObject = new GameObject("client");
			_created.Add(clientObject);
			MikanClient client = clientObject.AddComponent<MikanClient>();

			Assert.IsInstanceOf<MikanUniversalRenderPath>(client.RenderPath);
			Assert.AreEqual(MikanUniversalSetup.PackDepthRGBA, MikanShaderLibrary.Find(MikanShaderLibrary.PackDepthRGBA).name);
			Assert.AreEqual(MikanUniversalSetup.StencilHoldout, MikanShaderLibrary.Find(MikanShaderLibrary.StencilHoldout).name);
			Assert.AreEqual(MikanUniversalSetup.ShadowCatcher, MikanShaderLibrary.Find(MikanShaderLibrary.ShadowCatcher).name);
			yield break;
		}

		[UnityTest]
		public IEnumerator ColorCarriesTheSceneOverATransparentClear()
		{
			Camera camera = CreateCamera(new Color(0f, 0f, 0f, 0f), out RenderTexture color);
			CreateLight(new Vector3(50f, -30f, 0f));
			CreateCube(new Vector3(0f, 0f, 5f));

			_path.RenderCamera(camera);

			Color center = ReadPixel(color, 0.5f, 0.5f);
			Color corner = ReadPixel(color, 0.05f, 0.05f);
			Assert.Greater(center.r + center.g + center.b, 0.1f, "the cube is lit");
			Assert.AreEqual(1f, center.a, 0.01f, "the cube is opaque");
			Assert.AreEqual(0f, corner.a, 0.01f, "the clear keeps alpha 0");
			yield break;
		}

		[UnityTest]
		public IEnumerator DepthPackFollowsDistanceAndTheColorsOrientation()
		{
			Camera camera = CreateCamera(new Color(0f, 0f, 0f, 0f), out RenderTexture color);
			RenderTexture depth = CreateTexture(0, RenderTextureReadWrite.Linear);
			CreateLight(new Vector3(50f, -30f, 0f));
			// A unit cube in the upper half of the picture, its front face 4.5 from the camera
			GameObject cube = CreateCube(new Vector3(0f, 1.2f, 5f));

			Material packMaterial = CreatePackMaterial();
			_path.SetDepthPack(camera, depth, packMaterial);
			_path.RenderCamera(camera);

			Vector3 onCube = camera.WorldToViewportPoint(new Vector3(0f, 1.2f, 4.5f));
			Assert.AreEqual(1f, ReadPixel(color, onCube.x, onCube.y).a, 0.01f, "the cube is where the camera says");
			Assert.AreEqual(Normalized(4.5f), Unpack(ReadPixel(depth, onCube.x, onCube.y)), 0.002f, "depth at the cube");
			Assert.Greater(Unpack(ReadPixel(depth, onCube.x, 1f - onCube.y)), 0.99f, "far depth below the cube");

			cube.transform.position = new Vector3(0f, 1.2f, 10f);
			_path.RenderCamera(camera);
			onCube = camera.WorldToViewportPoint(new Vector3(0f, 1.2f, 9.5f));
			Assert.AreEqual(Normalized(9.5f), Unpack(ReadPixel(depth, onCube.x, onCube.y)), 0.002f, "depth follows the cube");

			// With the pack off the target keeps what it held
			cube.transform.position = new Vector3(0f, 1.2f, 3f);
			_path.SetDepthPack(camera, null, null);
			_path.RenderCamera(camera);
			Assert.AreEqual(Normalized(9.5f), Unpack(ReadPixel(depth, onCube.x, onCube.y)), 0.002f, "the pack stopped");
			yield break;
		}

		[UnityTest]
		public IEnumerator AHoldoutShowsInDepthAndNotInColor()
		{
			Camera camera = CreateCamera(new Color(0f, 0f, 0f, 0f), out RenderTexture color);
			RenderTexture depth = CreateTexture(0, RenderTextureReadWrite.Linear);
			CreateLight(new Vector3(50f, -30f, 0f));
			CreateCube(new Vector3(0f, 0f, 8f));

			// A holdout in front of the left half of the cube
			GameObject holdout = GameObject.CreatePrimitive(PrimitiveType.Quad);
			_created.Add(holdout);
			holdout.transform.position = new Vector3(-0.5f, 0f, 4f);
			Material holdoutMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.StencilHoldout);
			Assert.IsNotNull(holdoutMaterial);
			_created.Add(holdoutMaterial);
			holdout.GetComponent<MeshRenderer>().sharedMaterial = holdoutMaterial;

			_path.SetDepthPack(camera, depth, CreatePackMaterial());
			_path.RenderCamera(camera);

			Vector3 behindHoldout = camera.WorldToViewportPoint(new Vector3(-0.25f, 0f, 7.5f));
			Vector3 besideHoldout = camera.WorldToViewportPoint(new Vector3(0.25f, 0f, 7.5f));
			Assert.AreEqual(0f, ReadPixel(color, behindHoldout.x, behindHoldout.y).a, 0.01f, "the holdout rejects the cube");
			Assert.AreEqual(1f, ReadPixel(color, besideHoldout.x, besideHoldout.y).a, 0.01f, "the cube shows beside it");
			Assert.AreEqual(Normalized(4f), Unpack(ReadPixel(depth, behindHoldout.x, behindHoldout.y)), 0.002f, "the holdout's depth");
			Assert.AreEqual(Normalized(7.5f), Unpack(ReadPixel(depth, besideHoldout.x, besideHoldout.y)), 0.002f, "the cube's depth");
			yield break;
		}

		[UnityTest]
		public IEnumerator TheShadowRatioIsTheCatchersShadowAndWhiteElsewhere()
		{
			const float shadowStrength = 0.7f;

			Camera camera = CreateCamera(Color.white, out RenderTexture shadowed);
			camera.transform.position = new Vector3(0f, 4f, -6f);
			camera.transform.LookAt(new Vector3(0f, 0f, -1f));
			RenderTexture unshadowed = CreateTexture(24, RenderTextureReadWrite.Default);
			RenderTexture ratio = CreateTexture(0, RenderTextureReadWrite.Linear);

			// The light falls down and toward the camera, so the cube's shadow lies in front of it
			Light light = CreateLight(Vector3.zero);
			light.transform.rotation = Quaternion.LookRotation(new Vector3(0f, -1f, -1f));
			light.shadows = LightShadows.Hard;
			CreateCube(new Vector3(0f, 1.5f, 0f));

			GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
			_created.Add(floor);
			Material catcherMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.ShadowCatcher);
			Assert.IsNotNull(catcherMaterial);
			_created.Add(catcherMaterial);
			catcherMaterial.SetFloat("_ShadowStrength", shadowStrength);
			MeshRenderer floorRenderer = floor.GetComponent<MeshRenderer>();
			floorRenderer.sharedMaterial = catcherMaterial;
			floorRenderer.shadowCastingMode = ShadowCastingMode.Off;

			camera.targetTexture = shadowed;
			_path.RenderCamera(camera);
			camera.targetTexture = unshadowed;
			_path.RenderUnshadowed(camera);

			Material divideMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.ShadowDivide);
			Assert.IsNotNull(divideMaterial);
			_created.Add(divideMaterial);
			divideMaterial.SetTexture("_MikanReferenceTex", unshadowed);
			Graphics.Blit(shadowed, ratio, divideMaterial);

			Vector3 inShadow = camera.WorldToViewportPoint(new Vector3(0f, 0f, -1.5f));
			Vector3 inLight = camera.WorldToViewportPoint(new Vector3(2.5f, 0f, -1.5f));
			Assert.AreEqual(1f, ReadPixel(unshadowed, inShadow.x, inShadow.y).r, 0.02f, "the catcher writes 1 without shadows");
			Assert.AreEqual(1f - shadowStrength, ReadPixel(ratio, inShadow.x, inShadow.y).r, 0.05f, "the shadow's survival");
			Assert.AreEqual(1f, ReadPixel(ratio, inLight.x, inLight.y).r, 0.02f, "white outside the shadow");
			Assert.IsTrue(camera.GetUniversalAdditionalCameraData().renderShadows, "shadows are back on");
			yield break;
		}

		[UnityTest]
		public IEnumerator ThePackagesUnlitShadersDrawUnderUniversal()
		{
			Camera camera = CreateCamera(new Color(0f, 0f, 0f, 0f), out RenderTexture color);

			GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
			_created.Add(quad);
			quad.transform.position = new Vector3(0f, 0f, 3f);
			Material unlitMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.UnlitColor);
			Assert.IsNotNull(unlitMaterial);
			_created.Add(unlitMaterial);
			unlitMaterial.SetColor("_Color", Color.red);
			quad.GetComponent<MeshRenderer>().sharedMaterial = unlitMaterial;

			_path.RenderCamera(camera);

			Color center = ReadPixel(color, 0.5f, 0.5f);
			Assert.Greater(center.r, 0.9f);
			Assert.Less(center.g, 0.1f);
			yield break;
		}

		// A camera as MikanCameraObject.CreateRenderCamera makes one
		private Camera CreateCamera(Color clearColor, out RenderTexture target)
		{
			var cameraObject = new GameObject("camera");
			_created.Add(cameraObject);

			Camera camera = cameraObject.AddComponent<Camera>();
			camera.enabled = false;
			camera.clearFlags = CameraClearFlags.SolidColor;
			camera.backgroundColor = clearColor;
			camera.allowHDR = false;
			camera.allowMSAA = false;
			camera.useOcclusionCulling = false;
			camera.forceIntoRenderTexture = true;
			camera.nearClipPlane = k_near;
			camera.farClipPlane = k_far;
			camera.fieldOfView = 60f;

			target = CreateTexture(24, RenderTextureReadWrite.Default);
			camera.targetTexture = target;
			MikanUniversalRenderPath.Configure(camera);

			return camera;
		}

		private RenderTexture CreateTexture(int depthBits, RenderTextureReadWrite readWrite)
		{
			var texture = new RenderTexture(k_size, k_size, depthBits, RenderTextureFormat.ARGB32, readWrite)
			{
				antiAliasing = 1,
				useMipMap = false
			};
			texture.Create();
			_created.Add(texture);

			return texture;
		}

		private Light CreateLight(Vector3 eulerAngles)
		{
			var lightObject = new GameObject("light");
			_created.Add(lightObject);
			lightObject.transform.eulerAngles = eulerAngles;

			Light light = lightObject.AddComponent<Light>();
			light.type = LightType.Directional;

			return light;
		}

		private GameObject CreateCube(Vector3 position)
		{
			GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
			_created.Add(cube);
			cube.transform.position = position;

			return cube;
		}

		private Material CreatePackMaterial()
		{
			Material packMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.PackDepthRGBA);
			Assert.IsNotNull(packMaterial);
			_created.Add(packMaterial);
			packMaterial.SetFloat("_MikanZNear", k_near);
			packMaterial.SetFloat("_MikanZFar", k_far);

			return packMaterial;
		}

		private static float Normalized(float eyeDepth)
		{
			return (eyeDepth - k_near) / (k_far - k_near);
		}

		// The editor's decode of PACK_DEPTH_RGBA
		private static float Unpack(Color packed)
		{
			return packed.r + packed.g / 255f + packed.b / 65025f + packed.a / 16581375f;
		}

		private static Color ReadPixel(RenderTexture texture, float u, float v)
		{
			RenderTexture previous = RenderTexture.active;
			RenderTexture.active = texture;
			var readback = new Texture2D(texture.width, texture.height, TextureFormat.RGBAFloat, false, true);
			readback.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
			readback.Apply();
			RenderTexture.active = previous;

			Color pixel = readback.GetPixel(
				Mathf.Clamp(Mathf.FloorToInt(u * texture.width), 0, texture.width - 1),
				Mathf.Clamp(Mathf.FloorToInt(v * texture.height), 0, texture.height - 1));
			Object.Destroy(readback);

			return pixel;
		}
	}
}
