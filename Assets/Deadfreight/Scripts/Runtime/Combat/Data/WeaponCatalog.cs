using System;
using UnityEngine;

namespace Deadfreight.Combat
{
    /// <summary>
    /// Every weapon in the game, in one list. A gun is synced as its position here (GunItem.Weapon), so every
    /// machine must have the same list: it's an asset, never built at runtime. Add new weapons at the end.
    /// </summary>
    [CreateAssetMenu(menuName = "Deadfreight/Weapon Catalog")]
    public sealed class WeaponCatalog : ScriptableObject
    {
        [SerializeField] private WeaponDefinition[] weapons = new WeaponDefinition[0];

        /// <summary>This weapon's position in the list, or -1 if it isn't listed.</summary>
        public int IndexOf(WeaponDefinition weapon) => Array.IndexOf(weapons, weapon);

        /// <summary>The weapon at this position, or null.</summary>
        public WeaponDefinition Get(int index) => index >= 0 && index < weapons.Length ? weapons[index] : null;

        private void OnValidate()
        {
            for (int i = 0; i < weapons.Length; i++)
            {
                if (weapons[i] == null)
                    Debug.LogWarning($"[WeaponCatalog] {name}: element {i} is empty.", this);
                else if (Array.IndexOf(weapons, weapons[i]) != i)
                    Debug.LogWarning($"[WeaponCatalog] {name}: '{weapons[i].name}' is listed twice.", this);
            }
        }
    }
}
