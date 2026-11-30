using UnityEngine;

namespace Deadfreight.Combat
{
    /// <summary>
    /// A kind of ammunition. Guns that share a calibre share the rounds a player carries for it.
    /// List every calibre in the WeaponCatalog: it's synced as its position there.
    /// </summary>
    [CreateAssetMenu(menuName = "Deadfreight/Calibre")]
    public sealed class Calibre : ScriptableObject
    {
        [Tooltip("Most rounds of this calibre one player can carry (not counting what's loaded in their guns).")]
        [Min(0)] public int maxCarried = 30;
    }
}
