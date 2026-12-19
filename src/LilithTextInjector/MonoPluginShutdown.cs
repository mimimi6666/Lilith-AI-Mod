#if LILITH_MONO
using System;
using System.Threading;

namespace LilithTextInjector;

internal static partial class DialogueManagerUpdatePatch
{
    private static int _monoStopping;
    private static bool _monoFrameObserved;

    internal static bool MonoStopping => Volatile.Read(ref _monoStopping) != 0;

    private static void ObserveFirstMonoFrame()
    {
        if (_monoFrameObserved) return;
        _monoFrameObserved = true;
        Plugin.PluginLog?.LogInfo("Mono dialogue update active.");
    }

    // A Unity object can disappear while the process and Harmony hooks live on.
    // Only the committed application quit may permanently close the pipe adapter.
    internal static void RegisterMonoShutdown()
    {
        UnityEngine.Application.quitting -= StopMonoBackgroundWork;
        UnityEngine.Application.quitting += StopMonoBackgroundWork;
    }

    // Stop the producers before cancelling any remaining native I/O. Never
    // wait for continuations on the Unity thread during teardown.
    internal static void StopMonoBackgroundWork()
    {
        if (Interlocked.Exchange(ref _monoStopping, 1) != 0) return;
        Plugin.PluginLog?.LogInfo("Unity quitting. Closing Mono background connections.");
        Stop("telemetry", ControlCenterTelemetryShutdown.Cancel);
        Stop("notifications", GameHermesNotificationShutdown.Cancel);
        Stop("notes", LilithNativeNotesBridge.StopForProcessExit);
        Stop("chat test", () => _gameChatTestEndpoint?.Dispose());
        Stop("daily note", () => _dailyNoteBridge?.Dispose());
        Stop("inbox", () => _noteInboxToolBridge?.Dispose());
        Stop("history", CancelConversationHistoryLoad);
        Stop("pipes", LilithMono.Pipes.PipeStream.StopForProcessExit);

        static void Stop(string component, Action cancel)
        {
            try { cancel(); }
            catch (Exception error)
            {
                Plugin.PluginLog?.LogWarning($"Mono shutdown ({component}): {error.GetType().Name}");
            }
        }
    }
}
#endif
