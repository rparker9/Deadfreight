using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Player
{
    /// <summary>
    /// EVERY BODY, presentation: where this body's eyes are and where it's looking. FirstPersonGunPose holds the
    /// gun relative to these, on every machine, so everyone sees the same pose.
    ///   - Eyes: a point on the head bone (Eye Offset), smoothed in the player's own space so the animation's
    ///     jitter doesn't come through and driving doesn't make it trail.
    ///   - Aim: for your own body, your camera's rotation (exact). For other players, their synced aim, smoothed
    ///     so its network steps don't show.
    ///
    /// Your own body also gets its camera moved to the eyes (true first person: one body, the same one everyone
    /// sees). The camera keeps PlayerCameraController's rig for ROTATION (your mouse, never the head bone) and
    /// its head bob offset on top. Only the camera moves: shots still start from the EyePoint.
    /// </summary>
    [DefaultExecutionOrder(100)]   // after PlayerCameraController (0) and WeaponViewThirdPerson (50) in LateUpdate
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerState))]
    public sealed class TrueFirstPersonView : NetworkBehaviour
    {
        [SerializeField] private PlayerCameraController cameraController;

        [Header("Eyes")]
        [Tooltip("The head bone. Empty = the Animator's humanoid Head (from PlayerAnimator).")]
        [SerializeField] private Transform head;
        [Tooltip("Where the eyes are, in the head bone's local space. Tune in Play Mode with Gizmos on " +
                 "(cyan sphere).")]
        [SerializeField] private Vector3 eyeOffset = new Vector3(0f, 0.08f, 0.1f);
        [Tooltip("Seconds to ease toward the head. Higher = steadier eyes, more lag. 0 = rigid.")]
        [Min(0f)] [SerializeField] private float smoothing = 0.1f;

        [Header("Other Players")]
        [Tooltip("How fast other players' aim follows their synced aim (it arrives in network steps). 0 = instant.")]
        [Min(0f)] [SerializeField] private float aimSmoothSpeed = 15f;

        [Header("Your Camera")]
        [Tooltip("Near clip plane, so your own hands and gun can come close without being cut off.")]
        [Min(0.01f)] [SerializeField] private float nearClip = 0.05f;

        private PlayerState _state;
        private Camera _camera;          // your own body only
        private Vector3 _restLocal;      // the camera's local position on the rig (prefab value)
        private float _oldNearClip;
        private bool _ready;

        private Vector3 _smoothedLocal;  // smoothed eyes, in the player's own space
        private bool _hasSmoothed;

        private float _pitch, _yaw;      // aim (smoothed for other players)
        private int _aimFrame = -1;

        // ============================================================
        // FOR OTHER COMPONENTS (every machine)
        // ============================================================

        /// <summary>Where this body's eyes are this frame (world). Final after this component's LateUpdate.</summary>
        public Vector3 EyePosition { get; private set; }

        /// <summary>Which way this body looks: your camera's rotation, or another player's smoothed synced aim.</summary>
        public Quaternion AimRotation
        {
            get
            {
                if (_camera != null) return _camera.transform.rotation;
                UpdateAim();
                return Quaternion.Euler(_pitch, _yaw, 0f);
            }
        }

        /// <summary>Look pitch in degrees (down = positive): exact for you, smoothed for other players.</summary>
        public float AimPitch
        {
            get
            {
                UpdateAim();
                return _pitch;
            }
        }

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake() => _state = GetComponent<PlayerState>();

        public override void OnNetworkSpawn()
        {
            if (head == null && TryGetComponent(out PlayerAnimator body)) head = body.HeadBone;
            if (head == null)
            {
                Debug.LogError($"[TrueFirstPersonView] {name}: no head bone, so no eyes: the gun can't be held and " +
                               "your camera stays on the rig.", this);
                return;
            }

            _pitch = _state.AimPitch.Value;
            _yaw = _state.AimYaw.Value;
            _aimFrame = Time.frameCount;
            _ready = true;

            if (!IsOwner) return;

            if (cameraController == null) cameraController = GetComponent<PlayerCameraController>();
            _camera = cameraController != null ? cameraController.Camera : null;
            if (_camera == null)
            {
                Debug.LogError($"[TrueFirstPersonView] {name}: no PlayerCameraController camera; it stays on the rig.", this);
                return;
            }
            _restLocal = _camera.transform.localPosition;
            _oldNearClip = _camera.nearClipPlane;
            _camera.nearClipPlane = nearClip;
        }

        public override void OnNetworkDespawn()
        {
            if (_camera != null) _camera.nearClipPlane = _oldNearClip;
            _camera = null;
            _ready = false;
        }

        private void LateUpdate()
        {
            if (!_ready) return;

            // Eyes, in the player's own space (so driving doesn't make them trail), smoothed.
            Vector3 eyeLocal = transform.InverseTransformPoint(head.TransformPoint(eyeOffset));
            if (!_hasSmoothed || smoothing <= 0f)
            {
                _smoothedLocal = eyeLocal;
                _hasSmoothed = true;
            }
            else
            {
                _smoothedLocal = Vector3.Lerp(_smoothedLocal, eyeLocal, 1f - Mathf.Exp(-Time.deltaTime / smoothing));
            }
            EyePosition = transform.TransformPoint(_smoothedLocal);

            // Your camera: from the rig's eye to the body's eyes, keeping the head bob offset the controller added.
            // Not in a third-person seat (or while blending into/out of one): the controller owns the camera then.
            if (_camera == null || cameraController.IsThirdPersonView) return;
            Transform cam = _camera.transform;
            Vector3 rigEye = cam.parent.TransformPoint(_restLocal);
            cam.position += EyePosition - rigEye;   // the controller resets the camera every LateUpdate: no build-up
        }

        /// <summary>Once per frame: other players' aim eases toward their synced aim; yours is exact.</summary>
        private void UpdateAim()
        {
            if (_aimFrame == Time.frameCount) return;
            _aimFrame = Time.frameCount;

            if (IsOwner || aimSmoothSpeed <= 0f)
            {
                _pitch = _state.AimPitch.Value;
                _yaw = _state.AimYaw.Value;
                return;
            }
            float t = 1f - Mathf.Exp(-aimSmoothSpeed * Time.deltaTime);
            _pitch = Mathf.Lerp(_pitch, _state.AimPitch.Value, t);
            _yaw += Mathf.DeltaAngle(_yaw, _state.AimYaw.Value) * t;   // DeltaAngle: 359° -> 1° the short way
        }

        private void OnDrawGizmosSelected()
        {
            if (head == null) return;
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(head.TransformPoint(eyeOffset), 0.03f);
        }
    }
}
