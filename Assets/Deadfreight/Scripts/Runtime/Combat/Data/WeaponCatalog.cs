using System;
using UnityEngine;

namespace Deadfreight.Combat
{
    /// <summary>
    /// Every weapon and calibre in the game. Each is synced as its position in its list (a gun's GunItem.Weapon,
    /// a player's reserve per calibre), so every machine must have the same lists: it's an asset, never built at
    /// runtime. Add new entries at the end.
    /// </summary>
    [CreateAssetMenu(menuName = "Deadfreight/Weapon Catalog")]
    public sealed class WeaponCatalog : ScriptableObject
    {
        [SerializeField] private WeaponDefinition[] weapons = new WeaponDefinition[0];
        [SerializeField] private Calibre[] calibres = new Calibre[0];

        public int CalibreCount => calibres.Length;

        /// <summary>This calibre's position in the list, or -1 if it isn't listed.</summary>
        public int IndexOf(Calibre calibre) => Array.IndexOf(calibres, calibre);

        /// <summary>The calibre at this position, or null.</summary>
        public Calibre GetCalibre(int index) => index >= 0 && index < calibres.Length ? calibres[index] : null;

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
                else if (weapons[i].calibre != null && IndexOf(weapons[i].calibre) < 0)
                    Debug.LogWarning($"[WeaponCatalog] {name}: '{weapons[i].name}' fires '{weapons[i].calibre.name}', " +
                                     "which isn't in Calibres.", this);
            }
            for (int i = 0; i < calibres.Length; i++)
            {
                if (calibres[i] == null)
                    Debug.LogWarning($"[WeaponCatalog] {name}: calibre {i} is empty.", this);
                else if (Array.IndexOf(calibres, calibres[i]) != i)
                    Debug.LogWarning($"[WeaponCatalog] {name}: calibre '{calibres[i].name}' is listed twice.", this);
            }
        }
    }
}
