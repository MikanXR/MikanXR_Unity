using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace MikanXR.Unity
{
	// What differs between render pipelines in a Mikan camera's frame: when the frame may render,
	// how a Unity camera renders, how the depth pack rides on the color render, and how the
	// unshadowed half of the shadow pair turns shadows off. The built-in pipeline's path is the
	// default. A host on a scriptable pipeline installs its own through MikanClient.SetRenderPath.
	public interface IMikanRenderPath
	{
		// Sets up a Mikan camera's two Unity cameras for the pipeline, and undoes it
		void Attach(MikanCameraObject cameraObject);
		void Detach(MikanCameraObject cameraObject);

		// Renders the camera's frame through MikanCameraObject.RenderNow, at once or later in the
		// same frame when the pipeline only renders from inside its own loop
		void RequestRender(MikanCameraObject cameraObject, long frameIndex);

		void RenderCamera(Camera camera);

		// Packs the camera's depth through the material into the target as part of the camera's
		// render. A null target stops it.
		void SetDepthPack(Camera camera, RenderTexture depthTarget, Material packMaterial);

		// Renders the camera with shadows off and everything else as it was
		void RenderUnshadowed(Camera camera);

		// A spot light's intensity in the pipeline's own measure, from the fixture's on-axis
		// candela. The world scale is Unity units per Mikan meter. A path that says nothing gets
		// the built-in pipeline's answer.
		float GetSpotLightIntensity(float candela, float worldScale)
		{
			return MikanBuiltinRenderPath.SpotLightIntensityFromCandela(candela);
		}
	}

	public class MikanBuiltinRenderPath : IMikanRenderPath
	{
		// The built-in pipeline's light intensity has no unit, and its spot lights fall off against
		// their own range rather than with distance, so a fixture's candela cannot become a lit
		// surface's brightness. This many candela map to an intensity of one, tuned for a small LED
		// fixture to show against a scene's own key light, and the client's intensity scale takes
		// it from there.
		public const float k_candelaPerUnitIntensity = 5f;

		public static float SpotLightIntensityFromCandela(float candela)
		{
			return candela / k_candelaPerUnitIntensity;
		}

		private readonly Dictionary<Camera, CommandBuffer> _depthPacks = new Dictionary<Camera, CommandBuffer>();

		public void Attach(MikanCameraObject cameraObject)
		{
			// The screen-space directional shadows resolve against the shadow camera's depth texture
			cameraObject.ShadowCamera.depthTextureMode = DepthTextureMode.Depth;
		}

		public void Detach(MikanCameraObject cameraObject)
		{
			SetDepthPack(cameraObject.RenderCamera, null, null);
		}

		public void RequestRender(MikanCameraObject cameraObject, long frameIndex)
		{
			cameraObject.RenderNow(frameIndex);
		}

		public void RenderCamera(Camera camera)
		{
			camera.Render();
		}

		public void SetDepthPack(Camera camera, RenderTexture depthTarget, Material packMaterial)
		{
			if (_depthPacks.TryGetValue(camera, out CommandBuffer commands))
			{
				if (camera != null)
				{
					camera.RemoveCommandBuffer(CameraEvent.AfterEverything, commands);
				}
				commands.Release();
				_depthPacks.Remove(camera);
			}

			if (camera == null)
			{
				return;
			}

			// The pack runs inside the camera's render, where the camera depth texture is the one
			// this camera produced, and that texture is only rendered while it is wanted
			camera.depthTextureMode = depthTarget != null ? DepthTextureMode.Depth : DepthTextureMode.None;
			if (depthTarget == null)
			{
				return;
			}

			commands = new CommandBuffer() { name = "MikanXR pack depth" };
			commands.Blit(BuiltinRenderTextureType.None, depthTarget, packMaterial);
			camera.AddCommandBuffer(CameraEvent.AfterEverything, commands);
			_depthPacks[camera] = commands;
		}

		public void RenderUnshadowed(Camera camera)
		{
			// The one global switch, restored at once
			ShadowQuality shadowQuality = QualitySettings.shadows;
			QualitySettings.shadows = ShadowQuality.Disable;
			camera.Render();
			QualitySettings.shadows = shadowQuality;
		}
	}
}
