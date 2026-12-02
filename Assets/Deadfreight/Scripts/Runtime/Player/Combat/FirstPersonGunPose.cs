using Unity.Netcode;
using UnityEngine;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// PROTOTYPE, OWNER ONLY, true first person: holds your body's gun in front of the camera and puts both
    /// hands on it. Does nothing unless TrueFirstPersonView is on.
    ///
    /// Each LateUpdate, after the camera has its eye position (TrueFirstPersonView):
    ///  1. Gun pose, relative to the eye: the weapon's Hip pose, blending to its ADS pose (where the gun's Sight
    ///     sits relative to the eye: a believable distance, stock at the shoulder, so it looks right from outside),
    ///     plus sprint pose, sway (steadier when aiming) and kick.
    ///  2. Aiming moves the CAMERA, not the gun: it slides sideways/down onto the sight line (the ADS Sight
    ///     Position's x and y) and zooms (ADS FOV Multiplier). Nobody sees the camera, everyone sees the gun.
    ///  3. Right arm IK so Hand Socket lands on the gun's handle (shoulder helps if it's a stretch), then the gun
    ///     is placed exactly, so the sights line up even if the arm falls short.
    ///  4. Left arm IK onto the gun's Left Hand Grip: fixed on the gun, so it moves with the gun's sway and kick.
    /// Out of reach: a warning once per weapon and arm, and a red line in the Scene view (Gizmos on).
    ///
    /// While reloading, drawing or putting away, it hands the gun back to the body's animation clips
    /// (Pose Blend Time), so those clips still show.
    ///
    /// Presentation only: shots still go from the EyePoint along your view, wherever the gun is drawn.
    /// </summary>
    [DefaultExecutionOrder(110)]   // after TrueFirstPersonView (100), so the camera is final
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerWeapon), typeof(WeaponViewThirdPerson))]
    public sealed class FirstPersonGunPose : NetworkBehaviour
    {
        [Header("Arms")]
        [Tooltip("Where the elbows point, from each shoulder, in the body's space: x outward (mirrored for the " +
                 "left arm), y up, z forward.")]
        [SerializeField] private Vector3 elbowHint = new(0.35f, -0.6f, -0.2f);
        [Tooltip("How far the shoulders (clavicles) may turn toward a gun that's out of the arms' reach")]
        [Unit("°")] [SerializeField, Range(0f, 45f)] private float maxShoulderAngle = 20f;
        [Tooltip("A hand further than this from its grip counts as out of reach (warning + red gizmo line)")]
        [Unit("m")] [SerializeField, Min(0.001f)] private float reachTolerance = 0.01f;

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
        private PlayerCameraController _cameraController;
        private Camera _camera;
        private Transform _body;
        private Transform _rShoulder, _rUpper, _rLower, _rHand, _lShoulder, _lUpper, _lLower, _lHand;
        private float _rMiss, _lMiss;                 // how far each hand fell short this frame (gizmos)
        private Vector3 _rTarget, _lTarget;
        private WeaponDefinition _warnedRight, _warnedLeft;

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
            if (!IsOwner || !TrueFirstPersonView.IsOn(this)) return;

            _weapon = GetComponent<PlayerWeapon>();
            _state = GetComponent<PlayerState>();
            _view = GetComponent<WeaponViewThirdPerson>();
            _cameraController = GetComponent<PlayerCameraController>();
            _camera = _cameraController != null ? _cameraController.Camera : null;

            Animator animator = _view.Animator;
            if (animator != null && animator.isHuman)
            {
                _body = animator.transform;
                _rShoulder = animator.GetBoneTransform(HumanBodyBones.RightShoulder);   // optional in a humanoid
                _lShoulder = animator.GetBoneTransform(HumanBodyBones.LeftShoulder);
                _rUpper = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
                _rLower = animator.GetBoneTransform(HumanBodyBones.RightLowerArm);
                _rHand = animator.GetBoneTransform(HumanBodyBones.RightHand);
                _lUpper = animator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
                _lLower = animator.GetBoneTransform(HumanBodyBones.LeftLowerArm);
                _lHand = animator.GetBoneTransform(HumanBodyBones.LeftHand);
            }

            if (_camera == null || _view.HandSocket == null || _rUpper == null || _rLower == null || _rHand == null
                || _lUpper == null || _lLower == null || _lHand == null)
            {
                Debug.LogError($"[FirstPersonGunPose] {name}: needs a camera, WeaponViewThirdPerson's Hand Socket and " +
                               "a humanoid body with both arms. The gun stays on the animation.", this);
                return;
            }

            if (_rShoulder == null || _lShoulder == null)
                Debug.LogWarning($"[FirstPersonGunPose] {name}: the humanoid has no Shoulder bones, so there's no " +
                                 "shoulder assist when the gun is a stretch.", this);

            _baseFov = _camera.fieldOfView;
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
            bool firstPerson = !_cameraController.IsThirdPersonView;

            // The eye: where TrueFirstPersonView put the camera. The gun is placed relative to this.
            Transform cam = _camera.transform;
            Pose eye = new(cam.position, cam.rotation);

            // Aiming: the camera slides onto the sight line and zooms; the gun stays at a believable distance.
            // Follows the body view's ADS amount (same timing everyone sees).
            float ads = def != null && firstPerson ? Mathf.SmoothStep(0f, 1f, _view.Ads) : 0f;
            _camera.fieldOfView = _baseFov * (def != null ? Mathf.Lerp(1f, def.adsFovMultiplier, ads) : 1f);
            if (ads > 0f)
                cam.position += cam.rotation * new Vector3(def.adsSightPosition.x, def.adsSightPosition.y, 0f) * ads;

            bool holding = firstPerson && model != null && def != null && def == _weapon.Weapon
                           && _weapon.IsArmed && !_weapon.IsDrawing && !_weapon.IsReloading;
            _blend = Mathf.MoveTowards(_blend, holding ? 1f : 0f, dt / poseBlendTime);

            if (model == null || def == null || _blend <= 0f)
            {
                _hasLastView = false;
                return;
            }

            if (model != _sightModel) MeasureSight(model);

            _kick.Update(def, dt);
            UpdateSway(def, dt);
            bool sprinting = !_state.IsSeated && _state.IsSprinting.Value && !_weapon.IsAiming;
            _sprint = Mathf.MoveTowards(_sprint, sprinting ? 1f : 0f, dt / sprintBlendTime);

            // The gun: the animation's pose (on the hand socket) blended toward the first-person pose.
            Transform socket = _view.HandSocket;
            Pose fromClip = new(socket.position, socket.rotation);
            Pose target = FirstPersonPose(def, ads, eye);
            float w = Mathf.SmoothStep(0f, 1f, _blend);
            Pose gun = new(Vector3.Lerp(fromClip.position, target.position, w),
                           Quaternion.Slerp(fromClip.rotation, target.rotation, w));

            // Right hand: wherever puts the socket (and so the handle) on the gun.
            Quaternion socketInHand = Quaternion.Inverse(_rHand.rotation) * socket.rotation;
            Vector3 socketOffset = Quaternion.Inverse(_rHand.rotation) * (socket.position - _rHand.position);
            Quaternion handRot = gun.rotation * Quaternion.Inverse(socketInHand);
            Vector3 handPos = gun.position - handRot * socketOffset;
            _rTarget = handPos;
            _rMiss = TwoBoneIK.Solve(_rShoulder, _rUpper, _rLower, _rHand, handPos, handRot, Hint(_rUpper, 1f),
                                     maxShoulderAngle * w);
            if (w >= 1f) WarnIfShort(def, _rMiss, ref _warnedRight, "right hand", "Hip Position / ADS Sight Position");

            // The gun goes exactly where it should, even if the arm fell short.
            model.transform.SetPositionAndRotation(gun.position, gun.rotation);

            // Left hand on its grip (fore-end, or under the right hand for a pistol). The grip is fixed on the gun,
            // so the hand moves with every bit of sway and kick. Blended out while the clips have it (reloading).
            Transform grip = model.LeftHandGrip;
            _lMiss = 0f;
            if (grip != null)
            {
                Vector3 pos = Vector3.Lerp(_lHand.position, grip.position, w);
                Quaternion rot = Quaternion.Slerp(_lHand.rotation, grip.rotation, w);
                _lTarget = pos;
                _lMiss = TwoBoneIK.Solve(_lShoulder, _lUpper, _lLower, _lHand, pos, rot, Hint(_lUpper, -1f),
                                         maxShoulderAngle * w);
                if (w >= 1f) WarnIfShort(def, _lMiss, ref _warnedLeft, "left hand", "Left Hand Grip / Hip Position");
            }
        }

        /// <summary>Once per weapon and arm: say so when a hand can't reach the gun (it's drawn at arm's length).</summary>
        private void WarnIfShort(WeaponDefinition def, float miss, ref WeaponDefinition warned, string hand, string fix)
        {
            if (miss <= reachTolerance || warned == def) return;
            warned = def;
            Debug.LogWarning($"[FirstPersonGunPose] {name}: the {hand} can't reach '{def.name}' (short by " +
                             $"{miss * 100f:0.#} cm). Bring the gun closer to the body ({fix}). Red line in the Scene view.", this);
        }

        private void OnDrawGizmos()
        {
            if (!_active || _blend <= 0f) return;
            Gizmos.color = Color.red;
            if (_rMiss > reachTolerance) Gizmos.DrawLine(_rHand.position, _rTarget);
            if (_lMiss > reachTolerance) Gizmos.DrawLine(_lHand.position, _lTarget);
        }

        /// <summary>Where the gun's root (handle) goes this frame, in world space, relative to the eye.</summary>
        private Pose FirstPersonPose(WeaponDefinition def, float ads, Pose eye)
        {
            // Hip: from the weapon. ADS: barrel straight ahead, the Sight at ADS Sight Position.
            Quaternion hipRot = Quaternion.Euler(def.fpHipRotation);
            Vector3 adsPos = def.adsSightPosition - _sightLocal;

            Vector3 pos = Vector3.Lerp(def.fpHipPosition, adsPos, ads);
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

        /// <summary>Elbow hint for an arm: side = 1 right, -1 left.</summary>
        private Vector3 Hint(Transform shoulder, float side) =>
            shoulder.position + _body.TransformDirection(new Vector3(elbowHint.x * side, elbowHint.y, elbowHint.z));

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

        /// <summary>Sway: the gun lags behind how fast the view turns (mouse, or the vehicle turning).</summary>
        private void UpdateSway(WeaponDefinition def, float dt)
        {
            Quaternion viewRotation = _camera.transform.rotation;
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
