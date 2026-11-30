using System;
using Unity.Netcode;
using UnityEngine;
using Random = UnityEngine.Random;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// The player's gun. Lives on the Player prefab; input comes from PlayerInputController.
    ///
    /// Owner:  trigger -> predicted ammo/cooldown -> trace or spawn locally (instant feedback) -> RPC to server.
    /// Server: checks sender and seat here, then ShotValidator checks origin, fire rate, ammo and hits
    ///         -> applies damage -> RPC to others so they see the shot.
    /// Every machine raises the events below; PlayerWeaponFx and the views turn them into flashes, tracers and kick.
    ///
    /// Hitscan is "client-reported, server-validated", the same idea as PlayerInteractor's reach check:
    /// the shooter says what it hit and the server checks the claim is plausible (near the hitbox,
    /// no wall in the way). It trusts clients more than a competitive shooter would, which is fine for co-op.
    ///
    /// Shooting is first person only (passenger seats are first person; drivers can't shoot).
    /// While seated, every cast ignores the vehicle you're in, since your eye is inside it.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerState))]
    public sealed class PlayerWeapon : NetworkBehaviour
    {
        private const float MaxCatchUp = 0.25f;      // s, cap on projectile fast-forward

        [SerializeField] private WeaponDefinition weapon;

        [Header("References")]
        [Tooltip("Shot origin: the EyePoint on the camera rig's Pitch Pivot (it exists on every machine).")]
        [SerializeField] private EyePoint eye;
        [SerializeField] private PlayerCameraController cameraController;

        [Header("Layers")]
        [Tooltip("What shots can hit: world + Hitbox layer")]
        [SerializeField] private LayerMask hitMask = ~0;
        [Tooltip("Static world only, NOT the Hitbox layer. The server rejects hits that pass through these.")]
        [SerializeField] private LayerMask lineOfSightBlockers = 1;

        [Header("Server Validation")]
        [Tooltip("Allowed gap between the reported origin and the server's view of the eye. " +
                 "Needs headroom for riding a moving vehicle (15 m/s * ~0.15 s ≈ 2.3 m).")]
        [Unit("m")][SerializeField, Min(0f)] private float originTolerance = 3f;
        [Tooltip("Allowed gap between a claimed hit point and the hitbox's position on the server")]
        [Unit("m")][SerializeField, Min(0f)] private float hitTolerance = 1.5f;
        [Tooltip("Extra shots let through at once, for packets that arrive bunched together")]
        [SerializeField, Min(0)] private int burstAllowance = 2;

        // ---- All machines ----
        private PlayerState _state;
        private PlayerSeating _seating;
        private PlayerWeaponFx _fx;   // optional: without it, shots work but show no flash/tracer/impact

        // ---- Synced presentation state (owner writes; the views read it) ----
        private readonly NetworkVariable<bool> _aiming = new(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        private readonly NetworkVariable<bool> _reloading = new(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        // ---- Owner (predicted) ----
        private int _ammo;
        private float _nextFireTime;
        private float _reloadEndTime = -1f;
        private float _reloadSeenTime;        // all machines: when this machine saw the current reload start
        private bool _triggerHeld;
        private bool _semiAutoLatched;
        private float _aimStartTime = float.NegativeInfinity;
        private bool _wasArmed;
        private float _drawEndTime = float.NegativeInfinity;

        // ---- Server ----
        private ShotValidator _validator;

        // ---- Events (for presentation: PlayerWeaponFx, the views, later the first-person arms) ----

        /// <summary>A shot was fired (once per shot, not per pellet): on the owner when it fires,
        /// on everyone else when the server relays it.</summary>
        public event Action Fired;

        /// <summary>A hitscan shot's results, for tracers and impacts. Raised alongside Fired (before it).</summary>
        public event Action<ShotHit[]> HitscanShot;

        /// <summary>A reload started: on the owner when it's pressed, on everyone else when the synced
        /// reloading state arrives. (Like Fired. The first-person arms only listen on the owner.)</summary>
        public event Action ReloadStarted;

        // ---- For the HUD (owner) ----
        public WeaponDefinition Weapon => weapon;
        public int Ammo => _ammo;
        public bool IsReloading => _reloadEndTime >= 0f;

        /// <summary>OWNER: still raising the gun to aim (blocks firing). Lasts the weapon's ADS Time.</summary>
        public bool IsRaisingToAim => _aiming.Value && Time.time < _aimStartTime + weapon.adsTime;

        /// <summary>OWNER: bringing the gun back up after it was put away (blocks firing, aiming, reloading).</summary>
        public bool IsDrawing => Time.time < _drawEndTime;

        // ---- For the views (all machines) ----
        /// <summary>Aiming down sights (synced).</summary>
        public bool IsAiming => _aiming.Value;
        /// <summary>Reloading as everyone sees it: exact on the owner, synced for everyone else.</summary>
        public bool IsReloadingShown => IsOwner ? IsReloading : _reloading.Value;

        /// <summary>
        /// How far through the reload, 0..1, on every machine (counted from when this machine saw it start), and 1
        /// when not reloading. The one reload clock: both reload animations and the reload sounds follow it, so
        /// Reload Time is the only reload duration.
        /// </summary>
        public float ReloadProgress => IsReloadingShown && weapon != null
            ? Mathf.Clamp01((Time.time - _reloadSeenTime) / Mathf.Max(weapon.reloadTime, 0.01f))
            : 1f;

        /// <summary>The player's mode (on foot, driver, passenger). Seats are server-written, so this works everywhere.</summary>
        private PlayerMode Mode => _seating != null ? _seating.Mode : PlayerMode.OnFoot;

        /// <summary>Gun out: has a weapon, hands free, and a mode that allows shooting. Works on every machine.</summary>
        public bool IsArmed
        {
            get
            {
                if (weapon == null) return false;
                if (_state.HeldObject.Value.TryGet(out NetworkObject _)) return false;
                if (!Mode.CanShoot()) return false;
                return true;
            }
        }

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _state = GetComponent<PlayerState>();
            _seating = GetComponent<PlayerSeating>();
            _fx = GetComponent<PlayerWeaponFx>();
            if (_fx == null)
                Debug.LogWarning($"{name}: no PlayerWeaponFx; shots will have no flash, tracers or impacts.", this);
            if (cameraController == null)
                cameraController = GetComponent<PlayerCameraController>();
            if (eye == null)
                Debug.LogError($"{name}: PlayerWeapon has no EyePoint assigned.", this);
        }

        public override void OnNetworkSpawn()
        {
            _reloading.OnValueChanged += OnReloadingChanged;

            if (weapon == null) return;
            _ammo = weapon.magazineSize;

            if (IsServer)
                _validator = new ShotValidator(weapon, originTolerance, hitTolerance, burstAllowance, Time.time);
        }

        public override void OnNetworkDespawn()
        {
            _reloading.OnValueChanged -= OnReloadingChanged;
        }

        /// <summary>Everyone but the owner: a reload started (the owner raised ReloadStarted in Reload()).</summary>
        private void OnReloadingChanged(bool was, bool now)
        {
            if (IsOwner || !now) return;
            _reloadSeenTime = Time.time;
            ReloadStarted?.Invoke();
        }

        private void Update()
        {
            if (!IsOwner || weapon == null) return;
            PublishViewState();

            bool armed = IsArmed;
            if (armed && !_wasArmed) _drawEndTime = Time.time + weapon.drawTime;
            _wasArmed = armed;

            if (IsReloading && Time.time >= _reloadEndTime)
            {
                _ammo = weapon.magazineSize;
                _wasArmed = IsArmed;
                _reloadEndTime = -1f;
            }

            if (!_triggerHeld)
            {
                _semiAutoLatched = false;
                return;
            }

            if (_semiAutoLatched || IsReloading || IsRaisingToAim || IsDrawing || Time.time < _nextFireTime)
                return;

            if (_ammo <= 0)
            {
                Reload();
                return;
            }

            if (!weapon.automatic) _semiAutoLatched = true;
            _nextFireTime = Time.time + weapon.fireInterval;
            _ammo--;
            FireLocal();
        }

        // ============================================================
        // INPUT (owner, called by PlayerInputController)
        // ============================================================

        public void SetTrigger(bool held) => _triggerHeld = held;

        /// <summary>Aim down sights (only while armed).</summary>
        public void SetAiming(bool aiming)
        {
            if (!IsOwner) 
                return;
            bool value = aiming && IsArmed && !IsDrawing && !IsReloading;

            if (_aiming.Value == value) 
                return;
            if (value) 
                _aimStartTime = Time.time;
            _aiming.Value = value;
        }

        public void Reload()
        {
            if (!IsOwner || weapon == null || IsReloading || IsDrawing || _ammo >= weapon.magazineSize) return;
            _reloadEndTime = Time.time + weapon.reloadTime;
            _reloadSeenTime = Time.time;
            ReloadServerRpc();
            ReloadStarted?.Invoke();
        }

        // ============================================================
        // FIRING (owner)
        // ============================================================

        private void FireLocal()
        {
            Vector3 origin = EyePosition;
            Vector3 baseDir = (GetAimPoint() - origin).normalized;
            Transform vehicle = SeatedVehicle();
            int count = weapon.pelletsPerShot;

            if (weapon.kind == WeaponDefinition.FireKind.Hitscan)
            {
                var hits = new ShotHit[count];
                for (int i = 0; i < count; i++)
                    hits[i] = TraceHitscan(origin, ApplySpread(baseDir), vehicle);

                HitscanShot?.Invoke(hits);
                FireHitscanServerRpc(origin, hits);
            }
            else
            {
                var dirs = new Vector3[count];
                Vector3 visualStart = MuzzlePosition;
                for (int i = 0; i < count; i++)
                {
                    dirs[i] = ApplySpread(baseDir);
                    ProjectileSystem.Instance.Spawn(weapon, origin, dirs[i], hitMask, transform, vehicle,
                                                    OwnerClientId, authoritative: false, catchUp: 0f, visualStart);
                }
                FireProjectileServerRpc(origin, dirs);
            }

            Fired?.Invoke();

            if (cameraController != null)
                cameraController.AddRecoil(-weapon.recoilPitch, Random.Range(-weapon.recoilYaw, weapon.recoilYaw));
        }

        /// <summary>
        /// The point under the crosshair. Shots go from the eye to this point, so they still land
        /// on the crosshair if the camera is ever offset from the eye.
        /// </summary>
        private Vector3 GetAimPoint()
        {
            Transform view = cameraController != null && cameraController.Camera != null
                ? cameraController.Camera.transform
                : eye != null ? eye.transform : transform;
            Vector3 forward = view.forward;

            if (ShotQuery.Cast(view.position, forward, 0f, weapon.range, hitMask, transform, SeatedVehicle(), out RaycastHit hit) &&
                Vector3.Dot(hit.point - EyePosition, forward) > 0.5f)   // ignore anything between the camera and the eye
                return hit.point;

            return view.position + forward * weapon.range;
        }

        private Vector3 ApplySpread(Vector3 direction)
        {
            if (weapon.spreadDegrees <= 0f) return direction;
            Vector2 r = Random.insideUnitCircle * Mathf.Tan(weapon.spreadDegrees * Mathf.Deg2Rad);
            return (Quaternion.LookRotation(direction) * new Vector3(r.x, r.y, 1f)).normalized;
        }

        private ShotHit TraceHitscan(Vector3 origin, Vector3 direction, Transform vehicle)
        {
            var shot = new ShotHit { Point = origin + direction * weapon.range, Normal = -direction };
            if (!ShotQuery.Cast(origin, direction, 0f, weapon.range, hitMask, transform, vehicle, out RaycastHit hit))
                return shot;

            shot.HitSurface = true;
            shot.Point = hit.point;
            shot.Normal = hit.normal;

            if (hit.collider.TryGetComponent(out Hitbox hitbox) && hitbox.Owner != null && hitbox.Owner.NetworkObject != null)
            {
                shot.HitTarget = true;
                shot.Target = hitbox.Owner.NetworkObject;
                shot.HitboxIndex = (byte)hitbox.Index;
            }
            return shot;
        }

        // ============================================================
        // RPCs (server)
        // ============================================================

        [Rpc(SendTo.Server)]
        private void FireHitscanServerRpc(Vector3 origin, ShotHit[] hits, RpcParams rpcParams = default)
        {
            if (!ServerValidateShot(rpcParams.Receive.SenderClientId, origin, hits?.Length ?? 0)) return;

            Transform vehicle = SeatedVehicle();
            for (int i = 0; i < hits.Length; i++)
            {
                if (!hits[i].HitTarget) continue;
                if (!hits[i].Target.TryGet(out NetworkObject target) || !target.TryGetComponent(out Health health)) continue;
                if (_validator.TryGetHitDamage(origin, hits[i], health, OwnerClientId,
                                               lineOfSightBlockers, transform, vehicle, out DamageInfo damage))
                    health.ApplyDamage(damage);
            }

            ServerPushHitBodies(origin, hits, vehicle);
            ShotFxRpc(hits);
        }

        /// <summary>
        /// Shove whatever physics objects the shot hit. Re-casts on the server toward each reported point, so it
        /// pushes what's actually there (ignoring us and our vehicle), not whatever the client claims it hit.
        /// </summary>
        private void ServerPushHitBodies(Vector3 origin, ShotHit[] hits, Transform vehicle)
        {
            if (weapon.impactImpulse <= 0f) return;

            for (int i = 0; i < hits.Length; i++)
            {
                if (!hits[i].HitSurface) continue;
                Vector3 toPoint = hits[i].Point - origin;
                float distance = toPoint.magnitude;
                if (!(distance > 0.01f)) continue;   // also rejects NaN
                Vector3 direction = toPoint / distance;

                if (ShotQuery.Cast(origin, direction, 0f, distance + 0.1f, hitMask, transform, vehicle, out RaycastHit hit))
                    ImpactPhysics.Push(hit.collider, hit.point, direction, weapon.impactImpulse);
            }
        }

        [Rpc(SendTo.Server)]
        private void FireProjectileServerRpc(Vector3 origin, Vector3[] dirs, RpcParams rpcParams = default)
        {
            ulong sender = rpcParams.Receive.SenderClientId;
            if (!ServerValidateShot(sender, origin, dirs?.Length ?? 0)) return;

            // The shooter's copy started half a round trip ago: skip ahead to match it.
            float catchUp = Mathf.Min(HalfRttSeconds(sender), MaxCatchUp);
            Transform vehicle = SeatedVehicle();

            for (int i = 0; i < dirs.Length; i++)
            {
                if (!(dirs[i].sqrMagnitude >= 0.5f)) continue;   // not a real direction (also rejects NaN)
                ProjectileSystem.Instance.Spawn(weapon, origin, dirs[i], hitMask, transform, vehicle,
                                                OwnerClientId, authoritative: true, catchUp, origin);
            }

            SpawnProjectilesRpc(origin, dirs, catchUp);
        }

        [Rpc(SendTo.Server)]
        private void ReloadServerRpc(RpcParams rpcParams = default)
        {
            if (_validator == null || rpcParams.Receive.SenderClientId != OwnerClientId) return;
            _validator.BeginReload(Time.time);
        }

        // ============================================================
        // SERVER VALIDATION
        // ============================================================

        /// <summary>Who may shoot is checked here; whether the shot is plausible is ShotValidator's job.</summary>
        private bool ServerValidateShot(ulong sender, Vector3 origin, int pelletCount)
        {
            if (_validator == null || sender != OwnerClientId) return false;
            if (!Mode.CanShoot()) return false;

            switch (_validator.CheckShot(origin, EyePosition, pelletCount, Time.time))
            {
                case ShotValidator.Verdict.Accept:
                    return true;
                case ShotValidator.Verdict.RejectAndResync:
                    SyncAmmoRpc(_validator.Ammo);
                    return false;
                default:
                    return false;
            }
        }

        // ============================================================
        // RPCs (server -> clients)
        // ============================================================

        // NotOwner = everyone except the shooter (the host included, if the host didn't fire).
        [Rpc(SendTo.NotOwner)]
        private void ShotFxRpc(ShotHit[] hits)
        {
            HitscanShot?.Invoke(hits);
            Fired?.Invoke();
        }

        [Rpc(SendTo.NotOwner)]
        private void SpawnProjectilesRpc(Vector3 origin, Vector3[] dirs, float serverCatchUp)
        {
            float catchUp = Mathf.Min(serverCatchUp + (IsServer ? 0f : HalfRttSeconds(NetworkManager.ServerClientId)), MaxCatchUp);
            Vector3 visualStart = MuzzlePosition;
            Transform vehicle = SeatedVehicle();

            for (int i = 0; i < dirs.Length; i++)
                ProjectileSystem.Instance.Spawn(weapon, origin, dirs[i], hitMask, transform, vehicle,
                                                OwnerClientId, authoritative: false, catchUp, visualStart);

            Fired?.Invoke();
        }

        /// <summary>
        /// Corrects the owner's predicted ammo after the server rejected a shot.
        /// Can be off by one if more shots are in flight; the next reload resyncs it.
        /// </summary>
        [Rpc(SendTo.Owner)]
        private void SyncAmmoRpc(int serverAmmo) => _ammo = serverAmmo;

        // ============================================================
        // HELPERS
        // ============================================================

        /// <summary>Owner: keep the synced aiming/reloading in step (NetworkVariables only send on change).</summary>
        private void PublishViewState()
        {
            if (!IsArmed && _aiming.Value) _aiming.Value = false;
            if (_reloading.Value != IsReloading) _reloading.Value = IsReloading;
        }

        /// <summary>Where shots visually start on this machine (the muzzle you see), for projectile visuals.</summary>
        private Vector3 MuzzlePosition => _fx != null ? _fx.MuzzlePosition : EyePosition;

        /// <summary>Where shots start: the eye. Exists on every machine (the view uses it to aim the body's gun).</summary>
        public Vector3 EyePosition => eye.Position;

        /// <summary>The vehicle we're seated in, or null. Seats are server-written, so this works everywhere.</summary>
        private Transform SeatedVehicle()
        {
            if (!_state.IsSeated || !_state.SeatVehicle.Value.TryGet(out NetworkObject vehicle) || vehicle == null)
                return null;
            return vehicle.transform;
        }

        private float HalfRttSeconds(ulong clientId)
        {
            if (clientId == NetworkManager.LocalClientId) return 0f;
            return NetworkManager.NetworkConfig.NetworkTransport.GetCurrentRtt(clientId) * 0.0005f; // ms -> s, halved
        }
    }
}