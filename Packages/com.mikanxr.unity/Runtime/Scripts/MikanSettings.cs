using System;
using System.Collections.Generic;
using UnityEngine;

namespace MikanXR.Unity
{
	[Serializable]
	public class MikanStagePlacement
	{
		public string stageName = "";
		public Vector3 position = Vector3.zero;
		public Vector3 eulerAngles = Vector3.zero;
		public Vector3 scale = Vector3.one;
	}

	// Everything the client persists between runs. The host decides where it lives through
	// IMikanSettingsProvider; the Unity project keeps these on the MikanClient component and a
	// host such as VNyan supplies its own store.
	[Serializable]
	public class MikanSettings
	{
		public string host = "";
		public string port = "";

		// Unity units per Mikan meter. The editor's scenes are metric and tabletop sized; a host
		// whose world is built to a different unit, or whose avatar is meant to tower over a desk,
		// scales the whole mirrored scene by this.
		public float worldScale = 1f;

		public bool showCameraFrustums = true;
		// The translucent preview the host's own cameras see; the Mikan cameras never render it
		public bool showStencils = true;
		// The translucent cones of the spot lights, host view only as well
		public bool showLightCones = true;
		// The pixel grids, drawn in their live colors, host view only as well: the real panel is
		// in the video, so a Mikan camera never renders one over it
		public bool showPixelGrids = true;
		public bool renderStencils = true;
		// The shadow buffer needs stencils to catch on, so it is only published while both are on
		public bool renderShadows = true;
		// The packed depth buffer is off by default: the stencil knockout already cuts the character
		// out behind real geometry, so depth is only for a compositor that keys on it. With a stencil's
		// client_holdout off the editor needs the published depth to decide occlusion, so turn it on then.
		public bool renderDepth = false;
		public float shadowStrength = 0.7f;

		// The editor's lights in the host scene: the captured light environment as the ambient
		// probe and a key light, and the DMX spot lights as spot lights. The scale multiplies both.
		public bool applyLightEnvironment = true;
		public bool applySpotLights = true;
		public float lightIntensityScale = 1f;

		// The root's own placement in the host scene, for a host that creates the root itself
		public bool applyRootTransform = false;
		public Vector3 rootPosition = Vector3.zero;
		public Vector3 rootEulerAngles = Vector3.zero;
		public Vector3 rootScale = Vector3.one;

		// Stages the user has placed in the host scene, which then ignore the editor's transform
		public List<MikanStagePlacement> stagePlacements = new List<MikanStagePlacement>();

		public MikanStagePlacement FindStagePlacement(string stageName)
		{
			foreach (MikanStagePlacement placement in stagePlacements)
			{
				if (placement.stageName == stageName)
				{
					return placement;
				}
			}

			return null;
		}

		public MikanStagePlacement SetStagePlacement(string stageName, Vector3 position, Vector3 eulerAngles, Vector3 scale)
		{
			MikanStagePlacement placement = FindStagePlacement(stageName);
			if (placement == null)
			{
				placement = new MikanStagePlacement() { stageName = stageName };
				stagePlacements.Add(placement);
			}

			placement.position = position;
			placement.eulerAngles = eulerAngles;
			placement.scale = scale;

			return placement;
		}

		public void ClearStagePlacement(string stageName)
		{
			stagePlacements.RemoveAll(placement => placement.stageName == stageName);
		}
	}

	public interface IMikanSettingsProvider
	{
		// Returns false when nothing was stored yet, leaving the settings as they were
		bool Load(MikanSettings settings);
		void Save(MikanSettings settings);
	}
}
