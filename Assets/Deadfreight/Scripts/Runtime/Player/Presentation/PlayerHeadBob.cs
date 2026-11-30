using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Player
{
    /// <summary>
    /// OWNER-ONLY, PRESENTATION ONLY: moves the first-person camera with your body. Footstep bob, a lean when
    /// strafing, a dip when you land (deeper the faster you fell), and slow breathing while still.
    /// Settings in HeadBobSettings.
    ///
    /// The bob's timing comes from your (hidden) body's walk cycle (PlayerAnimator.StrideCycle): the head dips
    /// as each foot touches down, in step with your footstep sounds and the animation other players see.
    ///
    /// It only hands an offset to PlayerCameraController (SetViewOffset), which applies it in first person.
    /// The EyePoint never moves, so shots, reach and what other players see are unaffected.
    /// The first-person arms are drawn by their own camera at the origin, which copies only rotation:
    /// they tilt with the view but don't bob with it (their clips have their own bob).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerState), typeof(PlayerMotor), typeof(PlayerCameraController))]
    [RequireComponent(typeof(PlayerAnimator))]
    public sealed class PlayerHeadBob : NetworkBehaviour
    {
        [SerializeField] private HeadBobSettings settings;

        private PlayerState _state;
        private PlayerMotor _motor;
        private PlayerCameraController _camera;
        private MovementSettings _movement;
        private PlayerAnimator _body;

        private float _phase;          // the body's stride cycle, 0..2pi (feet down at 0 and pi)
        private float _weight;         // 0..1, fades the bob in and out
        private Vector3 _bob;          // eased footstep offset
        private float _bobRoll;
        private float _strafeRoll;

        private float _landStart = -1f;   // Time.time the current dip started, or -1
        private float _landDip;           // depth of the current dip (m)

        private float _noiseSeed;

        private void Awake()
        {
            _state = GetComponent<PlayerState>();
            _motor = GetComponent<PlayerMotor>();
            _camera = GetComponent<PlayerCameraController>();
            _body = GetComponent<PlayerAnimator>();
        }

        public override void OnNetworkSpawn()
        {
            enabled = false;
            if (!IsOwner) return;

            _movement = _motor.Settings;
            if (settings == null) Debug.LogError("[PlayerHeadBob] No HeadBobSettings assigned. No head bob.", this);
            if (_movement == null) Debug.LogError("[PlayerHeadBob] PlayerMotor has no MovementSettings. No head bob.", this);
            if (settings == null || _movement == null) return;

            _noiseSeed = Random.Range(0f, 100f);
            _motor.Landed += OnLanded;
            enabled = true;
        }

        public override void OnNetworkDespawn()
        {
            if (!enabled) return;
            _motor.Landed -= OnLanded;
            _camera.SetViewOffset(Vector3.zero, Vector3.zero);
        }

        /// <summary>Runs in Update, so the camera (placed in LateUpdate) uses this frame's offset.</summary>
        private void Update()
        {
            float dt = Time.deltaTime;
            bool onFoot = !_state.IsSeated;
            bool grounded = _state.IsGrounded.Value;
            Vector2 input = onFoot ? _state.MoveInput.Value : Vector2.zero;
            float gait = onFoot ? _movement.Gait(_state.Speed.Value) : 0f;

            // ---- Footsteps ----
            HeadBobSettings.Gait step = _state.IsCrouching.Value ? settings.crouch : settings.ForGait(gait);

            // Below walk speed the bob shrinks toward nothing; in the air or seated it fades out.
            float targetWeight = onFoot && grounded ? Mathf.Clamp01(gait) : 0f;
            _weight = Mathf.MoveTowards(_weight, targetWeight, settings.fadeSpeed * dt);

            // Dips (cos = ±1) land on the body's foot contacts (cycle 0 and 0.5). Not stepping: hold the phase
            // while the bob fades out.
            if (_body.IsStepping)
                _phase = _body.StrideCycle * 2f * Mathf.PI;

            float scale = _weight * DirectionScale(input);
            float side = Mathf.Sin(_phase);
            Vector3 bobTarget = new Vector3(side * step.horizontal, -Mathf.Abs(Mathf.Cos(_phase)) * step.vertical, 0f) * scale;
            float rollTarget = side * step.roll * scale;

            float ease = 1f - Mathf.Exp(-settings.smoothing * dt);
            _bob = Vector3.Lerp(_bob, bobTarget, ease);
            _bobRoll = Mathf.Lerp(_bobRoll, rollTarget, ease);

            // ---- Strafe lean ----
            _strafeRoll = Mathf.Lerp(_strafeRoll, -input.x * settings.strafeRoll,
                                     1f - Mathf.Exp(-settings.strafeRollSmoothing * dt));

            // ---- Landing dip (already smooth from its curve, so not eased again) ----
            float dip = 0f;
            if (_landStart >= 0f)
            {
                float t = (Time.time - _landStart) / settings.landingDuration;
                if (t >= 1f) _landStart = -1f;
                else dip = settings.landingCurve.Evaluate(t) * _landDip;
            }
            float nod = settings.maxDip > 0f ? dip / settings.maxDip * settings.pitchAtMaxDip : 0f;

            // ---- Breathing (only while still) ----
            float still = 1f - _weight;
            float n = Time.time * settings.breathingSpeed + _noiseSeed;
            Vector3 breathe = new Vector3(Noise(n, 0f), Noise(n, 1f), 0f) * (settings.breathingAmount * still);
            Vector2 breatheTilt = new Vector2(Noise(n, 2f), Noise(n, 3f)) * (settings.breathingRotation * still);

            _camera.SetViewOffset(
                _bob + breathe + Vector3.down * dip,
                new Vector3(nod + breatheTilt.x, breatheTilt.y, _bobRoll + _strafeRoll));
        }

        /// <summary>Smaller bob when strafing or backpedalling.</summary>
        private float DirectionScale(Vector2 input)
        {
            if (input.sqrMagnitude < 0.0001f) return 1f;
            if (input.y < -0.1f) return settings.backwardScale;
            if (Mathf.Abs(input.x) > Mathf.Abs(input.y)) return settings.strafeScale;
            return 1f;
        }

        /// <summary>Perlin noise in -1..1.</summary>
        private static float Noise(float x, float row) => Mathf.PerlinNoise(x, row * 7.3f) * 2f - 1f;

        /// <summary>From PlayerMotor (owner): we hit the ground falling at this speed (m/s).</summary>
        private void OnLanded(float fallSpeed)
        {
            if (fallSpeed < settings.minLandingSpeed) return;
            float depth = Mathf.Min(settings.maxDip, (fallSpeed - settings.minLandingSpeed) * settings.dipPerSpeed);

            // A new landing during a dip only replaces it if it's harder.
            if (_landStart >= 0f && depth <= _landDip) return;
            _landDip = depth;
            _landStart = Time.time;
        }
    }
}
