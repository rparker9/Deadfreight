using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using Deadfreight.Core;
using Deadfreight.Interaction;

namespace Deadfreight.Player
{
    /// <summary>
    /// The player's hands: finds the Interactable you're looking at and asks the server to use it (E).
    /// Also carries a held Pickup: E drops, Q throws.
    ///
    /// One path for everything: picking up is just the Pickup's interaction.
    /// Input comes from PlayerInputController. The HUD reads two kinds of prompt:
    ///   LookTarget  - the thing you're looking at (its Verb and PromptPoint): "Pick up", "Board", "Use".
    ///   ModeActions - what you can do because of what you're doing: "Get out", "Drop", "Throw".
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerState))]
    public sealed class PlayerInteractor : NetworkBehaviour, IInteractor
    {
        [Header("Reach")]
        [SerializeField] private float maxReachDistance = 3.0f;
        [Tooltip("Interactables on these layers can be selected")]
        [SerializeField] private LayerMask interactMask = ~0;
        [Tooltip("What blocks reach on the server (line of sight from the eye to the target)")]
        [SerializeField] private LayerMask reachBlockers = ~0;

        [Header("Carry")]
        [SerializeField] private float carryDistance = 1.8f;
        [SerializeField] private float carryUpdateInterval = 1f / 30f;
        [Tooltip("Pull the held object in when something is between it and the camera")]
        [SerializeField] private bool clampToObstacles = true;
        [Tooltip("What the held object is pulled in front of")]
        [SerializeField] private LayerMask carryObstacleMask = ~0;
        [SerializeField] private float obstaclePadding = 0.15f;
        [Tooltip("Stop the held object colliding with its holder")]
        [SerializeField] private bool ignoreHeldCollision = true;

        [Header("Throw")]
        [SerializeField] private float throwImpulse = 6.5f;

        [Header("References")]
        [SerializeField] private PlayerCameraController cameraController;
        [Tooltip("Where reach is measured from on the server: the EyePoint on the camera rig's Pitch Pivot")]
        [SerializeField] private EyePoint eye;

        // ---- For the HUD (owner) ----

        /// <summary>What E would use right now, or null.</summary>
        public Interactable LookTarget => _lookedAt;

        /// <summary>Actions that come from what you're doing, not what you're looking at. Rebuilt every frame.</summary>
        public IReadOnlyList<ModeAction> ModeActions => _modeActions;

        /// <summary>What you're doing, as far as prompts care. Changes when you sit down, pick up, etc.</summary>
        public ModeContext Context { get; private set; }

        public bool CanThrow => _held != null;

        /// <summary>IInteractor: where we stand.</summary>
        public Vector3 Position => transform.position;

        // ---- Owner ----
        private Interactable _lookedAt;
        private float _nextCarryUpdate;
        private readonly List<ModeAction> _modeActions = new(2);

        // ---- All machines ----
        private PlayerState _state;
        private Pickup _held;                 // what we're holding (from PlayerState.HeldObject)
        private Pickup _ignoringCollisionWith;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _state = GetComponent<PlayerState>();
            if (cameraController == null)
                cameraController = GetComponent<PlayerCameraController>();
            if (eye == null)
                Debug.LogError($"{name}: PlayerInteractor has no EyePoint assigned.", this);
        }

        public override void OnNetworkSpawn()
        {
            _state.HeldObject.OnValueChanged += OnHeldObjectChanged;
            OnHeldObjectChanged(default, _state.HeldObject.Value);
        }

        public override void OnNetworkDespawn()
        {
            _state.HeldObject.OnValueChanged -= OnHeldObjectChanged;
            if (IsServer) ServerDrop();
        }

        private void Update()
        {
            if (!IsOwner || cameraController == null || cameraController.Camera == null) return;

            _lookedAt = _state.IsSeated ? null : FindLookedAt();
            UpdateModeActions();

            if (_held != null && Time.time >= _nextCarryUpdate)
            {
                _nextCarryUpdate = Time.time + carryUpdateInterval;
                UpdateCarryTargetServerRpc(ComputeCarryTarget());
            }
        }

        // ============================================================
        // INPUT (owner, called by PlayerInputController)
        // ============================================================

        /// <summary>E: use what you're looking at, otherwise drop what you're holding.</summary>
        public void RequestPrimaryAction()
        {
            if (!IsOwner) return;
            var target = _lookedAt != null ? new NetworkBehaviourReference(_lookedAt) : default;
            PrimaryActionServerRpc(target);
        }

        /// <summary>Q: throw what you're holding.</summary>
        public void RequestThrow()
        {
            if (IsOwner && _held != null)
                ThrowServerRpc();
        }

        // ============================================================
        // LOOK TARGET & PROMPT (owner)
        // ============================================================

        /// <summary>
        /// The Interactable you're looking toward: within reach, its PromptPoint within its Prompt Angle of your
        /// view, and nothing in the way. Highest Priority wins, then whichever is closest to the centre of view.
        /// No collider needs to be under the crosshair.
        /// </summary>
        private Interactable FindLookedAt()
        {
            Transform cam = cameraController.Camera.transform;
            Vector3 origin = cam.position;
            Vector3 forward = cam.forward;

            Interactable best = null;
            float bestOff = float.MaxValue;   // angle off the view, as a fraction of the candidate's Prompt Angle

            foreach (Interactable candidate in Interactable.All)
            {
                if ((interactMask & (1 << candidate.gameObject.layer)) == 0) continue;
                if (!IsUsable(candidate) || !candidate.CanInteractLocal(this)) continue;

                Vector3 toPoint = candidate.PromptPoint - origin;
                float sqrDistance = toPoint.sqrMagnitude;
                if (sqrDistance > maxReachDistance * maxReachDistance || sqrDistance < 1e-6f) continue;

                float off = Vector3.Angle(forward, toPoint) / candidate.PromptAngle;
                if (off > 1f) continue;   // not looking toward it

                bool better = best == null
                              || candidate.Priority > best.Priority
                              || (candidate.Priority == best.Priority && off < bestOff);

                // Line of sight last: it's the only raycast, and only for a candidate that would win.
                if (better && CanSee(origin, candidate))
                {
                    best = candidate;
                    bestOff = off;
                }
            }
            return best;
        }

        /// <summary>Nothing between the eye and the target's PromptPoint except the target itself, us, or what we hold.</summary>
        private bool CanSee(Vector3 origin, Interactable target)
        {
            Vector3 toPoint = target.PromptPoint - origin;
            float distance = toPoint.magnitude;
            if (!Physics.Raycast(origin, toPoint / distance, out RaycastHit hit, distance, reachBlockers,
                                 QueryTriggerInteraction.Ignore))
                return true;

            Transform t = hit.collider.transform;
            return t.IsChildOf(transform)
                || (_held != null && t.IsChildOf(_held.transform))
                || hit.collider.GetComponentInParent<NetworkObject>() == target.NetworkObject;
        }

        /// <summary>Hands full: you can still use things, but not pick up a second object.</summary>
        private bool IsUsable(Interactable interactable)
            => interactable != null && !(_held != null && interactable is Pickup);

        /// <summary>What E and Q do because of what you're doing (they match RequestPrimaryAction / RequestThrow).</summary>
        private void UpdateModeActions()
        {
            _modeActions.Clear();

            if (_state.IsSeated)
            {
                Context = ModeContext.Seated;
                _modeActions.Add(new ModeAction(PromptKey.Interact, "Get out"));
            }
            else if (_held != null)
            {
                Context = ModeContext.Holding;
                // E uses what you're looking at if there's something; only otherwise does it drop.
                if (_lookedAt == null) _modeActions.Add(new ModeAction(PromptKey.Interact, "Drop"));
                _modeActions.Add(new ModeAction(PromptKey.Throw, "Throw"));
            }
            else
            {
                Context = ModeContext.None;
            }
        }

        // ============================================================
        // CARRY TARGET (owner)
        // ============================================================

        private Vector3 ComputeCarryTarget()
        {
            Transform cam = cameraController.Camera.transform;
            float dist = carryDistance;

            if (clampToObstacles)
            {
                var hits = Physics.RaycastAll(cam.position, cam.forward, carryDistance, carryObstacleMask, QueryTriggerInteraction.Ignore);
                foreach (var h in hits)
                {
                    if (_held != null && h.collider.transform.IsChildOf(_held.transform)) continue; // the held object
                    if (h.collider.transform.IsChildOf(transform)) continue;                       // ourselves
                    dist = Mathf.Min(dist, Mathf.Max(0.25f, h.distance - obstaclePadding));
                }
            }

            return cam.position + cam.forward * dist;
        }

        // ============================================================
        // HELD OBJECT (all machines)
        // ============================================================

        private void OnHeldObjectChanged(NetworkObjectReference prev, NetworkObjectReference curr)
        {
            _held = curr.TryGet(out NetworkObject obj) && obj != null ? obj.GetComponent<Pickup>() : null;

            if (!ignoreHeldCollision) return;

            if (_ignoringCollisionWith != null)
                SetCollisionWithHeld(_ignoringCollisionWith, ignore: false);

            _ignoringCollisionWith = _held;

            if (_held != null)
                SetCollisionWithHeld(_held, ignore: true);
        }

        private void SetCollisionWithHeld(Pickup held, bool ignore)
        {
            var mine = GetComponentsInChildren<Collider>(true);
            var theirs = held.GetComponentsInChildren<Collider>(true);

            foreach (var a in mine)
            {
                if (a == null || a.isTrigger) continue;
                foreach (var b in theirs)
                    if (b != null && !b.isTrigger)
                        Physics.IgnoreCollision(a, b, ignore);
            }
        }

        // ============================================================
        // RPCs (server)
        // ============================================================

        [Rpc(SendTo.Server)]
        private void PrimaryActionServerRpc(NetworkBehaviourReference targetRef)
        {
            if (targetRef.TryGet(out Interactable target) && IsUsable(target) && ServerCanReach(target.NetworkObject))
            {
                target.ServerInteract(this, OwnerClientId);
                return;
            }

            ServerDrop(); // nothing usable in view: E lets go
        }

        [Rpc(SendTo.Server)]
        private void ThrowServerRpc()
        {
            if (!TryGetHeldServer(out Pickup held)) return;

            held.ServerThrow(OwnerClientId, _state.AimDirection.normalized * throwImpulse);
            _state.ClearHeldObjectServer();
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable)]
        private void UpdateCarryTargetServerRpc(Vector3 target)
        {
            if (TryGetHeldServer(out Pickup held))
                held.ServerUpdateTarget(OwnerClientId, target, _state.AimYaw.Value);
        }

        // ============================================================
        // SERVER API
        // ============================================================

        /// <summary>Called by Pickup when this player uses it.</summary>
        public void ServerPickUp(Pickup pickup)
        {
            if (!IsServer || pickup == null) return;
            if (_state.HeldObject.Value.TryGet(out _)) return; // hands full

            Vector3 target = ServerEyePosition() + _state.AimDirection.normalized * carryDistance;

            if (pickup.ServerTryHold(OwnerClientId, target, _state.AimYaw.Value))
                _state.SetHeldObjectServer(pickup.NetworkObject);
        }

        /// <summary>Let go of whatever this player holds (e.g. when getting into a seat).</summary>
        public void ServerDrop()
        {
            if (!IsServer) return;

            if (TryGetHeldServer(out Pickup held))
                held.ServerRelease();

            _state.ClearHeldObjectServer();
        }

        /// <summary>The held Pickup, if we still hold it. Clears stale state otherwise.</summary>
        private bool TryGetHeldServer(out Pickup held)
        {
            held = null;
            if (!_state.HeldObject.Value.TryGet(out NetworkObject obj) || obj == null) return false;

            held = obj.GetComponent<Pickup>();
            if (held != null && held.HolderClientId.Value == OwnerClientId) return true;

            _state.ClearHeldObjectServer(); // the object was released some other way
            held = null;
            return false;
        }

        private bool ServerCanReach(NetworkObject target)
        {
            if (target == null) return false;

            Vector3 eyePos = ServerEyePosition();

            // Closest point on any of the target's colliders (vehicles keep theirs on children).
            Vector3 point = target.transform.position;
            float bestSqr = float.MaxValue;
            foreach (var col in target.GetComponentsInChildren<Collider>())
            {
                if (col.isTrigger || !col.enabled) continue;
                Vector3 p = col.ClosestPoint(eyePos);
                float d = (p - eyePos).sqrMagnitude;
                if (d < bestSqr) { bestSqr = d; point = p; }
            }

            Vector3 toTarget = point - eyePos;
            float dist = toTarget.magnitude;
            if (dist > maxReachDistance) return false;
            if (dist < 0.001f) return true;

            // Line of sight: the first thing hit (ignoring us and what we hold) must belong to the target.
            var hits = Physics.RaycastAll(eyePos, toTarget / dist, dist + 0.05f, reachBlockers, QueryTriggerInteraction.Ignore);
            System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));

            foreach (var hit in hits)
            {
                Transform t = hit.collider.transform;
                if (t.IsChildOf(transform)) continue;
                if (_held != null && t.IsChildOf(_held.transform)) continue;
                return hit.collider.GetComponentInParent<NetworkObject>() == target;
            }
            return true;   // nothing in the way (the target itself may not be on a blocking layer)
        }

        private Vector3 ServerEyePosition() => eye.Position;
    }
}
