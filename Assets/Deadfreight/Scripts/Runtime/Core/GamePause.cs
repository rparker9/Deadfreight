using System;
using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Core
{
    /// <summary>
    /// Whether the local game is paused. The one owner of pause state: UI shows the pause menu from
    /// Changed, input stops reading gameplay actions while IsPaused.
    /// Only freezes time offline; while networking runs the world keeps going for everyone else.
    /// </summary>
    public static class GamePause
    {
        public static bool IsPaused { get; private set; }

        /// <summary>Raised with the new value whenever IsPaused changes.</summary>
        public static event Action<bool> Changed;

        public static void Set(bool paused)
        {
            if (paused == IsPaused) return;
            IsPaused = paused;

            var nm = NetworkManager.Singleton;
            bool netRunning = nm != null && nm.IsListening;
            Time.timeScale = paused && !netRunning ? 0f : 1f;

            Changed?.Invoke(paused);
        }

        public static void Toggle() => Set(!IsPaused);

        // Statics survive Play Mode when domain reload is off; start each session clean.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            IsPaused = false;
            Changed = null;
        }
    }
}
