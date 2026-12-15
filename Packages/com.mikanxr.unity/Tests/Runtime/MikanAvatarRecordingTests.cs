using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;
using UnityEngine.TestTools.Utils;

namespace MikanXR.Unity.Tests
{
	// The avatar recording pieces, checked without an editor: the joints and poses a recordable
	// avatar yields, each rest pose source, the root transform, the morph targets, the client
	// frame index, and the recorder's calls against a writer that only notes them.
	public class MikanAvatarRecordingTests
	{
		private readonly List<UnityEngine.Object> _spawned = new List<UnityEngine.Object>();

		[TearDown]
		public void TearDown()
		{
			foreach (UnityEngine.Object spawned in _spawned)
			{
				if (spawned != null)
				{
					UnityEngine.Object.DestroyImmediate(spawned);
				}
			}
			_spawned.Clear();
		}

		private Transform Spawn(string objectName, Transform parent = null)
		{
			var spawned = new GameObject(objectName);
			if (parent != null)
			{
				spawned.transform.SetParent(parent, false);
			}
			else
			{
				_spawned.Add(spawned);
			}

			return spawned.transform;
		}

		// root > (Hips > (Spine > Head, LeftLeg), Body)
		private Transform SpawnRig(out Transform hips, out Transform spine, out Transform head, out Transform leftLeg, out Transform body)
		{
			Transform root = Spawn("Avatar");
			hips = Spawn("Hips", root);
			spine = Spawn("Spine", hips);
			head = Spawn("Head", spine);
			leftLeg = Spawn("LeftLeg", hips);
			body = Spawn("Body", root);

			return root;
		}

		private static void AssertJoint(float[] joints, int jointIndex, Quaternion unityRotation, Vector3 unityPosition, string message)
		{
			int offset = jointIndex * MikanAvatarPose.FloatsPerJoint;
			MikanQuatf rotation = MikanMath.ToMikanRotation(unityRotation);
			MikanVector3f position = MikanMath.ToMikanPosition(unityPosition);

			var actual = new Quaternion(joints[offset], joints[offset + 1], joints[offset + 2], joints[offset + 3]);
			var expected = new Quaternion(rotation.x, rotation.y, rotation.z, rotation.w);
			// q and -q are the same rotation
			Assert.That(Mathf.Abs(Quaternion.Dot(actual, expected)), Is.EqualTo(1f).Within(1e-4f), message + " rotation");
			Assert.That(joints[offset + 4], Is.EqualTo(position.x).Within(1e-4f), message + " x");
			Assert.That(joints[offset + 5], Is.EqualTo(position.y).Within(1e-4f), message + " y");
			Assert.That(joints[offset + 6], Is.EqualTo(position.z).Within(1e-4f), message + " z");
		}

		[Test]
		public void JointsComeParentsFirstUnderTheirTransformNames()
		{
			Transform root = SpawnRig(out _, out _, out _, out _, out _);
			MikanRecordableAvatar avatar = root.gameObject.AddComponent<MikanRecordableAvatar>();
			avatar.RefreshStructureIfChanged();

			CollectionAssert.AreEqual(new[] { "Hips", "Spine", "Head", "LeftLeg", "Body" }, avatar.JointNames);
			CollectionAssert.AreEqual(new[] { -1, 0, 1, 0, -1 }, avatar.JointParents);
			for (int jointIndex = 0; jointIndex < avatar.JointCount; ++jointIndex)
			{
				Assert.That(avatar.JointParents[jointIndex], Is.LessThan(jointIndex), "a parent comes before its child");
			}

			Assert.That(avatar.AvatarName, Is.EqualTo("Avatar"));
		}

		[Test]
		public void HierarchyChangeRebuildsTheJointsAndCountsAVersion()
		{
			Transform root = SpawnRig(out _, out _, out Transform head, out _, out _);
			MikanRecordableAvatar avatar = root.gameObject.AddComponent<MikanRecordableAvatar>();
			avatar.RefreshStructureIfChanged();
			int version = avatar.StructureVersion;

			avatar.RefreshStructureIfChanged();
			Assert.That(avatar.StructureVersion, Is.EqualTo(version), "nothing changed");

			// A change elsewhere in the hierarchy the avatar sits in is not a change of the avatar
			Transform holder = Spawn("Holder");
			root.SetParent(holder, false);
			Spawn("Sibling", holder);
			avatar.RefreshStructureIfChanged();
			Assert.That(avatar.StructureVersion, Is.EqualTo(version), "the avatar's own transforms are the same");

			Spawn("Hat", head);
			avatar.RefreshStructureIfChanged();
			Assert.That(avatar.StructureVersion, Is.EqualTo(version + 1));
			CollectionAssert.AreEqual(new[] { "Hips", "Spine", "Head", "Hat", "LeftLeg", "Body" }, avatar.JointNames);
		}

		[Test]
		public void PoseIsRootRelativeMirroredOnZWithScaleDropped()
		{
			Transform root = SpawnRig(out Transform hips, out Transform spine, out _, out _, out _);

			// Where the root stands must not show in a joint, and neither must a scale on the way
			root.position = new Vector3(5f, 1f, 3f);
			root.rotation = Quaternion.Euler(0f, 90f, 0f);
			hips.localPosition = new Vector3(1f, 0.9f, 0.2f);
			hips.localRotation = Quaternion.Euler(10f, 20f, 30f);
			hips.localScale = Vector3.one * 3f;
			spine.localPosition = new Vector3(0.1f, 0.2f, 0.3f);
			spine.localRotation = Quaternion.Euler(-40f, 5f, 15f);

			MikanRecordableAvatar avatar = root.gameObject.AddComponent<MikanRecordableAvatar>();
			avatar.SamplePose();

			AssertJoint(avatar.JointPoses, 0, hips.localRotation, hips.localPosition, "hips");
			AssertJoint(
				avatar.JointPoses, 1,
				hips.localRotation * spine.localRotation,
				hips.localPosition + hips.localRotation * (3f * spine.localPosition),
				"spine");

			// The mirror, spelled out: a joint half a meter ahead of the root in Unity (+Z) is at
			// -Z in model space, and its quaternion's x and y change sign
			var single = new float[MikanAvatarPose.FloatsPerJoint];
			Quaternion turn = Quaternion.Euler(30f, 0f, 0f);
			MikanAvatarPose.WriteJoint(Matrix4x4.TRS(new Vector3(0.1f, 0.2f, 0.5f), turn, Vector3.one), single, 0);
			Assert.That(single[0], Is.EqualTo(-turn.x).Within(1e-5f));
			Assert.That(single[1], Is.EqualTo(-turn.y).Within(1e-5f));
			Assert.That(single[2], Is.EqualTo(turn.z).Within(1e-5f));
			Assert.That(single[3], Is.EqualTo(turn.w).Within(1e-5f));
			Assert.That(single[4], Is.EqualTo(0.1f).Within(1e-5f));
			Assert.That(single[5], Is.EqualTo(0.2f).Within(1e-5f));
			Assert.That(single[6], Is.EqualTo(-0.5f).Within(1e-5f));
		}

		[Test]
		public void MirroredMatrixIsTheSameTransformBetweenMirroredSpaces()
		{
			Matrix4x4 unityMatrix = Matrix4x4.TRS(new Vector3(1f, 2f, 3f), Quaternion.Euler(20f, 40f, 60f), new Vector3(1f, 2f, 0.5f));
			Matrix4x4 mikanMatrix = MikanAvatarPose.ToMikanMatrix(unityMatrix);
			Matrix4x4 mirror = Matrix4x4.Scale(new Vector3(1f, 1f, -1f));
			Matrix4x4 expected = mirror * unityMatrix * mirror;

			for (int index = 0; index < 16; ++index)
			{
				Assert.That(mikanMatrix[index], Is.EqualTo(expected[index]).Within(1e-5f), $"element {index}");
			}
		}

		[Test]
		public void RestPoseComesFromTheSkeletonUnderTheParentsRest()
		{
			Transform root = SpawnRig(out Transform hips, out Transform spine, out _, out _, out _);

			// The avatar is posed, and the skeleton still says where it rests
			hips.localPosition = new Vector3(0.3f, 0.5f, -0.2f);
			hips.localRotation = Quaternion.Euler(50f, 0f, 0f);
			spine.localRotation = Quaternion.Euler(0f, 70f, 0f);

			var hipsRest = new SkeletonBone() { name = "Hips", position = new Vector3(0f, 1f, 0f), rotation = Quaternion.Euler(0f, 0f, 10f), scale = Vector3.one };
			var spineRest = new SkeletonBone() { name = "Spine", position = new Vector3(0f, 0.25f, 0.05f), rotation = Quaternion.Euler(15f, 0f, 0f), scale = Vector3.one };
			// A second entry of a name is ignored, and so is one that names no joint
			var duplicate = new SkeletonBone() { name = "Hips", position = Vector3.one * 9f, rotation = Quaternion.identity, scale = Vector3.one };
			var stranger = new SkeletonBone() { name = "Avatar", position = Vector3.one * 7f, rotation = Quaternion.identity, scale = Vector3.one };

			var skeletonLocals = new Dictionary<string, Matrix4x4>();
			MikanAvatarPose.CollectSkeletonLocals(new[] { stranger, hipsRest, spineRest, duplicate }, skeletonLocals);
			Assert.That(skeletonLocals.Count, Is.EqualTo(3));

			var joints = new List<Transform>();
			var parents = new List<int>();
			MikanAvatarPose.CollectJoints(root, joints, parents);
			var restMatrices = new Matrix4x4[joints.Count];
			MikanAvatarRestSources sources = MikanAvatarPose.ComputeRestMatrices(joints, parents, skeletonLocals, null, restMatrices);

			Assert.That(sources.fromSkeleton, Is.EqualTo(2));
			Assert.That(sources.fromBindPose, Is.EqualTo(0));
			Assert.That(sources.fromCurrentPose, Is.EqualTo(3));

			var rest = new float[MikanAvatarPose.FloatsPerJoint * joints.Count];
			for (int jointIndex = 0; jointIndex < joints.Count; ++jointIndex)
			{
				MikanAvatarPose.WriteJoint(restMatrices[jointIndex], rest, jointIndex * MikanAvatarPose.FloatsPerJoint);
			}

			AssertJoint(rest, 0, hipsRest.rotation, hipsRest.position, "hips rest");
			AssertJoint(rest, 1, hipsRest.rotation * spineRest.rotation, hipsRest.position + hipsRest.rotation * spineRest.position, "spine rest");
		}

		[Test]
		public void RestPoseComesFromTheBindPoseOfASkinnedMesh()
		{
			Transform root = SpawnRig(out Transform hips, out Transform spine, out _, out Transform leftLeg, out Transform body);
			root.position = new Vector3(2f, 0f, -1f);
			root.rotation = Quaternion.Euler(0f, 35f, 0f);
			body.localPosition = new Vector3(0f, 0.1f, 0f);
			hips.localPosition = new Vector3(0f, 1f, 0f);
			hips.localRotation = Quaternion.Euler(0f, 0f, 20f);
			spine.localPosition = new Vector3(0f, 0.3f, 0f);

			Quaternion hipsBindRotation = hips.localRotation;
			Vector3 hipsBindPosition = hips.localPosition;
			Quaternion spineBindRotation = hips.localRotation * spine.localRotation;
			Vector3 spineBindPosition = hips.localPosition + hips.localRotation * spine.localPosition;

			SkinnedMeshRenderer renderer = AddSkinnedMesh(body, new[] { hips, spine }, new string[0]);

			// Posed away from the bind, and the whole avatar moved since
			root.position = new Vector3(-3f, 2f, 8f);
			root.rotation = Quaternion.Euler(0f, 170f, 0f);
			hips.localRotation = Quaternion.Euler(80f, 10f, 0f);
			spine.localPosition = new Vector3(0.5f, 0.5f, 0.5f);

			// A second mesh bound to the same bones in the moved pose: the first mesh's bind
			// pose is the one taken
			SkinnedMeshRenderer laterRenderer = AddSkinnedMesh(leftLeg, new[] { spine, hips }, new string[0]);

			var bindPoses = new Dictionary<Transform, Matrix4x4>();
			MikanAvatarPose.CollectBindPoses(root, new[] { renderer, laterRenderer }, bindPoses);
			Assert.That(bindPoses.Count, Is.EqualTo(2));

			var joints = new List<Transform>();
			var parents = new List<int>();
			MikanAvatarPose.CollectJoints(root, joints, parents);
			var restMatrices = new Matrix4x4[joints.Count];
			MikanAvatarRestSources sources = MikanAvatarPose.ComputeRestMatrices(joints, parents, null, bindPoses, restMatrices);

			Assert.That(sources.fromBindPose, Is.EqualTo(2));
			Assert.That(sources.fromCurrentPose, Is.EqualTo(3));

			var rest = new float[MikanAvatarPose.FloatsPerJoint * joints.Count];
			for (int jointIndex = 0; jointIndex < joints.Count; ++jointIndex)
			{
				MikanAvatarPose.WriteJoint(restMatrices[jointIndex], rest, jointIndex * MikanAvatarPose.FloatsPerJoint);
			}

			AssertJoint(rest, 0, hipsBindRotation, hipsBindPosition, "hips rest");
			AssertJoint(rest, 1, spineBindRotation, spineBindPosition, "spine rest");
		}

		[Test]
		public void RestPoseFallsBackToTheLocalPoseAsItStandsAndTheBindPoseWinsOverTheSkeleton()
		{
			Transform root = SpawnRig(out Transform hips, out Transform spine, out Transform head, out _, out _);
			hips.localPosition = new Vector3(0f, 1f, 0f);
			spine.localPosition = new Vector3(0f, 0.3f, 0f);
			spine.localRotation = Quaternion.Euler(0f, 0f, 45f);
			head.localPosition = new Vector3(0f, 0.2f, 0f);

			// With no source at all a joint rests where it stands
			MikanRecordableAvatar avatar = root.gameObject.AddComponent<MikanRecordableAvatar>();
			avatar.RefreshStructureIfChanged();
			Assert.That(avatar.RestSources.fromCurrentPose, Is.EqualTo(5));
			AssertJoint(avatar.RestPose, 2, spine.localRotation, new Vector3(0f, 1.3f, 0f) + spine.localRotation * head.localPosition, "head rest");

			// A joint both sources know takes the bind pose's. A joint only the skeleton knows
			// takes the skeleton's under its parent's rest, and its child with no source of its
			// own keeps its local pose under that rest.
			var skeletonLocals = new Dictionary<string, Matrix4x4>
			{
				{ "Hips", Matrix4x4.TRS(new Vector3(9f, 9f, 9f), Quaternion.identity, Vector3.one) },
				{ "Spine", Matrix4x4.TRS(new Vector3(0f, 0.4f, 0f), Quaternion.identity, Vector3.one) }
			};
			var bindPoses = new Dictionary<Transform, Matrix4x4>
			{
				{ hips, Matrix4x4.TRS(new Vector3(0f, 2f, 0f), Quaternion.identity, Vector3.one) }
			};

			var restMatrices = new Matrix4x4[avatar.JointCount];
			var joints = new List<Transform>(avatar.Joints);
			var parents = new List<int>(avatar.JointParents);
			MikanAvatarRestSources sources = MikanAvatarPose.ComputeRestMatrices(joints, parents, skeletonLocals, bindPoses, restMatrices);

			Assert.That(sources.fromSkeleton, Is.EqualTo(1));
			Assert.That(sources.fromBindPose, Is.EqualTo(1));
			Assert.That(sources.fromCurrentPose, Is.EqualTo(3));
			Assert.That((Vector3)restMatrices[0].GetColumn(3), Is.EqualTo(new Vector3(0f, 2f, 0f)).Using(Vector3EqualityComparer.Instance), "hips from the bind pose");
			Assert.That((Vector3)restMatrices[1].GetColumn(3), Is.EqualTo(new Vector3(0f, 2.4f, 0f)).Using(Vector3EqualityComparer.Instance), "spine from the skeleton under the hips' rest");
			Assert.That((Vector3)restMatrices[2].GetColumn(3), Is.EqualTo(new Vector3(0f, 2.6f, 0f)).Using(Vector3EqualityComparer.Instance), "head as it stands under the spine's rest");
		}

		[Test]
		public void RootTransformCarriesModelSpaceIntoTheStageUnderAScaledWorldAndAMovedStage()
		{
			// client root > world root (scale 2) > stage (moved and turned) > camera
			Transform clientRoot = Spawn("Client");
			clientRoot.position = new Vector3(10f, 0.5f, -4f);
			clientRoot.rotation = Quaternion.Euler(0f, 30f, 0f);
			Transform worldRoot = Spawn("World", clientRoot);
			worldRoot.localScale = Vector3.one * 2f;
			Transform stage = Spawn("Stage", worldRoot);
			stage.localPosition = new Vector3(1f, 0f, 2f);
			stage.localRotation = Quaternion.Euler(0f, 45f, 0f);

			// The avatar stands 0.5 m right of and 1 m ahead of the stage origin in Unity's stage
			// space, turned a quarter, at 1.5 times its model's size
			Transform avatarRoot = Spawn("Avatar");
			avatarRoot.position = stage.TransformPoint(new Vector3(0.5f, 0f, 1f));
			avatarRoot.rotation = stage.rotation * Quaternion.Euler(0f, 90f, 0f);
			avatarRoot.localScale = Vector3.one * 3f;

			var rowMajor = new float[16];
			MikanAvatarPose.WriteMikanRowMajor(MikanAvatarPose.RootToStage(stage, avatarRoot), rowMajor);

			// The translation is the last column, in stage meters with Z mirrored
			Assert.That(rowMajor[3], Is.EqualTo(0.5f).Within(1e-4f));
			Assert.That(rowMajor[7], Is.EqualTo(0f).Within(1e-4f));
			Assert.That(rowMajor[11], Is.EqualTo(-1f).Within(1e-4f));
			Assert.That(new Vector3(rowMajor[12], rowMajor[13], rowMajor[14]), Is.EqualTo(Vector3.zero).Using(Vector3EqualityComparer.Instance));
			Assert.That(rowMajor[15], Is.EqualTo(1f).Within(1e-5f));

			// The world scale is gone and the avatar's own stays: 3 world units over a stage of 2
			var firstColumn = new Vector3(rowMajor[0], rowMajor[4], rowMajor[8]);
			Assert.That(firstColumn.magnitude, Is.EqualTo(1.5f).Within(1e-4f));

			// A model space point lands where Unity puts it. Model space mirrors Unity's root space.
			var modelPoints = new[] { new Vector3(0f, 0f, -1f), new Vector3(0.2f, 1.6f, 0.1f), new Vector3(-1f, 0f, 0f) };
			foreach (Vector3 modelPoint in modelPoints)
			{
				Vector3 unityStagePoint = stage.InverseTransformPoint(avatarRoot.TransformPoint(new Vector3(modelPoint.x, modelPoint.y, -modelPoint.z)));
				var expected = new Vector3(unityStagePoint.x, unityStagePoint.y, -unityStagePoint.z);
				var actual = new Vector3(
					rowMajor[0] * modelPoint.x + rowMajor[1] * modelPoint.y + rowMajor[2] * modelPoint.z + rowMajor[3],
					rowMajor[4] * modelPoint.x + rowMajor[5] * modelPoint.y + rowMajor[6] * modelPoint.z + rowMajor[7],
					rowMajor[8] * modelPoint.x + rowMajor[9] * modelPoint.y + rowMajor[10] * modelPoint.z + rowMajor[11]);
				Assert.That(actual, Is.EqualTo(expected).Using(new Vector3EqualityComparer(1e-4f)), $"model point {modelPoint}");
			}
		}

		[Test]
		public void MorphTargetsAreTheUnionOfTheBlendShapeNamesWithWeightsFromZeroToOne()
		{
			Transform root = SpawnRig(out Transform hips, out _, out _, out _, out Transform body);
			Transform face = Spawn("Face", root);
			SkinnedMeshRenderer bodyRenderer = AddSkinnedMesh(body, new[] { hips }, new[] { "Blink", "Smile" });
			SkinnedMeshRenderer faceRenderer = AddSkinnedMesh(face, new[] { hips }, new[] { "Smile", "Aa" });

			MikanRecordableAvatar avatar = root.gameObject.AddComponent<MikanRecordableAvatar>();
			avatar.RefreshStructureIfChanged();
			CollectionAssert.AreEqual(new[] { "Blink", "Smile", "Aa" }, avatar.MorphTargetNames);

			bodyRenderer.SetBlendShapeWeight(0, 50f);
			bodyRenderer.SetBlendShapeWeight(1, 20f);
			faceRenderer.SetBlendShapeWeight(0, 80f);
			faceRenderer.SetBlendShapeWeight(1, 100f);
			avatar.SamplePose();

			Assert.That(avatar.MorphWeights.Length, Is.EqualTo(3));
			Assert.That(avatar.MorphWeights[0], Is.EqualTo(0.5f).Within(1e-5f));
			Assert.That(avatar.MorphWeights[1], Is.EqualTo(0.8f).Within(1e-5f), "a shared target takes the largest weight");
			Assert.That(avatar.MorphWeights[2], Is.EqualTo(1f).Within(1e-5f));

			bodyRenderer.SetBlendShapeWeight(0, 0f);
			avatar.SamplePose();
			Assert.That(avatar.MorphWeights[0], Is.EqualTo(0f).Within(1e-5f), "the weights are sampled afresh");
		}

		[Test]
		public void ClientFrameIndexCountsPerCameraAndNeverRestarts()
		{
			var counter = new MikanClientFrameCounter();
			Assert.That(counter.Last(7), Is.EqualTo(-1));
			Assert.That(counter.Take(7), Is.EqualTo(0));
			Assert.That(counter.Take(7), Is.EqualTo(1));
			Assert.That(counter.Take(9), Is.EqualTo(0), "each camera counts alone");
			Assert.That(counter.Take(7), Is.EqualTo(2));
			Assert.That(counter.Last(7), Is.EqualTo(2));
		}

		// The counter is the client's, so neither a disconnect nor a rebuilt scene mirror touches it
		[UnityTest]
		public IEnumerator ClientFrameIndexSurvivesADisconnect()
		{
			var clientObject = new GameObject("MikanClient (frame index test)");
			_spawned.Add(clientObject);
			MikanClient client = clientObject.AddComponent<MikanClient>();
			yield return null;

			Assert.That(client.ClientFrameCounter.Take(42), Is.EqualTo(0));
			Assert.That(client.ClientFrameCounter.Take(42), Is.EqualTo(1));

			client.Disconnect();
			yield return null;
			client.SceneMirror.Clear();
			client.Connect();
			yield return null;

			Assert.That(client.ClientFrameCounter.Take(42), Is.EqualTo(2));
			Assert.That(client.AvatarRecorder, Is.Not.Null);
			Assert.That(client.API.AvatarDataWriter, Is.InstanceOf<MikanManagedAvatarDataWriter>());
		}

		[Test]
		public void RecorderOpensRegistersWritesClosesAndUploadsAcrossTwoShots()
		{
			Transform stage = Spawn("Stage");
			stage.position = new Vector3(3f, 0f, 0f);
			MikanRecordableAvatar plain = SpawnRecordableAvatar("Plain", new Vector3(3f, 0f, 2f));
			MikanRecordableAvatar modeled = SpawnRecordableAvatar("Modeled", new Vector3(4f, 0f, 0f));
			modeled.SetModel("C:/models/modeled.vrm", "ABCDEF");

			var writer = new FakeAvatarDataWriter();
			var logs = new List<string>();
			var recorder = new MikanAvatarRecorder(writer, () => "http://editor:8090", cameraId => cameraId == 5 ? stage : null, (level, message) => logs.Add(message));

			// Nothing is written outside a shot
			recorder.HandleCameraRendered(5, 1);
			Assert.That(writer.Calls, Is.Empty);

			recorder.HandleEvent(new MikanRecordingStartedEvent() { recording_id = "rec1" });
			Assert.That(recorder.IsRecording);
			recorder.HandleEvent(new MikanRecordingShotStartedEvent() { recording_id = "rec1", shot_index = 0, camera_id = 5, scene_id = 2, frame_rate = 30f });
			Assert.That(recorder.IsShotOpen);
			Assert.That(recorder.ShotCameraId, Is.EqualTo(5));

			recorder.HandleCameraRendered(5, 100);
			// Another camera's render is not the shot's picture
			recorder.HandleCameraRendered(6, 7);
			recorder.HandleCameraRendered(5, 101);
			recorder.HandleEvent(new MikanRecordingShotStoppedEvent() { recording_id = "rec1", shot_index = 0 });
			Assert.That(recorder.IsShotOpen, Is.False);
			Assert.That(recorder.ShotPoseCount, Is.EqualTo(4));

			recorder.HandleEvent(new MikanRecordingShotStartedEvent() { recording_id = "rec1", shot_index = 1, camera_id = 5 });
			recorder.HandleCameraRendered(5, 102);
			recorder.HandleEvent(new MikanRecordingShotStoppedEvent() { recording_id = "rec1", shot_index = 1 });
			recorder.HandleEvent(new MikanRecordingStoppedEvent() { recording_id = "rec1" });
			Assert.That(recorder.IsRecording, Is.False);

			CollectionAssert.AreEqual(
				new[]
				{
					"open rec1 0",
					"register 1 Plain sha= joints=2 morphs=0",
					"register 2 Modeled sha=abcdef joints=2 morphs=0",
					"write 1 frame=100",
					"write 2 frame=100",
					"write 1 frame=101",
					"write 2 frame=101",
					"close",
					"open rec1 1",
					"register 1 Plain sha= joints=2 morphs=0",
					"register 2 Modeled sha=abcdef joints=2 morphs=0",
					"write 1 frame=102",
					"write 2 frame=102",
					"close",
					"upload data http://editor:8090 rec1",
					"upload model http://editor:8090 rec1 abcdef C:/models/modeled.vrm"
				},
				writer.Calls);

			// The registration carried the joints, and the pose the root in the stage's space
			CollectionAssert.AreEqual(new[] { "Hips\nSpine", "Hips\nSpine" }, new[] { writer.JointNames[0], writer.JointNames[1] });
			CollectionAssert.AreEqual(new[] { -1, 0 }, writer.JointParents[0]);
			Assert.That(writer.RestPoses[0].Length, Is.EqualTo(14));
			float[] plainRoot = writer.RootTransforms[0];
			Assert.That(new Vector3(plainRoot[3], plainRoot[7], plainRoot[11]), Is.EqualTo(new Vector3(0f, 0f, -2f)).Using(Vector3EqualityComparer.Instance));
			float[] modeledRoot = writer.RootTransforms[1];
			Assert.That(new Vector3(modeledRoot[3], modeledRoot[7], modeledRoot[11]), Is.EqualTo(new Vector3(1f, 0f, 0f)).Using(Vector3EqualityComparer.Instance));
			Assert.That(writer.JointFloatCounts[0], Is.EqualTo(14));

			Assert.That(logs.Exists(message => message.Contains("Plain has no model file")), "an avatar with no model is named once");
			Assert.That(logs.FindAll(message => message.Contains("Plain has no model file")).Count, Is.EqualTo(1));
			Assert.That(logs.Exists(message => message.Contains("uploaded the avatar data of recording rec1")));
		}

		[Test]
		public void RecorderBeginsAnUnknownRecordingAtItsShotAndUploadsNothingAfterADisconnect()
		{
			Transform stage = Spawn("Stage");
			SpawnRecordableAvatar("Plain", Vector3.zero);

			var writer = new FakeAvatarDataWriter();
			var recorder = new MikanAvatarRecorder(writer, () => "http://editor:8090", cameraId => stage, null);

			// The recording started event was missed
			recorder.HandleEvent(new MikanRecordingShotStartedEvent() { recording_id = "rec2", shot_index = 3, camera_id = 5 });
			Assert.That(recorder.IsRecording);
			Assert.That(recorder.RecordingId, Is.EqualTo("rec2"));
			recorder.HandleCameraRendered(5, 40);

			recorder.HandleDisconnected();
			Assert.That(recorder.IsRecording, Is.False);
			Assert.That(recorder.IsShotOpen, Is.False);

			// Late events of the lost connection change nothing
			recorder.HandleCameraRendered(5, 41);
			recorder.HandleEvent(new MikanRecordingShotStoppedEvent() { recording_id = "rec2", shot_index = 3 });
			recorder.HandleEvent(new MikanRecordingStoppedEvent() { recording_id = "rec2" });
			recorder.HandleDisconnected();

			CollectionAssert.AreEqual(
				new[]
				{
					"open rec2 3",
					"register 1 Plain sha= joints=2 morphs=0",
					"write 1 frame=40",
					"close"
				},
				writer.Calls);
		}

		[Test]
		public void RecorderFollowsAvatarsThatComeGoAndChangeModelDuringAShot()
		{
			Transform stage = Spawn("Stage");
			MikanRecordableAvatar first = SpawnRecordableAvatar("First", Vector3.zero);

			var writer = new FakeAvatarDataWriter();
			var recorder = new MikanAvatarRecorder(writer, () => "http://editor:8090", cameraId => stage, null);
			recorder.HandleEvent(new MikanRecordingStartedEvent() { recording_id = "rec3" });
			recorder.HandleEvent(new MikanRecordingShotStartedEvent() { recording_id = "rec3", shot_index = 0, camera_id = 5 });
			recorder.HandleCameraRendered(5, 0);

			// A second avatar appears, and the first changes its model
			MikanRecordableAvatar second = SpawnRecordableAvatar("Second", Vector3.zero);
			first.SetModel("C:/models/first.vrm", "1111");
			recorder.HandleCameraRendered(5, 1);

			// The first is switched off, then on again, and keeps the id of the model it wears
			first.RecordingEnabled = false;
			recorder.HandleCameraRendered(5, 2);
			first.RecordingEnabled = true;
			second.gameObject.SetActive(false);
			recorder.HandleCameraRendered(5, 3);

			// A joint added under an avatar makes it another avatar to the writer
			Spawn("Hat", first.transform);
			recorder.HandleCameraRendered(5, 4);

			recorder.HandleEvent(new MikanRecordingStoppedEvent() { recording_id = "rec3" });

			CollectionAssert.AreEqual(
				new[]
				{
					"open rec3 0",
					"register 1 First sha= joints=2 morphs=0",
					"write 1 frame=0",
					"register 2 First sha=1111 joints=2 morphs=0",
					"register 3 Second sha= joints=2 morphs=0",
					"unregister 1",
					"write 2 frame=1",
					"write 3 frame=1",
					"unregister 2",
					"write 3 frame=2",
					"register 2 First sha=1111 joints=2 morphs=0",
					"unregister 3",
					"write 2 frame=3",
					"register 4 First sha=1111 joints=3 morphs=0",
					"unregister 2",
					"write 4 frame=4",
					"close",
					"upload data http://editor:8090 rec3",
					"upload model http://editor:8090 rec3 1111 C:/models/first.vrm"
				},
				writer.Calls);
		}

		// The recorder against the SDK's own managed writer: the track a shot closes with names
		// the avatar, its joints and the poses written
		[Test]
		public void RecorderWritesATrackThroughTheManagedWriter()
		{
			Transform stage = Spawn("Stage");
			SpawnRecordableAvatar("Plain", Vector3.zero);

			var transport = new FakeUploadTransport();
			var writer = new MikanManagedAvatarDataWriter("UnityTestClient", transport);
			var recorder = new MikanAvatarRecorder(writer, () => "http://editor:8090", cameraId => stage, null);

			recorder.HandleEvent(new MikanRecordingStartedEvent() { recording_id = "rec4" });
			recorder.HandleEvent(new MikanRecordingShotStartedEvent() { recording_id = "rec4", shot_index = 0, camera_id = 5 });
			recorder.HandleCameraRendered(5, 10);
			recorder.HandleCameraRendered(5, 11);
			recorder.HandleCameraRendered(5, 12);
			recorder.HandleEvent(new MikanRecordingShotStoppedEvent() { recording_id = "rec4", shot_index = 0 });
			recorder.HandleEvent(new MikanRecordingStoppedEvent() { recording_id = "rec4" });

			Assert.That(transport.Urls.Count, Is.EqualTo(1));
			Assert.That(transport.Urls[0], Is.EqualTo("http://editor:8090/recordings/avatars?recording=rec4&shot=0&client=UnityTestClient"));

			byte[] track = transport.Bodies[0];
			Assert.That(System.Text.Encoding.ASCII.GetString(track, 0, 7), Is.EqualTo("MKAVTRK"));
			long trailerOffset = BitConverter.ToInt64(track, 16);
			string trailer = System.Text.Encoding.UTF8.GetString(track, (int)trailerOffset, track.Length - (int)trailerOffset);
			StringAssert.Contains("\"joint_names\":[\"Hips\",\"Spine\"]", trailer);
			StringAssert.Contains("\"joint_parents\":[-1,0]", trailer);
			StringAssert.Contains("\"name\":\"Plain\"", trailer);
			StringAssert.Contains("\"model_sha256\":\"\"", trailer);
			StringAssert.Contains("\"record_count\":3", trailer);

			// Three records of a two joint avatar with no morph targets, after the 24 byte preamble
			int recordBytes = 4 + 4 + 8 + 4 * (16 + 14);
			Assert.That(trailerOffset, Is.EqualTo(24 + 3 * recordBytes));
			Assert.That(BitConverter.ToInt64(track, 24 + 8), Is.EqualTo(10), "the first record's client frame index");
		}

		[Test]
		public void UploadTransportMapsPathsAndResults()
		{
			Assert.That(MikanUnityAvatarUploadTransport.ToFileUrl("C:\\models\\my avatar#1.vrm"), Is.EqualTo("file:///C:/models/my%20avatar%231.vrm"));
			Assert.That(MikanUnityAvatarUploadTransport.ToFileUrl("models/relative.vrm"), Is.Null);
			Assert.That(MikanUnityAvatarUploadTransport.ToFileUrl(""), Is.Null);
			Assert.That(MikanUnityAvatarUploadTransport.ToFileUrl("http://example.com/a.vrm"), Is.Null);

			Assert.That(MikanUnityAvatarUploadTransport.ToPostOutcome(UnityWebRequest.Result.Success, 200, out int status), Is.EqualTo(MikanAvatarPostOutcome.Responded));
			Assert.That(status, Is.EqualTo(200));
			Assert.That(MikanUnityAvatarUploadTransport.ToPostOutcome(UnityWebRequest.Result.ProtocolError, 404, out status), Is.EqualTo(MikanAvatarPostOutcome.Responded));
			Assert.That(status, Is.EqualTo(404));
			Assert.That(MikanUnityAvatarUploadTransport.ToPostOutcome(UnityWebRequest.Result.ConnectionError, 0, out status), Is.EqualTo(MikanAvatarPostOutcome.NoResponse));
			Assert.That(status, Is.EqualTo(0));
		}

		// The model file is read through a file:// request and hashed, as a sandboxed host must
		[UnityTest]
		public IEnumerator ModelFileIsReadAndHashed()
		{
			string folder = System.IO.Path.Combine(Application.temporaryCachePath, "Mikan Avatar Test");
			System.IO.Directory.CreateDirectory(folder);
			string modelPath = System.IO.Path.Combine(folder, "abc model.vrm");
			System.IO.File.WriteAllBytes(modelPath, System.Text.Encoding.ASCII.GetBytes("abc"));

			MikanRecordableAvatar avatar = SpawnRecordableAvatar("Hashed", Vector3.zero);
			Assert.That(avatar.ModelState, Is.EqualTo(MikanAvatarModelState.None));

			avatar.ModelPath = modelPath;
			Assert.That(avatar.ModelState, Is.EqualTo(MikanAvatarModelState.Reading));
			yield return WaitForModel(avatar);

			// The SHA-256 of "abc" (FIPS 180-2)
			Assert.That(avatar.ModelState, Is.EqualTo(MikanAvatarModelState.Ready));
			Assert.That(avatar.ModelSha256, Is.EqualTo("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));

			// A file past one hash block, checked against the framework's one shot hash
			var large = new byte[3 * (1 << 20) + 12345];
			new System.Random(7).NextBytes(large);
			string largePath = System.IO.Path.Combine(folder, "large.vrm");
			System.IO.File.WriteAllBytes(largePath, large);
			avatar.ModelPath = largePath;
			yield return WaitForModel(avatar);

			string expected;
			using (var sha256 = System.Security.Cryptography.SHA256.Create())
			{
				expected = BitConverter.ToString(sha256.ComputeHash(large)).Replace("-", "").ToLowerInvariant();
			}
			Assert.That(avatar.ModelSha256, Is.EqualTo(expected));

			LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("reading .* failed"));
			avatar.ModelPath = System.IO.Path.Combine(folder, "missing.vrm");
			yield return WaitForModel(avatar);
			Assert.That(avatar.ModelState, Is.EqualTo(MikanAvatarModelState.Failed));
			Assert.That(avatar.ModelSha256, Is.Empty);

			avatar.ModelPath = "";
			Assert.That(avatar.ModelState, Is.EqualTo(MikanAvatarModelState.None));

			System.IO.Directory.Delete(folder, true);
		}

#if UNITY_EDITOR
		// The test project's humanoid characters, as imported and with no animation playing:
		// reports how each rest pose source compares with the pose the model file was imported in
		[Test]
		public void ReportsTheRestPoseSourcesOfTheTestCharacters()
		{
			string[] characterPaths =
			{
				"Assets/deadbeatFBX/source/Sketchfab_2021_11_11_01_46_00.fbx",
				"Assets/SmolCalli/source/smolcalli_seafoamboy_anim.fbx"
			};

			int found = 0;
			foreach (string characterPath in characterPaths)
			{
				var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(characterPath);
				if (prefab == null)
				{
					continue;
				}

				++found;
				GameObject character = UnityEngine.Object.Instantiate(prefab);
				_spawned.Add(character);
				MikanRecordableAvatar avatar = character.AddComponent<MikanRecordableAvatar>();
				avatar.SamplePose();

				Animator animator = character.GetComponentInChildren<Animator>(true);
				var joints = new List<Transform>(avatar.Joints);
				var parents = new List<int>(avatar.JointParents);
				var bindPoses = new Dictionary<Transform, Matrix4x4>();
				MikanAvatarPose.CollectBindPoses(character.transform, character.GetComponentsInChildren<SkinnedMeshRenderer>(true), bindPoses);
				var bindMatrices = new Matrix4x4[joints.Count];
				MikanAvatarRestSources bindSources = MikanAvatarPose.ComputeRestMatrices(joints, parents, null, bindPoses, bindMatrices);
				var bindRest = new float[avatar.RestPose.Length];
				for (int jointIndex = 0; jointIndex < joints.Count; ++jointIndex)
				{
					MikanAvatarPose.WriteJoint(bindMatrices[jointIndex], bindRest, jointIndex * MikanAvatarPose.FloatsPerJoint);
				}

				MikanAvatarRestSources sources = avatar.RestSources;
				Debug.Log($"[MikanXR test] {characterPath}: {avatar.JointCount} joints, {avatar.MorphTargetNames.Count} morph targets, " +
					$"animator avatar {(animator != null && animator.avatar != null ? (animator.avatar.isHuman ? "human" : "generic") : "none")}, " +
					$"rest from skeleton {sources.fromSkeleton}, bind poses {sources.fromBindPose}, as it stood {sources.fromCurrentPose}; " +
					$"skeleton rest against the imported pose: {DescribeDifference(avatar, avatar.RestPose, avatar.JointPoses)}; " +
					$"bind pose rest ({bindSources.fromBindPose} bones) against the imported pose: {DescribeDifference(avatar, bindRest, avatar.JointPoses)}");

				Transform hips = animator != null && animator.isHuman ? animator.GetBoneTransform(HumanBodyBones.Hips) : null;
				int hipsIndex = hips != null ? joints.IndexOf(hips) : -1;
				if (hipsIndex >= 0)
				{
					int offset = hipsIndex * MikanAvatarPose.FloatsPerJoint + 4;
					Debug.Log($"[MikanXR test] {characterPath}: hips {hips.name} at " +
						$"({avatar.RestPose[offset]:F3}, {avatar.RestPose[offset + 1]:F3}, {avatar.RestPose[offset + 2]:F3}) in the skeleton rest, " +
						$"({bindRest[offset]:F3}, {bindRest[offset + 1]:F3}, {bindRest[offset + 2]:F3}) in the bind pose rest, " +
						$"({avatar.JointPoses[offset]:F3}, {avatar.JointPoses[offset + 1]:F3}, {avatar.JointPoses[offset + 2]:F3}) as imported");
				}

				Assert.That(sources.fromSkeleton + sources.fromBindPose + sources.fromCurrentPose, Is.EqualTo(avatar.JointCount));
			}

			if (found == 0)
			{
				Assert.Ignore("The project has none of the test characters");
			}
		}

		// The largest translation and rotation difference between two pose arrays, with the joints they fall on
		private static string DescribeDifference(MikanRecordableAvatar avatar, float[] a, float[] b)
		{
			float maxDistance = 0f;
			float maxAngle = 0f;
			string distanceJoint = "";
			string angleJoint = "";
			for (int jointIndex = 0; jointIndex < avatar.JointCount; ++jointIndex)
			{
				int offset = jointIndex * MikanAvatarPose.FloatsPerJoint;
				float distance = Vector3.Distance(new Vector3(a[offset + 4], a[offset + 5], a[offset + 6]), new Vector3(b[offset + 4], b[offset + 5], b[offset + 6]));
				float angle = Quaternion.Angle(new Quaternion(a[offset], a[offset + 1], a[offset + 2], a[offset + 3]), new Quaternion(b[offset], b[offset + 1], b[offset + 2], b[offset + 3]));
				if (distance > maxDistance)
				{
					maxDistance = distance;
					distanceJoint = avatar.JointNames[jointIndex];
				}
				if (angle > maxAngle)
				{
					maxAngle = angle;
					angleJoint = avatar.JointNames[jointIndex];
				}
			}

			return $"up to {maxDistance:F4} m ({distanceJoint}) and {maxAngle:F2} degrees ({angleJoint})";
		}
#endif

		private static IEnumerator WaitForModel(MikanRecordableAvatar avatar)
		{
			float deadline = Time.realtimeSinceStartup + 10f;
			while (avatar.ModelState == MikanAvatarModelState.Reading && Time.realtimeSinceStartup < deadline)
			{
				yield return null;
			}
		}

		// Avatar > Hips > Spine at a place in the world
		private MikanRecordableAvatar SpawnRecordableAvatar(string avatarName, Vector3 position)
		{
			Transform root = Spawn(avatarName);
			root.position = position;
			Transform hips = Spawn("Hips", root);
			hips.localPosition = new Vector3(0f, 1f, 0f);
			Spawn("Spine", hips).localPosition = new Vector3(0f, 0.3f, 0f);

			return root.gameObject.AddComponent<MikanRecordableAvatar>();
		}

		// One triangle skinned to the bones as they stand, with a blend shape per name
		private SkinnedMeshRenderer AddSkinnedMesh(Transform meshTransform, Transform[] bones, string[] blendShapeNames)
		{
			var mesh = new Mesh() { name = meshTransform.name + " mesh" };
			_spawned.Add(mesh);
			mesh.vertices = new[] { Vector3.zero, Vector3.up, Vector3.right };
			mesh.triangles = new[] { 0, 1, 2 };
			mesh.boneWeights = new[]
			{
				new BoneWeight() { boneIndex0 = 0, weight0 = 1f },
				new BoneWeight() { boneIndex0 = 0, weight0 = 1f },
				new BoneWeight() { boneIndex0 = 0, weight0 = 1f }
			};

			var bindPoses = new Matrix4x4[bones.Length];
			for (int boneIndex = 0; boneIndex < bones.Length; ++boneIndex)
			{
				bindPoses[boneIndex] = bones[boneIndex].worldToLocalMatrix * meshTransform.localToWorldMatrix;
			}
			mesh.bindposes = bindPoses;

			foreach (string blendShapeName in blendShapeNames)
			{
				mesh.AddBlendShapeFrame(blendShapeName, 100f, new[] { Vector3.up, Vector3.up, Vector3.up }, null, null);
			}

			SkinnedMeshRenderer renderer = meshTransform.gameObject.AddComponent<SkinnedMeshRenderer>();
			renderer.sharedMesh = mesh;
			renderer.bones = bones;

			return renderer;
		}

		// Notes each call as a line, and answers every upload at once
		private class FakeAvatarDataWriter : IMikanAvatarDataWriter
		{
			public readonly List<string> Calls = new List<string>();
			public readonly List<string> JointNames = new List<string>();
			public readonly List<int[]> JointParents = new List<int[]>();
			public readonly List<float[]> RestPoses = new List<float[]>();
			public readonly List<float[]> RootTransforms = new List<float[]>();
			public readonly List<int> JointFloatCounts = new List<int>();

			public MikanAPIResult OpenAvatarDataBuffer(string recordingId, int shotIndex)
			{
				Calls.Add($"open {recordingId} {shotIndex}");
				return MikanAPIResult.Success;
			}

			public MikanAPIResult CloseAvatarDataBuffer()
			{
				Calls.Add("close");
				return MikanAPIResult.Success;
			}

			public MikanAPIResult RegisterAvatar(
				int avatarId, string name, string modelSha256, int jointCount, string jointNames, int[] jointParents,
				float[] restPose, int morphTargetCount, string morphTargetNames)
			{
				Calls.Add($"register {avatarId} {name} sha={modelSha256} joints={jointCount} morphs={morphTargetCount}");
				JointNames.Add(jointNames);
				JointParents.Add((int[])jointParents.Clone());
				RestPoses.Add((float[])restPose.Clone());
				return MikanAPIResult.Success;
			}

			public MikanAPIResult UnregisterAvatar(int avatarId)
			{
				Calls.Add($"unregister {avatarId}");
				return MikanAPIResult.Success;
			}

			public MikanAPIResult WriteAvatarPose(
				int avatarId, long clientFrameIndex, float[] rootTransformRowMajor, float[] jointPoses, int jointFloatCount,
				float[] morphWeights, int morphCount)
			{
				Calls.Add($"write {avatarId} frame={clientFrameIndex}");
				RootTransforms.Add((float[])rootTransformRowMajor.Clone());
				JointFloatCounts.Add(jointFloatCount);
				return MikanAPIResult.Success;
			}

			public MikanAPIResult UploadAvatarDataBuffer(string httpBaseUrl, string recordingId, MikanAvatarUploadCompleted onCompleted)
			{
				Calls.Add($"upload data {httpBaseUrl} {recordingId}");
				onCompleted(MikanAPIResult.Success);
				return MikanAPIResult.Success;
			}

			public MikanAPIResult UploadAvatarModel(
				string httpBaseUrl, string recordingId, string modelSha256, string modelPath, IntPtr modelData, long modelDataSize,
				MikanAvatarUploadCompleted onCompleted)
			{
				Calls.Add($"upload model {httpBaseUrl} {recordingId} {modelSha256} {modelPath}");
				onCompleted(MikanAPIResult.Success);
				return MikanAPIResult.Success;
			}
		}

		private class FakeUploadTransport : IMikanAvatarUploadTransport
		{
			public readonly List<string> Urls = new List<string>();
			public readonly List<byte[]> Bodies = new List<byte[]>();

			public void PostBytes(string url, byte[] body, MikanAvatarPostCompleted onCompleted)
			{
				Urls.Add(url);
				Bodies.Add(body);
				onCompleted(MikanAvatarPostOutcome.Responded, 200);
			}

			public void PostFile(string url, string filePath, MikanAvatarPostCompleted onCompleted)
			{
				Urls.Add(url);
				Bodies.Add(null);
				onCompleted(MikanAvatarPostOutcome.Responded, 200);
			}
		}
	}
}
