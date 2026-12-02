using Unity.Netcode;
using UnityEngine;
using Deadfreight.Core;
using Deadfreight.Vehicles;

namespace Deadfreight.Player
{
    /// <summary>
    /// Synced player values that other machines need.
    /// - Movement and aim: written by the OWNER (PlayerMovement), read by everyone.
    /// - Held object and vehicle seat: written by the SERVER, read by everyone.
    /// Remote clients read these to drive animation, head aim and the weapon pose.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerSyncedState : NetBehaviour, ISeatOccupant
    {
        private const NetworkVariableReadPermission Everyone = NetworkVariableReadPermission.Everyone;
        private const NetworkVariableWritePermission Owner = NetworkVariableWritePermission.Owner;
        private const NetworkVariableWritePermission Server = NetworkVariableWritePermission.Server;

        // ---- Movement (owner writes) ----
        public readonly NetworkVariable<Vector2> MoveInput = new(Vector2.zero, Everyone, Owner);
        public readonly NetworkVariable<float> Speed = new(0f, Everyone, Owner);
        public readonly NetworkVariable<bool> IsGrounded = new(true, Everyone, Owner);
        public readonly NetworkVariable<bool> IsJumping = new(false, Everyone, Owner);
        public readonly NetworkVariable<bool> IsCrouching = new(false, Everyone, Owner);
        public readonly NetworkVariable<bool> IsSprinting = new(false, Everyone, Owner);

        // ---- Aim (owner writes). Yaw also drives the remote body rotation. ----
        public readonly NetworkVariable<float> AimYaw = new(0f, Everyone, Owner);
        public readonly NetworkVariable<float> AimPitch = new(0f, Everyone, Owner);

        // ---- Held object (server writes; see PlayerInteraction) ----
        public readonly NetworkVariable<NetworkObjectReference> HeldObject = new(default, Everyone, Server);

        // ---- Vehicle seat (server writes; see VehicleSeating) ----
        public readonly NetworkVariable<NetworkObjectReference> SeatVehicle = new(default, Everyone, Server);
        public readonly NetworkVariable<int> SeatIndex = new(-1, Everyone, Server);

        // ---- Helpers ----
        public Vector3 AimDirection => Quaternion.Euler(AimPitch.Value, AimYaw.Value, 0f) * Vector3.forward;
        public Quaternion BodyRotation => Quaternion.Euler(0f, AimYaw.Value, 0f);
        public bool IsSeated => SeatIndex.Value >= 0;

        // ---- ISeatOccupant (Vehicles writes and reads the seat through this) ----
        public int CurrentSeatIndex => SeatIndex.Value;

        public bool TryGetVehicle(out NetworkObject vehicle)
        {
            vehicle = null;
            return IsSeated && SeatVehicle.Value.TryGet(out vehicle);
        }

        // ---- Lifecycle ----

        public override void OnNetworkSpawn()
        {
            if (IsOwner) LocalPlayer.Register(NetworkObject);
        }

        public override void OnNetworkDespawn()
        {
            if (IsOwner) LocalPlayer.Unregister(NetworkObject);
        }

        // ---- Server-only API ----
        public void ServerSetHeldObject(NetworkObject heldObj)
        {
            if (!RequireServer()) return;
            HeldObject.Value = heldObj != null ? new NetworkObjectReference(heldObj) : default;
        }

        public void ServerClearHeldObject()
        {
            if (!RequireServer()) return;
            HeldObject.Value = default;
        }

        public void ServerSetSeat(NetworkObject vehicle, int seatIndex)
        {
            if (!RequireServer()) return;
            SeatVehicle.Value = new NetworkObjectReference(vehicle);
            SeatIndex.Value = seatIndex;
        }

        public void ServerClearSeat()
        {
            if (!RequireServer()) return;
            SeatIndex.Value = -1;
            SeatVehicle.Value = default;
        }
    }
}
