using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Player
{
    /// <summary>
    /// PROTOTYPE, OWNER ONLY: true first person. Your camera sits in your own third-person body instead of
    /// drawing separate first-person arms.
    ///
    /// While this component is enabled on the Player prefab (read at spawn, so set it before Play):
    ///  - PlayerAnimator keeps your own body visible,
    ///  - WeaponViewThirdPerson runs for you too (the gun in your body's hands, with spine aim),
    ///  - WeaponViewFirstPerson (arms, overlay camera) doesn't start,
    ///  - muzzle flashes and tracers come from the body's gun.
    ///
    /// The camera keeps PlayerCameraController's stable rig for ROTATION (your mouse only, never the head
    /// bone's rotation). Its POSITION follows a point on the head, smoothed in the player's own space, so it
    /// crouches and leans with the body without picking up the animation's jitter. Head bob still applies on top.
    ///
    /// Only the camera moves. Shots still start from the EyePoint, exactly as before.
    /// Disable this component to get the old view back.
    /// </summary>
    [DefaultExecutionOrder(100)]   // after PlayerCameraController (0) and WeaponViewThirdPerson (50) in LateUpdate
    [DisallowMultipleComponent]
    public sealed class TrueFirstPersonView : NetworkBehaviour
    {
        [SerializeField] private PlayerCameraController cameraController;

        [Header("Eye")]
        [Tooltip("The head bone. Empty = the Animator's humanoid Head (from PlayerAnimator).")]
        [SerializeField] private Transform head;
        [Tooltip("Where the eyes are, in the head bone's local space. Tune in Play Mode with Gizmos on " +
                 "(cyan sphere = where the camera wants to be).")]
        [SerializeField] private Vector3 eyeOffset = new Vector3(0f, 0.08f, 0.1f);

        [Header("Follow")]
        [Tooltip("How much of the head's sideways/forward movement the camera follows. 0 = stay on the rig.")]
        [Range(0f, 1f)] [SerializeField] private float horizontalFollow = 1f;
        [Tooltip("How much of the head's up/down movement the camera follows (crouching, the walk cycle). " +
                 "0 = stay on the rig.")]
        [Range(0f, 1f)] [SerializeField] private float verticalFollow = 1f;
        [Tooltip("Seconds to ease toward the head. Higher = steadier view, more lag. 0 = rigid.")]
        [Min(0f)] [SerializeField] private float smoothing = 0.1f;

        [Header("Camera")]
        [Tooltip("Near clip plane while active, so your own hands and gun can come close without being cut off.")]
        [Min(0.01f)] [SerializeField] private float nearClip = 0.05f;

        private Camera _camera;
        private Vector3 _restLocal;      // the camera's first-person local position on the rig (prefab value)
        private Vector3 _smoothedLocal;  // smoothed eye, in the player's local space
        private bool _hasSmoothed;
        private float _oldNearClip;
        private bool _active;

        /// <summary>Is true first person on for this player? Other components ask at spawn.</summary>
        public static bool IsOn(Component c) => c.TryGetComponent(out TrueFirstPersonView view) && view.enabled;

        public override void OnNetworkSpawn()
        {
            if (!IsOwner || !enabled) return;

            if (cameraController == null) cameraController = GetComponent<PlayerCameraController>();
            if (head == null && TryGetComponent(out PlayerAnimator body)) head = body.HeadBone;

            _camera = cameraController != null ? cameraController.Camera : null;
            if (_camera == null || head == null)
            {
                Debug.LogError($"[TrueFirstPersonView] {name}: needs a PlayerCameraController with a camera and a head " +
                               "bone. The camera stays on the rig.", this);
                return;
            }

            _restLocal = _camera.transform.localPosition;
            _oldNearClip = _camera.nearClipPlane;
            _camera.nearClipPlane = nearClip;
            _active = true;
        }

        public override void OnNetworkDespawn()
        {
            if (_active && _camera != null) _camera.nearClipPlane = _oldNearClip;
            _active = false;
        }

        private void LateUpdate()
        {
            if (!_active) return;

            // Third-person seat (or blending into/out of one): leave the camera to the controller.
            if (cameraController.IsThirdPersonView)
            {
                _hasSmoothed = false;
                return;
            }

            // Where the eyes are this frame, in the player's own space (so driving doesn't make the view trail).
            Vector3 eyeLocal = transform.InverseTransformPoint(head.TransformPoint(eyeOffset));
            if (!_hasSmoothed || smoothing <= 0f)
            {
                _smoothedLocal = eyeLocal;
                _hasSmoothed = true;
            }
            else
            {
                float t = 1f - Mathf.Exp(-Time.deltaTime / smoothing);
                _smoothedLocal = Vector3.Lerp(_smoothedLocal, eyeLocal, t);
            }

            // Move the camera from the rig's eye toward the head's eye, per axis.
            Transform cam = _camera.transform;
            Vector3 rigEyeLocal = transform.InverseTransformPoint(cam.parent.TransformPoint(_restLocal));
            Vector3 delta = _smoothedLocal - rigEyeLocal;
            delta.x *= horizontalFollow;
            delta.z *= horizontalFollow;
            delta.y *= verticalFollow;

            // PlayerCameraController sets the camera every LateUpdate, so this never accumulates.
            cam.position += transform.TransformVector(delta);
        }

        private void OnDrawGizmosSelected()
        {
            if (head == null) return;
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(head.TransformPoint(eyeOffset), 0.03f);
        }
    }
}
