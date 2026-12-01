using Unity.Netcode;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Deadfreight.Core;
using Deadfreight.Combat;

namespace Deadfreight.Player
{
    /// <summary>
    /// OWNER-ONLY, PRESENTATION ONLY: your first-person arms and the gun in their hand.
    /// The arms (FirstPersonArms) play the weapon's clips: bob, aiming, kick, reload and put-away.
    /// This adds sway, the aiming zoom and a sprint pose (the pack has no sprint clips: while sprinting the
    /// run clip plays and the arms are turned down and in about the eye), and keeps the gun on the arms'
    /// hand_item_r bone.
    /// Reads everything from PlayerWeapon; nothing here affects where shots go.
    ///
    /// Arms and gun are drawn by their own overlay camera that sits at the WORLD ORIGIN and copies the main
    /// camera's rotation and field of view. Far from the origin (levels are kilometres wide), 32-bit
    /// positions round to about a millimetre, which makes things 40 cm from your eye shimmer. At the
    /// origin it's exact. It also draws on top of the world, so the gun never clips into walls.
    ///
    /// Switching guns: the arms put the old gun away (their Hide clip) before the new gun's clips and model are
    /// swapped in, starting from its Draw clip. Holstered: the arms stay put away and nothing is drawn.
    ///
    /// Needs: a "ViewModel" layer, Arms Prefab set here, and a Model Prefab and Arms Animations on each weapon.
    /// If any is missing it logs an error and shows nothing for it (shooting still works).
    /// </summary>
    [DefaultExecutionOrder(50)]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerWeapon))]
    public sealed class WeaponViewFirstPerson : NetworkBehaviour
    {
        [SerializeField] private PlayerCameraController cameraController;

        [Header("View Model Camera")]
        [Tooltip("Layer the arms and gun are drawn on. Add it in Tags & Layers; the main camera stops drawing it.")]
        [SerializeField] private string viewModelLayer = "ViewModel";
        [Unit("m")][SerializeField] private float viewModelNearClip = 0.01f;

        [Header("First-Person Arms")]
        [Tooltip("The FPArms prefab (FirstPersonArms on its root)")]
        [SerializeField] private FirstPersonArms armsPrefab;

        [Header("Sprint Pose (on top of the run clip)")]
        [Tooltip("How the arms turn about the eye while sprinting (down, left, roll). Positive X tips the gun down, " +
                 "negative Y swings the muzzle across the body, positive Z cants the top inward.")]
        [Unit("°")][SerializeField] private Vector3 sprintRotation = new(20f, -12f, 15f);
        [Tooltip("Extra move while sprinting (right, up, forward)")]
        [Unit("m")][SerializeField] private Vector3 sprintOffset = new(0f, -0.03f, 0f);
        [Tooltip("Time to blend into and out of the sprint pose")]
        [Unit("s")][SerializeField, Min(0.01f)] private float sprintBlendTime = 0.2f;

        private PlayerWeapon _weapon;
        private PlayerState _state;
        private PlayerAnimator _body;    // gait and stride clock, shared with the head bob and footsteps
        private Camera _camera;          // main camera (your view of the world)
        private Camera _viewCamera;      // draws the arms and gun, at the world origin
        private Transform _muzzleWorld;  // where the gun's muzzle appears in the world (for tracers)
        private int _viewLayer = -1;
        private FirstPersonArms _arms;
        private WeaponModel _model;
        private WeaponDefinition _shown;   // the gun whose clips and model are on the arms (null = none)
        private PlayerWeaponFx _fx;
        private float _baseFov;

        private float _ads;        // 0..1, drives the zoom and steadies the sway
        private float _sprint;     // 0..1, blend into the sprint pose
        private Vector2 _sway;
        private Quaternion _lastViewRotation;
        private bool _hasLastView;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _weapon = GetComponent<PlayerWeapon>();
            _state = GetComponent<PlayerState>();
            _body = GetComponent<PlayerAnimator>();
            _fx = GetComponent<PlayerWeaponFx>();
            if (cameraController == null)
                cameraController = GetComponent<PlayerCameraController>();
        }

        public override void OnNetworkSpawn()
        {
            enabled = false;   // until everything below checks out
            if (!IsOwner || TrueFirstPersonView.IsOn(this)) return;   // true first person (prototype): no arms

            _camera = cameraController != null ? cameraController.Camera : null;
            if (!CanShow()) return;

            _baseFov = _camera.fieldOfView;
            CreateViewCamera();

            _arms = Instantiate(armsPrefab, _viewCamera.transform, false);
            if (!_arms.enabled)   // FirstPersonArms already logged why
            {
                Destroy(_arms.gameObject);
                _arms = null;
                DestroyViewCamera();
                return;
            }
            SetUpViewModel(_arms.gameObject);
            _arms.SetVisible(false);   // until a gun is drawn

            // A point under the MAIN camera that mirrors the muzzle, so tracers start from where you see it.
            _muzzleWorld = new GameObject("View Muzzle (world)").transform;
            _muzzleWorld.SetParent(_camera.transform, false);

            _weapon.Fired += OnFired;
            _weapon.ReloadStarted += OnReloadStarted;
            enabled = true;
        }

        /// <summary>Everything the view needs; logs an error for whatever is missing.</summary>
        private bool CanShow()
        {
            bool ok = true;
            void Fail(string why) { Debug.LogError($"[WeaponViewFirstPerson] {why} No first-person view.", this); ok = false; }

            if (armsPrefab == null) Fail("Arms Prefab is not set.");
            if (_camera == null) Fail("No main camera on the PlayerCameraController.");
            if (_body == null) Fail("No PlayerAnimator (its gait and stride clock drive the arms' walk cycle).");

            _viewLayer = LayerMask.NameToLayer(viewModelLayer);
            if (_viewLayer < 0) Fail($"There is no '{viewModelLayer}' layer (add it in Tags & Layers).");

            return ok;
        }

        public override void OnNetworkDespawn()
        {
            if (_arms == null) return;

            _weapon.Fired -= OnFired;
            _weapon.ReloadStarted -= OnReloadStarted;
            if (_camera != null) _camera.fieldOfView = _baseFov;
            Destroy(_arms.gameObject);   // the gun is its child
            if (_muzzleWorld != null) Destroy(_muzzleWorld.gameObject);
            DestroyViewCamera();
        }

        private void LateUpdate()
        {
            float dt = Time.deltaTime;

            // A different gun in hand: once the arms have put the old one away, swap in the new one.
            WeaponDefinition want = _weapon.Weapon;
            if (want != _shown && (_shown == null || _arms.IsHidden))
                Show(want);

            WeaponDefinition def = _shown;
            if (def == null || _model == null)
            {
                _ads = 0f;
                _arms.SetVisible(false);
                _camera.fieldOfView = _baseFov;
                SyncViewCamera();
                return;
            }

            bool armed = _weapon.IsArmed && want == _shown;   // false while putting the old gun away
            _ads = Mathf.MoveTowards(_ads, armed && _weapon.IsAiming ? 1f : 0f, dt / def.adsTime);

            PoseArms(def, armed, dt);

            _camera.fieldOfView = _baseFov * Mathf.Lerp(1f, def.adsFovMultiplier, Mathf.SmoothStep(0f, 1f, _ads));
            SyncViewCamera();
        }

        /// <summary>
        /// Put this gun on the arms: its clips (from the Draw clip) and its model. Null = nothing in hand.
        /// A weapon missing its model or clips logs an error and shows nothing.
        /// </summary>
        private void Show(WeaponDefinition def)
        {
            if (_model != null) Destroy(_model.gameObject);
            _model = null;
            _shown = def;
            if (def == null) return;

            if (def.modelPrefab == null || def.armsAnimations == null)
            {
                Debug.LogError($"[WeaponViewFirstPerson] Weapon '{def.name}' needs a Model Prefab and Arms Animations.", this);
                return;
            }

            _arms.SetAnimations(def.armsAnimations);
            _model = WeaponModel.Spawn(def.modelPrefab, _arms.GunSocket, castShadows: false);
            SetUpViewModel(_model.gameObject);
            if (_fx != null) _fx.SetModelMuzzle(_model.Muzzle, firstPerson: true, _muzzleWorld);
        }

        private void OnFired() => _arms.PlayFire();
        private void OnReloadStarted() => _arms.PlayReload();

        // ============================================================
        // VIEW MODEL CAMERA
        // ============================================================

        /// <summary>An overlay camera at the world origin that only draws the arms and gun, stacked on the main camera.</summary>
        private void CreateViewCamera()
        {
            var go = new GameObject("ViewModel Camera");
            go.transform.SetPositionAndRotation(Vector3.zero, _camera.transform.rotation);

            _viewCamera = go.AddComponent<Camera>();
            _viewCamera.cullingMask = 1 << _viewLayer;
            _viewCamera.nearClipPlane = viewModelNearClip;
            _viewCamera.farClipPlane = 5f;
            _viewCamera.fieldOfView = _camera.fieldOfView;

            var mainData = _camera.GetUniversalAdditionalCameraData();
            var viewData = _viewCamera.GetUniversalAdditionalCameraData();
            viewData.renderType = CameraRenderType.Overlay;
            viewData.renderShadows = false;
            viewData.renderPostProcessing = mainData.renderPostProcessing;
            mainData.cameraStack.Add(_viewCamera);

            // The main camera stops drawing the view model layer.
            _camera.cullingMask &= ~(1 << _viewLayer);
        }

        private void DestroyViewCamera()
        {
            if (_viewCamera == null) return;
            if (_camera != null)
            {
                _camera.GetUniversalAdditionalCameraData().cameraStack.Remove(_viewCamera);
                _camera.cullingMask |= 1 << _viewLayer;
            }
            Destroy(_viewCamera.gameObject);
        }

        /// <summary>
        /// Arms or gun drawn by the ViewModel camera: put them on its layer, and since they really sit at the
        /// world origin, don't let the world's shadows or light probes there touch them.
        /// </summary>
        private void SetUpViewModel(GameObject go)
        {
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
                r.probeAnchor = _camera.transform;   // sample light probes where you actually are
            }
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = _viewLayer;
        }

        /// <summary>
        /// Runs after the main camera is placed (execution order 50): copy its rotation and FOV, stay at
        /// the origin, and move the world muzzle point to match the gun's muzzle.
        /// </summary>
        private void SyncViewCamera()
        {
            _viewCamera.transform.SetPositionAndRotation(Vector3.zero, _camera.transform.rotation);
            _viewCamera.fieldOfView = _camera.fieldOfView;

            // After the arms are aligned, so the muzzle is where it's drawn this frame.
            if (_model != null && _model.Muzzle != null)
            {
                Transform view = _viewCamera.transform;
                _muzzleWorld.SetLocalPositionAndRotation(
                    view.InverseTransformPoint(_model.Muzzle.position),
                    Quaternion.Inverse(view.rotation) * _model.Muzzle.rotation);
            }
        }

        // ============================================================
        // POSE
        // ============================================================

        /// <summary>
        /// Feed the Animator, keep the gun on the hand bone (live-tunable on the weapon asset),
        /// hide everything once the put-away clip has finished, then line the arms up with the view.
        /// </summary>
        private void PoseArms(WeaponDefinition def, bool armed, float dt)
        {
            bool onFoot = !_state.IsSeated;
            float gait = onFoot ? Mathf.Min(_body.Gait, 2f) : 0f;   // the clips have walk and run; sprint uses run
            _arms.SetState(gait, armed && _weapon.IsAiming, onFoot && _state.IsCrouching.Value, armed, dt);
            _arms.FollowStride(onFoot && _body.IsStepping, _body.StrideCycle, dt);
            _arms.SetReload(_weapon.IsReloading, _weapon.ReloadProgress);
            _arms.SetDrawing(_weapon.DrawProgress, _weapon.HolsterProgress);

            _model.transform.SetLocalPositionAndRotation(def.armsGripPosition, Quaternion.Euler(def.armsGripRotation));

            bool visible = !_arms.IsHidden;
            _arms.SetVisible(visible);
            _model.SetVisible(visible);

            bool sprinting = onFoot && armed && _state.IsSprinting.Value;
            _sprint = Mathf.MoveTowards(_sprint, sprinting ? 1f : 0f, dt / sprintBlendTime);

            if (visible)
            {
                float steady = Mathf.Lerp(1f, def.adsSteadiness, Mathf.SmoothStep(0f, 1f, _ads));
                UpdateSway(def, dt);

                float sprint = Mathf.SmoothStep(0f, 1f, _sprint);
                Quaternion sprintTurn = Quaternion.Euler(sprintRotation * sprint);
                Quaternion sway = Quaternion.Euler(_sway.x * steady, _sway.y * steady, 0f);
                _arms.AlignToView(sprintTurn * sway, sprintOffset * sprint);
            }
            else
            {
                _hasLastView = false;
            }
        }

        /// <summary>Sway: the arms lag behind how fast the view turns (mouse, or the vehicle turning).</summary>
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
