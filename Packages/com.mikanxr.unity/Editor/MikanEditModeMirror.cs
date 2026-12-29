using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MikanXR.Unity.Editor
{
	// Shows the editor's stencils in the open scenes while Unity is in edit mode, so the scene can
	// be laid out against them without entering play mode. Each MikanClient in an open scene
	// mirrors under its own root, where its stencils stand when the scene plays. The mirrored
	// objects are not saved with the scene, and they are taken down before anything Unity would
	// carry them through: play mode, a script reload, the scene closing.
	[InitializeOnLoad]
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public static class MikanEditModeMirror
	{
		private const string k_menuPath = "MikanXR/Mirror Stencils In Edit Mode";
		private const string k_enabledPref = "MikanXR.EditModeMirror.Enabled";
		private const double k_scanIntervalSeconds = 1.0;
		private const double k_repaintIntervalSeconds = 0.1;

		private static readonly List<MikanClient> s_clients = new List<MikanClient>();
		private static double s_nextScanTime;
		private static double s_nextRepaintTime;
		private static bool s_repaintWanted;

		public static bool Enabled
		{
			get { return EditorPrefs.GetBool(k_enabledPref, true); }
			set
			{
				EditorPrefs.SetBool(k_enabledPref, value);
				if (!value)
				{
					StopAll();
				}

				s_nextScanTime = 0.0;
			}
		}

		static MikanEditModeMirror()
		{
			// A batch run builds or tests, and has no one to lay a scene out for
			if (Application.isBatchMode)
			{
				return;
			}

			EditorApplication.update += Update;
			EditorApplication.playModeStateChanged += HandlePlayModeStateChanged;
			EditorApplication.quitting += StopAll;
			AssemblyReloadEvents.beforeAssemblyReload += StopAll;
			EditorSceneManager.sceneClosing += HandleSceneClosing;
		}

		[MenuItem(k_menuPath)]
		private static void ToggleEnabled()
		{
			Enabled = !Enabled;
		}

		[MenuItem(k_menuPath, true)]
		private static bool ValidateToggleEnabled()
		{
			Menu.SetChecked(k_menuPath, Enabled);
			return true;
		}

		private static void Update()
		{
			// The running client owns the connection from the moment play mode is asked for
			if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || !Enabled)
			{
				if (s_clients.Count > 0)
				{
					StopAll();
				}

				return;
			}

			double now = EditorApplication.timeSinceStartup;
			if (now >= s_nextScanTime)
			{
				s_nextScanTime = now + k_scanIntervalSeconds;
				Scan();
			}

			for (int index = s_clients.Count - 1; index >= 0; --index)
			{
				MikanClient client = s_clients[index];

				// A client that was deleted or switched off takes its mirror with it
				if (client == null || !client.isActiveAndEnabled || !client.IsEditModeMirror)
				{
					s_clients.RemoveAt(index);
					Stop(client);
					continue;
				}

				s_repaintWanted |= client.TickEditModeMirror();
			}

			if (s_repaintWanted && now >= s_nextRepaintTime)
			{
				s_repaintWanted = false;
				s_nextRepaintTime = now + k_repaintIntervalSeconds;
				UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
			}
		}

		// Starts a mirror on each client of the open scenes that has none. The search also finds
		// the clients of prefab assets and of a prefab being edited, which mirror nothing.
		private static void Scan()
		{
			foreach (MikanClient client in Resources.FindObjectsOfTypeAll<MikanClient>())
			{
				if (!client.isActiveAndEnabled || s_clients.Contains(client) || EditorUtility.IsPersistent(client) ||
					EditorSceneManager.IsPreviewSceneObject(client))
				{
					continue;
				}

				client.StartEditModeMirror();
				if (client.IsEditModeMirror)
				{
					s_clients.Add(client);
					s_repaintWanted = true;
				}
			}
		}

		private static void HandlePlayModeStateChanged(PlayModeStateChange change)
		{
			if (change == PlayModeStateChange.ExitingEditMode)
			{
				StopAll();
			}
			else if (change == PlayModeStateChange.EnteredEditMode)
			{
				s_nextScanTime = 0.0;
			}
		}

		private static void HandleSceneClosing(Scene scene, bool removingScene)
		{
			for (int index = s_clients.Count - 1; index >= 0; --index)
			{
				MikanClient client = s_clients[index];
				if (client == null || client.gameObject.scene == scene)
				{
					s_clients.RemoveAt(index);
					Stop(client);
				}
			}
		}

		private static void StopAll()
		{
			foreach (MikanClient client in s_clients)
			{
				Stop(client);
			}

			s_clients.Clear();
			SceneView.RepaintAll();
		}

		// The client may be a destroyed component, whose managed half still holds the connection
		private static void Stop(MikanClient client)
		{
			if (!ReferenceEquals(client, null))
			{
				client.StopEditModeMirror();
			}
		}
	}
}
