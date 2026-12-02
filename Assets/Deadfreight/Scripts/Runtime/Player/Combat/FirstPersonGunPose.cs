using Unity.Netcode;
using UnityEngine;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// EVERY BODY, presentation: holds the gun in front of the body's eyes and puts both hands on it. Runs on
    /// every machine from the same inputs (TrueFirstPersonView's eyes and aim; the synced aiming, sprinting and
    /// reloading state; the Fired event), so everyone sees the same pose you do.
    ///
    /// Each LateUpdate, after TrueFirstPersonView:
    ///  1. Gun pose, relative to the eyes: the weapon's Hip pose, blending to its ADS pose (where its Sight sits
    ///     relative to the eye: believable from outside, stock at the shoulder), plus sprint pose, sway
    ///     (steadier when aiming) and kick.
    ///  2. Hands (ArmIK): right hand so the Hand Socket lands on the handle, then the gun is placed exactly
    ///     (sights line up even if the arm falls short); left hand onto the gun's Left Hand Grip.
    ///  3. Your own body only, your camera: aiming slides it onto the sight line (ADS Sight Position's x and y)
    ///     and zooms (ADS FOV Multiplier). Nobody sees the camera; everyone sees the gun.
    ///
    /// While reloading (or, for you, drawing / putting away), it hands the gun back to the body's animation
    /// clips (Pose Blend Time), so those clips show.
    ///
    /// Presentation only: shots go from the EyePoint along the view, wherever the gun is drawn.
    /// </summary>
    [DefaultExecutionOrder(110)]   // after TrueFirstPersonView (100), so the eye is final
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerWeapon), typeof(WeaponViewThirdPerson), typeof(ArmIK))]
    [RequireComponent(typeof(TrueFirstPersonView))]
    public sealed class FirstPersonGunPose : NetworkBehaviour
    {
        [Header("Blend")]
        [Tooltip("Seconds to hand the gun between this pose and the animation clips (reload, draw, put away)")]
        [Unit("s")] [SerializeField, Min(0.01f)] private float poseBlendTime = 0.15f;

        [Header("Sprint (not while aiming)")]
        [Tooltip("Extra offset while sprinting, in camera space")]
        [Unit("m")] [SerializeField] private Vector3 sprintPosition = new(0.03f, -0.06f, -0.06f);
        [Tooltip("Extra tilt while sprinting (pitch, yaw, roll)")]
        [Unit("°")] [SerializeField] private Vector3 sprintRotation = new(20f, -25f, 10f);
        [Unit("s")] [SerializeField, Min(0.01f)] private float sprintBlendTime = 0.2f;

        [Header("Kick")]
        [Tooltip("How far the gun comes back per degree of the weapon's Kick Up")]
        [Unit("m")] [SerializeField, Min(0f)] private float kickBackPerDegree = 0.006f;
        [Tooltip("How much of the weapon's Kick Up tips the gun up, at the hip and when aiming")]
        [SerializeField] private Vector2 kickTiltHipAds = new(1f, 0.4f);

        private PlayerWeapon _weapon;
        private PlayerState _state;
        private WeaponViewThirdPerson _view;
        private ArmIK _arms;
        private TrueFirstPersonView _eyes;
        private PlayerCameraController _cameraController;   // your own body only
        private Camera _camera;                             // your own body only

        private bool _active;
        private float _baseFov;
        private float _blend;     // 0 = animation clips hold the gun, 1 = this pose
        private float _sprint;
        private readonly WeaponKick _kick = new();
        private Vector2 _sway;
        private Quaternion _lastViewRotation;
        private bool _hasLastView;

        private WeaponModel _sightModel;   // the model _sightLocal was measured on
        private Vector3 _sightLocal;       // the Sight, in the gun root's space

        public override void OnNetworkSpawn()
        {
            _weapon = GetComponent<PlayerWeapon>();
            _state = GetComponent<PlayerState>();
            _view = GetComponent<WeaponViewThirdPerson>();
            _arms = GetComponent<ArmIK>();
            _eyes = GetComponent<TrueFirstPersonView>();

            string missing = _view.HandSocket == null ? "a Hand Socket on WeaponViewThirdPerson"
                           : _eyes == null ? "a TrueFirstPersonView (the eyes) on the Player root"
                           : _arms == null ? "an ArmIK component on the Player root"
                           : !_arms.IsReady ? "a working ArmIK (see its error)"
                           : null;
            if (missing != null)
            {
                Debug.LogError($"[FirstPersonGunPose] {name}: needs {missing}. The gun stays on the animation.", this);
                return;
            }

            if (IsOwner)
            {
                _cameraController = GetComponent<PlayerCameraController>();
                _camera = _cameraController != null ? _cameraController.Camera : null;
                if (_camera == null)
                    Debug.LogError($"[FirstPersonGunPose] {name}: no PlayerCameraController camera, so no aiming zoom.", this);
                else
                    _baseFov = _camera.fieldOfView;
            }

            _weapon.Fired += OnFired;
            _active = true;
        }

        public override void OnNetworkDespawn()
        {
            if (!_active) return;
            _weapon.Fired -= OnFired;
            if (_camera != null) _camera.fieldOfView = _baseFov;
            _active = false;
        }

        private void OnFired()
        {
            if (_view.Shown != null) _kick.Add(_view.Shown);
        }

        private void LateUpdate()
        {
            if (!_active) return;
            float dt = Time.deltaTime;

            WeaponModel model = _view.Model;
            WeaponDefinition def = _view.Shown;

            // The eyes and aim: the same on every machine (TrueFirstPersonView). The gun is placed relative to these.
            Pose eye = new(_eyes.EyePosition, _eyes.AimRotation);

            // Aiming amount: from the synced aiming state, eased over ADS Time (WeaponViewThirdPerson).
            float ads = def != null ? Mathf.SmoothStep(0f, 1f, _view.Ads) : 0f;
            if (_camera != null) AimCamera(def, ads);

            // Reloading is synced; drawing / putting away is only known to the owner.
            bool holding = model != null && def != null && def == _weapon.Weapon && _weapon.IsArmed
                           && !_weapon.IsReloadingShown && !(IsOwner && _weapon.IsDrawing);
            _blend = Mathf.MoveTowards(_blend, holding ? 1f : 0f, dt / poseBlendTime);

            if (model == null || def == null || _blend <= 0f)
            {
                // Back on the socket exactly, for the clips (the pose above moved it off).
                if (model != null) model.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                _hasLastView = false;
                return;
            }

            if (model != _sightModel) MeasureSight(model);

            _kick.Update(def, dt);
            UpdateSway(def, eye.rotation, dt);
            bool sprinting = !_state.IsSeated && _state.IsSprinting.Value && !_weapon.IsAiming;
            _sprint = Mathf.MoveTowards(_sprint, sprinting ? 1f : 0f, dt / sprintBlendTime);

            // The gun: the animation's pose (on the hand socket) blended toward the first-person pose.
            Transform socket = _view.HandSocket;
            Pose target = FirstPersonPose(def, ads, eye);
            float w = Mathf.SmoothStep(0f, 1f, _blend);
            Pose gun = new(Vector3.Lerp(socket.position, target.position, w),
                           Quaternion.Slerp(socket.rotation, target.rotation, w));

            // Right hand on the handle, then the gun exactly where it should be, even if the arm fell short.
            Pose hand = _arms.RightHandPoseFor(socket, gun);
            _arms.Solve(ArmIK.Side.Right, hand.position, hand.rotation, 1f, def.name);
            model.transform.SetPositionAndRotation(gun.position, gun.rotation);

            // Left hand on its grip: fixed on the gun, so it follows every bit of sway and kick.
            // Blended out with the pose, so the clips have it while reloading.
            Transform grip = model.LeftHandGrip;
            if (grip != null)
                _arms.Solve(ArmIK.Side.Left, grip.position, grip.rotation, w, def.name);
        }

        /// <summary>
        /// Your camera only: while aiming, slide onto the sight line and zoom. Not in a third-person seat camera.
        /// The gun stays where everyone sees it; this is what makes its sights line up for you.
        /// </summary>
        private void AimCamera(WeaponDefinition def, float ads)
        {
            if (_cameraController.IsThirdPersonView) ads = 0f;
            _camera.fieldOfView = _baseFov * (def != null ? Mathf.Lerp(1f, def.adsFovMultiplier, ads) : 1f);
            if (ads > 0f)
            {
                Transform cam = _camera.transform;
                cam.position += cam.rotation * new Vector3(def.adsSightPosition.x, def.adsSightPosition.y, 0f) * ads;
            }
        }

        /// <summary>Where the gun's root (handle) goes this frame, in world space, relative to the eyes.</summary>
        private Pose FirstPersonPose(WeaponDefinition def, float ads, Pose eye)
        {
            // Hip: from the weapon. ADS: barrel straight ahead, the Sight at ADS Sight Position.
            Quaternion hipRot = Quaternion.Euler(def.hipRotation);
            Vector3 adsPos = def.adsSightPosition - _sightLocal;

            Vector3 pos = Vector3.Lerp(def.hipPosition, adsPos, ads);
            Quaternion rot = Quaternion.Slerp(hipRot, Quaternion.identity, ads);

            float sprint = Mathf.SmoothStep(0f, 1f, _sprint);
            pos += sprintPosition * sprint;
            rot = Quaternion.Euler(sprintRotation * sprint) * rot;

            float steady = Mathf.Lerp(1f, def.adsSteadiness, ads);
            rot = Quaternion.Euler(_sway.x * steady, _sway.y * steady, 0f) * rot;

            float tilt = _kick.Up * Mathf.Lerp(kickTiltHipAds.x, kickTiltHipAds.y, ads);
            rot = Quaternion.Euler(-tilt, 0f, 0f) * rot;
            pos.z -= _kick.Up * kickBackPerDegree;

            return new Pose(eye.position + eye.rotation * pos, eye.rotation * rot);
        }

        /// <summary>Where the Sight is relative to the gun's root (fixed per model).</summary>
        private void MeasureSight(WeaponModel model)
        {
            _sightModel = model;
            if (model.Sight == null)
            {
                Debug.LogError($"[FirstPersonGunPose] Gun model '{model.name}' has no Sight, so aiming can't line up " +
                               "its sights. Using a guess 7 cm above the handle.", model);
                _sightLocal = new Vector3(0f, 0.07f, 0f);
                return;
            }
            Transform root = model.transform;
            _sightLocal = Quaternion.Inverse(root.rotation) * (model.Sight.position - root.position);
        }

        /// <summary>Sway: the gun lags behind how fast the aim turns (mouse, or the vehicle turning).</summary>
        private void UpdateSway(WeaponDefinition def, Quaternion viewRotation, float dt)
        {
            Vector2 turnRate = Vector2.zero;
            if (_hasLastView && dt > 0f)
            {
                Vector3 d = (Quaternion.Inverse(_lastViewRotation) * viewRotation).eulerAngles;
                turnRate = new Vector2(Mathf.DeltaAngle(0f, d.x), Mathf.DeltaAngle(0f, d.y)) / dt;
            }
            _lastViewRotation = viewRotation;
            _hasLastView = true;

            Vector2 swayTarget = Vector2.ClampMagnitude(-turnRate * def.swayAmount, def.swayMax);
            _sway = Vector2.Lerp(_sway, swayTarget, 1f - Mathf.Exp(-def.swaySmoothing * dt));
        }
    }
}
