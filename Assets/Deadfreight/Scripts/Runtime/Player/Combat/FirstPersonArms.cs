using UnityEngine;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// OWNER-ONLY, PRESENTATION ONLY: the animated first-person arms. Put it on the root of the FPArms
    /// prefab (next to its Animator). WeaponViewFirstPerson spawns one under the ViewModel camera, feeds
    /// it the player's state every frame, and parents the gun to GunSocket.
    ///
    /// Every clip in the pack animates a "camera" bone: where the eye is meant to be. Each frame, after
    /// the Animator has run, AlignToView moves the arms so that bone sits exactly on the view camera.
    /// So the view itself never moves; any camera motion the animator authored shows up as the arms
    /// moving the opposite way, which is what you'd see from that camera.
    ///
    /// Animator parameters it drives (names must match the controller):
    ///   Gait (float: 0 still, 1 walk, 2 run), Aiming, Crouching, Armed (bools), Fire, Reload (triggers),
    ///   StrideCycle (float 0..1): the Motion Time of the looping states (Locomotion, Crouch, Aim), so the
    ///   arms' walk cycle follows the body's stride clock (see FollowStride) instead of running on its own.
    ///   Reloading (bool) and ReloadProgress (float 0..1, the Reload state's Motion Time): the reload fills exactly
    ///   Reload Time and leaves when the reload ends, like the third-person body's.
    ///   DrawProgress and HolsterProgress (float 0..1, the Draw and Hide states' Motion Time): drawing and putting
    ///   away fill exactly the gun's Draw Time, and move on when they reach the end.
    /// A state tagged "Hidden" means the arms are put away: nothing is drawn.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class FirstPersonArms : MonoBehaviour
    {
        private const string HiddenTag = "Hidden";

        private static readonly int GaitId = Animator.StringToHash("Gait");
        private static readonly int AimingId = Animator.StringToHash("Aiming");
        private static readonly int CrouchingId = Animator.StringToHash("Crouching");
        private static readonly int ArmedId = Animator.StringToHash("Armed");
        private static readonly int FireId = Animator.StringToHash("Fire");
        private static readonly int ReloadId = Animator.StringToHash("Reload");
        private static readonly int StrideCycleId = Animator.StringToHash("StrideCycle");
        private static readonly int ReloadingId = Animator.StringToHash("Reloading");
        private static readonly int ReloadProgressId = Animator.StringToHash("ReloadProgress");
        private static readonly int DrawState = Animator.StringToHash("Draw");
        private static readonly int DrawProgressId = Animator.StringToHash("DrawProgress");
        private static readonly int HolsterProgressId = Animator.StringToHash("HolsterProgress");

        /// <summary>How fast the arms' cycle pulls onto the body's stride when you start moving (per second).</summary>
        private const float StrideLockRate = 8f;

        [SerializeField] private Animator animator;
        [Tooltip("The rig's 'camera' bone (Arms_Armature/root/camera)")]
        [SerializeField] private Transform cameraBone;
        [Tooltip("The bone the gun attaches to (hand_item_r)")]
        [SerializeField] private Transform gunSocket;

        [Header("Alignment")]
        [Tooltip("Turns the camera bone's axes into a camera's (+Z forward, +Y up). The pack's bones look down " +
                 "their -X, hence (0, -90, 0). If the arms face sideways or backwards, this is the value to change.")]
        [Unit("°")][SerializeField] private Vector3 cameraBoneRotation = new(0f, -90f, 0f);
        [Tooltip("Extra offset of the arms in view space after alignment (right, up, forward). Normally 0.")]
        [Unit("m")][SerializeField] private Vector3 viewOffset = Vector3.zero;

        [Header("Stride")]
        [Tooltip("Shifts the arms' walk cycle against your footsteps, as a fraction of a cycle. 0 = the clips' " +
                 "start lines up with the first foot down. Change it if the gun dips between steps instead of on them.")]
        [SerializeField, Range(0f, 1f)] private float strideOffset = 0f;

        private Renderer[] _renderers;
        private bool _visible = true;

        private float _cycle;                       // the arms' cycle, 0..1 (sent as StrideCycle)
        private float _lastStride = float.NaN;      // last frame's body stride, while stepping

        /// <summary>Where the gun goes (hand_item_r).</summary>
        public Transform GunSocket => gunSocket;

        /// <summary>The put-away animation has finished: draw nothing.</summary>
        public bool IsHidden => animator.GetCurrentAnimatorStateInfo(0).IsTag(HiddenTag) && !animator.IsInTransition(0);

        private void Awake()
        {
            if (animator == null) animator = GetComponent<Animator>();
            if (animator == null || cameraBone == null || gunSocket == null)
            {
                Debug.LogError($"{name}: FirstPersonArms needs an Animator, a Camera Bone and a Gun Socket.", this);
                enabled = false;
                return;
            }

            animator.applyRootMotion = false;
            // It's only ever seen by the ViewModel camera; never skip animating it.
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            _renderers = GetComponentsInChildren<Renderer>(true);
        }

        /// <summary>
        /// Which gun's clips to play (the weapon's controller or override controller), starting from its Draw clip:
        /// a new controller would otherwise start in its default, already-drawn state.
        /// </summary>
        public void SetAnimations(RuntimeAnimatorController controller)
        {
            animator.runtimeAnimatorController = controller;
            if (animator.HasState(0, DrawState)) animator.Play(DrawState, 0, 0f);
            else Debug.LogError($"{name}: '{controller.name}' has no 'Draw' state on its base layer.", this);
        }

        /// <summary>Called every frame with what the player is doing.</summary>
        public void SetState(float gait, bool aiming, bool crouching, bool armed, float dt)
        {
            animator.SetFloat(GaitId, gait);   // already smoothed (PlayerAnimator.Gait)
            animator.SetBool(AimingId, aiming);
            animator.SetBool(CrouchingId, crouching);
            animator.SetBool(ArmedId, armed);
        }

        /// <summary>
        /// Called every frame. Moving: the arms' cycle advances with the body's stride and is pulled onto it
        /// (plus Stride Offset), so the gun dips with your steps. Still: it runs at the clip's own pace, so the
        /// idle keeps breathing. The pull takes a few frames, so starting to walk doesn't snap the pose.
        /// </summary>
        public void FollowStride(bool stepping, float strideCycle, float dt)
        {
            if (stepping)
            {
                // Advance by however far the body moved through its stride, then close the gap.
                if (!float.IsNaN(_lastStride)) _cycle += Mathf.Repeat(strideCycle - _lastStride, 1f);
                _lastStride = strideCycle;

                float gap = Mathf.Repeat(strideCycle + strideOffset - _cycle + 0.5f, 1f) - 0.5f;   // -0.5..0.5
                _cycle += gap * (1f - Mathf.Exp(-StrideLockRate * dt));
            }
            else
            {
                _lastStride = float.NaN;
                float length = animator.GetCurrentAnimatorStateInfo(0).length;
                if (length > 0.01f && !float.IsInfinity(length)) _cycle += dt / length;
            }

            _cycle = Mathf.Repeat(_cycle, 1f);
            animator.SetFloat(StrideCycleId, _cycle);
        }

        /// <summary>Called every frame: the reload's progress (PlayerWeapon.ReloadProgress) drives the Reload state.</summary>
        public void SetReload(bool reloading, float progress)
        {
            animator.SetBool(ReloadingId, reloading);
            animator.SetFloat(ReloadProgressId, progress);
        }

        /// <summary>Called every frame: drawing and putting away follow PlayerWeapon's clocks.</summary>
        public void SetDrawing(float drawProgress, float holsterProgress)
        {
            animator.SetFloat(DrawProgressId, drawProgress);
            animator.SetFloat(HolsterProgressId, holsterProgress);
        }

        public void PlayFire() => animator.SetTrigger(FireId);
        public void PlayReload() => animator.SetTrigger(ReloadId);

        public void SetVisible(bool visible)
        {
            if (_visible == visible) return;
            _visible = visible;
            foreach (var r in _renderers)
                if (r != null) r.enabled = visible;
        }

        /// <summary>
        /// Moves the arms so the camera bone sits on the parent (the view camera): at its origin plus
        /// viewOffset + extraOffset, looking down its +Z, turned by extraRotation (sway, sprint pose).
        /// The turn pivots on the eye, so pitching down swings the gun down and in, like lowering it.
        /// Call in LateUpdate, after the Animator has posed the bones for this frame.
        /// </summary>
        public void AlignToView(Quaternion extraRotation, Vector3 extraOffset)
        {
            Transform root = transform;
            Transform view = root.parent;
            if (view == null) return;

            // Where the camera bone is now, in the view's space.
            Quaternion boneRotation = Quaternion.Inverse(view.rotation) * cameraBone.rotation * Quaternion.Euler(cameraBoneRotation);
            Vector3 bonePosition = view.InverseTransformPoint(cameraBone.position);

            // Turn the whole rig about the bone until the bone faces extraRotation, then move it onto viewOffset.
            Quaternion turn = extraRotation * Quaternion.Inverse(boneRotation);
            root.localRotation = turn * root.localRotation;
            root.localPosition = viewOffset + extraOffset + turn * (root.localPosition - bonePosition);
        }
    }
}
