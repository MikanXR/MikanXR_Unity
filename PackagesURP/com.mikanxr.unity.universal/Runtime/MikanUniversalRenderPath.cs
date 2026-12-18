using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace MikanXR.Unity.Universal
{
	// The Mikan cameras under URP. A camera renders at once through a single camera render
	// request, which URP runs outside its own frame loop, so a frame renders and publishes in
	// the same LateUpdate as under the built-in pipeline. The depth pack is a render pass
	// enqueued on the camera's renderer as that request begins the camera.
	public class MikanUniversalRenderPath : IMikanRenderPath
	{
		private readonly Dictionary<Camera, DepthPackPass> _depthPacks = new Dictionary<Camera, DepthPackPass>();
		private readonly UniversalRenderPipeline.SingleCameraRequest _request = new UniversalRenderPipeline.SingleCameraRequest();
		private bool _listening;

		public void Attach(MikanCameraObject cameraObject)
		{
			Configure(cameraObject.RenderCamera);
			Configure(cameraObject.ShadowCamera);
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
			_request.destination = camera.targetTexture;
			if (_request.destination == null || !RenderPipeline.SupportsRenderRequest(camera, _request))
			{
				return;
			}

			RenderPipeline.SubmitRenderRequest(camera, _request);
			_request.destination = null;
		}

		public void SetDepthPack(Camera camera, RenderTexture depthTarget, Material packMaterial)
		{
			if (ReferenceEquals(camera, null))
			{
				return;
			}

			if (_depthPacks.TryGetValue(camera, out DepthPackPass depthPack))
			{
				depthPack.Release();
				_depthPacks.Remove(camera);
			}

			if (camera != null)
			{
				// URP makes the depth texture only for a camera that asks for it
				camera.GetUniversalAdditionalCameraData().requiresDepthOption =
					depthTarget != null ? CameraOverrideOption.On : CameraOverrideOption.Off;

				if (depthTarget != null)
				{
					_depthPacks[camera] = new DepthPackPass(depthTarget, packMaterial);
				}
			}

			SetListening(_depthPacks.Count > 0);
		}

		public void RenderUnshadowed(Camera camera)
		{
			UniversalAdditionalCameraData cameraData = camera.GetUniversalAdditionalCameraData();
			cameraData.renderShadows = false;
			try
			{
				RenderCamera(camera);
			}
			finally
			{
				cameraData.renderShadows = true;
			}
		}

		// URP's punctual lights fall off with the square of the distance in Unity units, and a
		// light of intensity one lights a surface one unit away as a directional light of one
		// does. So a fixture's candela over the square of a distance in meters, its lux there,
		// becomes a brightness once a lux level is named as an intensity of one: a well lit room.
		// The world scale stretches the distances, so the intensity grows by its square.
		public const float k_luxPerUnitIntensity = 500f;

		public float GetSpotLightIntensity(float candela, float worldScale)
		{
			return candela * worldScale * worldScale / k_luxPerUnitIntensity;
		}

		// A Mikan camera renders the scene as it is, to its own texture: no post-processing or
		// anti-aliasing of the host's, no headset, and no depth or color texture until the depth
		// pack asks for one
		public static void Configure(Camera camera)
		{
			UniversalAdditionalCameraData cameraData = camera.GetUniversalAdditionalCameraData();
			cameraData.renderPostProcessing = false;
			cameraData.antialiasing = AntialiasingMode.None;
			cameraData.renderShadows = true;
			cameraData.requiresDepthOption = CameraOverrideOption.Off;
			cameraData.requiresColorOption = CameraOverrideOption.Off;
			cameraData.stopNaN = false;
			cameraData.dithering = false;
			cameraData.allowXRRendering = false;
		}

		private void SetListening(bool listening)
		{
			if (listening == _listening)
			{
				return;
			}

			_listening = listening;
			if (listening)
			{
				RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
			}
			else
			{
				RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
			}
		}

		// URP empties a renderer's pass queue once the camera has rendered, so the pass goes on
		// again for every render
		private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
		{
			if (_depthPacks.TryGetValue(camera, out DepthPackPass depthPack))
			{
				camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(depthPack);
			}
		}

		// Packs the camera depth texture into the Mikan depth target once the camera has rendered,
		// while that texture is still the one this camera produced
		private class DepthPackPass : ScriptableRenderPass
		{
			private class PassData
			{
				public TextureHandle source;
				public Material material;
			}

			private readonly RTHandle _target;
			private readonly Material _material;

			public DepthPackPass(RenderTexture target, Material material)
			{
				_target = RTHandles.Alloc(target);
				_material = material;
				renderPassEvent = RenderPassEvent.AfterRendering;
				ConfigureInput(ScriptableRenderPassInput.Depth);
			}

			// Frees the handle and leaves the render texture to its owner
			public void Release()
			{
				_target.Release();
			}

			public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
			{
				UniversalResourceData resources = frameData.Get<UniversalResourceData>();
				TextureHandle source = resources.cameraDepthTexture;
				if (_material == null || !source.IsValid())
				{
					return;
				}

				TextureHandle target = renderGraph.ImportTexture(_target);
				using (var builder = renderGraph.AddRasterRenderPass<PassData>("MikanXR pack depth", out PassData passData))
				{
					passData.source = source;
					passData.material = _material;

					builder.UseTexture(source);
					builder.SetRenderAttachment(target, 0);
					builder.SetRenderFunc((PassData data, RasterGraphContext context) =>
					{
						Blitter.BlitTexture(context.cmd, data.source, new Vector4(1f, 1f, 0f, 0f), data.material, 0);
					});
				}
			}
		}
	}
}
