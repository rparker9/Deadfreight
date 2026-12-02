using Unity.Netcode;
using UnityEngine;
using UnityEngine.Serialization;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// PRESENTATION ONLY, every body on every machine: the gun model in the body's hands and the animation
    /// around it. Reads everything from PlayerWeapon (synced state); nothing here affects where shots go.
    ///
    ///  - The gun spawns in Hand Socket (an empty under the right hand bone, placed by eye in the prefab).
    ///  - The Animator's "Upper Body" layer plays hold / aim / reload clips for the weapon's hold type.
    ///  - Ads: how far into aiming the body is (0..1, eased over the weapon's ADS Time), from the synced state.
    ///  - After animation, the chest follows part of the look pitch, so the shoulders stay near the gun.
    ///    The head is put back afterwards, so head look isn't doubled.
    /// FirstPersonGunPose then places the gun in front of the eyes and puts the hands on it (same on every machine).
    ///
    /// Switching guns: the upper-body layer blends out, the gun model is swapped, then it blends back in.
    /// </summary>
    [DefaultExecutionOrder(50)]   // after animation, before TrueFirstPersonView (100) reads the head
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerWeapon), typeof(TrueFirstPersonView))]
    public sealed class WeaponViewThirdPerson : NetworkBehaviour
    {
        [Header("Body")]
        [SerializeField] private Animator animator;
        [Tooltip("Empty child of the right hand bone. The gun's root (its handle) goes exactly here.")]
        [SerializeField] private Transform handSocket;
        [Tooltip("Spine bones that bend with the look pitch, hips to chest (e.g. Spine, Spine1, Spine2)")]
        [SerializeField] private Transform[] spineBones;
        [SerializeField] private Transform head;

        [Header("Chest")]
        [Tooltip("How much of the look pitch the chest follows while armed, so the shoulders stay near the gun.")]
        [FormerlySerializedAs("ownerSpinePitch")]
        [Range(0f, 1f)] [SerializeField] private float spinePitch = 0.5f;
        [Tooltip("Most the chest bends either way, so extreme looks never fold the body")]
        [Unit("°")] [SerializeField, Range(0f, 90f)] private float maxChestPitch = 40f;
        [Tooltip("How fast the upper-body layer fades in/out (per second)")]
        [SerializeField] private float blendSpeed = 6f;

        [Header("Animator")]
        [SerializeField] private string upperBodyLayer = "Upper Body";
        [Tooltip("Int: 0 rifle, 1 pistol")]
        [SerializeField] private string weaponTypeParam = "WeaponType";
        [SerializeField] private string isAimingParam = "IsAiming";
        [SerializeField] private string isReloadingParam = "IsReloading";
        [Tooltip("Float 0..1: the reload states' Motion Time, so the clip fills exactly Reload Time")]
        [SerializeField] private string reloadProgressParam = "ReloadProgress";

        private PlayerWeapon _weapon;
        private TrueFirstPersonView _eyes;
        private WeaponModel _model;
        private WeaponDefinition _shown;   // the gun whose model is in the hand (null = none)
        private PlayerWeaponFx _fx;
        private bool _ready;

        private int _layer = -1;
        private int _weaponType, _isAiming, _isReloading, _reloadProgress;

        private float _weight;   // upper-body layer weight, 0..1
        private float _ads;      // 0..1

        // ---- For FirstPersonGunPose ----
        public Transform HandSocket => handSocket;
        /// <summary>The gun model in the hand (null = none).</summary>
        public WeaponModel Model => _model;
        /// <summary>The weapon whose model is in the hand (null = none).</summary>
        public WeaponDefinition Shown => _shown;
        /// <summary>Aiming down sights, 0..1, eased over the weapon's ADS Time.</summary>
        public float Ads => _ads;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _weapon = GetComponent<PlayerWeapon>();
            _eyes = GetComponent<TrueFirstPersonView>();
            _fx = GetComponent<PlayerWeaponFx>();
            if (animator == null) animator = GetComponentInChildren<Animator>();

            if (animator != null)
            {
                _layer = animator.GetLayerIndex(upperBodyLayer);
                _weaponType = Param(weaponTypeParam);
                _isAiming = Param(isAimingParam);
                _isReloading = Param(isReloadingParam);
                _reloadProgress = Param(reloadProgressParam);
            }
        }

        public override void OnNetworkSpawn()
        {
            if (animator == null || handSocket == null)
            {
                string missing = animator == null ? "an Animator" : "a Hand Socket (an empty under the right hand bone)";
                Debug.LogError($"[WeaponViewThirdPerson] {name}: needs {missing}. No gun on this body.", this);
                return;
            }
            if (_layer >= 0) animator.SetLayerWeight(_layer, 0f);
            _ready = true;
        }

        private void LateUpdate()
        {
            if (!_ready) return;
            float dt = Time.deltaTime;

            // A different gun in hand: once the old one has blended out, swap the model.
            WeaponDefinition want = _weapon.Weapon;
            if (want != _shown && (_shown == null || _weight <= 0f))
                Show(want);

            WeaponDefinition def = _shown;
            bool armed = _weapon.IsArmed && want == _shown && _model != null;   // false while putting one away
            _weight = Mathf.MoveTowards(_weight, armed ? 1f : 0f, blendSpeed * dt);
            if (_layer >= 0) animator.SetLayerWeight(_layer, _weight);
            if (_model != null) _model.SetVisible(armed);

            if (def == null || _model == null)
            {
                _ads = 0f;
                return;
            }

            bool aiming = armed && _weapon.IsAiming;
            bool reloading = _weapon.IsReloadingShown;
            _ads = Mathf.MoveTowards(_ads, aiming ? 1f : 0f, dt / def.adsTime);

            // Animator: which clips.
            if (_weaponType != 0) animator.SetInteger(_weaponType, (int)def.holdType);
            if (_isAiming != 0) animator.SetBool(_isAiming, aiming);
            if (_isReloading != 0) animator.SetBool(_isReloading, reloading);
            if (_reloadProgress != 0) animator.SetFloat(_reloadProgress, _weapon.ReloadProgress);

            PitchChest();
        }

        /// <summary>Put this gun's model in the hand (null = none).</summary>
        private void Show(WeaponDefinition def)
        {
            if (_model != null) Destroy(_model.gameObject);
            _model = null;
            _shown = def;
            if (def == null) return;

            if (def.modelPrefab == null)
            {
                Debug.LogError($"[WeaponViewThirdPerson] Weapon '{def.name}' has no Model Prefab.", this);
                return;
            }

            _model = WeaponModel.Spawn(def.modelPrefab, handSocket);
            _model.SetVisible(false);
            if (_fx != null) _fx.SetModelMuzzle(_model.Muzzle);
        }

        // ============================================================
        // CHEST
        // ============================================================

        /// <summary>The chest follows part of the look pitch (while armed). The head stays where head look put it.</summary>
        private void PitchChest()
        {
            if (spineBones == null || spineBones.Length == 0 || _weight <= 0f) return;

            Quaternion headBefore = head != null ? head.rotation : Quaternion.identity;
            float pitch = Mathf.Clamp(_eyes.AimPitch * spinePitch, -maxChestPitch, maxChestPitch) * _weight;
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

        /// <summary>Hash of a parameter the Animator has, or 0 (skipped) if it doesn't.</summary>
        private int Param(string paramName)
        {
            if (animator.runtimeAnimatorController == null) return 0;
            foreach (var p in animator.parameters)
                if (p.name == paramName) return p.nameHash;

            Debug.LogWarning($"[WeaponViewThirdPerson] Animator has no '{paramName}' parameter; it will be skipped.", this);
            return 0;
        }
    }
}
