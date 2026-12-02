using System;
using Unity.Netcode;
using UnityEngine;
using Deadfreight.Core;
using Deadfreight.Vehicles;

namespace Deadfreight.Player
{
    /// <summary>
    /// The player values every machine needs, synced. The network values are private: everything else reads plain
    /// properties and events, and writes through the methods below, which say who may write.
    ///
    ///   Motion (OWNER writes, PlayerMovement, every frame): movement and aim, as one PlayerMotion.
    ///          Other machines animate the body, aim the head and pose the gun from it.
    ///   Held   (SERVER writes, PlayerInteraction): the object in the player's hands. HeldChanged on every machine.
    ///   Seat   (SERVER writes, VehicleSeating through ISeatOccupant): which vehicle seat, if any.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerSyncedState : NetBehaviour, ISeatOccupant
    {
        private const NetworkVariableReadPermission Everyone = NetworkVariableReadPermission.Everyone;

        private readonly NetworkVariable<PlayerMotion> _motion =
            new(PlayerMotion.Default, Everyone, NetworkVariableWritePermission.Owner);
        private readonly NetworkVariable<NetworkObjectReference> _held =
            new(default, Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<NetworkObjectReference> _seatVehicle =
            new(default, Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<int> _seatIndex =
            new(-1, Everyone, NetworkVariableWritePermission.Server);

        // ============================================================
        // MOTION (owner writes; every machine reads)
        // ============================================================

        
        /// <summary>
        /// The motion of the player, including movement input, speed, aim direction, and various states such as grounded, jumping, crouching, and sprinting.
        /// This is updated by the owner (the local player) and synchronized across the network to other clients.
        /// </summary>
        public PlayerMotion Motion => _motion.Value;
        
        /// <summary>
        /// The movement input of the player.
        /// </summary>
        public Vector2 MoveInput => _motion.Value.Move;

        public float Speed => _motion.Value.Speed;
        public bool IsGrounded => _motion.Value.Grounded;
        public bool IsJumping => _motion.Value.Jumping;
        public bool IsCrouching => _motion.Value.Crouching;
        public bool IsSprinting => _motion.Value.Sprinting;
        public float AimYaw => _motion.Value.AimYaw;
        public float AimPitch => _motion.Value.AimPitch;

        public Vector3 AimDirection => Quaternion.Euler(AimPitch, AimYaw, 0f) * Vector3.forward;
        public Quaternion BodyRotation => Quaternion.Euler(0f, AimYaw, 0f);

        /// <summary>
        /// Sets the owner’s synchronized motion state.
        /// </summary>
        /// <remarks>The update is applied only when called by the owning player.</remarks>
        /// <param name="motion">The motion state to synchronize.</param>
        public void OwnerSetMotion(in PlayerMotion motion)
        {
            if (!RequireOwner()) return;
            _motion.Value = motion;
        }

        // ============================================================
        // HELD OBJECT (server writes; every machine reads)
        // ============================================================

        /// <summary>Every machine: the held object changed (null = hands empty). Not raised for the value at spawn:
        /// read Held then.</summary>
        public event Action<NetworkObject> HeldChanged;

        /// <summary>The object in the player's hands, or null.</summary>
        public NetworkObject Held => _held.Value.TryGet(out NetworkObject obj) ? obj : null;

        public bool IsHolding => Held != null;

        public void ServerSetHeldObject(NetworkObject heldObj)
        {
            if (!RequireServer()) return;
            _held.Value = heldObj != null ? new NetworkObjectReference(heldObj) : default;
        }

        public void ServerClearHeldObject()
        {
            if (!RequireServer()) return;
            _held.Value = default;
        }

        // ============================================================
        // SEAT (server writes; every machine reads)
        // ============================================================

        public bool IsSeated => _seatIndex.Value >= 0;

        /// <summary>Which seat of the vehicle, or -1 when not seated.</summary>
        public int SeatIndex => _seatIndex.Value;

        /// <summary>The seats of the vehicle the player is in, or null (not seated, or not spawned here yet).</summary>
        public VehicleSeating SeatVehicle =>
            TryGetVehicle(out NetworkObject vehicle) ? vehicle.GetComponent<VehicleSeating>() : null;

        // ---- ISeatOccupant (Vehicles writes and reads the seat through this) ----
        public int CurrentSeatIndex => _seatIndex.Value;

        public bool TryGetVehicle(out NetworkObject vehicle)
        {
            vehicle = null;
            return IsSeated && _seatVehicle.Value.TryGet(out vehicle) && vehicle != null;
        }

        public void ServerSetSeat(NetworkObject vehicle, int seatIndex)
        {
            if (!RequireServer()) return;
            _seatVehicle.Value = new NetworkObjectReference(vehicle);
            _seatIndex.Value = seatIndex;
        }

        public void ServerClearSeat()
        {
            if (!RequireServer()) return;
            _seatIndex.Value = -1;
            _seatVehicle.Value = default;
        }

        // ============================================================
        // LIFECYCLE
        // ============================================================

        public override void OnNetworkSpawn()
        {
            _held.OnValueChanged += OnHeldValueChanged;
            if (!IsOwner) return;

            LocalPlayer.Register(NetworkObject);

            // Your input, aim and camera are switched on by PlayerOwnerOnly. Without it they stay off: say so.
            if (GetComponent<PlayerOwnerOnly>() == null && GetComponentInChildren<IOwnerOnly>(true) != null)
                Debug.LogError($"[PlayerSyncedState] {name}: has owner-only components (input, aim, camera...) but no " +
                               "PlayerOwnerOnly to switch them on. Add PlayerOwnerOnly to the Player root.", this);
        }

        public override void OnNetworkDespawn()
        {
            _held.OnValueChanged -= OnHeldValueChanged;
            if (IsOwner) LocalPlayer.Unregister(NetworkObject);
        }

        private void OnHeldValueChanged(NetworkObjectReference previous, NetworkObjectReference current) =>
            HeldChanged?.Invoke(current.TryGet(out NetworkObject obj) ? obj : null);
    }
}
