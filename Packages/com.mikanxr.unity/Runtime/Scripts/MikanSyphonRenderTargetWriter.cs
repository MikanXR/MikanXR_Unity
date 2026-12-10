#if MIKAN_KLAK_SYPHON && (UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX)
using System;
using System.Collections.Generic;
using Klak.Syphon.Interop;
using UnityEngine;

namespace MikanXR.Unity
{
	// The client side of the shared texture seam over KlakSyphon. One Syphon server per buffer
	// per camera, named as the editor expects. The servers are KlakSyphon's plugin objects
	// with no SyphonServer component around them. Each camera's buffers are copied in right
	// after that camera renders, and the servers tell their clients of the frame when it is
	// published, which the frame publisher does once the GPU has finished the copies.
	//
	// A server's texture is BGRA, sRGB in a linear color space project. Color is drawn into a
	// target of the same encoding, which leaves it sRGB encoded as the editor expects of an
	// 8-bit client. The packed depth and the shadow ratio are raw bytes, so they are drawn
	// into a linear target, and the copy from either target moves the bytes as they are.
	public class MikanSyphonRenderTargetWriter : MikanRenderTargetWriter, IMikanRenderTargetPublisher
	{
		private class CameraTextures
		{
			public Texture color;
			public Texture depth;
			public Texture shadow;
		}

		private class Server
		{
			public PluginServer plugin;
			public Texture2D texture;
		}

		private class CameraServers
		{
			public Server color;
			public Server depth;
			public Server shadow;
		}

		private readonly MikanClient _client;
		private readonly Dictionary<int, CameraTextures> _textures = new Dictionary<int, CameraTextures>();
		private readonly Dictionary<int, CameraServers> _servers = new Dictionary<int, CameraServers>();

		public MikanSyphonRenderTargetWriter(MikanClient client)
		{
			_client = client;
		}

		public override void SetTextures(int cameraId, Texture color, Texture depth, Texture shadow)
		{
			if (!_textures.TryGetValue(cameraId, out CameraTextures textures))
			{
				textures = new CameraTextures();
				_textures[cameraId] = textures;
			}

			textures.color = color;
			textures.depth = depth;
			textures.shadow = shadow;
		}

		public override void OnCameraRendered(int cameraId)
		{
			if (!_textures.TryGetValue(cameraId, out CameraTextures textures) ||
				!_servers.TryGetValue(cameraId, out CameraServers servers))
			{
				return;
			}

			Copy(servers.color, textures.color, RenderTextureReadWrite.Default);
			Copy(servers.depth, textures.depth, RenderTextureReadWrite.Linear);
			Copy(servers.shadow, textures.shadow, RenderTextureReadWrite.Linear);
		}

		public MikanAPIResult PublishRenderTargetTextures(int cameraId, long frameIndex)
		{
			if (!_servers.TryGetValue(cameraId, out CameraServers servers))
			{
				return MikanAPIResult.RequestFailed;
			}

			servers.color.plugin.PublishTexture();
			servers.depth?.plugin.PublishTexture();
			servers.shadow?.plugin.PublishTexture();

			return MikanAPIResult.Success;
		}

		public override MikanAPIResult AllocateRenderTargetTextures(int cameraId, ref MikanRenderTargetDescriptor descriptor)
		{
			if (!_textures.TryGetValue(cameraId, out CameraTextures textures) || textures.color == null)
			{
				_client.Log(MikanLogLevel.Error, $"MikanSyphonRenderTargetWriter: no color texture registered for camera {cameraId}");
				return MikanAPIResult.InvalidParam;
			}

			FreeRenderTargetTextures(cameraId);

			// The plugin makes a server's texture sRGB or not by this switch, read when the
			// server is created
			if (QualitySettings.activeColorSpace == ColorSpace.Linear)
			{
				PluginCommon.EnableColorSpaceConversion();
			}
			else
			{
				PluginCommon.DisableColorSpaceConversion();
			}

			// A Syphon server carries 8-bit BGRA only, and depth from a managed client is the
			// packed RGBA encoding, so the editor is told those whatever was asked for
			descriptor.color_buffer_type = MikanColorBufferType.RGBA32;
			descriptor.depth_buffer_type = descriptor.depth_buffer_type != MikanDepthBufferType.NODEPTH && textures.depth != null
				? MikanDepthBufferType.PACK_DEPTH_RGBA
				: MikanDepthBufferType.NODEPTH;
			descriptor.shadow_buffer_type = descriptor.shadow_buffer_type != MikanShadowBufferType.NOSHADOW && textures.shadow != null
				? MikanShadowBufferType.RGBA32
				: MikanShadowBufferType.NOSHADOW;
			descriptor.graphicsAPI = CurrentGraphicsApi();

			string clientId = _client.API.GetClientUniqueID();
			var servers = new CameraServers();
			servers.color = CreateServer(SenderName(clientId, cameraId, "color"), textures.color);
			if (descriptor.depth_buffer_type != MikanDepthBufferType.NODEPTH)
			{
				servers.depth = CreateServer(SenderName(clientId, cameraId, "depth"), textures.depth);
			}
			if (descriptor.shadow_buffer_type != MikanShadowBufferType.NOSHADOW)
			{
				servers.shadow = CreateServer(SenderName(clientId, cameraId, "shadow"), textures.shadow);
			}

			if (servers.color == null)
			{
				DestroyServers(servers);
				_client.Log(MikanLogLevel.Error, $"MikanSyphonRenderTargetWriter: failed to start the Syphon server for camera {cameraId}");
				return MikanAPIResult.RequestFailed;
			}

			_servers[cameraId] = servers;

			return MikanAPIResult.Success;
		}

		public override MikanAPIResult FreeRenderTargetTextures(int cameraId)
		{
			if (_servers.TryGetValue(cameraId, out CameraServers servers))
			{
				_servers.Remove(cameraId);
				DestroyServers(servers);
			}

			return MikanAPIResult.Success;
		}

		public override MikanAPIResult WriteColorRenderTargetTexture(int cameraId, IntPtr apiTexturePtr)
		{
			return HasServer(cameraId, servers => servers.color) ? MikanAPIResult.Success : MikanAPIResult.RequestFailed;
		}

		public override MikanAPIResult WriteDepthRenderTargetTexture(int cameraId, IntPtr apiTexturePtr, float zNear, float zFar)
		{
			return HasServer(cameraId, servers => servers.depth) ? MikanAPIResult.Success : MikanAPIResult.RequestFailed;
		}

		public override MikanAPIResult WriteShadowRenderTargetTexture(int cameraId, IntPtr apiTexturePtr)
		{
			return HasServer(cameraId, servers => servers.shadow) ? MikanAPIResult.Success : MikanAPIResult.RequestFailed;
		}

		public override bool IsAllocated(int cameraId)
		{
			return _servers.ContainsKey(cameraId);
		}

		public override void FreeAll()
		{
			var cameraIds = new List<int>(_servers.Keys);
			foreach (int cameraId in cameraIds)
			{
				FreeRenderTargetTextures(cameraId);
			}
		}

		private bool HasServer(int cameraId, Func<CameraServers, Server> select)
		{
			return _servers.TryGetValue(cameraId, out CameraServers servers) && select(servers) != null;
		}

		private static Server CreateServer(string serverName, Texture source)
		{
			(PluginServer plugin, Texture2D texture) = PluginServer.CreateWithBackedTexture(serverName, source.width, source.height);
			if (plugin == null || texture == null)
			{
				plugin?.Dispose();
				return null;
			}

			texture.hideFlags = HideFlags.DontSave;

			return new Server() { plugin = plugin, texture = texture };
		}

		private static void DestroyServers(CameraServers servers)
		{
			DestroyServer(servers.color);
			DestroyServer(servers.depth);
			DestroyServer(servers.shadow);
		}

		private static void DestroyServer(Server server)
		{
			if (server == null)
			{
				return;
			}

			server.plugin.Dispose();
			UnityEngine.Object.Destroy(server.texture);
		}

		// Draws the source into a BGRA target of the wanted encoding and copies that into the
		// server's texture. A source the camera has since resized waits for the servers to be
		// allocated again.
		private static void Copy(Server server, Texture source, RenderTextureReadWrite readWrite)
		{
			if (server == null || source == null ||
				source.width != server.texture.width || source.height != server.texture.height)
			{
				return;
			}

			RenderTexture target = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.BGRA32, readWrite);
			Graphics.Blit(source, target);
			Graphics.CopyTexture(target, server.texture);
			RenderTexture.ReleaseTemporary(target);
		}
	}
}
#endif
