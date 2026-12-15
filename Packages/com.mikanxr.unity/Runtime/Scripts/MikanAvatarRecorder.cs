using System;
using System.Collections.Generic;
using UnityEngine;

namespace MikanXR.Unity
{
	// Writes the scene's MikanRecordableAvatar components into the takes the editor records.
	// The editor announces a recording and each of its shots. A shot opens a buffer in the avatar
	// data writer, every render of the shot's camera appends each avatar's pose under that
	// render's client frame index, and once the recording stops the buffers and the avatars'
	// model files upload to the editor, which joins the poses to the plate by that index.
	//
	// The set of avatars is followed frame by frame: an avatar that appears, changes its model or
	// its joints, or goes away registers and unregisters as it does. An avatar keeps one id for
	// a recording and registers again in each shot.
	//
	// The client owns one and feeds it. It holds no Unity object of its own, so it runs the same
	// against any IMikanAvatarDataWriter.
	public class MikanAvatarRecorder
	{
		private class RegisteredAvatar
		{
			public MikanRecordableAvatar avatar;
			public string modelSha256;
			public int structureVersion;
			public int avatarId;
			public bool seen;
		}

		// An avatar as one model with one set of joints, which is what an id stands for
		private struct AvatarIdentity
		{
			public MikanRecordableAvatar avatar;
			public string modelSha256;
			public int structureVersion;
			public int avatarId;
		}

		private struct RecordedModel
		{
			public string sha256;
			public string path;
		}

		private readonly IMikanAvatarDataWriter _writer;
		private readonly Func<string> _getHttpBaseUrl;
		private readonly Func<int, Transform> _findCameraStage;
		private readonly Action<MikanLogLevel, string> _log;

		private bool _recordingActive = false;
		private bool _anyShotOpened = false;
		private string _recordingId = "";
		private bool _shotOpen = false;
		private int _shotIndex = 0;
		private int _shotCameraId = (int)MikanConstants.InvalidMikanID;
		private long _shotPoseCount = 0;

		private readonly List<RegisteredAvatar> _registered = new List<RegisteredAvatar>();
		private readonly List<AvatarIdentity> _identities = new List<AvatarIdentity>();
		private readonly List<AvatarIdentity> _refused = new List<AvatarIdentity>();
		private readonly List<RecordedModel> _models = new List<RecordedModel>();
		private readonly List<MikanRecordableAvatar> _noModelLogged = new List<MikanRecordableAvatar>();
		private int _nextAvatarId = 1;
		private bool _poseFailureLogged = false;
		private bool _stageMissingLogged = false;
		private readonly float[] _rootTransform = new float[16];

		// findCameraStage answers the transform a camera's pose is relative to, or null while
		// the camera is not in the scene
		public MikanAvatarRecorder(
			IMikanAvatarDataWriter writer,
			Func<string> getHttpBaseUrl,
			Func<int, Transform> findCameraStage,
			Action<MikanLogLevel, string> log)
		{
			_writer = writer;
			_getHttpBaseUrl = getHttpBaseUrl;
			_findCameraStage = findCameraStage;
			_log = log;
		}

		// Between the editor's recording started and stopped events
		public bool IsRecording => _recordingActive;
		public string RecordingId => _recordingId;
		// A shot's buffer is open and poses are being written
		public bool IsShotOpen => _shotOpen;
		public int ShotIndex => _shotIndex;
		public int ShotCameraId => _shotCameraId;
		public int RegisteredAvatarCount => _registered.Count;
		// The poses written into the open shot, or into the last one once it closed
		public long ShotPoseCount => _shotPoseCount;

		public void HandleEvent(MikanEvent mikanEvent)
		{
			switch (mikanEvent)
			{
			case MikanRecordingStartedEvent started:
				HandleRecordingStarted(started);
				break;
			case MikanRecordingShotStartedEvent shotStarted:
				HandleShotStarted(shotStarted);
				break;
			case MikanRecordingShotStoppedEvent shotStopped:
				HandleShotStopped(shotStopped);
				break;
			case MikanRecordingStoppedEvent stopped:
				HandleRecordingStopped(stopped);
				break;
			}
		}

		// Called once a camera has rendered a frame, while the scene still stands as the render
		// saw it, with the client frame index the frame is published under
		public void HandleCameraRendered(int cameraId, long clientFrameIndex)
		{
			if (!_shotOpen)
			{
				return;
			}

			SweepAvatars();

			// Poses belong to the pictures of the shot's camera alone
			if (cameraId != _shotCameraId)
			{
				return;
			}

			Transform stage = _findCameraStage != null ? _findCameraStage(cameraId) : null;
			if (stage == null)
			{
				if (!_stageMissingLogged)
				{
					_stageMissingLogged = true;
					Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: camera {cameraId} has no stage in the scene, so no poses are written (logged once)");
				}
				return;
			}

			Matrix4x4 worldToStage = stage.worldToLocalMatrix;
			for (int index = 0; index < _registered.Count; ++index)
			{
				RegisteredAvatar registered = _registered[index];
				MikanRecordableAvatar avatar = registered.avatar;

				avatar.SamplePose();
				MikanAvatarPose.WriteMikanRowMajor(worldToStage * avatar.transform.localToWorldMatrix, _rootTransform);

				MikanAPIResult result = _writer.WriteAvatarPose(
					registered.avatarId,
					clientFrameIndex,
					_rootTransform,
					avatar.JointPoses,
					MikanAvatarPose.FloatsPerJoint * avatar.JointCount,
					avatar.MorphWeights,
					avatar.MorphTargetNames.Count);
				if (result == MikanAPIResult.Success)
				{
					++_shotPoseCount;
				}
				else if (!_poseFailureLogged)
				{
					_poseFailureLogged = true;
					Log(MikanLogLevel.Warning,
						$"MikanAvatarRecorder: writing avatar {registered.avatarId}'s pose at client frame {clientFrameIndex} failed ({result}, logged once)");
				}
			}
		}

		// The editor is gone: the open shot's buffer closes and nothing uploads
		public void HandleDisconnected()
		{
			if (!_recordingActive && !_shotOpen)
			{
				return;
			}

			CloseBuffer();
			if (_recordingActive)
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: disconnected while recording {_recordingId}, whose avatar data stays unsent");
			}
			_recordingActive = false;
		}

		private void BeginRecording(string recordingId)
		{
			_recordingActive = true;
			_anyShotOpened = false;
			_recordingId = recordingId;
			_shotIndex = 0;
			_shotCameraId = (int)MikanConstants.InvalidMikanID;
			_registered.Clear();
			_identities.Clear();
			_refused.Clear();
			_models.Clear();
			_noModelLogged.Clear();
			_nextAvatarId = 1;
			_poseFailureLogged = false;
			_stageMissingLogged = false;
		}

		private void HandleRecordingStarted(MikanRecordingStartedEvent started)
		{
			// A start with no stop before it leaves the earlier recording's buffers closed and
			// never uploaded
			if (_recordingActive)
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: recording {_recordingId} never stopped, so its avatar data stays unsent");
				CloseBuffer();
			}

			BeginRecording(started.recording_id ?? "");
			Log(MikanLogLevel.Info, $"MikanAvatarRecorder: recording {_recordingId} started");
		}

		private void HandleShotStarted(MikanRecordingShotStartedEvent shotStarted)
		{
			string recordingId = shotStarted.recording_id ?? "";

			// A shot start with no stop before it closes the earlier shot, which still uploads
			// with the recording
			CloseBuffer();

			// A shot of a recording whose start this connection missed begins that recording here
			if (!_recordingActive || recordingId != _recordingId)
			{
				if (_recordingActive)
				{
					Log(MikanLogLevel.Warning,
						$"MikanAvatarRecorder: shot {shotStarted.shot_index} of recording {recordingId} arrived while recording {_recordingId}, whose avatar data stays unsent");
				}

				BeginRecording(recordingId);
			}

			_shotIndex = shotStarted.shot_index;
			_shotCameraId = shotStarted.camera_id;
			_shotPoseCount = 0;

			MikanAPIResult result = _writer.OpenAvatarDataBuffer(_recordingId, _shotIndex);
			if (result != MikanAPIResult.Success)
			{
				Log(MikanLogLevel.Warning,
					$"MikanAvatarRecorder: shot {_shotIndex} of recording {_recordingId} started, but the avatar data buffer did not open ({result})");
				return;
			}

			_shotOpen = true;
			_anyShotOpened = true;
			Log(MikanLogLevel.Info,
				$"MikanAvatarRecorder: shot {_shotIndex} of recording {_recordingId} started on scene {shotStarted.scene_id} camera {_shotCameraId} at {shotStarted.frame_rate} fps");

			SweepAvatars();
		}

		private void HandleShotStopped(MikanRecordingShotStoppedEvent shotStopped)
		{
			if (!_shotOpen || (shotStopped.recording_id ?? "") != _recordingId || shotStopped.shot_index != _shotIndex)
			{
				return;
			}

			CloseBuffer();
			Log(MikanLogLevel.Info, $"MikanAvatarRecorder: shot {_shotIndex} of recording {_recordingId} stopped with {_shotPoseCount} poses");
		}

		private void HandleRecordingStopped(MikanRecordingStoppedEvent stopped)
		{
			if (!_recordingActive)
			{
				return;
			}

			string recordingId = stopped.recording_id ?? "";
			if (recordingId != _recordingId)
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: recording {recordingId} stopped while the avatars record {_recordingId}, ignored");
				return;
			}

			// A last shot with no stop of its own closes here
			CloseBuffer();
			_recordingActive = false;

			if (!_anyShotOpened)
			{
				Log(MikanLogLevel.Info, $"MikanAvatarRecorder: recording {_recordingId} stopped with no avatar data buffer opened, nothing to upload");
				return;
			}

			string httpBaseUrl = _getHttpBaseUrl != null ? _getHttpBaseUrl() : "";
			if (string.IsNullOrEmpty(httpBaseUrl))
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: recording {_recordingId} stopped with no editor to upload to, so its avatar data stays unsent");
				return;
			}

			Log(MikanLogLevel.Info, $"MikanAvatarRecorder: recording {_recordingId} stopped, uploading every shot's avatar data and {_models.Count} models");

			string dataLabel = $"the avatar data of recording {_recordingId}";
			ReportUploadStart(dataLabel, _writer.UploadAvatarDataBuffer(httpBaseUrl, _recordingId, result => ReportUploadEnd(dataLabel, result)));

			foreach (RecordedModel model in _models)
			{
				string modelLabel = $"model {model.sha256} from {model.path}";
				ReportUploadStart(modelLabel, _writer.UploadAvatarModel(
					httpBaseUrl, _recordingId, model.sha256, model.path, IntPtr.Zero, 0, result => ReportUploadEnd(modelLabel, result)));
			}
		}

		// The writer calls back only for an upload it accepted
		private void ReportUploadStart(string label, MikanAPIResult result)
		{
			if (result == MikanAPIResult.NoData)
			{
				Log(MikanLogLevel.Info, $"MikanAvatarRecorder: nothing to upload for {label}");
			}
			else if (result != MikanAPIResult.Success)
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: the upload of {label} could not start ({result})");
			}
		}

		private void ReportUploadEnd(string label, MikanAPIResult result)
		{
			if (result == MikanAPIResult.Success)
			{
				Log(MikanLogLevel.Info, $"MikanAvatarRecorder: uploaded {label}");
			}
			else
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: the upload of {label} failed ({result})");
			}
		}

		// Closes the open shot's buffer, which joins the recording's closed buffers the stop
		// uploads, and forgets who was registered in it
		private void CloseBuffer()
		{
			if (!_shotOpen)
			{
				return;
			}

			MikanAPIResult result = _writer.CloseAvatarDataBuffer();
			if (result != MikanAPIResult.Success)
			{
				Log(MikanLogLevel.Warning,
					$"MikanAvatarRecorder: closing the avatar data buffer of shot {_shotIndex} of recording {_recordingId} failed ({result})");
			}

			_shotOpen = false;
			_registered.Clear();
		}

		// An avatar registered as it stands stays. One that is gone, disabled, or stands as
		// another model or other joints unregisters. One that stands unregistered registers. An
		// avatar whose model is still being read waits for it.
		private void SweepAvatars()
		{
			for (int index = 0; index < _registered.Count; ++index)
			{
				_registered[index].seen = false;
			}

			int registeredCount = _registered.Count;
			IReadOnlyList<MikanRecordableAvatar> avatars = MikanRecordableAvatar.EnabledAvatars;

			for (int avatarIndex = 0; avatarIndex < avatars.Count; ++avatarIndex)
			{
				MikanRecordableAvatar avatar = avatars[avatarIndex];
				if (avatar == null || !avatar.RecordingEnabled || avatar.ModelState == MikanAvatarModelState.Reading)
				{
					continue;
				}

				avatar.RefreshStructureIfChanged();
				string modelSha256 = avatar.ModelSha256;
				int structureVersion = avatar.StructureVersion;

				bool found = false;
				for (int index = 0; index < registeredCount; ++index)
				{
					RegisteredAvatar registered = _registered[index];
					if (registered.avatar == avatar && registered.modelSha256 == modelSha256 && registered.structureVersion == structureVersion)
					{
						registered.seen = true;
						found = true;
					}
				}

				if (found || FindIdentity(_refused, avatar, modelSha256, structureVersion) >= 0)
				{
					continue;
				}

				if (!Register(avatar, modelSha256, structureVersion))
				{
					_refused.Add(new AvatarIdentity() { avatar = avatar, modelSha256 = modelSha256, structureVersion = structureVersion });
				}
			}

			for (int index = _registered.Count - 1; index >= 0; --index)
			{
				RegisteredAvatar registered = _registered[index];
				if (registered.seen)
				{
					continue;
				}

				MikanAPIResult result = _writer.UnregisterAvatar(registered.avatarId);
				if (result != MikanAPIResult.Success)
				{
					Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: unregistering avatar {registered.avatarId} failed ({result})");
				}
				else
				{
					Log(MikanLogLevel.Info, $"MikanAvatarRecorder: unregistered avatar {registered.avatarId}");
				}

				_registered.RemoveAt(index);
			}
		}

		private static int FindIdentity(List<AvatarIdentity> identities, MikanRecordableAvatar avatar, string modelSha256, int structureVersion)
		{
			for (int index = 0; index < identities.Count; ++index)
			{
				AvatarIdentity identity = identities[index];
				if (identity.avatar == avatar && identity.modelSha256 == modelSha256 && identity.structureVersion == structureVersion)
				{
					return index;
				}
			}

			return -1;
		}

		private bool Register(MikanRecordableAvatar avatar, string modelSha256, int structureVersion)
		{
			// The same avatar keeps its id from shot to shot of a recording
			int identityIndex = FindIdentity(_identities, avatar, modelSha256, structureVersion);
			bool isNewIdentity = identityIndex < 0;
			int avatarId = isNewIdentity ? _nextAvatarId++ : _identities[identityIndex].avatarId;
			if (isNewIdentity)
			{
				_identities.Add(new AvatarIdentity()
				{
					avatar = avatar,
					modelSha256 = modelSha256,
					structureVersion = structureVersion,
					avatarId = avatarId
				});
			}

			int jointCount = avatar.JointCount;
			int[] jointParents = new int[jointCount];
			for (int jointIndex = 0; jointIndex < jointCount; ++jointIndex)
			{
				jointParents[jointIndex] = avatar.JointParents[jointIndex];
			}

			MikanAPIResult result = _writer.RegisterAvatar(
				avatarId,
				avatar.AvatarName,
				modelSha256,
				jointCount,
				string.Join("\n", avatar.JointNames),
				jointParents,
				avatar.RestPose,
				avatar.MorphTargetNames.Count,
				string.Join("\n", avatar.MorphTargetNames));
			if (result != MikanAPIResult.Success)
			{
				Log(MikanLogLevel.Warning, $"MikanAvatarRecorder: registering avatar {avatarId} ({avatar.AvatarName}) failed ({result})");
				return false;
			}

			_registered.Add(new RegisteredAvatar()
			{
				avatar = avatar,
				modelSha256 = modelSha256,
				structureVersion = structureVersion,
				avatarId = avatarId,
				seen = true
			});

			if (!string.IsNullOrEmpty(modelSha256) && !string.IsNullOrEmpty(avatar.ModelPath))
			{
				bool listed = false;
				foreach (RecordedModel model in _models)
				{
					listed = listed || model.sha256 == modelSha256;
				}

				if (!listed)
				{
					_models.Add(new RecordedModel() { sha256 = modelSha256, path = avatar.ModelPath });
				}
			}
			else if (!_noModelLogged.Contains(avatar))
			{
				_noModelLogged.Add(avatar);
				Log(MikanLogLevel.Warning,
					$"MikanAvatarRecorder: {avatar.AvatarName} has no model file, so its poses record but a renderer has no model to put them on");
			}

			if (isNewIdentity)
			{
				MikanAvatarRestSources rest = avatar.RestSources;
				Log(MikanLogLevel.Info,
					$"MikanAvatarRecorder: registered avatar {avatarId} ({avatar.AvatarName}, model {(string.IsNullOrEmpty(modelSha256) ? "none" : modelSha256)}, " +
					$"{jointCount} joints, {avatar.MorphTargetNames.Count} morph targets, rest pose of {rest.fromBindPose} joints from bind poses, " +
					$"{rest.fromSkeleton} from the animator's skeleton, {rest.fromCurrentPose} from the pose as it stood)");
			}

			return true;
		}

		private void Log(MikanLogLevel level, string message)
		{
			_log?.Invoke(level, message);
		}
	}
}
