using System;
using Unity.Netcode;
using UnityEngine;

namespace Deadfreight.Combat
{
    /// <summary>
    /// One physical gun, as it's synced: which weapon (its position in the WeaponCatalog), how many rounds are in
    /// its magazine, and a serial that changes whenever a different gun takes its place. Plain data, a few bytes.
    /// </summary>
    public struct GunItem : INetworkSerializable, IEquatable<GunItem>
    {
        /// <summary>Position in the WeaponCatalog, or -1 for no gun.</summary>
        public short Weapon;
        /// <summary>Rounds in the magazine.</summary>
        public byte Loaded;
        /// <summary>Which physical gun this is: a new one gets a new serial, even if it's the same weapon.</summary>
        public ushort Serial;

        public GunItem(short weapon, byte loaded, ushort serial)
        {
            Weapon = weapon;
            Loaded = loaded;
            Serial = serial;
        }

        /// <summary>No gun.</summary>
        public static GunItem None => new(-1, 0, 0);

        private static ushort s_lastSerial;

        /// <summary>
        /// SERVER: a new physical gun (a fresh serial). Every gun anywhere (a player's slot, a locker's rack) comes
        /// from here, so two different guns never share a serial. 0 is kept for "no gun".
        /// </summary>
        public static GunItem Mint(int weapon, int loaded)
        {
            if (++s_lastSerial == 0) s_lastSerial = 1;
            return new GunItem((short)weapon, (byte)Mathf.Clamp(loaded, 0, byte.MaxValue), s_lastSerial);
        }

        // Statics survive Play Mode when domain reload is off; start each session clean.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => s_lastSerial = 0;

        public bool IsEmpty => Weapon < 0;

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref Weapon);
            serializer.SerializeValue(ref Loaded);
            serializer.SerializeValue(ref Serial);
        }

        public bool Equals(GunItem other) => Weapon == other.Weapon && Loaded == other.Loaded && Serial == other.Serial;
        public override bool Equals(object obj) => obj is GunItem other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Weapon, Loaded, Serial);
    }
}
