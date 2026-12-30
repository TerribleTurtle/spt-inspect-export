using System.Collections.Concurrent;
using UnityEngine;

namespace InspectExport.Plugin;

/// <summary>
/// Persistent Unity MonoBehaviour hosted on BepInEx's manager GameObject that marshals
/// background-worker notifications and log callbacks safely back onto the Unity/IL2CPP main thread.
/// </summary>
public sealed class MainThreadDispatcher(IntPtr pointer) : MonoBehaviour(pointer)
{
    private static readonly ConcurrentQueue<Action> PendingActions = new();

    /// <summary>
    /// Enqueues a callback to run on the Unity main thread during the next Update tick.
    /// Thread-safe and touches zero UnityEngine.Object references.
    /// </summary>
    internal static void Enqueue(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        PendingActions.Enqueue(action);
    }

    private void Update()
    {
        while (PendingActions.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] Main-thread dispatched callback failed: {ex}");
            }
        }
    }
}
