#if UNITY_6000_5_OR_NEWER
namespace MikanXR
{
	// The registry's table of factories is filled once by its static constructor and holds no
	// play session state, so it is kept when play mode starts without a domain reload
	[global::Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
	public static partial class MikanTypeRegistry
	{
	}
}
#endif
