#if LILITH_MONO
namespace LilithTextInjector;

internal sealed class ChessBoardUpdate : UnityEngine.MonoBehaviour
{
    private void LateUpdate() => DialogueManagerUpdatePatch.EnsureChessFrame();
}
#endif
