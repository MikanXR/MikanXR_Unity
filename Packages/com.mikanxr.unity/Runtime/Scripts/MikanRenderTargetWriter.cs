using System;
using UnityEngine;

namespace MikanXR.Unity
{
	// The client side of the shared texture seam inside a Unity host: one sender per buffer
	// per camera, named as the editor expects, fed from the render textures the camera object
	// registers. The transport is the platform's, Spout on Windows and Syphon on macOS.
	public abstract class MikanRenderTargetWriter : IMikanRenderTargetWriter
	{
		// The writer for the platform the host runs on
		public static MikanRenderTargetWriter Create(MikanClient client)
		{
#if UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
#if MIKAN_KLAK_SYPHON
			return new MikanSyphonRenderTargetWriter(client);
#else
			client.Log(MikanLogLevel.Error,
				"MikanRenderTargetWriter: publishing on macOS needs the jp.keijiro.klak.syphon package in the project");
			return new MikanSpoutRenderTargetWriter(client);
#endif
#else
			return new MikanSpoutRenderTargetWriter(client);
#endif
		}

		public static MikanClientGraphicsApi CurrentGraphicsApi()
		{
			switch (SystemInfo.graphicsDeviceType)
			{
			case UnityEngine.Rendering.GraphicsDeviceType.Direct3D11:
				return MikanClientGraphicsApi.Direct3D11;
			case UnityEngine.Rendering.GraphicsDeviceType.Direct3D12:
				return MikanClientGraphicsApi.Direct3D12;
			case UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore:
				return MikanClientGraphicsApi.OpenGL;
			case UnityEngine.Rendering.GraphicsDeviceType.Vulkan:
				return MikanClientGraphicsApi.Vulkan;
			case UnityEngine.Rendering.GraphicsDeviceType.Metal:
				return MikanClientGraphicsApi.Metal;
			default:
				return MikanClientGraphicsApi.UNKNOWN;
			}
		}

		public static string SenderName(string clientId, int cameraId, string bufferName)
		{
			return $"{clientId}_camera{cameraId}_{bufferName}";
		}

		// The textures the camera's senders carry. Set before allocating, and again whenever
		// the camera recreates them.
		public abstract void SetTextures(int cameraId, Texture color, Texture depth, Texture shadow);

		// Called once a camera's render has filled its textures, before the frame is queued
		// for publishing
		public abstract void OnCameraRendered(int cameraId);

		public abstract bool IsAllocated(int cameraId);
		public abstract void FreeAll();

		public abstract MikanAPIResult AllocateRenderTargetTextures(int cameraId, ref MikanRenderTargetDescriptor descriptor);
		public abstract MikanAPIResult FreeRenderTargetTextures(int cameraId);
		public abstract MikanAPIResult WriteColorRenderTargetTexture(int cameraId, IntPtr apiTexturePtr);
		public abstract MikanAPIResult WriteDepthRenderTargetTexture(int cameraId, IntPtr apiTexturePtr, float zNear, float zFar);
		public abstract MikanAPIResult WriteShadowRenderTargetTexture(int cameraId, IntPtr apiTexturePtr);
	}
}
