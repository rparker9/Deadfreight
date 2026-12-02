using System;
using Unity.Netcode;
using UnityEngine;
using Random = UnityEngine.Random;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// The player's gun in hand: whichever PlayerLoadout says (sidearm, long gun, or none). Lives on the Player
    /// prefab; input comes from PlayerInputRouter.
    ///
    /// Owner:  trigger -> predicted ammo/cooldown -> trace or spawn locally (instant feedback) -> RPC to server.
    /// Server: checks sender and seat here, then ShotValidator checks origin, fire rate, ammo and hits
    ///         -> applies damage -> RPC to others so they see the shot.
    /// Every machine raises the events below; PlayerWeaponFx and PlayerWeaponPose turn them into flashes, tracers and kick.
    ///
    /// Hitscan is "client-reported, server-validated", the same idea as PlayerInteraction's reach check:
    /// the shooter says what it hit and the server checks the claim is plausible (near the hitbox,
    /// no wall in the way). It trusts clients more than a competitive shooter would, which is fine for co-op.
    ///
    /// Shooting is first person only (passenger seats are first person; drivers can't shoot), and only aimed down
    /// sights: the trigger does nothing from the hip.
    /// While seated, every cast ignores the vehicle you're in, since your eye is inside it.
    ///
    /// Each carried gun keeps its own magazine: predicted per slot on the owner, and checked per slot on the
    /// server (one ShotValidator per slot, rebuilt when a different gun goes in that slot). Switching guns
    /// drops a reload in progress and puts one gun away before drawing the other.
    ///
    /// Reloading takes rounds from the player's reserve of the gun's calibre (PlayerLoadout). The owner decides
    /// how many when the reload starts (all it needs, or what's left); the server takes them from the reserve
    /// when its own copy of the reload finishes.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(PlayerSyncedState), typeof(PlayerLoadout))]
    public sealed class PlayerShooting : NetworkBehaviour
    {
        private const float MaxCatchUp = 0.25f;      // s, cap on projectile fast-forward

        [Header("References")]
        [Tooltip("Shot origin: the EyePoint on the camera rig's Pitch Pivot (it exists on every machine).")]
        [SerializeField] private EyePoint eye;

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
        private PlayerSyncedState _state;
        private PlayerLoadout _loadout;
        private PlayerRiding _riding;
        private PlayerWeaponFx _fx;   // optional: without it, shots work but show no flash/tracer/impact
        private PlayerAim _aim;          // owner: recoil kicks it
        private PlayerCamera _camera;    // owner: shots aim at what's under its crosshair

        // ---- Synced presentation state (owner writes; PlayerWeaponPose and the animation read it) ----
        private readonly NetworkVariable<bool> _aiming = new(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        private readonly NetworkVariable<bool> _reloading = new(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

        // ---- Owner (predicted) ----
        private readonly int[] _ammo = new int[PlayerLoadout.SlotCount];   // per slot
        private readonly ushort[] _seenSerial = new ushort[PlayerLoadout.SlotCount];
        private int _seenHand = PlayerLoadout.Holstered;
        private ushort _seenHandSerial;
        private WeaponDefinition _seenWeapon;
        private float _nextFireTime;
        private float _reloadEndTime = -1f;
        private float _reloadSeenTime;        // all machines: when this machine saw the current reload start
        private int _reloadFill;              // owner: rounds the current reload will load
        private bool _triggerHeld;
        private bool _semiAutoLatched;
        private float _aimStartTime = float.NegativeInfinity;
        private bool _wasArmed;
        private float _drawEndTime = float.NegativeInfinity;
        private float _drawStartTime;
        private float _holsterStartTime, _holsterEndTime;

        // ---- Server ----
        private readonly ShotValidator[] _validators = new ShotValidator[PlayerLoadout.SlotCount];   // per slot
        private readonly ushort[] _serverSerial = new ushort[PlayerLoadout.SlotCount];
        private int _serverHand = PlayerLoadout.Holstered;

        // ---- Events (for presentation: PlayerWeaponFx, PlayerUpperBodyAnimation, PlayerWeaponPose) ----

        /// <summary>A shot was fired (once per shot, not per pellet): on the owner when it fires,
        /// on everyone else when the server relays it.</summary>
        public event Action Fired;

        /// <summary>A hitscan shot's results, for tracers and impacts. Raised alongside Fired (before it).</summary>
        public event Action<ShotHit[]> HitscanShot;

        /// <summary>A reload started: on the owner when it's pressed, on everyone else when the synced
        /// reloading state arrives. (Like Fired.)</summary>
        public event Action ReloadStarted;

        // ---- For the HUD (owner) ----
        /// <summary>The weapon in hand, or null (holstered). Every machine.</summary>
        public WeaponDefinition Weapon => _loadout.InHandWeapon;
        /// <summary>OWNER: rounds in the magazine of the gun in hand.</summary>
        public int Ammo => _loadout.InHand == PlayerLoadout.Holstered ? 0 : _ammo[_loadout.InHand];
        /// <summary>OWNER: rounds in the magazine of the gun in this slot (WeaponDefinition.Slot), in hand or not.</summary>
        public int AmmoIn(int slot) => slot >= 0 && slot < _ammo.Length ? _ammo[slot] : 0;

        /// <summary>Rounds carried for the gun in hand's calibre (not loaded). Synced from the server.</summary>
        public int Reserve => Weapon != null ? _loadout.Reserve(Weapon.calibre) : 0;
        public bool IsReloading => _reloadEndTime >= 0f;

        /// <summary>OWNER: still raising the gun to aim (blocks firing). Lasts the weapon's ADS Time.</summary>
        public bool IsRaisingToAim => _aiming.Value && Weapon != null && Time.time < _aimStartTime + Weapon.adsTime;

        /// <summary>
        /// OWNER: putting a gun away and/or bringing one up (blocks firing, aiming, reloading). When switching, this
        /// covers both: the old gun goes away, then the new one comes up.
        /// </summary>
        public bool IsDrawing => Time.time < _drawEndTime;

        /// <summary>OWNER: you can change what's in hand (switch or holster). Not mid-reload: finish it first.</summary>
        public bool CanSwitch => !IsReloading;

        /// <summary>
        /// OWNER: the put-away and draw clocks, 0..1 (1 when not happening), for draw/put-away animations to follow,
        /// so a gun's Draw Time alone sets how long each takes. Nothing reads them yet (the body has no draw clips).
        /// </summary>
        public float DrawProgress => Progress(_drawStartTime, _drawEndTime);
        public float HolsterProgress => Progress(_holsterStartTime, _holsterEndTime);

        private static float Progress(float start, float end) =>
            end > start ? Mathf.Clamp01((Time.time - start) / (end - start)) : 1f;

        // ---- For presentation (all machines) ----
        /// <summary>Aiming down sights (synced).</summary>
        public bool IsAiming => _aiming.Value;
        /// <summary>Reloading as everyone sees it: exact on the owner, synced for everyone else.</summary>
        public bool IsReloadingShown => IsOwner ? IsReloading : _reloading.Value;

        /// <summary>
        /// How far through the reload, 0..1, on every machine (counted from when this machine saw it start), and 1
        /// when not reloading. The one reload clock: both reload animations and the reload sounds follow it, so
        /// Reload Time is the only reload duration.
        /// </summary>
        public float ReloadProgress => IsReloadingShown && Weapon != null
            ? Mathf.Clamp01((Time.time - _reloadSeenTime) / Mathf.Max(Weapon.reloadTime, 0.01f))
            : 1f;

        /// <summary>The player's mode (on foot, driver, passenger). Seats are server-written, so this works everywhere.</summary>
        private PlayerMode Mode => _riding != null ? _riding.Mode : PlayerMode.OnFoot;

        /// <summary>Gun out: has a weapon, hands free, and a mode that allows shooting. Works on every machine.</summary>
        public bool IsArmed
        {
            get
            {
                if (Weapon == null) return false;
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
            _state = GetComponent<PlayerSyncedState>();
            _loadout = GetComponent<PlayerLoadout>();
            _loadout.ServerLoadedRounds = slot => _validators[slot] != null ? _validators[slot].Ammo : -1;
            _riding = GetComponent<PlayerRiding>();
            _fx = GetComponent<PlayerWeaponFx>();
            if (_fx == null)
                Debug.LogWarning($"{name}: no PlayerWeaponFx; shots will have no flash, tracers or impacts.", this);
            _aim = GetComponent<PlayerAim>();
            _camera = GetComponent<PlayerCamera>();
            if (eye == null)
                Debug.LogError($"{name}: PlayerShooting has no EyePoint assigned.", this);
        }

        public override void OnNetworkSpawn()
        {
            _reloading.OnValueChanged += OnReloadingChanged;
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
            if (IsServer) ServerTrackGuns();
            if (!IsOwner) return;

            TrackGuns();
            PublishViewState();
            if (Weapon == null)
            {
                _wasArmed = false;
                return;
            }
            int hand = _loadout.InHand;

            bool armed = IsArmed;
            if (armed && !_wasArmed) BeginDraw(Time.time, Weapon);   // hands free again, or drawn from holstered
            else if (!armed && _wasArmed) BeginHolster(Weapon);      // picked something up, took the wheel...
            _wasArmed = armed;

            if (IsReloading && Time.time >= _reloadEndTime)
            {
                _ammo[hand] = Mathf.Min(Weapon.magazineSize, _ammo[hand] + _reloadFill);
                _wasArmed = IsArmed;
                _reloadEndTime = -1f;
            }

            if (!_triggerHeld)
            {
                _semiAutoLatched = false;
                return;
            }

            // Only fires aimed down sights, once the gun is up (never from the hip).
            if (!IsAiming || IsRaisingToAim || _semiAutoLatched || IsReloading || IsDrawing || Time.time < _nextFireTime)
                return;

            if (_ammo[hand] <= 0)
            {
                Reload();
                return;
            }

            if (!Weapon.automatic) _semiAutoLatched = true;
            _nextFireTime = Time.time + Weapon.fireInterval;
            _ammo[hand]--;
            FireLocal();
        }

        // ============================================================
        // INPUT (owner, called by PlayerInputRouter)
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
            if (!IsOwner || Weapon == null || IsReloading || IsDrawing || Ammo >= Weapon.magazineSize) return;
            if (Reserve <= 0) return;   // nothing to load

            // Decided now: the server may take these rounds from the synced reserve before we finish.
            _reloadFill = Mathf.Min(Weapon.magazineSize - Ammo, Reserve);
            _reloadEndTime = Time.time + Weapon.reloadTime;
            _reloadSeenTime = Time.time;
            ReloadServerRpc();
            ReloadStarted?.Invoke();
        }

        // ============================================================
        // GUNS (what's carried and in hand)
        // ============================================================

        /// <summary>
        /// OWNER: a different gun in a slot brings its own magazine. A different gun in hand drops the reload and
        /// the aim, and if the old gun was out it's put away first; the new one is drawn once it's gone (from
        /// holstered, Update's usual draw covers it). Each takes that gun's Draw Time.
        /// </summary>
        private void TrackGuns()
        {
            for (int s = 0; s < PlayerLoadout.SlotCount; s++)
            {
                GunItem gun = _loadout.Get(s);
                if (gun.Serial == _seenSerial[s]) continue;
                _seenSerial[s] = gun.Serial;
                _ammo[s] = gun.Loaded;
            }

            int hand = _loadout.InHand;
            ushort handSerial = hand == PlayerLoadout.Holstered ? (ushort)0 : _loadout.Get(hand).Serial;
            if (hand == _seenHand && handSerial == _seenHandSerial) return;

            WeaponDefinition before = _seenWeapon, now = Weapon;
            _seenHand = hand;
            _seenHandSerial = handSerial;
            _seenWeapon = now;

            _reloadEndTime = -1f;
            if (_aiming.Value) _aiming.Value = false;

            if (before == null || !_wasArmed) return;   // nothing was out to put away
            BeginHolster(before);
            if (now != null) BeginDraw(_holsterEndTime, now);
        }

        private void BeginDraw(float start, WeaponDefinition gun)
        {
            _drawStartTime = start;
            _drawEndTime = start + gun.drawTime;
        }

        private void BeginHolster(WeaponDefinition gun)
        {
            _holsterStartTime = Time.time;
            _holsterEndTime = Time.time + gun.drawTime;
        }

        /// <summary>
        /// SERVER: one validator per slot, rebuilt (with that gun's loaded rounds) whenever a different gun goes in
        /// the slot. Putting a gun away mid-reload cancels its reload, as it does on the owner. A reload that has
        /// run its time is finished here with rounds from the player's reserve.
        /// </summary>
        private void ServerTrackGuns()
        {
            for (int s = 0; s < PlayerLoadout.SlotCount; s++)
            {
                GunItem gun = _loadout.Get(s);
                if (gun.Serial == _serverSerial[s]) continue;
                _serverSerial[s] = gun.Serial;

                WeaponDefinition def = _loadout.WeaponOf(gun);
                _validators[s] = def != null
                    ? new ShotValidator(def, gun.Loaded, originTolerance, hitTolerance, burstAllowance, Time.time)
                    : null;
            }

            int hand = _loadout.InHand;
            if (hand != _serverHand)
            {
                if (_serverHand != PlayerLoadout.Holstered) _validators[_serverHand]?.CancelReload();
                _serverHand = hand;
            }

            // A reload that has run its time takes its rounds from the reserve.
            for (int s = 0; s < PlayerLoadout.SlotCount; s++)
            {
                ShotValidator validator = _validators[s];
                if (validator == null || !validator.ReloadDue(Time.time)) continue;

                WeaponDefinition def = _loadout.WeaponOf(_loadout.Get(s));
                int taken = def != null ? _loadout.ServerTakeAmmo(def.calibre, validator.RoundsMissing) : 0;
                validator.FinishReload(taken);
            }
        }

        /// <summary>SERVER: the validator for the gun in hand, or null.</summary>
        private ShotValidator HandValidator =>
            _loadout.InHand == PlayerLoadout.Holstered ? null : _validators[_loadout.InHand];

        // ============================================================
        // FIRING (owner)
        // ============================================================

        private void FireLocal()
        {
            Vector3 origin = EyePosition;
            Vector3 baseDir = (GetAimPoint() - origin).normalized;
            Transform vehicle = SeatedVehicle();
            int count = Weapon.pelletsPerShot;

            if (Weapon.kind == WeaponDefinition.FireKind.Hitscan)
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
                    ProjectileSystem.Instance.Spawn(Weapon, origin, dirs[i], hitMask, transform, vehicle,
                                                    OwnerClientId, authoritative: false, catchUp: 0f, visualStart);
                }
                FireProjectileServerRpc(origin, dirs);
            }

            Fired?.Invoke();

            if (_aim != null)
                _aim.AddRecoil(-Weapon.recoilPitch, Random.Range(-Weapon.recoilYaw, Weapon.recoilYaw));
        }

        /// <summary>
        /// The point under the crosshair. Shots go from the eye to this point, so they still land
        /// on the crosshair if the camera is ever offset from the eye.
        /// </summary>
        private Vector3 GetAimPoint()
        {
            Transform view = _camera != null && _camera.Camera != null
                ? _camera.Camera.transform
                : eye != null ? eye.transform : transform;
            Vector3 forward = view.forward;

            if (ShotQuery.Cast(view.position, forward, 0f, Weapon.range, hitMask, transform, SeatedVehicle(), out RaycastHit hit) &&
                Vector3.Dot(hit.point - EyePosition, forward) > 0.5f)   // ignore anything between the camera and the eye
                return hit.point;

            return view.position + forward * Weapon.range;
        }

        private Vector3 ApplySpread(Vector3 direction)
        {
            if (Weapon.spreadDegrees <= 0f) return direction;
            Vector2 r = Random.insideUnitCircle * Mathf.Tan(Weapon.spreadDegrees * Mathf.Deg2Rad);
            return (Quaternion.LookRotation(direction) * new Vector3(r.x, r.y, 1f)).normalized;
        }

        private ShotHit TraceHitscan(Vector3 origin, Vector3 direction, Transform vehicle)
        {
            var shot = new ShotHit { Point = origin + direction * Weapon.range, Normal = -direction };
            if (!ShotQuery.Cast(origin, direction, 0f, Weapon.range, hitMask, transform, vehicle, out RaycastHit hit))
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
                if (HandValidator.TryGetHitDamage(origin, hits[i], health, OwnerClientId,
                                               lineOfSightBlockers, transform, vehicle, out DamageInfo damage))
                    health.ServerApplyDamage(damage);
            }

            ServerPushHitBodies(origin, hits, vehicle);
            ShotFxClientsRpc(hits);
        }

        /// <summary>
        /// Shove whatever physics objects the shot hit. Re-casts on the server toward each reported point, so it
        /// pushes what's actually there (ignoring us and our vehicle), not whatever the client claims it hit.
        /// </summary>
        private void ServerPushHitBodies(Vector3 origin, ShotHit[] hits, Transform vehicle)
        {
            if (Weapon.impactImpulse <= 0f) return;

            for (int i = 0; i < hits.Length; i++)
            {
                if (!hits[i].HitSurface) continue;
                Vector3 toPoint = hits[i].Point - origin;
                float distance = toPoint.magnitude;
                if (!(distance > 0.01f)) continue;   // also rejects NaN
                Vector3 direction = toPoint / distance;

                if (ShotQuery.Cast(origin, direction, 0f, distance + 0.1f, hitMask, transform, vehicle, out RaycastHit hit))
                    ImpactPhysics.Push(hit.collider, hit.point, direction, Weapon.impactImpulse);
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
                ProjectileSystem.Instance.Spawn(Weapon, origin, dirs[i], hitMask, transform, vehicle,
                                                OwnerClientId, authoritative: true, catchUp, origin);
            }

            SpawnProjectilesClientsRpc(origin, dirs, catchUp);
        }

        [Rpc(SendTo.Server)]
        private void ReloadServerRpc(RpcParams rpcParams = default)
        {
            if (rpcParams.Receive.SenderClientId != OwnerClientId) return;
            HandValidator?.BeginReload(Time.time);
        }

        // ============================================================
        // SERVER VALIDATION
        // ============================================================

        /// <summary>Who may shoot is checked here; whether the shot is plausible is ShotValidator's job.</summary>
        private bool ServerValidateShot(ulong sender, Vector3 origin, int pelletCount)
        {
            ShotValidator validator = HandValidator;
            if (validator == null || sender != OwnerClientId) return false;
            if (!Mode.CanShoot()) return false;

            switch (validator.CheckShot(origin, EyePosition, pelletCount, Time.time))
            {
                case ShotValidator.Verdict.Accept:
                    return true;
                case ShotValidator.Verdict.RejectAndResync:
                    SyncAmmoOwnerRpc(_loadout.InHand, validator.Ammo);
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
        private void ShotFxClientsRpc(ShotHit[] hits)
        {
            HitscanShot?.Invoke(hits);
            Fired?.Invoke();
        }

        [Rpc(SendTo.NotOwner)]
        private void SpawnProjectilesClientsRpc(Vector3 origin, Vector3[] dirs, float serverCatchUp)
        {
            if (Weapon == null) return;   // they switched away before this arrived

            float catchUp = Mathf.Min(serverCatchUp + (IsServer ? 0f : HalfRttSeconds(NetworkManager.ServerClientId)), MaxCatchUp);
            Vector3 visualStart = MuzzlePosition;
            Transform vehicle = SeatedVehicle();

            for (int i = 0; i < dirs.Length; i++)
                ProjectileSystem.Instance.Spawn(Weapon, origin, dirs[i], hitMask, transform, vehicle,
                                                OwnerClientId, authoritative: false, catchUp, visualStart);

            Fired?.Invoke();
        }

        /// <summary>
        /// Corrects the owner's predicted ammo after the server rejected a shot.
        /// Can be off by one if more shots are in flight; the next reload resyncs it.
        /// </summary>
        [Rpc(SendTo.Owner)]
        private void SyncAmmoOwnerRpc(int slot, int serverAmmo) => _ammo[slot] = serverAmmo;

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