using UnityEngine;

namespace LilithTextInjector;

// The Mono player normally crops its transparent window around the character
// and expands it to include UI graphics. A game-sized surface must not derive
// its next size from this crop. Use the same monitor contract as native panels.
internal static class MiniGameMonitorScope
{
    internal static void Acquire(object owner)
    {
#if LILITH_MONO
        // Request coverage only. Existing character drag and keyboard rules
        // still apply. The game tracks F10 and the table as separate owners.
        LilithWindow.RequestFullMonitor(owner, 0f, false, null);
#endif
    }

    internal static void Release(object owner)
    {
#if LILITH_MONO
        LilithWindow.ReleaseFullMonitor(owner);
#endif
    }

    internal static bool TryWorkArea(out Rect work)
    {
#if LILITH_MONO
        // The origin can be negative while the native resize is in flight.
        // Clipping to Screen here would reintroduce the sizing feedback loop.
        if (LilithMonitorUiPlacement.TryGetLilithWorkAreaInWindowPixels(out work)
            && float.IsFinite(work.x) && float.IsFinite(work.y)
            && work.width is >= 32 and <= 65536 && work.height is >= 32 and <= 65536)
            return true;
#endif
        work = default;
        return false;
    }
}
