using System.Collections.Generic;
using UnityEngine;
using Hotshot.World;

namespace Hotshot.Vehicles
{
    /// <summary>
    /// Present only, every machine: each wheel leaves marks and throws spray, styled by the ground under it
    /// (GroundSurface's Tire Marks, or the TireMarkSystem's default on bare ground). See TireMarkStyle for when
    /// marks appear.
    ///
    /// How hard a wheel marks the ground is worked out locally from how it moves, so clients see marks without any
    /// networking: sideways slide from the wheel's own movement, and spin from the synced skid on driven wheels
    /// (clients can't see wheel spin directly).
    ///
    /// Needs a TireMarkSystem in the scene. Put this on the vehicle with the other modules.
    /// </summary>
    public sealed class VehicleTireMarks : VehicleModule
    {
        [Tooltip("Spray starts this far (m) above the contact point, along the ground's normal.")]
        [SerializeField] private float sprayHeight = 0.1f;

        [Tooltip("How steeply spray is thrown up (0 = flat behind the wheel, 1 = 45°).")]
        [SerializeField, Range(0f, 2f)] private float sprayLift = 0.6f;

        public override int Order => VehicleModuleOrder.TireMarks;

        private sealed class WheelState
        {
            public TireMarkSystem.Trail Trail;
            public Vector3 LastPosition;
            public bool HasLast;
            public TireMarkStyle SprayStyle;
            public ParticleSystem Spray;
            public readonly Dictionary<TireMarkStyle, ParticleSystem> Sprays = new();
        }

        private readonly List<WheelState> _wheels = new();
        private bool _warnedNoSystem;
        private readonly HashSet<ParticleSystem> _warnedSpace = new();

        public override void Present(in VehicleNetState state, float dt)
        {
            TireMarkSystem system = TireMarkSystem.Instance;
            if (system == null)
            {
                if (!_warnedNoSystem)
                {
                    _warnedNoSystem = true;
                    Debug.LogError($"[VehicleTireMarks] '{Vehicle.name}': no TireMarkSystem in the scene, so no tyre marks or spray.", this);
                }
                return;
            }
            if (dt <= 0f) return;

            var wheels = Vehicle.Wheels;
            while (_wheels.Count < wheels.Count) _wheels.Add(new WheelState());

            for (int i = 0; i < wheels.Count; i++)
                PresentWheel(system, wheels[i], _wheels[i], state, dt);
        }

        private void PresentWheel(TireMarkSystem system, VehicleWheel wheel, WheelState ws, in VehicleNetState state, float dt)
        {
            // Movement of the wheel mount this frame (works on clients, whose copy has no physics velocity).
            Vector3 position = wheel.transform.position;
            Vector3 velocity = ws.HasLast ? (position - ws.LastPosition) / dt : Vector3.zero;
            ws.LastPosition = position;
            ws.HasLast = true;

            if (!wheel.IsGrounded)
            {
                system.Break(ref ws.Trail);
                SetSpray(ws, null, 0f, default, default);
                return;
            }

            TireMarkStyle style = wheel.Surface != null && wheel.Surface.TireMarks != null
                ? wheel.Surface.TireMarks
                : system.DefaultStyle;
            if (style == null)
            {
                system.Break(ref ws.Trail);
                SetSpray(ws, null, 0f, default, default);
                return;
            }

            Vector3 normal = wheel.ContactNormal;
            Vector3 flat = Vector3.ProjectOnPlane(velocity, normal);
            float speed = flat.magnitude;
            Vector3 heading = Vector3.ProjectOnPlane(wheel.transform.forward, normal).normalized;
            Vector3 side = Vector3.Cross(normal, heading);

            // How hard it's marking: sliding sideways, or spinning (driven wheels, from the server's skid).
            float slide = Mathf.InverseLerp(style.slideRange.x, style.slideRange.y, Mathf.Abs(Vector3.Dot(flat, side)));
            float spin = wheel.IsDriven ? state.Skid : 0f;
            float slip = Mathf.Max(slide, spin);
            float rolling = speed > 0.3f ? style.rollingAlpha : 0f;
            float alpha = Mathf.Max(rolling, slip * style.skidAlpha);

            // Sideways = how far the travel direction is off the wheel's heading, 0..1.
            float sideways = speed > 0.5f ? Mathf.Abs(Vector3.Dot(flat / speed, side)) : 0f;

            if (alpha > 0.01f && (speed > 0.2f || spin > 0.1f))
                system.AddPoint(style, ref ws.Trail, wheel.ContactPoint, normal, heading,
                                1f + sideways * style.sidewaysSmear, alpha);
            else
                system.Break(ref ws.Trail);

            // Spray: rolling speed plus slip, thrown back from the direction of travel (or the wheel's heading if spinning in place).
            float rate = (speed >= style.sprayMinSpeed ? speed * style.sprayPerSpeed : 0f) + slip * style.sprayAtFullSlip;
            Vector3 back = speed > 0.5f ? -flat / speed : -heading * Mathf.Sign(state.Throttle == 0f ? 1f : state.Throttle);
            Vector3 throwDir = (back + normal * sprayLift).normalized;
            SetSpray(ws, style, rate, wheel.ContactPoint + normal * sprayHeight, throwDir);
        }

        /// <summary>Run the spray for this style (stopping any other), or stop all spray if style is null.</summary>
        private void SetSpray(WheelState ws, TireMarkStyle style, float rate, Vector3 position, Vector3 direction)
        {
            ParticleSystem wanted = null;
            if (style != null && style.spray != null)
            {
                if (!ws.Sprays.TryGetValue(style, out wanted) || wanted == null)
                {
                    wanted = Instantiate(style.spray, Vehicle.transform);
                    wanted.name = $"{style.spray.name} ({name})";
                    var main = wanted.main;
                    if (main.simulationSpace != ParticleSystemSimulationSpace.World && _warnedSpace.Add(style.spray))
                        Debug.LogWarning($"[VehicleTireMarks] Spray '{style.spray.name}' isn't in World simulation space, so " +
                                         "its particles will move with the truck instead of flying off.", style.spray);
                    var emission = wanted.emission;
                    emission.rateOverTime = 0f;
                    wanted.Play();
                    ws.Sprays[style] = wanted;
                }
            }

            // Stop the one that's no longer in use (its particles finish their flight).
            if (ws.Spray != null && ws.Spray != wanted)
            {
                var old = ws.Spray.emission;
                old.rateOverTime = 0f;
            }
            ws.Spray = wanted;
            ws.SprayStyle = style;
            if (wanted == null) return;

            wanted.transform.SetPositionAndRotation(position, Quaternion.LookRotation(direction, Vehicle.transform.up));
            var em = wanted.emission;
            em.rateOverTime = rate;
        }

        private void OnDestroy()
        {
            // The trails' segments belong to the mark system and stay on the ground; only the sprays go.
            foreach (var ws in _wheels)
                foreach (var spray in ws.Sprays.Values)
                    if (spray != null) Destroy(spray.gameObject);
        }
    }
}
