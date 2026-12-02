using System;
using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Player
{
    /// <summary>
    /// The player object this machine owns, once it has spawned. Lets UI and other local-only systems
    /// find "my player" without searching the scene. Set by PlayerSyncedState.
    /// </summary>
    public static class LocalPlayer
    {
        /// <summary>The local player's NetworkObject, or null while there isn't one.</summary>
        public static NetworkObject Object { get; private set; }

        public static event Action<NetworkObject> Spawned;
        public static event Action Despawned;

        internal static void Register(NetworkObject player)
        {
            Object = player;
            Spawned?.Invoke(player);
        }

        internal static void Unregister(NetworkObject player)
        {
            if (Object != player) return;
            Object = null;
            Despawned?.Invoke();
        }

        // Statics survive Play Mode when domain reload is off; start each session clean.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Object = null;
            Spawned = null;
            Despawned = null;
        }
    }
}
