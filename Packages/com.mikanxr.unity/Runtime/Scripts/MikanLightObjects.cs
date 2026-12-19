using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace MikanXR.Unity
{
	// The editor's captured lighting probe: an order-2 spherical harmonic radiance environment
	// plus a key light direction, both in the space of its scene's stage. The probe sits under
	// its scene, one per scene, and the scene names it in light_environment_id. It lights only
	// the renders of the camera that scene is shot through: the camera brackets each render
	// with BeginRender and EndRender, which make the probe the scene's ambient and turn the
	// directional key light on, then put the host's ambient back and the key light off. The host's own views keep the host's lighting, a host that rewrites its
	// ambient every frame (Warudo) cannot undo it, and one key light at a time leaves the
	// forward renderer's per-pixel light slots to the spot lights.
	public class MikanLightEnvironmentObject : MikanTransformObject
	{
		// Below this the recovered direction is noise and the key light stays off
		private const float k_keyLightDirectionalityThreshold = 0.25f;

		private Light _keyLight;
		private SphericalHarmonicsL2 _probe;
		private bool _probeDirty = true;
		private Quaternion _probeStageRotation = Quaternion.identity;
		private float _probeIntensityScale = -1f;
		private bool _rendering;
		private Light _savedSun;

		public MikanLightEnvironmentComponentValues EnvironmentValues => TransformValues as MikanLightEnvironmentComponentValues;

		public override void Bind(MikanClient client, string systemName, int componentId, MikanComponentValues values)
		{
			base.Bind(client, systemName, componentId, values);

			var keyLightObject = new GameObject("Key light");
			keyLightObject.transform.SetParent(transform, false);
			_keyLight = keyLightObject.AddComponent<Light>();
			_keyLight.type = LightType.Directional;
			_keyLight.color = Color.white;
			_keyLight.shadows = LightShadows.Soft;
			_keyLight.enabled = false;

			_probeDirty = true;
		}

		public override void OnValuesChanged(string fieldName)
		{
			base.OnValuesChanged(fieldName);

			switch (fieldName)
			{
			case "sh_coefficients":
			case "exposure_scale":
				_probeDirty = true;
				break;
			}
		}

		public void RefreshLighting()
		{
			_probeDirty = true;
		}

		// Lights the scene for one render of the camera this probe's scene is shot through. Answers false,
		// with nothing changed, while the client does not apply light environments.
		public bool BeginRender()
		{
			MikanLightEnvironmentComponentValues values = EnvironmentValues;
			if (!IsBound || values == null || !Client.ApplyLightEnvironment || _rendering)
			{
				return false;
			}

			// The coefficients and the direction are in the stage's space, so the stage's world
			// rotation (and the root's, which it includes) turns them into world lighting
			MikanStageObject stage = GetComponentInParent<MikanStageObject>();
			Quaternion stageRotation = stage != null ? stage.transform.rotation : transform.rotation;

			if (_probeDirty ||
				Quaternion.Angle(stageRotation, _probeStageRotation) > 0.01f ||
				!Mathf.Approximately(Client.LightIntensityScale, _probeIntensityScale))
			{
				_probe = MikanAmbientProbe.Project(
					values.sh_coefficients, values.exposure_scale * Client.LightIntensityScale, stageRotation);
				_probeDirty = false;
				_probeStageRotation = stageRotation;
				_probeIntensityScale = Client.LightIntensityScale;
			}

			MikanAmbientProbe.BeginOverride(_probe);
			UpdateKeyLight(stageRotation);

			// A scriptable pipeline casts shadows from one directional light, the scene's sun, so
			// the key light takes that place for the render beside any directional light of the host
			_savedSun = RenderSettings.sun;
			if (_keyLight != null && _keyLight.enabled)
			{
				RenderSettings.sun = _keyLight;
			}

			_rendering = true;
			return true;
		}

		public void EndRender()
		{
			if (!_rendering)
			{
				return;
			}

			_rendering = false;
			RenderSettings.sun = _savedSun;
			_savedSun = null;
			if (_keyLight != null)
			{
				_keyLight.enabled = false;
			}
			MikanAmbientProbe.EndOverride();
		}

		private void UpdateKeyLight(Quaternion stageRotation)
		{
			MikanLightEnvironmentComponentValues values = EnvironmentValues;
			if (_keyLight == null || values == null)
			{
				return;
			}

			Vector3 keyDirection = values.key_light_direction != null
				? MikanMath.ToUnityDirection(values.key_light_direction)
				: Vector3.zero;
			bool show = values.directionality >= k_keyLightDirectionalityThreshold && keyDirection.sqrMagnitude > 1e-6f;
			_keyLight.enabled = show;
			if (!show)
			{
				return;
			}

			// The direction points from the scene toward the light, so the light shines back along it
			Vector3 worldDirection = (stageRotation * keyDirection).normalized;
			_keyLight.transform.rotation = Quaternion.LookRotation(-worldDirection);
			_keyLight.intensity = Client.LightIntensityScale;
		}
	}

	// The scene's ambient probe for the length of one Mikan render, with what the scene had
	// before put back after it
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public static class MikanAmbientProbe
	{
		// Enough directions that a clamped order-2 environment projects back without visible error
		private const int k_sampleCount = 256;

		// Unity keeps a probe in the form its shaders read: each radiance coefficient times its
		// basis constant, times the clamped cosine lobe's band factor (pi, 2pi/3, pi/4) over pi,
		// so that evaluating the bare polynomials gives the diffuse shading directly
		private static readonly float[] k_unityFromRadiance =
		{
			0.282095f,
			0.325735f, 0.325735f, 0.325735f,
			0.273137f, 0.273137f, 0.078848f, 0.273137f, 0.136569f,
		};

		private static bool s_overriding;
		private static AmbientMode s_savedMode;
		private static SphericalHarmonicsL2 s_savedProbe;

		public static void BeginOverride(SphericalHarmonicsL2 probe)
		{
			if (!s_overriding)
			{
				s_savedMode = RenderSettings.ambientMode;
				s_savedProbe = RenderSettings.ambientProbe;
				s_overriding = true;
			}

			RenderSettings.ambientMode = AmbientMode.Custom;
			RenderSettings.ambientProbe = probe;
		}

		public static void EndOverride()
		{
			if (s_overriding)
			{
				RenderSettings.ambientMode = s_savedMode;
				RenderSettings.ambientProbe = s_savedProbe;
				s_overriding = false;
			}
		}

		// The editor's coefficients are 9 RGB triples of a radiance environment in Mikan stage
		// space. A spherical function cannot be mirrored into Unity's frame by rewriting its
		// coefficients, so the environment is sampled over the sphere, each sample's direction is
		// converted and rotated like any other direction, and the samples are projected again.
		// The radiance is clamped at zero first, as every other consumer of the probe does,
		// since order-2 harmonics ring negative around sharp lights.
		public static SphericalHarmonicsL2 Project(List<float> mikanCoefficients, float scale, Quaternion stageToWorld)
		{
			var probe = new SphericalHarmonicsL2();
			if (mikanCoefficients == null || mikanCoefficients.Count < 27)
			{
				return probe;
			}

			var basis = new float[9];
			float weight = 4f * Mathf.PI / k_sampleCount;
			float goldenAngle = Mathf.PI * (3f - Mathf.Sqrt(5f));

			for (int sample = 0; sample < k_sampleCount; ++sample)
			{
				// A Fibonacci sphere: evenly spread directions in Mikan space
				float y = 1f - 2f * (sample + 0.5f) / k_sampleCount;
				float radius = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
				float angle = goldenAngle * sample;
				var mikanDirection = new Vector3(Mathf.Cos(angle) * radius, y, Mathf.Sin(angle) * radius);

				EvaluateBasis(mikanDirection, basis);
				float r = 0f, g = 0f, b = 0f;
				for (int coefficient = 0; coefficient < 9; ++coefficient)
				{
					r += mikanCoefficients[coefficient * 3] * basis[coefficient];
					g += mikanCoefficients[coefficient * 3 + 1] * basis[coefficient];
					b += mikanCoefficients[coefficient * 3 + 2] * basis[coefficient];
				}
				r = Mathf.Max(0f, r) * scale * weight;
				g = Mathf.Max(0f, g) * scale * weight;
				b = Mathf.Max(0f, b) * scale * weight;

				Vector3 worldDirection = stageToWorld * MikanMath.ToUnityDirection(mikanDirection);
				EvaluateBasis(worldDirection, basis);
				for (int coefficient = 0; coefficient < 9; ++coefficient)
				{
					probe[0, coefficient] += r * basis[coefficient];
					probe[1, coefficient] += g * basis[coefficient];
					probe[2, coefficient] += b * basis[coefficient];
				}
			}

			for (int coefficient = 0; coefficient < 9; ++coefficient)
			{
				probe[0, coefficient] *= k_unityFromRadiance[coefficient];
				probe[1, coefficient] *= k_unityFromRadiance[coefficient];
				probe[2, coefficient] *= k_unityFromRadiance[coefficient];
			}

			return probe;
		}

		// The real order-2 basis in the order both the editor and Unity use
		public static void EvaluateBasis(Vector3 d, float[] basis)
		{
			basis[0] = 0.282095f;
			basis[1] = 0.488603f * d.y;
			basis[2] = 0.488603f * d.z;
			basis[3] = 0.488603f * d.x;
			basis[4] = 1.092548f * d.x * d.y;
			basis[5] = 1.092548f * d.y * d.z;
			basis[6] = 0.315392f * (3f * d.z * d.z - 1f);
			basis[7] = 1.092548f * d.x * d.z;
			basis[8] = 0.546274f * (d.x * d.x - d.y * d.y);
		}
	}

	// A DMX driven RGB spot light on a stage: a Unity spot light whose cone comes from the
	// fixture and whose color and output come from its three channels and its emitter spec,
	// with a cone outline the host's own cameras see
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public class MikanRGBSpotLightObject : MikanTransformObject
	{
		private const int k_rimPointCount = 16;
		private const int k_spokeCount = 4;
		private static readonly Color k_darkConeColor = new Color(0.4f, 0.4f, 0.4f, 1f);
		private static Material s_lineMaterial;

		private Light _light;
		private LineRenderer _coneLines;
		private bool _coneHiddenForRender;
		private float _appliedWorldScale = -1f;

		public MikanRGBSpotLightComponentValues SpotLightValues => TransformValues as MikanRGBSpotLightComponentValues;

		// A fixture sits under its stage
		public override int DesiredParentId => SpotLightValues != null && SpotLightValues.stage_id != (int)MikanConstants.InvalidMikanID
			? SpotLightValues.stage_id
			: base.DesiredParentId;

		public override bool IsParentField(string fieldName)
		{
			return fieldName == "stage_id" || base.IsParentField(fieldName);
		}

		public override void Bind(MikanClient client, string systemName, int componentId, MikanComponentValues values)
		{
			base.Bind(client, systemName, componentId, values);

			// The editor's cone has its tip at the origin and opens along Mikan -Z, which is this
			// object's +Z, the axis a Unity spot light shines along
			_light = gameObject.AddComponent<Light>();
			_light.type = LightType.Spot;
			_light.shadows = LightShadows.None;
			// A fixture's cone only reads per pixel. Left to the renderer's choice the scene's
			// directional lights take the few per-pixel slots and the fixtures fall back to vertex
			// lighting, where a cone on a character is a faint smear.
			_light.renderMode = LightRenderMode.ForcePixel;
			_light.enabled = false;

			// The cone outline is built in meters under this object, so the root's scale sizes it
			var coneObject = new GameObject("Cone");
			coneObject.transform.SetParent(transform, false);
			_coneLines = coneObject.AddComponent<LineRenderer>();
			_coneLines.useWorldSpace = false;
			_coneLines.startWidth = 0.01f;
			_coneLines.endWidth = 0.01f;
			_coneLines.shadowCastingMode = ShadowCastingMode.Off;
			_coneLines.receiveShadows = false;
			_coneLines.positionCount = 0;
			if (s_lineMaterial == null)
			{
				s_lineMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.UnlitColor);
			}
			if (s_lineMaterial != null)
			{
				_coneLines.sharedMaterial = s_lineMaterial;
			}

			client.DMXStore.Changed += RefreshOutput;
			RefreshCone();
			RefreshOutput();
		}

		public override void Unbind()
		{
			if (IsBound)
			{
				Client.DMXStore.Changed -= RefreshOutput;
			}

			base.Unbind();
		}

		public override void HideHelpersForRender()
		{
			_coneHiddenForRender = true;
			RefreshConeVisibility();
		}

		public override void RestoreHelpers()
		{
			_coneHiddenForRender = false;
			RefreshConeVisibility();
		}

		public void RefreshConeVisibility()
		{
			if (_coneLines != null)
			{
				_coneLines.enabled = !_coneHiddenForRender && IsBound && Client.ShowLightCones;
			}
		}

		public override void OnValuesChanged(string fieldName)
		{
			base.OnValuesChanged(fieldName);

			switch (fieldName)
			{
			case "cone_angle_degrees":
			case "cone_range_meters":
				RefreshCone();
				break;
			case "is_disabled":
			case "dmx_universe":
			case "dmx_start_channel":
			case "max_wattage":
			case "lumens_per_watt":
				RefreshOutput();
				break;
			}
		}

		private void LateUpdate()
		{
			if (IsBound && !Mathf.Approximately(Client.WorldScale, _appliedWorldScale))
			{
				RefreshCone();
				// A pipeline whose lights fall off with distance scales the output with the world
				RefreshOutput();
			}
		}

		private void RefreshCone()
		{
			MikanRGBSpotLightComponentValues values = SpotLightValues;
			if (_light == null || values == null)
			{
				return;
			}

			_light.spotAngle = Mathf.Clamp(values.cone_angle_degrees, 1f, 179f);
			// The range is a world distance, which the root's scale does not reach
			_light.range = values.cone_range_meters * Client.WorldScale;
			_appliedWorldScale = Client.WorldScale;

			// The outline is a stub, as the editor draws a light it has not selected. The light
			// itself keeps its whole range.
			RebuildCone(_light.spotAngle, Mathf.Min(values.cone_range_meters, Client.HelperStubLocalLength));
			RefreshConeVisibility();
		}

		// The editor's cone as an outline: the rim circle at a length, then spokes from the tip
		// at the origin, opening along +Z here. One strip, so each spoke is walked out and back.
		private void RebuildCone(float angleDegrees, float lengthMeters)
		{
			if (_coneLines == null)
			{
				return;
			}

			float radius = lengthMeters * Mathf.Tan(angleDegrees * 0.5f * Mathf.Deg2Rad);
			var rim = new Vector3[k_rimPointCount];
			for (int point = 0; point < k_rimPointCount; ++point)
			{
				float angle = point * 2f * Mathf.PI / k_rimPointCount;
				rim[point] = new Vector3(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius, lengthMeters);
			}

			var points = new List<Vector3>(rim) { rim[0] };
			for (int spoke = 0; spoke < k_spokeCount; ++spoke)
			{
				points.Add(Vector3.zero);
				points.Add(rim[(spoke + 1) * k_rimPointCount / k_spokeCount % k_rimPointCount]);
			}

			_coneLines.positionCount = points.Count;
			_coneLines.SetPositions(points.ToArray());
		}

		// The three channels are the red, green and blue fractions; their mean is the fraction of
		// the fixture's wattage drawn, and the emitter spec turns that into lumens. The output
		// becomes the fixture's on-axis candela, lumens over the cone's solid angle, so a narrow
		// fixture reads as bright as it is, and the render path turns candela into its pipeline's
		// intensity.
		public void RefreshOutput()
		{
			MikanRGBSpotLightComponentValues values = SpotLightValues;
			if (_light == null || values == null || !IsBound)
			{
				return;
			}

			MikanDMXStore store = Client.DMXStore;
			float red = store.ReadChannel(values.dmx_universe, values.dmx_start_channel) / 255f;
			float green = store.ReadChannel(values.dmx_universe, values.dmx_start_channel + 1) / 255f;
			float blue = store.ReadChannel(values.dmx_universe, values.dmx_start_channel + 2) / 255f;

			float wattFraction = (red + green + blue) / 3f;
			float lumens = values.max_wattage * wattFraction * values.lumens_per_watt;

			float halfAngle = Mathf.Clamp(values.cone_angle_degrees, 1f, 179f) * 0.5f * Mathf.Deg2Rad;
			float solidAngle = 2f * Mathf.PI * (1f - Mathf.Cos(halfAngle));
			float candela = lumens / solidAngle;

			_light.color = new Color(red, green, blue);
			_light.intensity = Client.RenderPath.GetSpotLightIntensity(candela, Client.WorldScale) * Client.LightIntensityScale;
			_light.enabled = Client.ApplySpotLights && !values.is_disabled && lumens > 0f;

			// The outline carries the light's color, grey while the fixture is dark, as in the editor
			if (_coneLines != null)
			{
				Color coneColor = red + green + blue > 0.01f ? _light.color : k_darkConeColor;
				_coneLines.startColor = coneColor;
				_coneLines.endColor = coneColor;
			}
		}
	}

	// Where a pixel grid's pixels sit and which channels they read, by the editor's own rules
	public static class MikanPixelGridLayout
	{
		public const int k_channelsPerPixel = 3;

		// The place of the pixel at a column and row in the grid's DMX stream, or -1 outside the
		// grid. Row 0 is the top row and column 0 the left column as the panel is seen from its
		// front. The origin corner fixes which end of each axis the wiring starts from, and
		// serpentine wiring runs every other row backwards.
		public static int GetPixelWireIndex(
			int column, int row, int columns, int rows, MikanPixelGridOrigin origin, bool zigZag)
		{
			if (column < 0 || column >= columns || row < 0 || row >= rows)
			{
				return -1;
			}

			bool scanFromTop = origin == MikanPixelGridOrigin.UpperLeft || origin == MikanPixelGridOrigin.UpperRight;
			bool scanFromLeft = origin == MikanPixelGridOrigin.UpperLeft || origin == MikanPixelGridOrigin.LowerLeft;

			int scanRow = scanFromTop ? row : rows - 1 - row;
			int scanColumn = scanFromLeft ? column : columns - 1 - column;
			if (zigZag && scanRow % 2 == 1)
			{
				scanColumn = columns - 1 - scanColumn;
			}

			return scanRow * columns + scanColumn;
		}

		// A pixel's centre in the grid's own space, in meters. In Mikan space the columns run
		// along +X and the rows along -Y, centred on the origin, and the panel faces +Z.
		public static Vector3 GetPixelLocalCenter(int column, int row, int columns, int rows, Vector2 separationMeters)
		{
			float x = (column - (columns - 1) * 0.5f) * separationMeters.x;
			float y = -(row - (rows - 1) * 0.5f) * separationMeters.y;
			return MikanMath.ToUnityPosition(new Vector3(x, y, 0f));
		}

		// The universe and the channel, 1 to 512, of a byte of the grid's stream. A grid longer
		// than what is left of its universe continues at channel 1 of the next one.
		public static void GetChannelAddress(
			int startUniverse, int startChannel, int streamOffset, out int universe, out int channel)
		{
			int absoluteOffset = startChannel - 1 + streamOffset;
			universe = startUniverse + absoluteOffset / MikanDMXStore.k_universeChannelCount;
			channel = absoluteOffset % MikanDMXStore.k_universeChannelCount + 1;
		}

		// One box per pixel, eight corners each, in grid order: the pixel at a column and row
		// owns the vertices from (row * columns + column) * 8
		public static void BuildBoxes(
			int columns, int rows, Vector3 sizeMeters, Vector2 separationMeters,
			List<Vector3> vertices, List<int> triangles)
		{
			vertices.Clear();
			triangles.Clear();

			Vector3 half = sizeMeters * 0.5f;
			for (int row = 0; row < rows; ++row)
			{
				for (int column = 0; column < columns; ++column)
				{
					Vector3 center = GetPixelLocalCenter(column, row, columns, rows, separationMeters);
					int first = vertices.Count;
					for (int corner = 0; corner < k_boxCornerCount; ++corner)
					{
						vertices.Add(center + new Vector3(
							(corner & 1) != 0 ? half.x : -half.x,
							(corner & 2) != 0 ? half.y : -half.y,
							(corner & 4) != 0 ? half.z : -half.z));
					}

					foreach (int corner in k_boxTriangles)
					{
						triangles.Add(first + corner);
					}
				}
			}
		}

		public const int k_boxCornerCount = 8;

		// Corner bits are x, y, z. The material draws both sides, so winding carries no meaning.
		private static readonly int[] k_boxTriangles =
		{
			0, 2, 1, 1, 2, 3,
			4, 5, 6, 5, 7, 6,
			0, 1, 4, 1, 5, 4,
			2, 6, 3, 3, 6, 7,
			0, 4, 2, 2, 4, 6,
			1, 3, 5, 3, 7, 5,
		};
	}

	// A DMX driven grid of RGB pixels on a stage, such as an LED matrix panel: a box per pixel
	// in the color its three channels hold. It casts no light. The real panel is in the video,
	// so the grid is a helper for the host's own cameras and no Mikan camera renders it.
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public class MikanRGBPixelGridObject : MikanTransformObject
	{
		private const float k_millimetersToMeters = 0.001f;

		private static Material s_pixelMaterial;

		private MeshFilter _meshFilter;
		private MeshRenderer _meshRenderer;
		private Mesh _mesh;
		private Color[] _colors;
		private int _builtColumns;
		private int _builtRows;
		private bool _hiddenForRender;

		private readonly List<Vector3> _vertices = new List<Vector3>();
		private readonly List<int> _triangles = new List<int>();

		public MikanRGBPixelGridComponentValues PixelGridValues => TransformValues as MikanRGBPixelGridComponentValues;
		public Mesh PixelMesh => _mesh;
		public bool IsShown => _meshRenderer != null && _meshRenderer.enabled;

		// A fixture sits under its stage
		public override int DesiredParentId => PixelGridValues != null && PixelGridValues.stage_id != (int)MikanConstants.InvalidMikanID
			? PixelGridValues.stage_id
			: base.DesiredParentId;

		public override bool IsParentField(string fieldName)
		{
			return fieldName == "stage_id" || base.IsParentField(fieldName);
		}

		public override void Bind(MikanClient client, string systemName, int componentId, MikanComponentValues values)
		{
			base.Bind(client, systemName, componentId, values);

			// The boxes are built in meters under this object, so the root's scale sizes them
			var pixelsObject = new GameObject("Pixels");
			pixelsObject.transform.SetParent(transform, false);
			_meshFilter = pixelsObject.AddComponent<MeshFilter>();
			_meshRenderer = pixelsObject.AddComponent<MeshRenderer>();
			_meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
			_meshRenderer.receiveShadows = false;
			if (s_pixelMaterial == null)
			{
				s_pixelMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.UnlitColor);
			}
			if (s_pixelMaterial != null)
			{
				_meshRenderer.sharedMaterial = s_pixelMaterial;
			}

			_mesh = new Mesh() { name = "Mikan pixel grid" };
			_mesh.MarkDynamic();
			_meshFilter.sharedMesh = _mesh;

			client.DMXStore.Changed += RefreshColors;
			RebuildMesh();
			RefreshVisibility();
		}

		public override void Unbind()
		{
			if (IsBound)
			{
				Client.DMXStore.Changed -= RefreshColors;
			}

			base.Unbind();
		}

		private void OnDestroy()
		{
			if (_mesh != null)
			{
				Destroy(_mesh);
				_mesh = null;
			}
		}

		public override void HideHelpersForRender()
		{
			_hiddenForRender = true;
			RefreshVisibility();
		}

		public override void RestoreHelpers()
		{
			_hiddenForRender = false;
			RefreshVisibility();
		}

		public void RefreshVisibility()
		{
			if (_meshRenderer != null)
			{
				_meshRenderer.enabled = !_hiddenForRender && IsBound && Client.ShowPixelGrids;
			}
		}

		public override void OnValuesChanged(string fieldName)
		{
			base.OnValuesChanged(fieldName);

			switch (fieldName)
			{
			case "grid_columns":
			case "grid_rows":
			case "pixel_size_mm":
			case "pixel_separation_mm":
				RebuildMesh();
				break;
			case "origin_pixel":
			case "zig_zag":
			case "is_disabled":
			case "dmx_universe":
			case "dmx_start_channel":
				RefreshColors();
				break;
			}
		}

		private void RebuildMesh()
		{
			MikanRGBPixelGridComponentValues values = PixelGridValues;
			if (_mesh == null || values == null)
			{
				return;
			}

			_builtColumns = Mathf.Max(0, values.grid_columns);
			_builtRows = Mathf.Max(0, values.grid_rows);

			Vector3 size = values.pixel_size_mm != null
				? new Vector3(values.pixel_size_mm.x, values.pixel_size_mm.y, values.pixel_size_mm.z) * k_millimetersToMeters
				: Vector3.zero;
			Vector2 separation = values.pixel_separation_mm != null
				? new Vector2(values.pixel_separation_mm.x, values.pixel_separation_mm.y) * k_millimetersToMeters
				: Vector2.zero;

			MikanPixelGridLayout.BuildBoxes(_builtColumns, _builtRows, size, separation, _vertices, _triangles);

			_mesh.Clear();
			_mesh.indexFormat = _vertices.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
			_mesh.SetVertices(_vertices);
			_mesh.SetTriangles(_triangles, 0);
			_mesh.RecalculateBounds();
			_colors = new Color[_vertices.Count];

			RefreshColors();
		}

		// Each pixel reads its red, green and blue bytes from the place its wiring gives it in
		// the grid's stream. A disabled grid, or one the editor has sent nothing for, is black.
		public void RefreshColors()
		{
			MikanRGBPixelGridComponentValues values = PixelGridValues;
			if (_mesh == null || _colors == null || values == null || !IsBound)
			{
				return;
			}

			MikanDMXStore store = Client.DMXStore;
			bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;

			for (int row = 0; row < _builtRows; ++row)
			{
				for (int column = 0; column < _builtColumns; ++column)
				{
					Color color = Color.black;
					int wireIndex = MikanPixelGridLayout.GetPixelWireIndex(
						column, row, _builtColumns, _builtRows, values.origin_pixel, values.zig_zag);
					if (!values.is_disabled && wireIndex >= 0)
					{
						int streamOffset = wireIndex * MikanPixelGridLayout.k_channelsPerPixel;
						color = new Color(
							ReadStreamByte(store, values, streamOffset) / 255f,
							ReadStreamByte(store, values, streamOffset + 1) / 255f,
							ReadStreamByte(store, values, streamOffset + 2) / 255f);
						// The bytes are display values. A linear project's shaders work in linear
						// light and encode on output, so the color goes in decoded.
						if (linear)
						{
							color = color.linear;
						}
					}

					int first = (row * _builtColumns + column) * MikanPixelGridLayout.k_boxCornerCount;
					for (int corner = 0; corner < MikanPixelGridLayout.k_boxCornerCount; ++corner)
					{
						_colors[first + corner] = color;
					}
				}
			}

			_mesh.colors = _colors;
		}

		private static byte ReadStreamByte(MikanDMXStore store, MikanRGBPixelGridComponentValues values, int streamOffset)
		{
			MikanPixelGridLayout.GetChannelAddress(
				values.dmx_universe, values.dmx_start_channel, streamOffset, out int universe, out int channel);
			return store.ReadChannel(universe, channel);
		}
	}
}
