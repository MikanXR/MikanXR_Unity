using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;

namespace MikanXR.Unity
{
	// The root of the mirrored Mikan scene and the owner of the connection. Place it where the
	// Mikan world should sit in the Unity scene; everything the editor reports is spawned under
	// it. One client per editor connection.
	//
	// Requests are answered on the transport's receive thread, so this never attaches a
	// continuation to a future: it keeps the pending futures in a list and polls them from Update,
	// which is where every callback runs.
	//
	// The JSON file settings default lives in Scripts/FileSystem, which a host that forbids
	// System.IO leaves out. Without it the default is no persistence, and the host installs
	// its own provider.
	[DisallowMultipleComponent]
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public partial class MikanClient : MonoBehaviour
	{
		[Header("Connection")]
		[Tooltip("The id the editor knows this client by, and the prefix of its Spout sender names. A compositor's client texture source names it, so keep it stable.")]
		[SerializeField] private string _clientName = "MikanXR_Unity";
		[SerializeField] private string _host = "";
		[SerializeField] private string _port = "";
		[SerializeField] private bool _connectOnStart = true;
		[SerializeField] private float _reconnectIntervalSeconds = 1f;
		[SerializeField] private MikanLogLevel _minLogLevel = MikanLogLevel.Info;

		[Header("Scene")]
		[Tooltip("Unity units per Mikan meter. Everything mirrored from the editor is scaled by this under the client root.")]
		[Min(0.0001f)]
		[SerializeField] private float _worldScale = 1f;
		[Tooltip("Draw each Mikan camera's frustum in the host's own view. The Mikan cameras never see it.")]
		[SerializeField] private bool _showCameraFrustums = true;
		[Tooltip("Draw the stencils in the host's own view as translucent previews. The Mikan cameras never see the preview.")]
		[SerializeField] private bool _showStencils = true;
		[Tooltip("Draw each spot light's cone in the host's own view. The Mikan cameras never see it.")]
		[SerializeField] private bool _showLightCones = true;
		[Tooltip("Draw each pixel grid in its live DMX colors in the host's own view. The Mikan cameras never see it.")]
		[SerializeField] private bool _showPixelGrids = true;
		[Tooltip("Render the stencils into the Mikan cameras as knockout holdouts.")]
		[SerializeField] private bool _renderStencils = true;
		[Tooltip("Render the shadow pass and publish the shadow buffer. Needs stencils to catch the shadows.")]
		[SerializeField] private bool _renderShadows = true;
		[Tooltip("Pack and publish the depth buffer. The stencil knockout covers occlusion without it, so it is off unless a compositor keys on depth.")]
		[SerializeField] private bool _renderDepth = false;
		[Tooltip("Drive the scene's ambient probe and a directional key light from the editor's captured light environment.")]
		[SerializeField] private bool _applyLightEnvironment = true;
		[Tooltip("Mirror the editor's DMX spot lights as Unity spot lights, lit from the live DMX channels.")]
		[SerializeField] private bool _applySpotLights = true;
		[Tooltip("Multiplies the intensity of every light the client creates.")]
		[Min(0f)]
		[SerializeField] private float _lightIntensityScale = 1f;
		[Tooltip("How dark a fully shadowed point on a stencil gets in the shadow buffer: 1 is black, 0 is no shadow.")]
		[Range(0f, 1f)]
		[SerializeField] private float _shadowStrength = 0.7f;
		[Tooltip("Persist the settings to a JSON file under the persistent data path when no host provider is installed.")]
		[SerializeField] private bool _persistSettingsToJson = false;

		private const float k_requestTimeoutSeconds = 5f;
		private const int k_uiLayer = 5;

		private int _renderCullingMask = ~(1 << k_uiLayer);
		private IMikanRenderPath _renderPath;

		private class PendingRequest
		{
			public MikanResponseFuture future;
			public Action<MikanResponse> onResponse;
			public float deadline;
		}

		private Transform _worldRoot;
		private MikanAPI _api;
		private MikanRenderTargetWriter _renderTargetWriter;
		private MikanDataStore _dataStore;
		private readonly MikanDMXStore _dmxStore = new MikanDMXStore();
		private MikanSceneMirror _sceneMirror;
		private MikanFramePublisher _framePublisher;
		private MikanAvatarRecorder _avatarRecorder;
		private readonly MikanClientFrameCounter _clientFrameCounter = new MikanClientFrameCounter();
		private MikanSettings _settings = new MikanSettings();
		private IMikanSettingsProvider _settingsProvider;
		private readonly List<PendingRequest> _pendingRequests = new List<PendingRequest>();
		private float _reconnectTimer = 0f;
		private bool _wasConnected = false;
		private bool _clientInitialized = false;

		public MikanAPI API => _api;
		public MikanDataStore DataStore => _dataStore;
		public MikanDMXStore DMXStore => _dmxStore;
		public MikanSceneMirror SceneMirror => _sceneMirror;
		public MikanFramePublisher FramePublisher => _framePublisher;
		// Records the scene's MikanRecordableAvatar components into the takes the editor records
		public MikanAvatarRecorder AvatarRecorder => _avatarRecorder;
		// The client frame index of each camera's renders. It belongs to the client and not to a
		// camera object or a connection, so it never restarts while the client lives.
		public MikanClientFrameCounter ClientFrameCounter => _clientFrameCounter;
		public MikanRenderTargetWriter RenderTargetWriter => _renderTargetWriter;
		public MikanSettings Settings => _settings;
		// The transform the mirrored scene hangs from: the client root's child that carries the world scale
		public Transform WorldRoot => _worldRoot;
		public float WorldScale => _settings.worldScale;
		public bool IsConnected => _api != null && _api.GetIsConnected();
		// The editor's HTTP server, which a model's geometry_url is joined to. Empty until connected.
		public string HttpBaseUrl => _api != null ? _api.HttpBaseUrl : "";
		// Connected and past the client handshake, which is when scene data starts flowing
		public bool IsClientInitialized => _clientInitialized;
		public bool ShowCameraFrustums => _settings.showCameraFrustums;
		public bool ShowStencils => _settings.showStencils;
		public bool ShowLightCones => _settings.showLightCones;
		public bool ShowPixelGrids => _settings.showPixelGrids;
		public bool RenderStencils => _settings.renderStencils;
		public bool RenderShadows => _settings.renderShadows;
		public bool RenderDepth => _settings.renderDepth;
		public float ShadowStrength => _settings.shadowStrength;
		public bool ApplyLightEnvironment => _settings.applyLightEnvironment;
		public bool ApplySpotLights => _settings.applySpotLights;
		public float LightIntensityScale => _settings.lightIntensityScale;

		// Host-facing setters. The client name must be set before Awake, since it is the id the
		// editor and the Spout senders are keyed by; the rest take effect at once.
		public void SetClientName(string clientName)
		{
			_clientName = clientName;
		}

		public void SetWorldScale(float worldScale)
		{
			worldScale = Mathf.Max(worldScale, 0.0001f);
			_worldScale = worldScale;
			_settings.worldScale = worldScale;
			ApplyWorldScale();
		}

		public void SetRenderStencils(bool renderStencils)
		{
			_settings.renderStencils = renderStencils;
		}

		public void SetRenderShadows(bool renderShadows)
		{
			_settings.renderShadows = renderShadows;
		}

		public void SetRenderDepth(bool renderDepth)
		{
			_settings.renderDepth = renderDepth;
		}

		public void SetShadowStrength(float shadowStrength)
		{
			_settings.shadowStrength = Mathf.Clamp01(shadowStrength);
		}

		public void SetShowLightCones(bool show)
		{
			_settings.showLightCones = show;
			if (_sceneMirror != null)
			{
				foreach (MikanRGBSpotLightObject spotLight in _sceneMirror.FindAll<MikanRGBSpotLightObject>())
				{
					spotLight.RefreshConeVisibility();
				}
			}
		}

		public void SetShowPixelGrids(bool show)
		{
			_settings.showPixelGrids = show;
			if (_sceneMirror != null)
			{
				foreach (MikanRGBPixelGridObject pixelGrid in _sceneMirror.FindAll<MikanRGBPixelGridObject>())
				{
					pixelGrid.RefreshVisibility();
				}
			}
		}

		public void SetApplyLightEnvironment(bool apply)
		{
			_settings.applyLightEnvironment = apply;
		}

		public void SetApplySpotLights(bool apply)
		{
			_settings.applySpotLights = apply;
			RefreshSpotLights();
		}

		public void SetLightIntensityScale(float scale)
		{
			_settings.lightIntensityScale = Mathf.Max(0f, scale);
			RefreshSpotLights();
		}

		// The light environments watch the scale themselves; the spot lights are told
		private void RefreshSpotLights()
		{
			if (_sceneMirror != null)
			{
				foreach (MikanRGBSpotLightObject spotLight in _sceneMirror.FindAll<MikanRGBSpotLightObject>())
				{
					spotLight.RefreshOutput();
				}
			}
		}

		public void SetShowCameraFrustums(bool show)
		{
			_settings.showCameraFrustums = show;
			if (_sceneMirror != null)
			{
				foreach (MikanCameraObject camera in _sceneMirror.FindAll<MikanCameraObject>())
				{
					camera.SetFrustumVisible(show);
				}
			}
		}

		public void SetShowStencils(bool show)
		{
			_settings.showStencils = show;
			if (_sceneMirror != null)
			{
				foreach (MikanStencilObject stencil in _sceneMirror.FindAll<MikanStencilObject>())
				{
					stencil.RefreshHostView();
				}
			}
		}

		public event Action Connected;
		public event Action Disconnected;
		public event Action<MikanEvent> EventReceived;
		public event Action<MikanLogLevel, string> LogMessage;

		// Raised around each Mikan camera's renders (the color pass and the shadow pass) inside
		// the frame, for a host to change something of its own for those renders alone, such as
		// hiding a light of its own. Finished is raised even when a render throws.
		public event Action<MikanCameraObject> CameraRenderStarting;
		public event Action<MikanCameraObject> CameraRenderFinished;

		internal void NotifyCameraRenderStarting(MikanCameraObject camera)
		{
			CameraRenderStarting?.Invoke(camera);
		}

		internal void NotifyCameraRenderFinished(MikanCameraObject camera)
		{
			CameraRenderFinished?.Invoke(camera);
		}

		// Raised once a Mikan camera has rendered a frame, with the client frame index that
		// frame is published under. The scene still stands as the render saw it, so this is where
		// anything that must match the picture is sampled, as the avatar recorder does.
		public event Action<MikanCameraObject, long> CameraRendered;

		internal long TakeClientFrameIndex(int cameraId)
		{
			return _clientFrameCounter.Take(cameraId);
		}

		internal void NotifyCameraRendered(MikanCameraObject camera, long clientFrameIndex)
		{
			try
			{
				_avatarRecorder?.HandleCameraRendered(camera.ComponentId, clientFrameIndex);
				CameraRendered?.Invoke(camera, clientFrameIndex);
			}
			catch (Exception e)
			{
				// The frame still publishes when a listener throws
				Debug.LogException(e, this);
			}
		}

		// The stage a camera's pose is relative to, which is the camera object's parent
		private Transform FindCameraStage(int cameraId)
		{
			MikanTransformObject cameraObject = _sceneMirror != null ? _sceneMirror.Find(cameraId) : null;
			return cameraObject is MikanCameraObject ? cameraObject.transform.parent : null;
		}

		// What the Mikan cameras render: every layer but Unity's UI layer. The helpers and the
		// stencils hide themselves around each Mikan render instead of living on a layer of their
		// own, since a host may not render the spare layers.
		public int RenderCullingMask => _renderCullingMask;

		// A host with its own layer scheme names what the Mikan cameras render. The cameras pick
		// it up on their next frame.
		// How long a camera's pyramid and a light's cone outline are drawn for the host's own
		// cameras, in Unity units. The editor draws an object it has not selected as a stub a
		// couple of icons long on screen, whatever the project's scale. A length in the host's
		// units stands in for that here, so a helper stays the same size beside the host's
		// scene at any world scale.
		public const float HelperStubLength = 0.5f;

		// The stub's length under the world root, whose scale brings it back to HelperStubLength
		public float HelperStubLocalLength => HelperStubLength / Mathf.Max(WorldScale, 0.0001f);

		public void SetRenderCullingMask(int mask)
		{
			_renderCullingMask = mask;
		}

		// The path of a client no host set one on, asked when the path is first wanted. A package
		// for a scriptable render pipeline installs this, and returns null while its pipeline is
		// not the active one.
		public static Func<IMikanRenderPath> DefaultRenderPathFactory { get; set; }

		// How the Mikan cameras render under the host's render pipeline: the path the host set,
		// else the default factory's, else the built-in pipeline's. A camera keeps the path it was
		// bound with, so a host sets this before the client starts.
		public IMikanRenderPath RenderPath
		{
			get
			{
				_renderPath ??= DefaultRenderPathFactory?.Invoke() ?? new MikanBuiltinRenderPath();
				return _renderPath;
			}
		}

		public void SetRenderPath(IMikanRenderPath renderPath)
		{
			_renderPath = renderPath;
		}

		// A host installs its store before the client awakes (create the object inactive, set this,
		// then activate), so the stored settings override the inspector's
		public IMikanSettingsProvider SettingsProvider
		{
			get { return _settingsProvider; }
			set { _settingsProvider = value; }
		}

		// Implemented in Scripts/FileSystem. A host that leaves that folder out compiles the call away.
		static partial void CreateDefaultSettingsProvider(ref IMikanSettingsProvider provider);

		private void Awake()
		{
			_settings.host = _host;
			_settings.port = _port;
			_settings.showCameraFrustums = _showCameraFrustums;
			_settings.showStencils = _showStencils;
			_settings.showLightCones = _showLightCones;
			_settings.showPixelGrids = _showPixelGrids;
			_settings.renderStencils = _renderStencils;
			_settings.renderShadows = _renderShadows;
			_settings.renderDepth = _renderDepth;
			_settings.shadowStrength = _shadowStrength;
			_settings.applyLightEnvironment = _applyLightEnvironment;
			_settings.applySpotLights = _applySpotLights;
			_settings.lightIntensityScale = _lightIntensityScale;
			_settings.worldScale = _worldScale;

			if (_settingsProvider == null && _persistSettingsToJson)
			{
				CreateDefaultSettingsProvider(ref _settingsProvider);
			}

			if (_settingsProvider != null && _settingsProvider.Load(_settings) && _settings.applyRootTransform)
			{
				transform.localPosition = _settings.rootPosition;
				transform.localEulerAngles = _settings.rootEulerAngles;
				transform.localScale = _settings.rootScale;
			}

			var worldRoot = new GameObject("Mikan World");
			worldRoot.transform.SetParent(transform, false);
			_worldRoot = worldRoot.transform;
			ApplyWorldScale();

			// A stable name, since a compositor's client texture source refers to it by name; a
			// second instance with the same name would collide on the Spout sender names
			string clientName = string.IsNullOrEmpty(_clientName) ? "MikanXR_Unity" : _clientName;

			_api = new MikanAPI(new MikanWebSocketTransport(), null);
			_api.SetLogCallback(HandleLog);

			MikanAPIResult result = _api.Initialize(clientName, _minLogLevel);
			if (result != MikanAPIResult.Success)
			{
				Log(MikanLogLevel.Error, $"MikanClient: failed to initialize the client API ({result})");
				enabled = false;
				return;
			}

			_renderTargetWriter = MikanRenderTargetWriter.Create(this);
			_api.RenderTargetWriter = _renderTargetWriter;

			// The managed transport comes without an avatar data writer. The managed one keeps each
			// shot's track in memory and posts it through this client's coroutines.
			var avatarDataWriter = new MikanManagedAvatarDataWriter(clientName, new MikanUnityAvatarUploadTransport(this));
			_api.AvatarDataWriter = avatarDataWriter;
			_avatarRecorder = new MikanAvatarRecorder(avatarDataWriter, () => HttpBaseUrl, FindCameraStage, Log);

			_dataStore = new MikanDataStore(this);
			_sceneMirror = new MikanSceneMirror(this);
			_framePublisher = gameObject.AddComponent<MikanFramePublisher>();
			_framePublisher.hideFlags = HideFlags.HideInInspector;
		}

		private void Start()
		{
			if (_connectOnStart)
			{
				Connect();
			}
		}

		private void OnDestroy()
		{
			if (_api == null)
			{
				return;
			}

			_avatarRecorder?.HandleDisconnected();
			_sceneMirror?.Clear();
			_dataStore?.Clear();
			MikanStencilObject.ReleaseSharedMaterials();

			if (_api.GetIsConnected())
			{
				// Fire and forget: the editor drops the client on the socket close anyway
				_api.SendRequest(new DisposeClientRequest() { clientId = _api.GetClientUniqueID() });
				_api.Disconnect();
			}

			_api.Dispose();
			_api = null;
		}

		public void Connect()
		{
			if (_api == null || _api.GetIsConnected())
			{
				return;
			}

			MikanAPIResult result = _api.Connect(_settings.host, _settings.port);
			if (result != MikanAPIResult.Success && result != MikanAPIResult.AlreadyConnected)
			{
				Log(MikanLogLevel.Warning, $"MikanClient: connect failed ({result})");
			}

			_reconnectTimer = _reconnectIntervalSeconds;
		}

		public void Disconnect()
		{
			_api?.Disconnect();
		}

		public void SaveSettings()
		{
			_settings.rootPosition = transform.localPosition;
			_settings.rootEulerAngles = transform.localEulerAngles;
			_settings.rootScale = transform.localScale;

			_settingsProvider?.Save(_settings);
		}

		// Sends a request and delivers its response on the main thread. A response that never
		// arrives is delivered as a Timeout result.
		public void SendRequest(MikanRequest request, Action<MikanResponse> onResponse = null)
		{
			if (_api == null)
			{
				return;
			}

			MikanResponseFuture future = _api.SendRequest(request);

			if (onResponse == null)
			{
				return;
			}

			_pendingRequests.Add(new PendingRequest()
			{
				future = future,
				onResponse = onResponse,
				deadline = Time.unscaledTime + k_requestTimeoutSeconds
			});
		}

		// Fetches a URL and delivers its body, or null on failure, on the main thread
		public void FetchBytes(string url, Action<byte[]> onFetched)
		{
			StartCoroutine(FetchBytesRoutine(url, onFetched));
		}

		private IEnumerator FetchBytesRoutine(string url, Action<byte[]> onFetched)
		{
			using (UnityWebRequest request = UnityWebRequest.Get(url))
			{
				yield return request.SendWebRequest();

				if (request.result != UnityWebRequest.Result.Success)
				{
					Log(MikanLogLevel.Warning, $"MikanClient: fetch of {url} failed ({request.error})");
					onFetched(null);
				}
				else
				{
					onFetched(request.downloadHandler.data);
				}
			}
		}

		private void Update()
		{
			if (_api == null)
			{
				return;
			}

			PumpEvents();
			PollPendingRequests();

			bool connected = _api.GetIsConnected();
			if (!connected)
			{
				if (_wasConnected)
				{
					_wasConnected = false;
					HandleDisconnected(null);
				}

				if (_connectOnStart)
				{
					_reconnectTimer -= Time.unscaledDeltaTime;
					if (_reconnectTimer <= 0f)
					{
						Connect();
					}
				}
			}
			else
			{
				_wasConnected = true;
			}
		}

		private void PumpEvents()
		{
			while (_api != null && _api.FetchNextEvent(out MikanEvent mikanEvent) == MikanAPIResult.Success)
			{
				HandleEvent(mikanEvent);
			}
		}

		private void PollPendingRequests()
		{
			for (int index = _pendingRequests.Count - 1; index >= 0; --index)
			{
				PendingRequest pending = _pendingRequests[index];
				MikanResponse response = null;

				if (pending.future.TryFetchResponse(out response))
				{
					_pendingRequests.RemoveAt(index);
				}
				else if (Time.unscaledTime >= pending.deadline)
				{
					_pendingRequests.RemoveAt(index);
					response = new MikanResponse()
					{
						responseTypeName = nameof(MikanResponse),
						requestId = (int)MikanConstants.InvalidMikanID,
						resultCode = MikanAPIResult.Timeout
					};
				}

				if (response != null)
				{
					try
					{
						pending.onResponse(response);
					}
					catch (Exception e)
					{
						Debug.LogException(e, this);
					}
				}
			}
		}

		private void HandleEvent(MikanEvent mikanEvent)
		{
			switch (mikanEvent)
			{
			case MikanConnectedEvent connectedEvent:
				HandleConnected(connectedEvent);
				break;
			case MikanDisconnectedEvent disconnectedEvent:
				_wasConnected = false;
				HandleDisconnected(disconnectedEvent);
				break;
			case MikanPropertyUpdateEvent propertyUpdate:
				_dataStore.HandlePropertyUpdate(propertyUpdate);
				break;
			case MikanCameraNewFrameEvent newFrame:
				_sceneMirror.RouteCameraEvent(newFrame.camera_id, mikanEvent);
				break;
			case MikanCameraNewPropertiesEvent newProperties:
				_sceneMirror.RouteCameraEvent(newProperties.camera_id, mikanEvent);
				break;
			case MikanCompositorStartedEvent started:
				_sceneMirror.RouteCameraEvent(started.camera_id, mikanEvent);
				break;
			case MikanCompositorStoppedEvent stopped:
				_sceneMirror.RouteCameraEvent(stopped.camera_id, mikanEvent);
				break;
			case MikanLightDMXDataChangedEvent dmxChanged:
				_dmxStore.Apply(dmxChanged.dmx_data);
				break;
			case MikanRecordingStartedEvent _:
			case MikanRecordingShotStartedEvent _:
			case MikanRecordingShotStoppedEvent _:
			case MikanRecordingStoppedEvent _:
				_avatarRecorder.HandleEvent(mikanEvent);
				break;
			}

			EventReceived?.Invoke(mikanEvent);
		}

		private void HandleConnected(MikanConnectedEvent connectedEvent)
		{
			Log(MikanLogLevel.Info,
				$"MikanClient: connected (server version {connectedEvent.serverVersion?.version}, compatible: {connectedEvent.isClientCompatible})");

			if (!connectedEvent.isClientCompatible)
			{
				Log(MikanLogLevel.Error, "MikanClient: the editor reports this client API version as incompatible");
			}

			MikanClientInfo clientInfo = _api.AllocateClientInfo();
			clientInfo.engineName = "Unity";
			clientInfo.engineVersion = Application.unityVersion;
			clientInfo.applicationName = Application.productName;
			clientInfo.applicationVersion = Application.version;
			clientInfo.xrDeviceName = "";
			clientInfo.graphicsAPI = MikanRenderTargetWriter.CurrentGraphicsApi();
			clientInfo.supportsRGB24 = false;
			clientInfo.supportsRGBA32 = true;
			clientInfo.supportsBGRA32 = false;
			clientInfo.supportsDepth = true;

			SendRequest(new InitClientRequest() { clientInfo = clientInfo }, response =>
			{
				if (response.resultCode != MikanAPIResult.Success)
				{
					Log(MikanLogLevel.Error, $"MikanClient: InitClientRequest failed ({response.resultCode})");
					return;
				}

				// Without this the editor publishes no property updates, and the create and
				// destroy notifications ride on them
				SendRequest(new SetPropertyNotifyMode()
				{
					systemFilter = "",
					componentFilter = "",
					propertyFilter = "",
					notifyMode = MikanPropertyNotifyMode.NAME_AND_VALUE
				});

				_clientInitialized = true;
				_dataStore.RefreshAll();

				// An empty light list subscribes to every light's universe writes
				SendRequest(new SetLightDMXDataSubcription() { light_ids = new List<int>(), subscribe = true }, dmxResponse =>
				{
					if (dmxResponse.resultCode != MikanAPIResult.Success)
					{
						Log(MikanLogLevel.Warning, $"MikanClient: DMX subscription failed ({dmxResponse.resultCode})");
					}
				});

				Connected?.Invoke();
			});
		}

		private void HandleDisconnected(MikanDisconnectedEvent disconnectedEvent)
		{
			if (disconnectedEvent != null)
			{
				Log(MikanLogLevel.Info, $"MikanClient: disconnected ({disconnectedEvent.code}: {disconnectedEvent.reason})");
			}

			bool wasInitialized = _clientInitialized;
			_clientInitialized = false;
			_pendingRequests.Clear();

			// The open shot's buffer closes and nothing uploads, since the editor is gone
			_avatarRecorder.HandleDisconnected();

			// The mirrored scene is rebuilt from scratch on the next connection
			_sceneMirror.Clear();
			_dataStore.Clear();
			_dmxStore.Clear();

			if (wasInitialized)
			{
				Disconnected?.Invoke();
			}

			_reconnectTimer = _reconnectIntervalSeconds;
		}

		private void ApplyWorldScale()
		{
			if (_worldRoot != null)
			{
				_worldRoot.localScale = Vector3.one * _settings.worldScale;
			}
		}

		private void HandleLog(MikanLogLevel level, string message)
		{
			Log(level, message);
		}

		public void Log(MikanLogLevel level, string message)
		{
			if (level < _minLogLevel)
			{
				return;
			}

			LogMessage?.Invoke(level, message);

			switch (level)
			{
			case MikanLogLevel.Error:
			case MikanLogLevel.Fatal:
				Debug.LogError("[MikanXR] " + message, this);
				break;
			case MikanLogLevel.Warning:
				Debug.LogWarning("[MikanXR] " + message, this);
				break;
			default:
				Debug.Log("[MikanXR] " + message, this);
				break;
			}
		}
	}
}
