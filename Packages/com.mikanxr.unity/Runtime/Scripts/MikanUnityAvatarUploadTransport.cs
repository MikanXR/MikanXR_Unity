using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

namespace MikanXR.Unity
{
	// The HTTP half of the managed avatar data writer inside a Unity host: each post is a
	// UnityWebRequest run as a coroutine on the owner, so its completion arrives on the main
	// thread. A file's content is read through a file:// request, since a sandboxed host has no
	// file access of its own.
	public class MikanUnityAvatarUploadTransport : IMikanAvatarUploadTransport
	{
		private readonly MonoBehaviour _owner;

		public MikanUnityAvatarUploadTransport(MonoBehaviour owner)
		{
			_owner = owner;
		}

		public void PostBytes(string url, byte[] body, MikanAvatarPostCompleted onCompleted)
		{
			_owner.StartCoroutine(PostRoutine(url, body, onCompleted));
		}

		public void PostFile(string url, string filePath, MikanAvatarPostCompleted onCompleted)
		{
			_owner.StartCoroutine(PostFileRoutine(url, filePath, onCompleted));
		}

		// The file:// form of an absolute path, or null when the path is not one
		public static string ToFileUrl(string filePath)
		{
			if (string.IsNullOrEmpty(filePath))
			{
				return null;
			}

			try
			{
				var uri = new Uri(filePath, UriKind.Absolute);
				return uri.IsFile ? uri.AbsoluteUri : null;
			}
			catch (UriFormatException)
			{
				return null;
			}
		}

		// How a finished request reads as a post outcome. A status the server sent counts as an
		// answer whatever it is, and only a request that never heard from the server has none.
		public static MikanAvatarPostOutcome ToPostOutcome(UnityWebRequest.Result result, long responseCode, out int httpStatus)
		{
			httpStatus = 0;

			switch (result)
			{
			case UnityWebRequest.Result.Success:
			case UnityWebRequest.Result.ProtocolError:
			case UnityWebRequest.Result.DataProcessingError:
				if (responseCode > 0)
				{
					httpStatus = (int)responseCode;
					return MikanAvatarPostOutcome.Responded;
				}
				return MikanAvatarPostOutcome.NoResponse;
			case UnityWebRequest.Result.ConnectionError:
				return MikanAvatarPostOutcome.NoResponse;
			default:
				return MikanAvatarPostOutcome.Failed;
			}
		}

		private static IEnumerator PostRoutine(string url, byte[] body, MikanAvatarPostCompleted onCompleted)
		{
			using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
			{
				request.uploadHandler = new UploadHandlerRaw(body) { contentType = "application/octet-stream" };
				request.downloadHandler = new DownloadHandlerBuffer();
				request.useHttpContinue = false;

				yield return request.SendWebRequest();

				MikanAvatarPostOutcome outcome = ToPostOutcome(request.result, request.responseCode, out int httpStatus);
				onCompleted(outcome, httpStatus);
			}
		}

		private static IEnumerator PostFileRoutine(string url, string filePath, MikanAvatarPostCompleted onCompleted)
		{
			string fileUrl = ToFileUrl(filePath);
			if (fileUrl == null)
			{
				onCompleted(MikanAvatarPostOutcome.Failed, 0);
				yield break;
			}

			byte[] body;
			using (UnityWebRequest read = UnityWebRequest.Get(fileUrl))
			{
				yield return read.SendWebRequest();

				body = read.result == UnityWebRequest.Result.Success ? read.downloadHandler.data : null;
			}

			if (body == null)
			{
				onCompleted(MikanAvatarPostOutcome.Failed, 0);
				yield break;
			}

			yield return PostRoutine(url, body, onCompleted);
		}
	}
}
