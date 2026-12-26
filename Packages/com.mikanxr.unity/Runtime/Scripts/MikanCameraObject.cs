using UnityEngine;
using UnityEngine.Rendering;

namespace MikanXR.Unity
{
	// A Mikan camera: this object's transform is the camera's stage-relative pose, so it sits
	// under its stage object and the stage's placement in the host scene carries it. Two disabled
	// Unity cameras on children render on demand with the projection the editor's intrinsics
	// describe: the color camera into the color texture (with the depth pack riding on its
	// command buffer), and the shadow camera into the shadow texture. The Spout senders capture
	// all three.
	//
	// The shadow pass is the Unreal plugin's: the scene renders twice into white-cleared targets,
	// with shadows and without, and the shadow texture is the ratio. The stencils carry the
	// catcher material for those renders, which writes light survival and exactly 1 without
	// shadows, so they come through as their shadow while everything else, rendered the same
	// way both times, divides out to white. The host's own materials are never touched.
	//
	// Pacing follows the editor's frame sync mode: a video-frame synced camera renders once per
	// MikanCameraNewFrameEvent and publishes that frame's index, a free-running one renders on
	// its own clock, capped at the video rate, while the editor's compositor runs for it. Either
	// way each render also takes the next client frame index of its camera from the client.
	[DefaultExecutionOrder(900)]
	public class MikanCameraObject : MikanTransformObject
	{
		private const float k_defaultFreeRunningRate = 30f;
		private const long k_freeRunningFrameIndex = -1;
		// The span of the active camera's frustum helper in meters, as the editor clamps the
		// frustum of a camera it has selected
		private const float k_activeFrustumMinNear = 0.1f;
		private const float k_activeFrustumMaxFar = 2f;

		private Camera _camera;
		private Camera _shadowCamera;
		private MikanCameraVisualizer _visualizer;
		private RenderTexture _colorTexture;
		private RenderTexture _depthTexture;
		private RenderTexture _shadowTexture;
		private RenderTexture _shadowedTexture;
		private RenderTexture _unshadowedTexture;
		private Material _packDepthMaterial;
		private Material _shadowDivideMaterial;
		private IMikanRenderPath _renderPath;

		// The last camera state the editor sent
		private bool _hasState = false;
		private Vector2Int _pixelSize = Vector2Int.zero;
		private Vector2Int _auxPixelSize = Vector2Int.zero;
		private Vector2 _zBounds = new Vector2(0.1f, 20f);
		private float _appliedWorldScale = 1f;

		private bool _compositorRunning = false;
		private bool _isActiveCamera = false;
		private bool _allocated = false;
		private bool _allocationInFlight = false;

		private bool _frameDirty = false;
		private long _pendingFrameIndex = k_freeRunningFrameIndex;
		private float _freeRunningInterval = 1f / k_defaultFreeRunningRate;
		private float _lastRenderTime = -1f;
		private long _renderCount = 0;

		public MikanCameraComponentValues CameraValues => TransformValues as MikanCameraComponentValues;
		public Camera RenderCamera => _camera;
		public Camera ShadowCamera => _shadowCamera;
		public RenderTexture ColorTexture => _colorTexture;
		public RenderTexture DepthTexture => _depthTexture;
		public RenderTexture ShadowTexture => _shadowTexture;
		// The shadowed render the shadow texture is divided from, for diagnostics
		public RenderTexture ShadowedTexture => _shadowedTexture;
		public bool IsAllocated => _allocated;
		public bool CompositorRunning => _compositorRunning;
		public long RenderCount => _renderCount;
		public Vector2Int PixelSize => _pixelSize;

		// A camera lives under its stage rather than its transform parent
		public override int DesiredParentId => CameraValues != null && CameraValues.stage_id != (int)MikanConstants.InvalidMikanID
			? CameraValues.stage_id
			: base.DesiredParentId;

		public override bool IsParentField(string fieldName)
		{
			return fieldName == "stage_id" || base.IsParentField(fieldName);
		}

		public void SetFrustumVisible(bool visible)
		{
			_visualizer?.SetVisible(visible);
		}

		// Whether the current scene is shot through this camera, which picks the helper it draws
		public void SetActiveCamera(bool active)
		{
			if (_isActiveCamera != active)
			{
				_isActiveCamera = active;
				if (_hasState)
				{
					RebuildVisualizer();
				}
			}
		}

		public override void HideHelpersForRender()
		{
			_visualizer?.BeginRender();
		}

		public override void RestoreHelpers()
		{
			_visualizer?.EndRender();
		}

		public bool IsVideoFrameSynced
		{
			get
			{
				if (CameraValues == null)
				{
					return true;
				}

				switch (CameraValues.frame_sync_mode)
				{
				case MikanCameraFrameSyncMode.VideoFrame:
					return true;
				case MikanCameraFrameSyncMode.FreeRunning:
					return false;
				default:
					return CameraValues.pose_driven_per_frame;
				}
			}
		}

		// The shadow buffer exists while stencils render as holdouts and the divide shader
		// resolved; without stencils there is nothing to catch a shadow
		private bool WantsShadowBuffer => Client.RenderStencils && Client.RenderShadows && _shadowDivideMaterial != null;

		// The depth buffer exists while the client asks for it and the pack shader resolved
		private bool WantsDepthBuffer => Client.RenderDepth && _packDepthMaterial != null;

		public override void Bind(MikanClient client, string systemName, int componentId, MikanComponentValues values)
		{
			base.Bind(client, systemName, componentId, values);

			_camera = CreateRenderCamera("Render Camera", new Color(0f, 0f, 0f, 0f));
			_shadowCamera = CreateRenderCamera("Shadow Camera", Color.white);
			_renderPath = client.RenderPath;
			_renderPath.Attach(this);

			_shadowDivideMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.ShadowDivide);
			if (_shadowDivideMaterial == null)
			{
				client.Log(MikanLogLevel.Warning, "MikanCameraObject: shadow divide shader not found, publishing no shadow buffer");
			}

			var visualizerObject = new GameObject("Frustum");
			visualizerObject.transform.SetParent(transform, false);
			_visualizer = visualizerObject.AddComponent<MikanCameraVisualizer>();
			_visualizer.Initialize();
			_visualizer.SetVisible(client.ShowCameraFrustums);

			_packDepthMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.PackDepthRGBA);

			// A camera bound while the compositor already runs hears no event until something
			// changes, so its state is pulled once
			client.SendRequest(new GetCameraProperties() { camera_id = componentId }, response =>
			{
				if (this == null || !IsBound)
				{
					return;
				}

				if (response is MikanCameraPropertiesResponse properties && response.resultCode == MikanAPIResult.Success)
				{
					ApplyState(properties.camera_position, properties.camera_forward, properties.camera_up,
						properties.pixel_size, properties.aux_pixel_size, properties.focal_length,
						properties.principal_point, properties.z_bounds);
					_compositorRunning = properties.compositor_running;
				}
			});

			RequestVideoSourceRate();
		}

		private Camera CreateRenderCamera(string objectName, Color clearColor)
		{
			var cameraObject = new GameObject(objectName);
			cameraObject.transform.SetParent(transform, false);

			Camera camera = cameraObject.AddComponent<Camera>();
			camera.enabled = false;
			camera.clearFlags = CameraClearFlags.SolidColor;
			camera.backgroundColor = clearColor;
			camera.cullingMask = Client.RenderCullingMask;
			camera.allowHDR = false;
			camera.allowMSAA = false;
			camera.useOcclusionCulling = false;
			// A scriptable pipeline keeps this setting on its own camera data, and warns when it is set here
			if (GraphicsSettings.currentRenderPipeline == null)
			{
				camera.stereoTargetEye = StereoTargetEyeMask.None;
			}
			camera.forceIntoRenderTexture = true;

			return camera;
		}

		public override void Unbind()
		{
			if (IsBound && _allocated)
			{
				Client.SendRequest(new FreeCameraRenderTargetTextures() { camera_id = ComponentId });
			}

			_allocated = false;
			ReleaseTextures();
			_renderPath?.Detach(this);
			_renderPath = null;

			if (_packDepthMaterial != null)
			{
				Destroy(_packDepthMaterial);
				_packDepthMaterial = null;
			}

			if (_shadowDivideMaterial != null)
			{
				Destroy(_shadowDivideMaterial);
				_shadowDivideMaterial = null;
			}

			base.Unbind();
		}

		public override void OnValuesChanged(string fieldName)
		{
			base.OnValuesChanged(fieldName);

			if (fieldName == "video_source_id")
			{
				RequestVideoSourceRate();
			}
		}

		// The camera pose comes from the camera events, not the component's transform values
		public override void ApplyTransform()
		{
		}

		public void HandleCameraEvent(MikanEvent mikanEvent)
		{
			switch (mikanEvent)
			{
			case MikanCameraNewFrameEvent frame:
				ApplyState(frame.camera_position, frame.camera_forward, frame.camera_up, frame.pixel_size,
					frame.aux_pixel_size, frame.focal_length, frame.principal_point, frame.z_bounds);
				_pendingFrameIndex = frame.frame;
				_frameDirty = true;
				break;
			case MikanCameraNewPropertiesEvent properties:
				ApplyState(properties.camera_position, properties.camera_forward, properties.camera_up,
					properties.pixel_size, properties.aux_pixel_size, properties.focal_length,
					properties.principal_point, properties.z_bounds);
				break;
			case MikanCompositorStartedEvent _:
				_compositorRunning = true;
				break;
			case MikanCompositorStoppedEvent _:
				_compositorRunning = false;
				break;
			}
		}

		private void ApplyState(
			MikanVector3f position, MikanVector3f forward, MikanVector3f up,
			MikanVector2i pixelSize, MikanVector2i auxPixelSize,
			MikanVector2d focalLength, MikanVector2d principalPoint, MikanVector2d zBounds)
		{
			if (position == null || forward == null || up == null || pixelSize == null || focalLength == null ||
				principalPoint == null || zBounds == null)
			{
				return;
			}

			transform.localPosition = MikanMath.ToUnityPosition(position);
			transform.localRotation = MikanMath.ToUnityCameraRotation(forward, up);

			_pixelSize = new Vector2Int(pixelSize.x, pixelSize.y);
			_auxPixelSize = auxPixelSize != null && auxPixelSize.x > 0 && auxPixelSize.y > 0
				? new Vector2Int(auxPixelSize.x, auxPixelSize.y)
				: _pixelSize;
			// The clip planes arrive in meters and the cameras live in Unity units
			_zBounds = new Vector2((float)zBounds.x, (float)zBounds.y) * Client.WorldScale;
			_appliedWorldScale = Client.WorldScale;

			if (_pixelSize.x > 0 && _pixelSize.y > 0 && focalLength.x > 0 && focalLength.y > 0)
			{
				_lastFocalLength = new Vector2((float)focalLength.x, (float)focalLength.y);
				_lastPrincipalPoint = new Vector2((float)principalPoint.x, (float)principalPoint.y);
				ApplyProjections();

				_hasState = true;
				RebuildVisualizer();
			}
		}

		private Vector2 _lastFocalLength;
		private Vector2 _lastPrincipalPoint;

		// The stub keeps its size in the host's units, so it is built again when the world scale
		// changes. The active frustum is in meters under the world root, which scales it.
		private void RebuildVisualizer()
		{
			float metersPerUnit = 1f / Mathf.Max(_appliedWorldScale, 0.0001f);
			float near = Mathf.Max(_zBounds.x * metersPerUnit, k_activeFrustumMinNear);
			float far = Mathf.Min(_zBounds.y * metersPerUnit, k_activeFrustumMaxFar);

			if (_isActiveCamera && far > near)
			{
				_visualizer.RebuildFrustum(_pixelSize.x, _pixelSize.y, _lastFocalLength.x, _lastFocalLength.y,
					_lastPrincipalPoint.x, _lastPrincipalPoint.y, near, far);
			}
			else
			{
				_visualizer.RebuildStub(_pixelSize.x, _pixelSize.y, _lastFocalLength.x, _lastFocalLength.y,
					_lastPrincipalPoint.x, _lastPrincipalPoint.y, Client.HelperStubLocalLength);
			}
		}

		private void ApplyProjections()
		{
			Matrix4x4 projection = MikanMath.ProjectionFromIntrinsics(
				_pixelSize.x, _pixelSize.y, _lastFocalLength.x, _lastFocalLength.y,
				_lastPrincipalPoint.x, _lastPrincipalPoint.y, _zBounds.x, _zBounds.y);

			ApplyProjection(_camera, projection);
			ApplyProjection(_shadowCamera, projection);
		}

		private void ApplyProjection(Camera camera, Matrix4x4 projection)
		{
			camera.nearClipPlane = _zBounds.x;
			camera.farClipPlane = _zBounds.y;
			camera.projectionMatrix = projection;
		}

		// A world scale changed at runtime moves the clip planes with it
		private void RefreshWorldScale()
		{
			if (!_hasState || Mathf.Approximately(_appliedWorldScale, Client.WorldScale))
			{
				return;
			}

			_zBounds *= Client.WorldScale / _appliedWorldScale;
			_appliedWorldScale = Client.WorldScale;
			RebuildVisualizer();
			ApplyProjections();
		}

		private void RequestVideoSourceRate()
		{
			if (CameraValues == null || CameraValues.video_source_id == (int)MikanConstants.InvalidMikanID)
			{
				return;
			}

			Client.SendRequest(new GetVideoSourceMode() { video_source_id = CameraValues.video_source_id }, response =>
			{
				if (this != null && response is MikanVideoSourceModeResponse mode && mode.frame_rate > 0f)
				{
					_freeRunningInterval = 1f / mode.frame_rate;
				}
			});
		}

		private void LateUpdate()
		{
			if (!IsBound || !_hasState || !Client.IsClientInitialized)
			{
				return;
			}

			_camera.cullingMask = Client.RenderCullingMask;
			_shadowCamera.cullingMask = Client.RenderCullingMask;
			RefreshWorldScale();

			if (IsVideoFrameSynced)
			{
				if (_frameDirty)
				{
					_frameDirty = false;
					RenderFrame(_pendingFrameIndex);
				}
			}
			else if (_compositorRunning && Time.unscaledTime - _lastRenderTime >= _freeRunningInterval)
			{
				RenderFrame(k_freeRunningFrameIndex);
			}
		}

		private void RenderFrame(long frameIndex)
		{
			EnsureTextures();

			if (!_allocated)
			{
				TryAllocate();
				return;
			}

			_renderPath.RequestRender(this, frameIndex);
		}

		// Renders and publishes one frame, when the render path allows it
		public void RenderNow(long frameIndex)
		{
			if (!IsBound || !_allocated)
			{
				return;
			}

			if (_packDepthMaterial != null)
			{
				_packDepthMaterial.SetFloat("_MikanZNear", _zBounds.x);
				_packDepthMaterial.SetFloat("_MikanZFar", _zBounds.y);
			}

			// The host-only helpers and the stencils leave the host view for this render. With the
			// knockout on each stencil is shown or hidden by the editor's per camera cull rule and
			// carries the holdout material; without it they all hide, so the preview never reaches
			// the published frame.
			foreach (MikanTransformObject mikanObject in Client.SceneMirror.Objects.Values)
			{
				mikanObject.HideHelpersForRender();
			}

			bool renderStencils = Client.RenderStencils;
			Vector3 cameraPosition = transform.position;
			Vector3 cameraForward = transform.forward;
			foreach (MikanStencilObject stencil in Client.SceneMirror.FindAll<MikanStencilObject>())
			{
				stencil.BeginPass(MikanStencilPass.Holdout,
					renderStencils && stencil.IsFacingCamera(cameraPosition, cameraForward));
			}

			// The lighting probe of the scene shot through this camera lights this render alone, and the host gets its say
			// for anything of its own to change around it. Both are undone even when a render
			// throws, since the host's view would otherwise keep the change.
			MikanLightEnvironmentObject lightEnvironment = FindLightEnvironment();
			bool lit = lightEnvironment != null && lightEnvironment.BeginRender();
			Client.NotifyCameraRenderStarting(this);
			try
			{
				_renderPath.RenderCamera(_camera);

				if (_shadowTexture != null)
				{
					RenderShadowPass();
				}
			}
			finally
			{
				Client.NotifyCameraRenderFinished(this);
				if (lit)
				{
					lightEnvironment.EndRender();
				}

				foreach (MikanStencilObject stencil in Client.SceneMirror.FindAll<MikanStencilObject>())
				{
					stencil.EndPass();
				}

				foreach (MikanTransformObject mikanObject in Client.SceneMirror.Objects.Values)
				{
					mikanObject.RestoreHelpers();
				}
			}

			Client.RenderTargetWriter.OnCameraRendered(ComponentId);

			_lastRenderTime = Time.unscaledTime;
			++_renderCount;

			// The client's own index for this render, which the publish carries and the avatar
			// poses sampled now are written under, so the two meet again in a recording
			long clientFrameIndex = Client.TakeClientFrameIndex(ComponentId);
			Client.NotifyCameraRendered(this, clientFrameIndex);

			Client.FramePublisher.QueuePublish(ComponentId, frameIndex, clientFrameIndex);
		}

		// The lighting probe of the scene shot through this camera. The editor parents a probe to
		// its scene, one per scene, and the scene names both this camera and the probe. The
		// current scene wins, then the lowest id among the other scenes that draw, and a camera
		// no drawn scene is shot through renders under the host's own lighting rather than
		// another scene's, which may be another room.
		private MikanLightEnvironmentObject FindLightEnvironment()
		{
			int currentSceneId = Client.DataStore.CurrentSceneId;
			MikanSceneObject found = null;
			foreach (MikanSceneObject scene in Client.SceneMirror.FindAll<MikanSceneObject>())
			{
				MikanSceneComponentValues values = scene.SceneValues;
				if (values == null || values.camera_id != ComponentId || !scene.gameObject.activeInHierarchy)
				{
					continue;
				}

				if (scene.ComponentId == currentSceneId)
				{
					found = scene;
					break;
				}

				if (found == null || scene.ComponentId < found.ComponentId)
				{
					found = scene;
				}
			}

			return found != null
				? Client.SceneMirror.Find(found.SceneValues.light_environment_id) as MikanLightEnvironmentObject
				: null;
		}

		private void RenderShadowPass()
		{
			foreach (MikanStencilObject stencil in Client.SceneMirror.FindAll<MikanStencilObject>())
			{
				stencil.SetPass(MikanStencilPass.ShadowCatcher);
			}

			_shadowCamera.targetTexture = _shadowedTexture;
			_renderPath.RenderCamera(_shadowCamera);

			// The same frame without shadows
			_shadowCamera.targetTexture = _unshadowedTexture;
			_renderPath.RenderUnshadowed(_shadowCamera);

			_shadowDivideMaterial.SetTexture("_MikanReferenceTex", _unshadowedTexture);
			Graphics.Blit(_shadowedTexture, _shadowTexture, _shadowDivideMaterial);
		}

		// The textures follow the sizes the editor asks for and which buffers are wanted; a change
		// frees the senders so the next frame allocates them again
		private void EnsureTextures()
		{
			bool wantsShadow = WantsShadowBuffer;
			bool wantsDepth = WantsDepthBuffer;
			bool changed = _colorTexture == null ||
				_colorTexture.width != _pixelSize.x || _colorTexture.height != _pixelSize.y ||
				(_depthTexture != null) != wantsDepth ||
				(_depthTexture != null && (_depthTexture.width != _auxPixelSize.x || _depthTexture.height != _auxPixelSize.y)) ||
				(_shadowTexture != null) != wantsShadow;
			if (!changed)
			{
				return;
			}

			if (_allocated)
			{
				Client.SendRequest(new FreeCameraRenderTargetTextures() { camera_id = ComponentId });
				_allocated = false;
			}

			ReleaseTextures();

			// The color buffer keeps the project's default encoding: in a linear color space project
			// that is an sRGB render texture, in a gamma project the shaders write display values,
			// and either way the published bytes are sRGB encoded, which is what the editor decodes.
			// The depth packing and the shadow ratio are raw numbers, so their textures stay linear.
			_colorTexture = CreateTexture($"Mikan camera {ComponentId} color", _pixelSize, 24, RenderTextureReadWrite.Default);
			if (wantsDepth)
			{
				_depthTexture = CreateTexture($"Mikan camera {ComponentId} depth", _auxPixelSize, 0, RenderTextureReadWrite.Linear);
			}
			if (wantsShadow)
			{
				_shadowTexture = CreateTexture($"Mikan camera {ComponentId} shadow", _auxPixelSize, 0, RenderTextureReadWrite.Linear);
				_shadowedTexture = CreateTexture($"Mikan camera {ComponentId} shadowed", _auxPixelSize, 24, RenderTextureReadWrite.Default);
				_unshadowedTexture = CreateTexture($"Mikan camera {ComponentId} unshadowed", _auxPixelSize, 24, RenderTextureReadWrite.Default);
			}

			_camera.targetTexture = _colorTexture;

			_renderPath.SetDepthPack(_camera, _depthTexture, _packDepthMaterial);

			Client.RenderTargetWriter.SetTextures(ComponentId, _colorTexture, _depthTexture, _shadowTexture);
		}

		private static RenderTexture CreateTexture(string textureName, Vector2Int size, int depthBits, RenderTextureReadWrite readWrite)
		{
			var texture = new RenderTexture(size.x, size.y, depthBits, RenderTextureFormat.ARGB32, readWrite)
			{
				name = textureName,
				antiAliasing = 1,
				useMipMap = false,
				hideFlags = HideFlags.DontSave
			};
			texture.Create();

			return texture;
		}

		private void ReleaseTextures()
		{
			if (_camera != null)
			{
				_renderPath?.SetDepthPack(_camera, null, null);
				_camera.targetTexture = null;
			}

			if (_shadowCamera != null)
			{
				_shadowCamera.targetTexture = null;
			}


			ReleaseTexture(ref _colorTexture);
			ReleaseTexture(ref _depthTexture);
			ReleaseTexture(ref _shadowTexture);
			ReleaseTexture(ref _shadowedTexture);
			ReleaseTexture(ref _unshadowedTexture);

			if (IsBound)
			{
				Client.RenderTargetWriter.FreeRenderTargetTextures(ComponentId);
				Client.RenderTargetWriter.SetTextures(ComponentId, null, null, null);
			}
		}

		private static void ReleaseTexture(ref RenderTexture texture)
		{
			if (texture != null)
			{
				texture.Release();
				Destroy(texture);
				texture = null;
			}
		}

		private void TryAllocate()
		{
			if (_allocationInFlight)
			{
				return;
			}

			_allocationInFlight = true;
			Vector2Int requestedSize = _pixelSize;
			Vector2Int requestedAuxSize = _auxPixelSize;
			bool withShadow = _shadowTexture != null;

			var request = new AllocateCameraRenderTargetTextures()
			{
				camera_id = ComponentId,
				descriptor = new MikanRenderTargetDescriptor()
				{
					color_buffer_type = MikanColorBufferType.RGBA32,
					depth_buffer_type = _depthTexture != null ? MikanDepthBufferType.PACK_DEPTH_RGBA : MikanDepthBufferType.NODEPTH,
					shadow_buffer_type = withShadow ? MikanShadowBufferType.RGBA32 : MikanShadowBufferType.NOSHADOW,
					width = (uint)requestedSize.x,
					height = (uint)requestedSize.y,
					aux_width = (uint)requestedAuxSize.x,
					aux_height = (uint)requestedAuxSize.y,
					graphicsAPI = MikanRenderTargetWriter.CurrentGraphicsApi()
				}
			};

			Client.SendRequest(request, response =>
			{
				_allocationInFlight = false;

				if (this == null || !IsBound)
				{
					return;
				}

				if (response.resultCode != MikanAPIResult.Success)
				{
					Client.Log(MikanLogLevel.Warning,
						$"MikanCameraObject: allocating render targets for camera {ComponentId} failed ({response.resultCode})");
					return;
				}

				_allocated = true;
				Client.Log(MikanLogLevel.Info,
					$"MikanCameraObject: camera {ComponentId} render targets allocated at {requestedSize.x}x{requestedSize.y} (aux {requestedAuxSize.x}x{requestedAuxSize.y}, shadow: {withShadow})");
			});
		}
	}
}
