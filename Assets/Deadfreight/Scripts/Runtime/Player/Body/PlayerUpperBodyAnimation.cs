using Unity.Netcode;
using UnityEngine;
using UnityEngine.Serialization;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// EVERY BODY, presentation: the upper body's animation around the gun. Nothing here affects where shots go.
    ///  - The Animator's "Upper Body" layer plays hold / aim / reload clips for the shown weapon's hold type,
    ///    fading in and out with PlayerWeaponPose's Out (so it follows the gun coming out and going away).
    ///  - After animation, the chest follows part of the look pitch (PlayerSightline), so the shoulders stay
    ///    near the gun. The head is put back afterwards, so head aim isn't doubled.
    /// PlayerWeaponPose then places the gun and puts the hands on it.
    /// </summary>
    [DefaultExecutionOrder(50)]   // after animation, before PlayerSightline (100) reads the head
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerShooting), typeof(PlayerWeaponPose), typeof(PlayerSightline))]
    public sealed class PlayerUpperBodyAnimation : NetworkBehaviour
    {
        [Header("Body")]
        [SerializeField] private Animator animator;
        [Tooltip("Spine bones that bend with the look pitch, hips to chest (e.g. Spine, Spine1, Spine2)")]
        [SerializeField] private Transform[] spineBones;
        [SerializeField] private Transform head;

        [Header("Chest")]
        [Tooltip("How much of the look pitch the chest follows while armed, so the shoulders stay near the gun.")]
        [FormerlySerializedAs("ownerSpinePitch")]
        [Range(0f, 1f)] [SerializeField] private float spinePitch = 0.5f;
        [Tooltip("Most the chest bends either way, so extreme looks never fold the body")]
        [Unit("°")] [SerializeField, Range(0f, 90f)] private float maxChestPitch = 40f;

        [Header("Animator")]
        [SerializeField] private string upperBodyLayer = "Upper Body";
        [Tooltip("Int: 0 rifle, 1 pistol")]
        [SerializeField] private string weaponTypeParam = "WeaponType";
        [SerializeField] private string isAimingParam = "IsAiming";
        [SerializeField] private string isReloadingParam = "IsReloading";
        [Tooltip("Float 0..1: the reload states' Motion Time, so the clip fills exactly Reload Time")]
        [SerializeField] private string reloadProgressParam = "ReloadProgress";

        private PlayerShooting _shooting;
        private PlayerWeaponPose _pose;
        private PlayerSightline _sightline;
        private bool _ready;

        private int _layer = -1;
        private int _weaponType, _isAiming, _isReloading, _reloadProgress;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _shooting = GetComponent<PlayerShooting>();
            _pose = GetComponent<PlayerWeaponPose>();
            _sightline = GetComponent<PlayerSightline>();
            if (animator == null) animator = GetComponentInChildren<Animator>();

            if (animator != null)
            {
                _layer = animator.GetLayerIndex(upperBodyLayer);
                if (_layer < 0)
                    Debug.LogError($"[PlayerUpperBodyAnimation] {name}: the Animator has no '{upperBodyLayer}' layer.", this);
                _weaponType = Param(weaponTypeParam);
                _isAiming = Param(isAimingParam);
                _isReloading = Param(isReloadingParam);
                _reloadProgress = Param(reloadProgressParam);
            }
        }

        public override void OnNetworkSpawn()
        {
            if (animator == null)
            {
                Debug.LogError($"[PlayerUpperBodyAnimation] {name}: needs an Animator. No upper-body animation.", this);
                return;
            }
            if (_layer >= 0) animator.SetLayerWeight(_layer, 0f);
            _ready = true;
        }

        private void LateUpdate()
        {
            if (!_ready) return;

            // Fade with the gun coming out / going away.
            float weight = _pose.Out;
            if (_layer >= 0) animator.SetLayerWeight(_layer, weight);

            WeaponDefinition def = _pose.Shown;
            if (def == null) return;

            // Animator: which clips (they apply on the next animation pass).
            if (_weaponType != 0) animator.SetInteger(_weaponType, (int)def.holdType);
            if (_isAiming != 0) animator.SetBool(_isAiming, _pose.IsAimingShown);
            if (_isReloading != 0) animator.SetBool(_isReloading, _shooting.IsReloadingShown);
            if (_reloadProgress != 0) animator.SetFloat(_reloadProgress, _shooting.ReloadProgress);

            PitchChest(weight);
        }

        // ============================================================
        // CHEST
        // ============================================================

        /// <summary>The chest follows part of the look pitch (while the gun is out). The head stays where head aim put it.</summary>
        private void PitchChest(float weight)
        {
            if (spineBones == null || spineBones.Length == 0 || weight <= 0f || !_sightline.IsReady) return;

            Quaternion headBefore = head != null ? head.rotation : Quaternion.identity;
            float pitch = Mathf.Clamp(_sightline.AimPitch * spinePitch, -maxChestPitch, maxChestPitch) * weight;
            TurnSpine(Quaternion.AngleAxis(pitch, animator.transform.right));
            if (head != null) head.rotation = headBefore;
        }

        /// <summary>
        /// Spread a world-space turn evenly over the spine. Each bone turns by a share, and each share
        /// also carries the bones above it, so the chest ends up turned by the whole amount.
        /// </summary>
        private void TurnSpine(Quaternion turn)
        {
            Quaternion step = Quaternion.Slerp(Quaternion.identity, turn, 1f / spineBones.Length);
            foreach (Transform bone in spineBones)
                if (bone != null) bone.rotation = step * bone.rotation;
        }

        // ============================================================
        // HELPERS
        // ============================================================

        /// <summary>Hash of a parameter the Animator has, or 0 (skipped, with a warning) if it doesn't.</summary>
        private int Param(string paramName)
        {
            if (animator.runtimeAnimatorController == null) return 0;
            foreach (var p in animator.parameters)
                if (p.name == paramName) return p.nameHash;

            Debug.LogWarning($"[PlayerUpperBodyAnimation] Animator has no '{paramName}' parameter; it will be skipped.", this);
            return 0;
        }
    }
}
