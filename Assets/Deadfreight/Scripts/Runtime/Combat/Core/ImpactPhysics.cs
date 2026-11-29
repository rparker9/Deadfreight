using UnityEngine;

namespace Deadfreight.Combat
{
    /// <summary>
    /// SERVER: shots shove physics objects. Pickups and vehicles are simulated on the server and kinematic
    /// on clients, so this only ever moves something on the server; kinematic bodies (every body on a client,
    /// held pickups) are skipped. Players aren't rigidbodies, so they're never pushed.
    /// </summary>
    public static class ImpactPhysics
    {
        /// <param name="impulse">N·s. Speed change = impulse / mass.</param>
        public static void Push(Collider collider, Vector3 point, Vector3 direction, float impulse)
        {
            Rigidbody rb = collider.attachedRigidbody;
            if (rb == null || rb.isKinematic || impulse <= 0f) return;
            rb.AddForceAtPosition(direction * impulse, point, ForceMode.Impulse);
        }
    }
}
