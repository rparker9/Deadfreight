using System.Collections.Generic;
using Unity.Netcode.Components;
using UnityEngine;

namespace Hotshot.Vehicles
{
    /// <summary>
    /// Where a vehicle starts. The only thing that places vehicles (for now): wherever the vehicle sits in the
    /// scene doesn't matter.
    ///
    /// Put it in the scene as a child of the PlayerSpawn, so it keeps its offset from the players wherever the spawn
    /// goes (the LevelBuilder moves it). Its X and Z and its facing (blue arrow) are used. Its height isn't:
    /// the vehicle is dropped onto whatever ground is below, Drop Height above it.
    ///
    /// SERVER: once the vehicle is spawned on the network and there's ground below the spot, the vehicle is
    /// teleported there at rest (the NetworkTransform teleports too, so clients don't see it slide over).
    /// If no ground turns up within Ground Timeout, it logs an error and drops the vehicle here anyway.
    /// </summary>
    public sealed class VehicleSpawn : MonoBehaviour
    {
        [Tooltip("The vehicle this spot places.")]
        [SerializeField] private Vehicle vehicle;

        [Tooltip("Height (m) above the ground the vehicle starts at, so it settles onto its wheels.")]
        [SerializeField, Min(0f)] private float dropHeight = 0.5f;

        [Tooltip("Layers that count as ground.")]
        [SerializeField] private LayerMask groundMask = ~0;

        [Tooltip("How far above and below this spot (m) to look for ground.")]
        [SerializeField, Min(1f)] private float searchRange = 500f;

        [Tooltip("Seconds to wait for ground to exist (the level may still be building) before giving up loudly.")]
        [SerializeField, Min(0f)] private float groundTimeout = 10f;

        // Which spawn is responsible for which vehicle. Static, so it outlives play sessions when Enter Play Mode
        // Options skip the domain reload: cleared on every entry below, and stale entries (destroyed spawns) ignored.
        private static readonly Dictionary<Vehicle, VehicleSpawn> Owners = new();
        private static readonly RaycastHit[] Hits = new RaycastHit[16];

        private bool _done;
        private float _waited;

        /// <summary>True if a VehicleSpawn in the loaded scenes places this vehicle.</summary>
        public static bool HasSpawnFor(Vehicle v) => v != null && Owners.TryGetValue(v, out var spawn) && spawn != null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Owners.Clear();

        private void Awake()
        {
            if (vehicle == null)
            {
                Debug.LogError($"[VehicleSpawn] '{name}': no Vehicle assigned, so nothing will be placed.", this);
                enabled = false;
                return;
            }
            if (Owners.TryGetValue(vehicle, out var other) && other != null && other != this)
                Debug.LogError($"[VehicleSpawn] '{name}': '{vehicle.name}' already has a VehicleSpawn ('{other.name}'). Use one per vehicle.", this);
            else
                Owners[vehicle] = this;

            if (GetComponentInParent<Hotshot.Core.PlayerSpawn>() == null)
                Debug.LogWarning($"[VehicleSpawn] '{name}' isn't a child of the PlayerSpawn, so it won't follow it when the spawn moves.", this);
        }

        private void OnDestroy()
        {
            // Remove by owner, not by vehicle: the vehicle may already be destroyed (and compare as null).
            Vehicle key = null;
            foreach (var pair in Owners)
                if (ReferenceEquals(pair.Value, this)) { key = pair.Key; break; }
            if (!ReferenceEquals(key, null)) Owners.Remove(key);
        }

        private void Update()
        {
            if (_done || !vehicle.IsSpawned || !vehicle.IsServer) return;

            if (TryFindGround(out Vector3 ground))
            {
                Place(ground + Vector3.up * dropHeight);
                return;
            }

            _waited += Time.unscaledDeltaTime;
            if (_waited >= groundTimeout)
            {
                Debug.LogError($"[VehicleSpawn] '{name}': no ground found within {searchRange} m of {transform.position} " +
                               $"after {groundTimeout} s (Ground Mask: {groundMask.value}). Placing '{vehicle.name}' at the spot itself.", this);
                Place(transform.position);
            }
        }

        private bool TryFindGround(out Vector3 point)
        {
            Vector3 top = transform.position + Vector3.up * searchRange;
            int count = Physics.RaycastNonAlloc(top, Vector3.down, Hits, searchRange * 2f, groundMask, QueryTriggerInteraction.Ignore);

            float best = float.MaxValue;
            point = default;
            Rigidbody own = vehicle.Body;
            for (int i = 0; i < count; i++)
            {
                // Skip the vehicle itself (it may be sitting right here) and anything else that moves.
                if (Hits[i].rigidbody != null) continue;
                if (Hits[i].collider.transform.IsChildOf(vehicle.transform)) continue;
                if (Hits[i].distance < best)
                {
                    best = Hits[i].distance;
                    point = Hits[i].point;
                }
            }
            return best < float.MaxValue;
        }

        private void Place(Vector3 position)
        {
            _done = true;
            Quaternion rotation = Quaternion.Euler(0f, transform.eulerAngles.y, 0f);

            // The body has to move too: with interpolation on, physics copies its pose back onto the transform.
            Rigidbody body = vehicle.Body;
            body.position = position;
            body.rotation = rotation;
            if (!body.isKinematic)
            {
                body.linearVelocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }
            vehicle.transform.SetPositionAndRotation(position, rotation);

            // Teleport rather than move, so clients snap instead of interpolating across the map.
            if (vehicle.TryGetComponent(out NetworkTransform netTransform) && netTransform.IsSpawned)
                netTransform.Teleport(position, rotation, vehicle.transform.localScale);
        }

        private void OnDrawGizmos()
        {
            // Rough truck footprint at the spot, plus its facing.
            Gizmos.color = new Color(0.35f, 0.75f, 0.95f);
            Matrix4x4 old = Gizmos.matrix;
            Gizmos.matrix = Matrix4x4.TRS(transform.position, Quaternion.Euler(0f, transform.eulerAngles.y, 0f), Vector3.one);
            Gizmos.DrawWireCube(new Vector3(0f, 1f, 0f), new Vector3(2.2f, 2f, 5f));
            Gizmos.DrawLine(new Vector3(0f, 1f, 0f), new Vector3(0f, 1f, 4f));
            Gizmos.matrix = old;
        }
    }
}
