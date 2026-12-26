using UnityEngine;

namespace MikanXR.Unity
{
	// Draws a Mikan camera's field of view from its intrinsics, so the host's own view shows
	// where each camera looks from. The camera the current scene is shot through gets a yellow
	// frustum, as the editor draws a camera it has selected, and every other camera a short gray
	// pyramid. It hides around every Mikan render, so the published frames never carry it.
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public class MikanCameraVisualizer : MonoBehaviour
	{
		private const int k_pyramidPointCount = 12;
		private const int k_frustumPointCount = 16;

		private static readonly Color k_activeColor = Color.yellow;
		private static readonly Color k_inactiveColor = new Color(0.7f, 0.7f, 0.7f);

		private LineRenderer _lineRenderer;
		private bool _visible = true;
		private static Material s_lineMaterial;

		public void Initialize()
		{
			_lineRenderer = gameObject.AddComponent<LineRenderer>();
			_lineRenderer.useWorldSpace = false;
			_lineRenderer.startWidth = 0.01f;
			_lineRenderer.endWidth = 0.01f;
			_lineRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
			_lineRenderer.receiveShadows = false;
			_lineRenderer.positionCount = 0;

			if (s_lineMaterial == null)
			{
				s_lineMaterial = MikanShaderLibrary.CreateMaterial(MikanShaderLibrary.UnlitColor);
			}

			if (s_lineMaterial != null)
			{
				_lineRenderer.sharedMaterial = s_lineMaterial;
			}
			SetColor(k_inactiveColor);
		}

		private void SetColor(Color color)
		{
			_lineRenderer.startColor = color;
			_lineRenderer.endColor = color;
		}

		public void SetVisible(bool visible)
		{
			_visible = visible;
			EndRender();
		}

		// A Mikan camera is about to render; EndRender gives the host view back
		public void BeginRender()
		{
			if (_lineRenderer != null)
			{
				_lineRenderer.enabled = false;
			}
		}

		public void EndRender()
		{
			if (_lineRenderer != null)
			{
				_lineRenderer.enabled = _visible;
			}
		}

		// The inactive pyramid in the camera's own space: +Z forward, with the off-center extents
		// the principal point implies, and its base the given length from the camera
		public void RebuildStub(int pixelWidth, int pixelHeight, double fx, double fy, double cx, double cy, float length)
		{
			if (_lineRenderer == null || pixelWidth <= 0 || pixelHeight <= 0 || fx <= 0 || fy <= 0)
			{
				return;
			}

			float leftRatio = (float)(-cx / fx);
			float rightRatio = (float)((pixelWidth - cx) / fx);
			float topRatio = (float)(cy / fy);
			float bottomRatio = (float)(-(pixelHeight - cy) / fy);

			Vector3[] corners = Corners(length, leftRatio, rightRatio, topRatio, bottomRatio);
			Vector3 origin = Vector3.zero;

			var points = new Vector3[k_pyramidPointCount];
			int point = 0;

			// Four edges from the origin to the base's corners, each returning along a base edge
			for (int corner = 0; corner < 4; ++corner)
			{
				points[point++] = origin;
				points[point++] = corners[corner];
				points[point++] = corners[(corner + 1) % 4];
			}

			_lineRenderer.positionCount = point;
			_lineRenderer.SetPositions(points);
			SetColor(k_inactiveColor);
		}

		// The active frustum in the camera's own space, between the two given distances
		public void RebuildFrustum(int pixelWidth, int pixelHeight, double fx, double fy, double cx, double cy, float near, float far)
		{
			if (_lineRenderer == null || pixelWidth <= 0 || pixelHeight <= 0 || fx <= 0 || fy <= 0 || far <= near)
			{
				return;
			}

			float leftRatio = (float)(-cx / fx);
			float rightRatio = (float)((pixelWidth - cx) / fx);
			float topRatio = (float)(cy / fy);
			float bottomRatio = (float)(-(pixelHeight - cy) / fy);

			Vector3[] n = Corners(near, leftRatio, rightRatio, topRatio, bottomRatio);
			Vector3[] f = Corners(far, leftRatio, rightRatio, topRatio, bottomRatio);

			// One strip over all twelve edges: the near rectangle, then the far one, dipping back
			// to each near corner along the edge that joins the two
			var points = new Vector3[k_frustumPointCount]
			{
				n[0], n[1], n[2], n[3], n[0],
				f[0], f[1], n[1], f[1],
				f[2], n[2], f[2],
				f[3], n[3], f[3], f[0],
			};

			_lineRenderer.positionCount = points.Length;
			_lineRenderer.SetPositions(points);
			SetColor(k_activeColor);
		}

		private static Vector3[] Corners(float distance, float left, float right, float top, float bottom)
		{
			return new Vector3[]
			{
				new Vector3(right * distance, top * distance, distance),
				new Vector3(left * distance, top * distance, distance),
				new Vector3(left * distance, bottom * distance, distance),
				new Vector3(right * distance, bottom * distance, distance),
			};
		}
	}
}
