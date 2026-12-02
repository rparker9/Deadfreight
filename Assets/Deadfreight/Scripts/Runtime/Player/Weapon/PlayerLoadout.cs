using System;
using Unity.Netcode;
using UnityEngine;
using Deadfreight.Core;
using Deadfreight.Combat;

namespace Deadfreight.Player
{
    /// <summary>
    /// The guns a player carries: one sidearm and one long gun (fixed slots), and which one is in hand, if any.
    ///
    /// - The slots are SERVER-written: what you carry is the server's decision (starting guns now, the truck's
    ///   gun locker later).
    /// - Which slot is in hand is OWNER-written, so switching feels instant. The server still checks every shot
    ///   against the gun actually in that slot (PlayerShooting).
    ///
    /// Guns are synced as GunItems: a position in the WeaponCatalog plus the rounds in the magazine.
    ///
    /// Also the ammo carried for reloading: a reserve per calibre (SERVER-written, in the catalog's calibre
    /// order), up to each calibre's Max Carried. The starting guns' calibres start full.
    ///
    /// It's the player's IGunCarrier: a GunLocker moves guns and rounds in and out through it. The locker menu's
    /// actions come here as the owner's requests, and the server checks the player is in reach of that locker.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerLoadout : NetBehaviour, IGunCarrier
    {
        /// <summary>InHand when no gun is in hand.</summary>
        public const int Holstered = -1;
        /// <summary>Number of slots (WeaponDefinition.Slot): Sidearm = 0, LongGun = 1.</summary>
        public const int SlotCount = 2;

        [Tooltip("Every weapon in the game. Guns are synced as their position in this list.")]
        [SerializeField] private WeaponCatalog catalog;

        [Header("Starting guns (empty = nothing in that slot)")]
        [SerializeField] private WeaponDefinition startSidearm;
        [SerializeField] private WeaponDefinition startLongGun;

        private const NetworkVariableReadPermission Everyone = NetworkVariableReadPermission.Everyone;

        private readonly NetworkVariable<GunItem> _sidearm =
            new(GunItem.None, Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<GunItem> _longGun =
            new(GunItem.None, Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<int> _inHand =
            new(Holstered, Everyone, NetworkVariableWritePermission.Owner);

        private NetworkList<int> _reserve;    // rounds carried per calibre, catalog order (server-written)

        private bool _drewFirstGun;           // owner: drew a gun once the starting guns arrived

        // ============================================================
        // READ (every machine)
        // ============================================================

        /// <summary>The gun in a slot, or GunItem.None.</summary>
        public GunItem Get(int slot) => slot == (int)WeaponDefinition.Slot.Sidearm ? _sidearm.Value : _longGun.Value;
        public GunItem Get(WeaponDefinition.Slot slot) => Get((int)slot);

        /// <summary>Which slot is in hand, or Holstered.</summary>
        public int InHand => _inHand.Value;

        /// <summary>The weapon in hand, or null (holstered, or that slot is empty).</summary>
        public WeaponDefinition InHandWeapon => InHand == Holstered ? null : WeaponOf(Get(InHand));

        /// <summary>Rounds of this calibre carried for reloading (not counting what's loaded). Every machine.</summary>
        public int Reserve(Calibre calibre)
        {
            int index = catalog != null && calibre != null ? catalog.IndexOf(calibre) : -1;
            return index >= 0 && index < _reserve.Count ? _reserve[index] : 0;
        }

        /// <summary>The weapon a gun is, or null for no gun.</summary>
        public WeaponDefinition WeaponOf(GunItem gun) => gun.IsEmpty || catalog == null ? null : catalog.Get(gun.Weapon);

        public WeaponCatalog Catalog => catalog;

        /// <summary>
        /// SERVER: the rounds actually loaded in a slot's gun right now (the server's magazine count), or -1 if
        /// unknown. Set by PlayerShooting; GunItem.Loaded is only the count when the gun arrived.
        /// </summary>
        internal Func<int, int> ServerLoadedRounds;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake() => _reserve = new NetworkList<int>();

        public override void OnNetworkSpawn()
        {
            if (catalog == null)
            {
                Debug.LogError($"[PlayerLoadout] {name}: no Weapon Catalog, so no guns.", this);
                return;
            }
            if (!IsServer) return;

            _reserve.Clear();
            for (int i = 0; i < catalog.CalibreCount; i++) _reserve.Add(0);

            ServerSetSlot(WeaponDefinition.Slot.Sidearm, startSidearm);
            ServerSetSlot(WeaponDefinition.Slot.LongGun, startLongGun);
            if (startSidearm != null) ServerAddAmmo(startSidearm.calibre, int.MaxValue);
            if (startLongGun != null) ServerAddAmmo(startLongGun.calibre, int.MaxValue);
        }

        /// <summary>OWNER: draw a gun once the starting guns arrive; holster if the gun in hand is taken away.</summary>
        private void Update()
        {
            if (!IsOwner) return;

            if (InHand != Holstered && Get(InHand).IsEmpty)
                _inHand.Value = Holstered;

            if (_drewFirstGun || (Get(0).IsEmpty && Get(1).IsEmpty)) return;
            _drewFirstGun = true;
            if (InHand == Holstered) DrawFirstCarried();
        }

        // ============================================================
        // OWNER: choosing what's in hand
        // ============================================================

        /// <summary>Take this slot's gun in hand. Asking for the one already in hand holsters it.</summary>
        public void Select(WeaponDefinition.Slot slot)
        {
            if (!IsOwner) return;
            int index = (int)slot;

            if (InHand == index) _inHand.Value = Holstered;
            else if (!Get(index).IsEmpty) _inHand.Value = index;
        }

        /// <summary>Switch to the other carried gun, or draw one if holstered.</summary>
        public void Cycle()
        {
            if (!IsOwner) return;

            if (InHand == Holstered)
            {
                DrawFirstCarried();
                return;
            }

            int other = (InHand + 1) % SlotCount;
            if (!Get(other).IsEmpty) _inHand.Value = other;
        }

        /// <summary>The long gun if carried, otherwise the sidearm.</summary>
        private void DrawFirstCarried()
        {
            if (!Get(WeaponDefinition.Slot.LongGun).IsEmpty) _inHand.Value = (int)WeaponDefinition.Slot.LongGun;
            else if (!Get(WeaponDefinition.Slot.Sidearm).IsEmpty) _inHand.Value = (int)WeaponDefinition.Slot.Sidearm;
        }

        // ============================================================
        // SERVER: what's carried
        // ============================================================

        /// <summary>SERVER: put a fully loaded gun in a slot, or empty the slot with null.</summary>
        public void ServerSetSlot(WeaponDefinition.Slot slot, WeaponDefinition weapon) =>
            ServerSetSlot(slot, weapon, weapon != null ? weapon.magazineSize : 0);

        /// <summary>SERVER: put a gun with this many rounds loaded in a slot, or empty the slot with null.</summary>
        public void ServerSetSlot(WeaponDefinition.Slot slot, WeaponDefinition weapon, int loaded)
        {
            if (!RequireServer()) return;
            if (catalog == null) return;

            GunItem gun = GunItem.None;
            if (weapon != null)
            {
                if (weapon.slot != slot)
                {
                    Debug.LogError($"[PlayerLoadout] {name}: '{weapon.name}' is a {weapon.slot}, not a {slot}.", this);
                    return;
                }
                int index = catalog.IndexOf(weapon);
                if (index < 0)
                {
                    Debug.LogError($"[PlayerLoadout] {name}: '{weapon.name}' isn't in the Weapon Catalog.", this);
                    return;
                }
                gun = GunItem.Mint(index, loaded);
            }

            ServerSetGun(slot, gun);
        }

        // ============================================================
        // IGunCarrier (SERVER)
        // ============================================================

        public GunItem ServerGetGun(WeaponDefinition.Slot slot)
        {
            GunItem gun = Get(slot);
            int loaded = ServerLoadedRounds != null ? ServerLoadedRounds((int)slot) : -1;
            if (!gun.IsEmpty && loaded >= 0) gun.Loaded = (byte)Mathf.Clamp(loaded, 0, byte.MaxValue);
            return gun;
        }

        public void ServerSetGun(WeaponDefinition.Slot slot, GunItem gun)
        {
            if (!RequireServer()) return;
            if (slot == WeaponDefinition.Slot.Sidearm) _sidearm.Value = gun;
            else _longGun.Value = gun;
        }

        // ============================================================
        // GUN LOCKER (owner requests, checked on the server)
        // ============================================================

        /// <summary>OWNER: take the gun at this rack place (swapping out what's in its slot).</summary>
        public void RequestLockerTake(GunLocker locker, int rackIndex)
        {
            if (IsOwner && locker != null) LockerTakeServerRpc(locker, rackIndex);
        }

        /// <summary>OWNER: put the gun in this slot into the locker.</summary>
        public void RequestLockerStore(GunLocker locker, WeaponDefinition.Slot slot)
        {
            if (IsOwner && locker != null) LockerStoreServerRpc(locker, (int)slot);
        }

        /// <summary>OWNER: take as much of this calibre (catalog position) as can be carried.</summary>
        public void RequestLockerAmmo(GunLocker locker, int calibreIndex)
        {
            if (IsOwner && locker != null) LockerAmmoServerRpc(locker, calibreIndex);
        }

        [Rpc(SendTo.Server)]
        private void LockerTakeServerRpc(NetworkBehaviourReference lockerRef, int rackIndex, RpcParams rpcParams = default)
        {
            if (ServerUsableLocker(lockerRef, rpcParams, out GunLocker locker)) locker.ServerTake(this, rackIndex);
        }

        [Rpc(SendTo.Server)]
        private void LockerStoreServerRpc(NetworkBehaviourReference lockerRef, int slot, RpcParams rpcParams = default)
        {
            if (slot < 0 || slot >= SlotCount) return;
            if (ServerUsableLocker(lockerRef, rpcParams, out GunLocker locker))
                locker.ServerStore(this, (WeaponDefinition.Slot)slot);
        }

        [Rpc(SendTo.Server)]
        private void LockerAmmoServerRpc(NetworkBehaviourReference lockerRef, int calibreIndex, RpcParams rpcParams = default)
        {
            if (ServerUsableLocker(lockerRef, rpcParams, out GunLocker locker)) locker.ServerTakeAmmo(this, calibreIndex);
        }

        /// <summary>SERVER: sent by this player, about a real locker, and they're standing at it.</summary>
        private bool ServerUsableLocker(NetworkBehaviourReference lockerRef, RpcParams rpcParams, out GunLocker locker)
        {
            locker = null;
            if (rpcParams.Receive.SenderClientId != OwnerClientId) return false;
            if (!lockerRef.TryGet(out locker) || locker == null) return false;
            return locker.InReach(transform.position);
        }

        /// <summary>SERVER: add rounds to the reserve, up to the calibre's Max Carried. Returns how many fit.</summary>
        public int ServerAddAmmo(Calibre calibre, int rounds)
        {
            int index = ServerCalibreIndex(calibre);
            if (index < 0 || rounds <= 0) return 0;

            int added = Mathf.Min(rounds, calibre.maxCarried - _reserve[index]);
            if (added <= 0) return 0;
            _reserve[index] += added;
            return added;
        }

        /// <summary>SERVER: take up to this many rounds from the reserve (for a reload). Returns how many there were.</summary>
        public int ServerTakeAmmo(Calibre calibre, int wanted)
        {
            int index = ServerCalibreIndex(calibre);
            if (index < 0 || wanted <= 0) return 0;

            int taken = Mathf.Min(wanted, _reserve[index]);
            if (taken > 0) _reserve[index] -= taken;
            return taken;
        }

        /// <summary>The calibre's slot in the reserve, or -1 with an error if it isn't in the catalog.</summary>
        private int ServerCalibreIndex(Calibre calibre)
        {
            if (!RequireServer()) return -1;
            if (catalog == null || calibre == null) return -1;

            int index = catalog.IndexOf(calibre);
            if (index < 0 || index >= _reserve.Count)
            {
                Debug.LogError($"[PlayerLoadout] {name}: calibre '{calibre.name}' isn't in the Weapon Catalog.", this);
                return -1;
            }
            return index;
        }

        private void OnValidate()
        {
            if (startSidearm != null && startSidearm.slot != WeaponDefinition.Slot.Sidearm)
                Debug.LogWarning($"[PlayerLoadout] {name}: Start Sidearm '{startSidearm.name}' isn't a sidearm.", this);
            if (startLongGun != null && startLongGun.slot != WeaponDefinition.Slot.LongGun)
                Debug.LogWarning($"[PlayerLoadout] {name}: Start Long Gun '{startLongGun.name}' isn't a long gun.", this);
        }
    }
}
