using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Player
{
    /// <summary>
    /// Marks a component that only ever runs on the machine that owns the player: your input, your aim, your
    /// camera. It's a plain MonoBehaviour with no network code: PlayerOwnerOnly switches it on for the owner and
    /// leaves it off everywhere else. Do setup in OnEnable and cleanup in OnDisable.
    ///
    /// Leave these components unticked (disabled) in the prefab. Unity runs OnEnable as soon as the player is
    /// created, before anyone knows who owns it, so an enabled one would start on every machine.
    /// </summary>
    public interface IOwnerOnly { }

    /// <summary>
    /// Switches on the player's IOwnerOnly components on the machine that owns the player, and only there.
    /// One place decides "is this my player?", so those components never have to ask.
    ///
    /// Put it on the Player root. It finds every IOwnerOnly component on the player (children included).
    /// A marked component left enabled in the prefab logs an error and is switched off until spawn.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerOwnerOnly : NetworkBehaviour
    {
        private readonly List<Behaviour> _components = new();

        /// <summary>The components this switches (for the Inspector and debugging).</summary>
        public IReadOnlyList<Behaviour> Components => _components;

        private void Awake()
        {
            foreach (IOwnerOnly marked in GetComponentsInChildren<IOwnerOnly>(true))
            {
                if (marked is not Behaviour behaviour) continue;
                _components.Add(behaviour);

                if (behaviour.enabled)
                {
                    Debug.LogError($"[PlayerOwnerOnly] {name}: {behaviour.GetType().Name} is enabled in the prefab. " +
                                   "Untick it: it may already have started on a machine that doesn't own this player.",
                                   behaviour);
                    behaviour.enabled = false;
                }
            }
        }

        public override void OnNetworkSpawn()
        {
            if (!IsOwner) return;
            foreach (Behaviour behaviour in _components)
                if (behaviour != null) behaviour.enabled = true;
        }

        public override void OnNetworkDespawn()
        {
            // Let them clean up (cursor, fallback camera...) before the player goes away.
            foreach (Behaviour behaviour in _components)
                if (behaviour != null) behaviour.enabled = false;
        }
    }
}
