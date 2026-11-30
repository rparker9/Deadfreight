using System.Collections;
using Unity.Netcode;
using UnityEngine;
using Deadfreight.Audio;
using Deadfreight.Core;

namespace Deadfreight.Vehicles
{
    /// <summary>
    /// The vehicle's sounds. SERVER (Simulate) writes what clients can't know (how hard the gas is pressed, whether
    /// the engine is running) into VehicleNetState; EVERY MACHINE (Present) plays from that and from how the vehicle
    /// actually moves on this machine. Put it on a child at the engine: the loops play from there.
    ///
    /// Engine: two loops, idle and driving, crossfaded by speed. The driving loop's pitch follows a made-up RPM that
    /// climbs through each of Gears speed bands and drops at each "shift"; the gas pushes it up. Standing still, the
    /// gas revs the idle loop instead. While your player sits in this vehicle, the driving loop is the interior one.
    /// The engine only runs while someone drives: start and stop sounds, and the loops fade in and out.
    ///
    /// Doors: someone getting in or out plays the door opening, then closing, at that seat's VehicleDoor.
    /// </summary>
    public sealed class VehicleAudio : VehicleModule
    {
        [Header("Engine loops")]
        [SerializeField] private SoundDef idleLoop;
        [SerializeField] private SoundDef driveLoop;
        [Tooltip("Played instead of Drive Loop, in 2D, while your player is seated in this vehicle.")]
        [SerializeField] private SoundDef driveLoopInterior;

        [Header("Engine")]
        [SerializeField] private SoundDef engineStart;
        [SerializeField] private SoundDef engineStop;
        [Tooltip("Pretend gears: the made-up RPM climbs through each speed band, then drops at the shift.")]
        [SerializeField, Min(1)] private int gears = 4;
        [Tooltip("Driving loop pitch at the bottom (x) and top (y) of each gear.")]
        [SerializeField] private Vector2 drivePitch = new(0.8f, 1.3f);
        [Tooltip("Idle loop pitch with the gas held while standing still (1 = no gas).")]
        [SerializeField, Min(1f)] private float idleRevPitch = 1.4f;
        [Tooltip("Speed by which the idle loop has fully crossfaded into the driving loop.")]
        [Unit("m/s")][SerializeField, Min(0.1f)] private float driveFadeSpeed = 4f;
        [Tooltip("Time from the start sound beginning to the engine loops coming up (the cranking).")]
        [Unit("s")][SerializeField, Min(0f)] private float startDelay = 0.8f;

        [Header("Doors")]
        [SerializeField] private SoundDef doorOpen;
        [SerializeField] private SoundDef doorClose;
        [Tooltip("Time between a door opening and closing as someone gets in or out.")]
        [Unit("s")][SerializeField, Min(0f)] private float doorCloseDelay = 0.7f;

        private const float RevSmoothing = 0.12f;    // s: engine inertia, also softens the drop at each shift
        private const float SpeedSmoothing = 0.1f;   // s: movement on clients arrives in steps
        private const float EngineFade = 0.4f;       // s: loops fading in or out
        private const float ThrottleLoad = 0.15f;    // extra made-up RPM with the gas fully held
        private const float OffGasVolume = 0.7f;     // the driving loop's volume off the gas (1 on it)

        private VehicleEngine _engine;
        private VehicleSeating _seating;
        private AudioSource _idle, _drive, _driveInside;
        private float _idleVolume, _driveVolume, _insideVolume;   // each loop's full volume (its SoundDef's)
        private bool _ready;      // the loops are set up
        private bool _started;    // first Present done (state known)

        private bool _engineOn;
        private float _engineLevel;                       // 0..1, loops fading in or out
        private float _engineStartTime = float.NegativeInfinity;
        private float _rev;                               // made-up RPM, 0..1, smoothed
        private Vector3 _lastPosition;
        private float _speed;                             // m/s along the vehicle's forward, as it moves here

        private Transform[] _doorPoints;                  // per seat: its door, or the seat itself
        private int[] _seatState;                         // per seat: -1 unknown yet, 0 free, 1 taken

        public override int Order => VehicleModuleOrder.Audio;

        protected override void OnBind()
        {
            _engine = Vehicle.GetModule<VehicleEngine>();
            _seating = Vehicle.GetComponent<VehicleSeating>();
            if (_engine == null) Debug.LogError($"[VehicleAudio] {Vehicle.name}: no VehicleEngine, so no engine sound.", this);

            Require(idleLoop, "Idle Loop");
            Require(driveLoop, "Drive Loop");
            Require(driveLoopInterior, "Drive Loop Interior");
            Require(engineStart, "Engine Start");
            Require(engineStop, "Engine Stop");
            Require(doorOpen, "Door Open");
            Require(doorClose, "Door Close");

            if (_engine == null || idleLoop == null || driveLoop == null || driveLoopInterior == null) return;
            _idle = MakeLoop(idleLoop, spatial: true, out _idleVolume);
            _drive = MakeLoop(driveLoop, spatial: true, out _driveVolume);
            _driveInside = MakeLoop(driveLoopInterior, spatial: false, out _insideVolume);
            _ready = _idle != null && _drive != null && _driveInside != null;
        }

        private void Require(SoundDef sound, string field)
        {
            if (sound == null) Debug.LogError($"[VehicleAudio] {Vehicle.name}: no {field}.", this);
        }

        /// <summary>A looping source on this object, silent until Present turns it up.</summary>
        private AudioSource MakeLoop(SoundDef sound, bool spatial, out float fullVolume)
        {
            var source = gameObject.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.dopplerLevel = 0f;
            fullVolume = 0f;
            if (!sound.SetUpLoop(source, spatial)) return null;   // SoundDef logged why

            fullVolume = source.volume;
            source.volume = 0f;
            return source;
        }

        // ============================================================
        // SERVER
        // ============================================================

        public override void Simulate(in VehicleControls controls, ref VehicleNetState state, float dt)
        {
            state.EngineOn = Vehicle.HasControlSource;
            state.Throttle = state.EngineOn ? Mathf.Abs(controls.Throttle) : 0f;
        }

        // ============================================================
        // EVERY MACHINE
        // ============================================================

        public override void Present(in VehicleNetState state, float dt)
        {
            if (!_started) Begin(state);

            UpdateSpeed(dt);
            UpdateDoors();
            if (_ready) UpdateEngine(state, dt);
        }

        /// <summary>The first frame: take things as they are, so a late joiner hears no start or door sounds.</summary>
        private void Begin(in VehicleNetState state)
        {
            _started = true;
            _lastPosition = Vehicle.transform.position;
            _engineOn = state.EngineOn;
            _engineLevel = _engineOn ? 1f : 0f;

            if (_ready)
            {
                _idle.Play();
                _drive.Play();
                _driveInside.Play();
            }

            int seats = _seating != null ? _seating.SeatCount : 0;
            _seatState = new int[seats];
            _doorPoints = new Transform[seats];
            for (int i = 0; i < seats; i++)
            {
                _seatState[i] = -1;
                VehicleSeat seat = _seating.GetSeat(i);
                _doorPoints[i] = seat != null ? seat.transform : Vehicle.transform;
            }
            foreach (VehicleDoor door in Vehicle.GetComponentsInChildren<VehicleDoor>())
                if (door.SeatIndex >= 0 && door.SeatIndex < seats) _doorPoints[door.SeatIndex] = door.transform;
        }

        /// <summary>Speed from how the vehicle moves on this machine (clients' rigidbodies are kinematic).</summary>
        private void UpdateSpeed(float dt)
        {
            Vector3 position = Vehicle.transform.position;
            float raw = dt > 0f ? Vector3.Dot(position - _lastPosition, Vehicle.transform.forward) / dt : 0f;
            _lastPosition = position;
            _speed = Mathf.Lerp(_speed, raw, 1f - Mathf.Exp(-dt / SpeedSmoothing));
        }

        private void UpdateEngine(in VehicleNetState state, float dt)
        {
            // Start and stop.
            if (state.EngineOn != _engineOn)
            {
                _engineOn = state.EngineOn;
                PlayHere(_engineOn ? engineStart : engineStop);
                if (_engineOn) _engineStartTime = Time.time;
            }
            bool running = _engineOn && Time.time >= _engineStartTime + startDelay;
            _engineLevel = Mathf.MoveTowards(_engineLevel, running ? 1f : 0f, dt / EngineFade);

            // Made-up RPM: climbs through each gear's share of top speed, drops at the shift, plus the gas.
            float speed = Mathf.Abs(_speed);
            float bands = Mathf.Clamp01(speed / Mathf.Max(_engine.TopSpeed, 0.1f)) * gears;
            int gear = Mathf.Min(Mathf.FloorToInt(bands), gears - 1);
            float revTarget = Mathf.Clamp01(bands - gear) + state.Throttle * ThrottleLoad;
            _rev = Mathf.Lerp(_rev, revTarget, 1f - Mathf.Exp(-dt / RevSmoothing));

            // Idle when still, driving when moving.
            float driving = Mathf.SmoothStep(0f, 1f, speed / driveFadeSpeed);
            float onGas = Mathf.Lerp(OffGasVolume, 1f, state.Throttle);

            _idle.volume = _idleVolume * _engineLevel * (1f - driving);
            _idle.pitch = Mathf.Lerp(1f, idleRevPitch, state.Throttle * (1f - driving));

            bool inside = LocalPlayerInside();
            float pitch = Mathf.Lerp(drivePitch.x, drivePitch.y, _rev);
            _drive.volume = inside ? 0f : _driveVolume * _engineLevel * driving * onGas;
            _driveInside.volume = inside ? _insideVolume * _engineLevel * driving * onGas : 0f;
            _drive.pitch = pitch;
            _driveInside.pitch = pitch;
        }

        /// <summary>Someone got in or out of a seat: that door opens, then closes.</summary>
        private void UpdateDoors()
        {
            if (_seating == null) return;

            for (int i = 0; i < _seatState.Length; i++)
            {
                if (i >= _seating.Occupants.Count) continue;   // not synced yet
                int now = _seating.IsFree(i) ? 0 : 1;
                int before = _seatState[i];
                _seatState[i] = now;
                if (before >= 0 && before != now) StartCoroutine(DoorSound(_doorPoints[i]));
            }
        }

        private IEnumerator DoorSound(Transform door)
        {
            if (doorOpen != null) AudioService.PlayAt(doorOpen, door.position);
            yield return new WaitForSeconds(doorCloseDelay);
            if (doorClose != null && door != null) AudioService.PlayAt(doorClose, door.position);
        }

        /// <summary>This machine's player is in one of this vehicle's seats.</summary>
        private bool LocalPlayerInside()
        {
            if (_seating == null || NetworkManager.Singleton == null) return false;

            ulong me = NetworkManager.Singleton.LocalClientId;
            for (int i = 0; i < _seating.Occupants.Count; i++)
                if (_seating.Occupants[i] == me) return true;
            return false;
        }

        private void PlayHere(SoundDef sound)
        {
            if (sound != null) AudioService.PlayAt(sound, transform.position);
        }
    }
}
