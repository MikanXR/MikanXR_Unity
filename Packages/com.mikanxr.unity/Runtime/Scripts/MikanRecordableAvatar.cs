using System.Collections;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace MikanXR.Unity
{
	public enum MikanAvatarModelState
	{
		// No model path: the avatar records with no model
		None,
		// The model file is being read and hashed, and the avatar waits for it
		Reading,
		// The hash is known and the avatar records under it
		Ready,
		// The file could not be read: the avatar records with no model
		Failed
	}

	// Marks an avatar for the client's avatar recorder. A host adds it to the avatar's root
	// GameObject and sets the path of the model file the avatar was loaded from. While the editor
	// records a take, every enabled one is written into it: each transform under the root as a
	// joint named by the transform's name, and the blend shapes of the skinned meshes under the
	// root as morph targets.
	//
	// The model file is what a renderer rebuilds the avatar from, so it travels with the take,
	// named by its SHA-256. It is read once per path, through a file:// request. Without a path
	// the poses still record, but a renderer has no model to put them on.
	[DisallowMultipleComponent]
#if UNITY_6000_5_OR_NEWER
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public class MikanRecordableAvatar : MonoBehaviour
	{
		[Tooltip("The avatar's name in a recording. Empty takes the GameObject's name.")]
		[SerializeField] private string _avatarName = "";
		[Tooltip("The absolute path of the model file this avatar was loaded from, which is uploaded with a recording.")]
		[SerializeField] private string _modelPath = "";
		[Tooltip("Off keeps this avatar out of recordings without removing the component.")]
		[SerializeField] private bool _recordingEnabled = true;

		private const int k_hashBlockBytes = 1 << 20;
		private const float k_hashSliceSeconds = 0.004f;

		private struct MorphSource
		{
			public SkinnedMeshRenderer renderer;
			public int blendShapeIndex;
			public int morphIndex;
		}

		private static readonly List<MikanRecordableAvatar> s_enabledAvatars = new List<MikanRecordableAvatar>();
		private static readonly List<Transform> s_scratchJoints = new List<Transform>();
		private static readonly List<int> s_scratchParents = new List<int>();

		private string _modelSha256 = "";
		private MikanAvatarModelState _modelState = MikanAvatarModelState.None;
		private int _modelReadSerial = 0;
		private bool _modelReadRunning = false;

		private bool _structureBuilt = false;
		private int _structureVersion = 0;
		private int _hierarchyCount = 0;
		private readonly List<Transform> _joints = new List<Transform>();
		private readonly List<int> _jointParents = new List<int>();
		private readonly List<string> _jointNames = new List<string>();
		private readonly List<string> _morphTargetNames = new List<string>();
		private MorphSource[] _morphSources = new MorphSource[0];
		private float[] _restPose = new float[0];
		private float[] _jointPoses = new float[0];
		private float[] _morphWeights = new float[0];
		private MikanAvatarRestSources _restSources;

		// Every avatar whose component is enabled on an active GameObject, which is the set the
		// recorder follows
		public static IReadOnlyList<MikanRecordableAvatar> EnabledAvatars => s_enabledAvatars;

		public string AvatarName
		{
			get { return string.IsNullOrEmpty(_avatarName) ? gameObject.name : _avatarName; }
			set { _avatarName = value ?? ""; }
		}

		// Off takes the avatar out of the recording at the next frame, and on puts it back
		public bool RecordingEnabled
		{
			get { return _recordingEnabled; }
			set { _recordingEnabled = value; }
		}

		// Setting another path reads and hashes that file. The avatar leaves a running recording
		// until the hash is known, then joins it again as the new model.
		public string ModelPath
		{
			get { return _modelPath; }
			set
			{
				value = value ?? "";
				if (_modelPath == value)
				{
					return;
				}

				_modelPath = value;
				BeginModelRead();
			}
		}

		public MikanAvatarModelState ModelState => _modelState;
		// Lowercase hex, and empty unless the state is Ready
		public string ModelSha256 => _modelSha256;

		// For a host that already knows the file's SHA-256, which skips the read. Without a hash
		// this is the same as setting the path.
		public void SetModel(string modelPath, string modelSha256)
		{
			_modelPath = modelPath ?? "";
			if (string.IsNullOrEmpty(modelSha256))
			{
				BeginModelRead();
				return;
			}

			++_modelReadSerial;
			_modelReadRunning = false;
			_modelSha256 = modelSha256.ToLowerInvariant();
			_modelState = MikanAvatarModelState.Ready;
		}

		// Counts up each time the joints or the morph targets change, which the recorder reads as
		// another avatar
		public int StructureVersion => _structureVersion;
		public int JointCount => _joints.Count;
		public IReadOnlyList<Transform> Joints => _joints;
		public IReadOnlyList<string> JointNames => _jointNames;
		public IReadOnlyList<int> JointParents => _jointParents;
		public IReadOnlyList<string> MorphTargetNames => _morphTargetNames;
		public MikanAvatarRestSources RestSources => _restSources;

		// Seven floats per joint. The arrays are the component's own and are written again by
		// each SamplePose, so a caller reads them and keeps nothing.
		public float[] RestPose => _restPose;
		public float[] JointPoses => _jointPoses;
		public float[] MorphWeights => _morphWeights;

		private void OnEnable()
		{
			s_enabledAvatars.Add(this);

			if (!string.IsNullOrEmpty(_modelPath) && _modelState != MikanAvatarModelState.Ready && !_modelReadRunning)
			{
				BeginModelRead();
			}
		}

		private void OnDisable()
		{
			s_enabledAvatars.Remove(this);

			// A read in flight is dropped, and OnEnable starts it again
			if (_modelReadRunning)
			{
				++_modelReadSerial;
				_modelReadRunning = false;
			}
		}

		// Reads the hierarchy again. The component notices transforms that come and go by itself.
		// A host calls this after a change it cannot see, such as a renamed transform or a mesh
		// swapped for one with other blend shapes.
		public void RefreshStructure()
		{
			BuildStructure();
		}

		// Builds the joints on first use, and again when the hierarchy holds other transforms
		// than it did. Cheap when nothing changed.
		public void RefreshStructureIfChanged()
		{
			if (!_structureBuilt)
			{
				BuildStructure();
				return;
			}

			int hierarchyCount = transform.hierarchyCount;
			if (hierarchyCount == _hierarchyCount)
			{
				return;
			}

			// The count covers the whole hierarchy the root sits in, so the joints are compared
			// before a change elsewhere is taken for a change here
			_hierarchyCount = hierarchyCount;
			MikanAvatarPose.CollectJoints(transform, s_scratchJoints, s_scratchParents);

			bool same = s_scratchJoints.Count == _joints.Count;
			for (int jointIndex = 0; same && jointIndex < _joints.Count; ++jointIndex)
			{
				same = s_scratchJoints[jointIndex] == _joints[jointIndex] && s_scratchParents[jointIndex] == _jointParents[jointIndex];
			}

			s_scratchJoints.Clear();
			s_scratchParents.Clear();

			if (!same)
			{
				BuildStructure();
			}
		}

		private void BuildStructure()
		{
			Transform root = transform;

			MikanAvatarPose.CollectJoints(root, _joints, _jointParents);
			_hierarchyCount = root.hierarchyCount;

			_jointNames.Clear();
			for (int jointIndex = 0; jointIndex < _joints.Count; ++jointIndex)
			{
				_jointNames.Add(SanitizeName(_joints[jointIndex].name));
			}

			SkinnedMeshRenderer[] renderers = GetComponentsInChildren<SkinnedMeshRenderer>(true);
			BuildMorphTargets(renderers);

			var skeletonLocals = new Dictionary<string, Matrix4x4>();
			var bindPoses = new Dictionary<Transform, Matrix4x4>();
			MikanAvatarPose.CollectSkeletonLocals(GetComponentInChildren<Animator>(true), skeletonLocals);
			MikanAvatarPose.CollectBindPoses(root, renderers, bindPoses);

			var restMatrices = new Matrix4x4[_joints.Count];
			_restSources = MikanAvatarPose.ComputeRestMatrices(_joints, _jointParents, skeletonLocals, bindPoses, restMatrices);

			_restPose = new float[MikanAvatarPose.FloatsPerJoint * _joints.Count];
			_jointPoses = new float[_restPose.Length];
			for (int jointIndex = 0; jointIndex < _joints.Count; ++jointIndex)
			{
				MikanAvatarPose.WriteJoint(restMatrices[jointIndex], _restPose, jointIndex * MikanAvatarPose.FloatsPerJoint);
			}

			_structureBuilt = true;
			++_structureVersion;
		}

		// The union of the blend shape names of every skinned mesh under the root, in the order
		// they are first met
		private void BuildMorphTargets(SkinnedMeshRenderer[] renderers)
		{
			_morphTargetNames.Clear();
			var morphIndexByName = new Dictionary<string, int>();
			var sources = new List<MorphSource>();

			foreach (SkinnedMeshRenderer renderer in renderers)
			{
				Mesh mesh = renderer.sharedMesh;
				if (mesh == null)
				{
					continue;
				}

				for (int blendShapeIndex = 0; blendShapeIndex < mesh.blendShapeCount; ++blendShapeIndex)
				{
					string morphName = SanitizeName(mesh.GetBlendShapeName(blendShapeIndex));
					if (!morphIndexByName.TryGetValue(morphName, out int morphIndex))
					{
						morphIndex = _morphTargetNames.Count;
						morphIndexByName.Add(morphName, morphIndex);
						_morphTargetNames.Add(morphName);
					}

					sources.Add(new MorphSource() { renderer = renderer, blendShapeIndex = blendShapeIndex, morphIndex = morphIndex });
				}
			}

			_morphSources = sources.ToArray();
			_morphWeights = new float[_morphTargetNames.Count];
		}

		// A name list crosses to the writer joined with line feeds, so a name holds none
		private static string SanitizeName(string name)
		{
			return string.IsNullOrEmpty(name) ? "" : name.Replace('\n', '_');
		}

		// Fills JointPoses and MorphWeights from the avatar as it stands. A Unity blend shape
		// weight runs 0 to 100 and a morph weight 0 to 1. A morph target several meshes share
		// takes the largest of their weights.
		public void SamplePose()
		{
			// The recorder checks the hierarchy before it samples. A pose never rebuilds the joints
			// by itself, since the counts must stay those the avatar registered with.
			if (!_structureBuilt)
			{
				BuildStructure();
			}

			Matrix4x4 worldToRoot = transform.worldToLocalMatrix;
			for (int jointIndex = 0; jointIndex < _joints.Count; ++jointIndex)
			{
				MikanAvatarPose.WriteJoint(
					worldToRoot * _joints[jointIndex].localToWorldMatrix,
					_jointPoses,
					jointIndex * MikanAvatarPose.FloatsPerJoint);
			}

			for (int morphIndex = 0; morphIndex < _morphWeights.Length; ++morphIndex)
			{
				_morphWeights[morphIndex] = 0f;
			}

			for (int sourceIndex = 0; sourceIndex < _morphSources.Length; ++sourceIndex)
			{
				MorphSource source = _morphSources[sourceIndex];
				if (source.renderer == null)
				{
					continue;
				}

				float weight = Mathf.Clamp01(source.renderer.GetBlendShapeWeight(source.blendShapeIndex) * 0.01f);
				if (weight > _morphWeights[source.morphIndex])
				{
					_morphWeights[source.morphIndex] = weight;
				}
			}
		}

		private void BeginModelRead()
		{
			++_modelReadSerial;
			_modelReadRunning = false;
			_modelSha256 = "";

			if (string.IsNullOrEmpty(_modelPath))
			{
				_modelState = MikanAvatarModelState.None;
				return;
			}

			// An inactive object runs no coroutine, so the read waits for OnEnable
			_modelState = MikanAvatarModelState.Reading;
			if (isActiveAndEnabled)
			{
				_modelReadRunning = true;
				StartCoroutine(ReadModelRoutine(_modelPath, _modelReadSerial));
			}
		}

		private void EndModelRead(string sha256)
		{
			_modelReadRunning = false;
			_modelSha256 = sha256 ?? "";
			_modelState = sha256 != null ? MikanAvatarModelState.Ready : MikanAvatarModelState.Failed;
		}

		// Reads the file through a request, since a sandboxed host has no file access, and hashes
		// it a slice per frame so a large model does not stall the host
		private IEnumerator ReadModelRoutine(string modelPath, int serial)
		{
			string fileUrl = MikanUnityAvatarUploadTransport.ToFileUrl(modelPath);
			if (fileUrl == null)
			{
				Debug.LogWarning($"[MikanXR] MikanRecordableAvatar: {modelPath} is not an absolute file path, so {AvatarName} records with no model", this);
				EndModelRead(null);
				yield break;
			}

			byte[] bytes;
			using (UnityWebRequest request = UnityWebRequest.Get(fileUrl))
			{
				yield return request.SendWebRequest();

				if (serial != _modelReadSerial)
				{
					yield break;
				}

				if (request.result != UnityWebRequest.Result.Success)
				{
					Debug.LogWarning($"[MikanXR] MikanRecordableAvatar: reading {modelPath} failed ({request.error}), so {AvatarName} records with no model", this);
					EndModelRead(null);
					yield break;
				}

				bytes = request.downloadHandler.data ?? new byte[0];
			}

			using (SHA256 sha256 = SHA256.Create())
			{
				float sliceStart = Time.realtimeSinceStartup;
				for (int offset = 0; offset < bytes.Length; offset += k_hashBlockBytes)
				{
					sha256.TransformBlock(bytes, offset, Mathf.Min(k_hashBlockBytes, bytes.Length - offset), null, 0);

					if (Time.realtimeSinceStartup - sliceStart >= k_hashSliceSeconds)
					{
						yield return null;

						if (serial != _modelReadSerial)
						{
							yield break;
						}

						sliceStart = Time.realtimeSinceStartup;
					}
				}

				sha256.TransformFinalBlock(bytes, 0, 0);
				EndModelRead(ToLowerHex(sha256.Hash));
			}

			Debug.Log($"[MikanXR] MikanRecordableAvatar: {AvatarName} has the model {_modelSha256} ({bytes.Length} bytes from {modelPath})", this);
		}

		private static string ToLowerHex(byte[] bytes)
		{
			const string hexDigits = "0123456789abcdef";

			var builder = new StringBuilder(bytes.Length * 2);
			foreach (byte value in bytes)
			{
				builder.Append(hexDigits[value >> 4]).Append(hexDigits[value & 0x0F]);
			}

			return builder.ToString();
		}
	}
}
