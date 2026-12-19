using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace MikanXR.Unity.Universal
{
	// Makes URP the client's default while URP is the active pipeline: a client no host set a
	// render path on renders through MikanUniversalRenderPath, and the three shaders that differ
	// under URP resolve to their URP forms. Under any other pipeline both hooks step aside.
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public static class MikanUniversalSetup
	{
		public const string PackDepthRGBA = "MikanXR/PackDepthRGBAURP";
		public const string StencilHoldout = "MikanXR/StencilHoldoutURP";
		public const string ShadowCatcher = "MikanXR/ShadowCatcherURP";

		private static MikanUniversalRenderPath s_renderPath;

		public static bool IsUniversalActive => GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset;

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
		public static void Install()
		{
			MikanClient.DefaultRenderPathFactory = CreateRenderPath;
			MikanShaderLibrary.ShaderNameResolver = ResolveShaderName;
		}

		// One path serves every client: it keeps its state per camera
		private static IMikanRenderPath CreateRenderPath()
		{
			if (!IsUniversalActive)
			{
				return null;
			}

			s_renderPath ??= new MikanUniversalRenderPath();
			return s_renderPath;
		}

		private static string ResolveShaderName(string shaderName)
		{
			if (!IsUniversalActive)
			{
				return shaderName;
			}

			switch (shaderName)
			{
			case MikanShaderLibrary.PackDepthRGBA:
				return PackDepthRGBA;
			case MikanShaderLibrary.StencilHoldout:
				return StencilHoldout;
			case MikanShaderLibrary.ShadowCatcher:
				return ShadowCatcher;
			default:
				return shaderName;
			}
		}
	}
}
