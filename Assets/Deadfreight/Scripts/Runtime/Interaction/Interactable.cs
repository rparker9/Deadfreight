using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Interaction
{
    /// <summary>
    /// Base class for anything a player can use with E: pickups, buttons, doors, vehicle seats...
    /// An IInteractor (PlayerInteractor, on players) finds the Interactable you're looking toward (within
    /// Prompt Angle of its PromptPoint), shows its Verb, and asks the server to run it. It doesn't need a
    /// collider under the crosshair; every enabled Interactable is listed in All.
    ///
    /// Put on a NetworkObject (or anywhere under one: the interactor searches the parent chain).
    /// Several Interactables on one object are allowed; the highest Priority that's usable wins.
    /// </summary>
    public abstract class Interactable : NetworkBehaviour
    {
        [Header("Interaction")]
        [Tooltip("Prompt text, e.g. \"Open\", \"Press\". Empty = this type's default.")]
        [SerializeField] private string verb = "";
        [SerializeField] private int priority = 0;
        [Tooltip("Where the prompt points to. Empty = the centre of this object's renderers. " +
                 "Set it on big objects whose centre isn't useful (e.g. a vehicle's door for its seats).")]
        [SerializeField] private Transform promptAnchor;

        [Tooltip("How far off your view (degrees) the Prompt Anchor can be for the prompt to show. " +
                 "Same feel at any distance; bigger = easier to select.")]
        [SerializeField, Range(1f, 45f)] private float promptAngle = 10f;

        private Renderer[] _renderers;

        private static readonly List<Interactable> s_all = new();

        /// <summary>Every enabled Interactable, for look-based selection.</summary>
        public static IReadOnlyList<Interactable> All => s_all;

        /// <summary>How far off your view (degrees) PromptPoint can be and still be selected.</summary>
        public float PromptAngle => promptAngle;

        protected virtual void OnEnable() => s_all.Add(this);
        protected virtual void OnDisable() => s_all.Remove(this);

        // Statics survive Play Mode when domain reload is off; start each session clean.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => s_all.Clear();

        /// <summary>Prompt shown to the player.</summary>
        public string Verb => string.IsNullOrEmpty(verb) ? DefaultVerb : verb;

        /// <summary>Higher wins when several Interactables are on the same object.</summary>
        public int Priority => priority;

        /// <summary>
        /// The point in the world the prompt refers to: Prompt Anchor if set, otherwise the centre of this
        /// object's renderers (or its position if it has none).
        /// </summary>
        public Vector3 PromptPoint
        {
            get
            {
                if (promptAnchor != null) return promptAnchor.position;

                _renderers ??= GetComponentsInChildren<Renderer>();
                bool any = false;
                Bounds bounds = default;
                foreach (Renderer r in _renderers)
                {
                    if (r == null || !r.enabled) continue;
                    if (!any) { bounds = r.bounds; any = true; }
                    else bounds.Encapsulate(r.bounds);
                }
                return any ? bounds.center : transform.position;
            }
        }

        /// <summary>Prompt used when Verb is left empty.</summary>
        protected virtual string DefaultVerb => "Use";

        /// <summary>
        /// CLIENT: should the prompt show? (UI only, not authoritative)
        /// e.g. hide "Pick up" for something already held.
        /// </summary>
        public virtual bool CanInteractLocal(IInteractor interactor) => true;

        /// <summary>SERVER: authoritative check before running the interaction.</summary>
        public virtual bool CanInteractServer(IInteractor interactor, ulong clientId) => true;

        /// <summary>SERVER: called by the interactor. Validates, then runs OnServerInteract.</summary>
        public void ServerInteract(IInteractor interactor, ulong clientId)
        {
            if (!IsServer) return;
            if (!CanInteractServer(interactor, clientId)) return;

            OnServerInteract(interactor, clientId);
        }

        /// <summary>SERVER: what using this does.</summary>
        protected abstract void OnServerInteract(IInteractor interactor, ulong clientId);
    }
}
