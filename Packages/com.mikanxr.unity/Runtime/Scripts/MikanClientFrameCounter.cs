using System.Collections.Generic;

namespace MikanXR.Unity
{
	// The client's own index for each render of each camera, which a publish carries as
	// client_frame_index and the avatar poses of that render are written under. The editor joins
	// the two in a recording, so an index must never come round again: the counts are keyed by
	// camera id and held by the client, where neither a camera object that binds again nor a
	// reconnect restarts them.
	public class MikanClientFrameCounter
	{
		private readonly Dictionary<int, long> _nextIndexByCamera = new Dictionary<int, long>();

		// The index of the camera's next render, counting from 0
		public long Take(int cameraId)
		{
			_nextIndexByCamera.TryGetValue(cameraId, out long index);
			_nextIndexByCamera[cameraId] = index + 1;

			return index;
		}

		// The index the camera's last render took, or -1 before its first
		public long Last(int cameraId)
		{
			return _nextIndexByCamera.TryGetValue(cameraId, out long index) ? index - 1 : -1;
		}
	}
}
