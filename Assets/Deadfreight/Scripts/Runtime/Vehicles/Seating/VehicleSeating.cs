using Unity.Netcode;
using UnityEngine;
using Deadfreight.Interaction;

namespace Deadfreight.Vehicles
{
    /// <summary>
    /// SERVER-AUTHORITATIVE seat manager for a vehicle. Goes on the vehicle root (same NetworkObject).
    /// Pressing E while looking at the vehicle puts you in the nearest free seat.
    ///
    /// The server decides who sits where and writes it to the occupant (ISeatOccupant, the Player's
    /// PlayerState); every machine then places seated players locally (the Player's PlayerSeating).
    ///
    /// While a driver is seated, this is the vehicle's control source: it hands the
    /// vehicle the driver's latest input. No driver = the vehicle parks.
    /// </summary>
    public sealed class VehicleSeating : Interactable, IVehicleControlSource
    {
        [SerializeField] private VehicleSeat[] seats;

        /// <summary>Client id in each seat (ulong.MaxValue = empty). Index matches the seats array.</summary>
        public NetworkList<ulong> Occupants { get; private set; }

        private const ulong Empty = ulong.MaxValue;
        private Vehicle _vehicle;
        private VehicleControls _driverControls;

        public int SeatCount => seats.Length;

        protected override string DefaultVerb => "Board";
        public VehicleSeat GetSeat(int index) => index >= 0 && index < seats.Length ? seats[index] : null;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            Occupants = new NetworkList<ulong>();
            _vehicle = GetComponent<Vehicle>();
        }

        public override void OnNetworkSpawn()
        {
            if (!IsServer) return;

            Occupants.Clear();
            for (int i = 0; i < seats.Length; i++)
                Occupants.Add(Empty);

            NetworkManager.OnClientDisconnectCallback += OnClientDisconnected;
        }

        public override void OnNetworkDespawn()
        {
            if (IsServer && NetworkManager != null)
                NetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        }

        // ============================================================
        // INTERACTION (E on the vehicle)
        // ============================================================

        public override bool CanInteractLocal(IInteractor interactor)
        {
            var occupant = interactor.NetworkObject.GetComponent<ISeatOccupant>();
            return occupant != null && !occupant.IsSeated && NearestFreeSeat(interactor.Position) >= 0;
        }

        protected override void OnServerInteract(IInteractor interactor, ulong clientId)
        {
            var occupant = interactor.NetworkObject.GetComponent<ISeatOccupant>();
            if (occupant == null || occupant.IsSeated) return;

            int seat = NearestFreeSeat(interactor.Position);
            if (seat < 0) return;

            interactor.ServerDrop(); // hands must be free to ride
            Occupants[seat] = clientId;
            occupant.SetSeatServer(NetworkObject, seat);

            if (seats[seat].Role == VehicleSeat.SeatRole.Driver)
                TakeControls();
        }

        // ============================================================
        // SERVER API
        // ============================================================

        public void ServerExit(ISeatOccupant occupant)
        {
            if (!IsServer || occupant == null) return;

            int seat = occupant.CurrentSeatIndex;
            if (seat >= 0 && seat < seats.Length && Occupants[seat] == occupant.OwnerClientId)
            {
                Occupants[seat] = Empty;
                if (seats[seat].Role == VehicleSeat.SeatRole.Driver)
                    ReleaseControls();
            }

            occupant.ClearSeatServer();
        }

        /// <summary>Driver input from the driver's machine (the Player's PlayerSeating). Ignored unless that client is in a driver seat.</summary>
        public void ServerDriverInput(ulong clientId, float throttle, float steer, bool brake, float handbrake)
        {
            if (!IsServer || !IsDriver(clientId)) return;
            _driverControls = new VehicleControls(throttle, steer, brake ? 1f : 0f, handbrake);
        }

        /// <summary>IVehicleControlSource: called by the vehicle every physics step.</summary>
        public VehicleControls GetControls() => _driverControls;

        // ============================================================
        // HELPERS
        // ============================================================

        private bool IsDriver(ulong clientId)
        {
            for (int i = 0; i < seats.Length; i++)
                if (Occupants[i] == clientId && seats[i].Role == VehicleSeat.SeatRole.Driver)
                    return true;
            return false;
        }

        private int NearestFreeSeat(Vector3 position)
        {
            int best = -1;
            float bestDist = float.MaxValue;

            for (int i = 0; i < seats.Length && i < Occupants.Count; i++)
            {
                if (Occupants[i] != Empty || seats[i] == null) continue;

                float d = (seats[i].transform.position - position).sqrMagnitude;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            return best;
        }

        private void TakeControls()
        {
            _driverControls = default; // a new driver starts with no input
            if (_vehicle != null) _vehicle.ServerSetControlSource(this);
        }

        private void ReleaseControls()
        {
            // No source: the vehicle parks (brake on).
            _driverControls = default;
            if (_vehicle != null) _vehicle.ServerClearControlSource(this);
        }

        private void OnClientDisconnected(ulong clientId)
        {
            for (int i = 0; i < Occupants.Count; i++)
            {
                if (Occupants[i] != clientId) continue;

                Occupants[i] = Empty;
                if (seats[i].Role == VehicleSeat.SeatRole.Driver)
                    ReleaseControls();
            }
        }
    }
}
