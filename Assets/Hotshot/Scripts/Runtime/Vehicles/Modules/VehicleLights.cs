using UnityEngine;
using Hotshot.Core;

namespace Hotshot.Vehicles
{
    /// <summary>
    /// Brake lights, headlights and tail lights.
    ///
    /// SERVER (Simulate) decides what's on and writes it into VehicleNetState; EVERY MACHINE (Present)
    /// fades the Lights to match. So everyone sees the same lights, and nothing here touches physics.
    ///
    /// Brake lights are on while the driver is slowing down on purpose:
    ///   - the brake (Space) is held
    ///   - reversing (S), which includes pressing S while still rolling forward
    ///   - pressing W while rolling backward
    ///   - drifting and losing speed faster than Drift Brake Decel. There's no brake key for this: a driver
    ///     dabbing the brake mid-drift is faked from how quickly the car is actually slowing down.
    ///   - drift button (VehicleDrift): a flash as the drift starts (a trail-brake dab to throw the weight
    ///     forward), and short flickers when the driver swings the steering hard against the drift (a
    ///     left-foot dab to adjust the angle). Faked too: it reads instantly to anyone watching.
    /// Nobody driving = off (a parked vehicle holds its brake, but there's no foot on the pedal).
    ///
    /// Headlights: on/off, toggled by the driver (VehicleSeating.ServerToggleHeadlights). Tail lights follow them.
    /// </summary>
    public sealed class VehicleLights : VehicleModule
    {
        [Header("Lights")]
        [SerializeField] private Light[] brakeLights = new Light[0];
        [SerializeField] private Light[] headlights = new Light[0];
        [Tooltip("Dim rear lights that are on whenever the headlights are. Can be empty.")]
        [SerializeField] private Light[] tailLights = new Light[0];
        [Tooltip("Time for a light to fade fully on or off. 0 = instant. A short fade looks like a bulb and hides flicker.")]
        [Unit("s")][SerializeField, Min(0f)] private float fadeTime = 0.08f;

        [Header("Headlights")]
        [SerializeField] private bool headlightsOnAtStart = true;

        [Header("Drift braking")]
        [Tooltip("While drifting, the brake lights come on when the vehicle loses speed faster than this. " +
                 "Lower = they show on gentler slides. Watch it on the F3 overlay's speed to tune.")]
        [Unit("m/s²")][SerializeField, Min(0f)] private float driftBrakeDecel = 3f;
        [Tooltip("Once a drift turns them on, they stay on at least this long, so they don't flicker.")]
        [Unit("s")][SerializeField, Min(0f)] private float driftBrakeHold = 0.3f;

        [Header("Drift button (VehicleDrift)")]
        [Tooltip("Brake light flash (seconds) when a drift starts. 0 = none.")]
        [Unit("s")][SerializeField, Min(0f)] private float driftEntryFlash = 0.3f;
        [Tooltip("Steering swung against the drift at least this fast (full lock = 1, per second) flickers the brake lights. " +
                 "Lower = flickers on gentler corrections.")]
        [Unit("1/s")][SerializeField, Min(0.1f)] private float counterSteerRate = 4f;
        [Tooltip("Length (seconds) of each counter-steer flicker.")]
        [Unit("s")][SerializeField, Min(0f)] private float counterSteerFlicker = 0.12f;
        [Tooltip("Minimum gap (seconds) between counter-steer flickers, so a sawing wheel blinks instead of staying lit.")]
        [Unit("s")][SerializeField, Min(0f)] private float counterSteerGap = 0.25f;

        [Header("Emissive Materials")]
        [SerializeField] private Material[] emissives = new Material[0];

        /// <summary>Pressing W counts as braking only when rolling backward faster than this (m/s).</summary>
        private const float RollingBackSpeed = 0.5f;
        /// <summary>Time constant (s) for smoothing speed loss: physics steps are noisy.</summary>
        private const float DecelSmoothing = 0.15f;
        /// <summary>Handbrake slide (0..1) above which we count as drifting.</summary>
        private const float DriftingSlide = 0.1f;

        // Every machine: each light's intensity as set in the prefab = its "full on".
        private float[] _brakeFull, _headFull, _tailFull;

        // Server
        private VehicleBrakes _brakes;
        private bool _headlightsOn;
        private float _lastSpeed;
        private float _speedLoss;        // smoothed, m/s²
        private float _driftHold;        // seconds left of drift brake lights
        private VehicleDrift _drift;     // optional
        private int _lastDriftDir;
        private float _lastSteer;
        private float _flickerGap;       // seconds until another counter-steer flicker is allowed

        public override int Order => VehicleModuleOrder.Lights;

        protected override void OnBind()
        {
            _brakes = Vehicle.GetModule<VehicleBrakes>();
            if (_brakes == null)
                Debug.LogError($"[VehicleLights] {Vehicle.name}: no VehicleBrakes, so drift braking can't show.", this);
            _drift = Vehicle.GetModule<VehicleDrift>();   // optional: no drift button, no drift flashes

            _brakeFull = FullIntensities(brakeLights, nameof(brakeLights));
            _headFull = FullIntensities(headlights, nameof(headlights));
            _tailFull = FullIntensities(tailLights, nameof(tailLights));

            _headlightsOn = headlightsOnAtStart;

            // Emissive materials: on when the lights are on, off when they're off. This is purely cosmetic.
            bool emissiveOn = _headlightsOn;
            for (int i = 0; i < emissives.Length; i++)
            {
                if (emissives[i] == null) continue;
                emissives[i].SetFloat("_EMISSION", emissiveOn ? 1f : 0f);
            }
        }

        // ============================================================
        // SERVER
        // ============================================================

        /// <summary>SERVER: brake-light dabs for the drift button: a flash on entry, flickers on hard counter-steer.</summary>
        private void DriftButtonFlashes(in VehicleControls controls, float dt)
        {
            _flickerGap = Mathf.Max(0f, _flickerGap - dt);
            if (_drift == null) return;

            int dir = _drift.Direction;
            if (dir != 0 && _lastDriftDir == 0)
                _driftHold = Mathf.Max(_driftHold, driftEntryFlash);

            if (dir != 0 && _lastDriftDir != 0 && dt > 0f)
            {
                // How fast the steering is moving against the drift (positive = countersteering).
                float against = -(controls.Steer - _lastSteer) * dir / dt;
                if (against > counterSteerRate && _flickerGap <= 0f)
                {
                    _driftHold = Mathf.Max(_driftHold, counterSteerFlicker);
                    _flickerGap = counterSteerFlicker + counterSteerGap;
                }
            }

            _lastDriftDir = dir;
            _lastSteer = controls.Steer;
        }

        /// <summary>SERVER: flip the headlights.</summary>
        public void ServerToggleHeadlights()
        {
            if (Vehicle.IsServer) 
                _headlightsOn = !_headlightsOn;
        }

        public override void Simulate(in VehicleControls controls, ref VehicleNetState state, float dt)
        {
            // Speed loss every step (even when it isn't used), so the smoothing is always warm.
            float speed = Vehicle.Body.linearVelocity.magnitude;
            float loss = dt > 0f ? (_lastSpeed - speed) / dt : 0f;
            _lastSpeed = speed;
            _speedLoss = Mathf.Lerp(_speedLoss, loss, 1f - Mathf.Exp(-dt / DecelSmoothing));

            bool drifting = _brakes != null && _brakes.HandbrakeSlide > DriftingSlide;
            _driftHold = drifting && _speedLoss > driftBrakeDecel
                ? driftBrakeHold
                : Mathf.Max(0f, _driftHold - dt);

            DriftButtonFlashes(controls, dt);

            bool pedal = state.Brake > 0f                     // Space (VehicleBrakes ran before us)
                         || controls.Throttle < -0.01f         // reversing, or S against forward motion
                         || (controls.Throttle > 0.01f && Vehicle.ForwardSpeed < -RollingBackSpeed);

            state.BrakeLights = Vehicle.HasControlSource && (pedal || _driftHold > 0f);
            state.Headlights = _headlightsOn;

            // Emissive materials: on when the lights are on, off when they're off. This is purely cosmetic.
            bool emissiveOn = state.BrakeLights || state.Headlights;
            for (int i = 0; i < emissives.Length; i++)
            {
                if (emissives[i] == null) continue;
                emissives[i].SetFloat("_EmissiveOn", emissiveOn ? 1f : 0f);
            }
        }
        // ============================================================
        // EVERY MACHINE
        // ============================================================

        public override void Present(in VehicleNetState state, float dt)
        {
            float step = fadeTime > 0f ? dt / fadeTime : 1f;

            // Smashed lights stay dark whatever the switches say. Zones are synced, so every machine agrees.
            VehicleDamage damage = Vehicle.Damage;
            bool front = damage == null || damage.HeadlightsWork;
            bool rear = damage == null || damage.RearLightsWork;

            Fade(brakeLights, _brakeFull, state.BrakeLights && rear, step);
            Fade(headlights, _headFull, state.Headlights && front, step);
            Fade(tailLights, _tailFull, state.Headlights && rear, step);
        }

        /// <summary>Moves each light toward full or off; a light at zero is disabled (no cost, no shadows).</summary>
        private static void Fade(Light[] lights, float[] full, bool on, float step)
        {
            for (int i = 0; i < lights.Length; i++)
            {
                Light light = lights[i];
                if (light == null) continue;

                light.intensity = Mathf.MoveTowards(light.intensity, on ? full[i] : 0f, full[i] * step);
                light.enabled = light.intensity > 0f;
            }
        }

        private float[] FullIntensities(Light[] lights, string field)
        {
            var full = new float[lights.Length];
            for (int i = 0; i < lights.Length; i++)
            {
                if (lights[i] == null)
                    Debug.LogError($"[VehicleLights] {Vehicle.name}: {field} element {i} is empty.", this);
                else
                    full[i] = lights[i].intensity;
            }
            return full;
        }
    }
}
