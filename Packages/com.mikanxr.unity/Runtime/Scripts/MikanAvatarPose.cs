using System.Collections.Generic;
using UnityEngine;

namespace MikanXR.Unity
{
	// How many joints of an avatar took their rest pose from each source
	public struct MikanAvatarRestSources
	{
		public int fromSkeleton;
		public int fromBindPose;
		public int fromCurrentPose;
	}

	// The numbers a recorded avatar is made of. Avatar model space is right handed with +Y up, in
	// meters, and a Unity pose taken relative to the avatar's root becomes model space through
	// the same Z mirror as everything else (MikanMath): a matrix M becomes S * M * S with
	// S = diag(1, 1, -1, 1). A joint is seven floats, the rotation quaternion (x, y, z, w) then
	// the translation, relative to the avatar's root and not to its parent, with scale dropped.
	public static class MikanAvatarPose
	{
		public const int FloatsPerJoint = 7;

		// Every transform under the root, depth first, so a parent always comes before its
		// children. The root itself is not a joint: the root transform of each pose carries it.
		// A joint directly under the root has the parent index -1.
		public static void CollectJoints(Transform root, List<Transform> joints, List<int> parents)
		{
			joints.Clear();
			parents.Clear();
			AppendChildren(root, -1, joints, parents);
		}

		private static void AppendChildren(Transform parent, int parentIndex, List<Transform> joints, List<int> parents)
		{
			int childCount = parent.childCount;
			for (int childIndex = 0; childIndex < childCount; ++childIndex)
			{
				Transform child = parent.GetChild(childIndex);
				int index = joints.Count;
				joints.Add(child);
				parents.Add(parentIndex);
				AppendChildren(child, index, joints, parents);
			}
		}

		// A joint's pose in the root's space, in Unity's handedness
		public static Matrix4x4 RootRelative(Transform root, Transform joint)
		{
			return root.worldToLocalMatrix * joint.localToWorldMatrix;
		}

		// Writes a pose held as a Unity matrix as a joint's seven floats in model space. The
		// basis is made orthonormal first, which drops any scale, and a basis with no length
		// (a bone scaled to nothing) reads as no rotation.
		public static void WriteJoint(Matrix4x4 unityPose, float[] jointFloats, int offset)
		{
			Vector3 forward = unityPose.GetColumn(2);
			Vector3 up = unityPose.GetColumn(1);
			Quaternion rotation = forward.sqrMagnitude > 1e-12f && up.sqrMagnitude > 1e-12f
				? Quaternion.LookRotation(forward, up)
				: Quaternion.identity;

			MikanQuatMirror(rotation, jointFloats, offset);
			jointFloats[offset + 4] = unityPose.m03;
			jointFloats[offset + 5] = unityPose.m13;
			jointFloats[offset + 6] = -unityPose.m23;
		}

		// MikanMath.ToMikanRotation without the object
		private static void MikanQuatMirror(Quaternion rotation, float[] jointFloats, int offset)
		{
			jointFloats[offset] = -rotation.x;
			jointFloats[offset + 1] = -rotation.y;
			jointFloats[offset + 2] = rotation.z;
			jointFloats[offset + 3] = rotation.w;
		}

		// S * M * S: the same transform between the mirrored spaces
		public static Matrix4x4 ToMikanMatrix(Matrix4x4 unityMatrix)
		{
			Matrix4x4 mikanMatrix = unityMatrix;
			mikanMatrix.m02 = -unityMatrix.m02;
			mikanMatrix.m12 = -unityMatrix.m12;
			mikanMatrix.m32 = -unityMatrix.m32;
			mikanMatrix.m20 = -unityMatrix.m20;
			mikanMatrix.m21 = -unityMatrix.m21;
			mikanMatrix.m23 = -unityMatrix.m23;

			return mikanMatrix;
		}

		// What carries the avatar's model space into the stage space of a camera, in Unity's
		// handedness. The stage's inverse takes out the client root, the world scale and any
		// pinned stage placement, and the avatar root's own scale stays in.
		public static Matrix4x4 RootToStage(Transform stage, Transform avatarRoot)
		{
			return stage.worldToLocalMatrix * avatarRoot.localToWorldMatrix;
		}

		// Writes a Unity matrix as the 16 row major floats of the same transform in Mikan space
		public static void WriteMikanRowMajor(Matrix4x4 unityMatrix, float[] rowMajor)
		{
			Matrix4x4 mikanMatrix = ToMikanMatrix(unityMatrix);
			for (int row = 0; row < 4; ++row)
			{
				for (int column = 0; column < 4; ++column)
				{
					rowMajor[row * 4 + column] = mikanMatrix[row, column];
				}
			}
		}

		// Rest source two: the skeleton an Animator's avatar was built from, which holds each
		// transform's local pose at rest by name. Empty when there is no avatar, or its
		// description lists no skeleton. The first entry of a name wins. A humanoid avatar
		// Unity built on import holds its enforced T-pose here, not the pose of the model file,
		// which is why the bind poses are asked first.
		public static void CollectSkeletonLocals(Animator animator, Dictionary<string, Matrix4x4> localsByName)
		{
			localsByName.Clear();
			if (animator != null && animator.avatar != null)
			{
				CollectSkeletonLocals(animator.avatar.humanDescription.skeleton, localsByName);
			}
		}

		public static void CollectSkeletonLocals(SkeletonBone[] skeleton, Dictionary<string, Matrix4x4> localsByName)
		{
			localsByName.Clear();
			if (skeleton == null)
			{
				return;
			}

			foreach (SkeletonBone bone in skeleton)
			{
				if (!string.IsNullOrEmpty(bone.name) && !localsByName.ContainsKey(bone.name))
				{
					localsByName.Add(bone.name, Matrix4x4.TRS(bone.position, bone.rotation, bone.scale));
				}
			}
		}

		// Rest source one: the bind poses of the skinned meshes. A bind pose takes the mesh's
		// space into the bone's, so its inverse is the bone in the renderer's space as the mesh
		// was bound, which the renderer's own place under the root carries into root space. A
		// bone several renderers share rests in the same place by each of them, so the first
		// renderer that lists it gives its rest and the others are not compared.
		public static void CollectBindPoses(Transform root, IList<SkinnedMeshRenderer> renderers, Dictionary<Transform, Matrix4x4> rootRelativeByBone)
		{
			rootRelativeByBone.Clear();

			for (int rendererIndex = 0; rendererIndex < renderers.Count; ++rendererIndex)
			{
				SkinnedMeshRenderer renderer = renderers[rendererIndex];
				if (renderer == null || renderer.sharedMesh == null)
				{
					continue;
				}

				Transform[] bones = renderer.bones;
				Matrix4x4[] bindPoses = renderer.sharedMesh.bindposes;
				Matrix4x4 rendererInRoot = RootRelative(root, renderer.transform);
				int boneCount = Mathf.Min(bones.Length, bindPoses.Length);

				for (int boneIndex = 0; boneIndex < boneCount; ++boneIndex)
				{
					Transform bone = bones[boneIndex];
					if (bone != null && !rootRelativeByBone.ContainsKey(bone))
					{
						rootRelativeByBone.Add(bone, rendererInRoot * bindPoses[boneIndex].inverse);
					}
				}
			}
		}

		// Rest source three: the joint's local pose as it stands, under its parent's rest
		public static Matrix4x4 CurrentLocal(Transform joint)
		{
			return Matrix4x4.TRS(joint.localPosition, joint.localRotation, joint.localScale);
		}

		// Each joint's rest pose in the root's space, in Unity's handedness, from the first
		// source that knows the joint: its bind pose, else the skeleton entry of its name under
		// its parent's rest, else its local pose as it stands under its parent's rest. A parent
		// comes before its children, so its rest is known when a child asks for it.
		public static MikanAvatarRestSources ComputeRestMatrices(
			IList<Transform> joints,
			IList<int> parents,
			Dictionary<string, Matrix4x4> skeletonLocalsByName,
			Dictionary<Transform, Matrix4x4> bindPosesByBone,
			Matrix4x4[] restMatrices)
		{
			var sources = new MikanAvatarRestSources();

			for (int jointIndex = 0; jointIndex < joints.Count; ++jointIndex)
			{
				Transform joint = joints[jointIndex];
				int parentIndex = parents[jointIndex];
				Matrix4x4 parentRest = parentIndex >= 0 ? restMatrices[parentIndex] : Matrix4x4.identity;

				if (bindPosesByBone != null && bindPosesByBone.TryGetValue(joint, out Matrix4x4 bindPose))
				{
					restMatrices[jointIndex] = bindPose;
					++sources.fromBindPose;
				}
				else if (skeletonLocalsByName != null && skeletonLocalsByName.TryGetValue(joint.name, out Matrix4x4 skeletonLocal))
				{
					restMatrices[jointIndex] = parentRest * skeletonLocal;
					++sources.fromSkeleton;
				}
				else
				{
					restMatrices[jointIndex] = parentRest * CurrentLocal(joint);
					++sources.fromCurrentPose;
				}
			}

			return sources;
		}
	}
}
