using Unity.Netcode;
using UnityEngine;
using UnityEngine.Animations.Rigging;

namespace Deadfreight.Player
{
    /// <summary>
    /// EVERY BODY, presentation: turns the head (Multi-Aim rig) toward where the body is looking. Uses
    /// PlayerSightline's aim, the same one the gun follows: exact for you, smoothed synced aim for others.
    /// Seated, it fades out and leaves the head to the animation.
    /// </summary>
    [RequireComponent(typeof(PlayerSyncedState), typeof(PlayerSightline))]
    public sealed class PlayerHeadAim : NetworkBehaviour
    {
        [Header("Rig")]
        [Tooltip("Rig containing a Multi-Aim constraint on the head/neck that targets Head Aim Target")]
        [SerializeField] private Rig lookRig;

        [Header("Targets")]
        [SerializeField] private Transform viewPosition;
        [SerializeField] private Transform headAimTarget;

        [Header("Settings")]
        [SerializeField] private float aimDistance = 10f;

        [Tooltip("How fast head look fades in/out when getting in or out of a seat (per second)")]
        [SerializeField] private float blendSpeed = 4f;

        private PlayerSyncedState _state;
        private PlayerSightline _sightline;

        private void Awake()
        {
            _state = GetComponent<PlayerSyncedState>();
            _sightline = GetComponent<PlayerSightline>();
            if (lookRig == null)
                lookRig = GetComponentInChildren<Rig>();
        }

        public override void OnNetworkSpawn()
        {
            if (lookRig == null || viewPosition == null || headAimTarget == null)
                Debug.LogError($"[PlayerHeadAim] {name}: needs Look Rig, View Position and Head Aim Target. " +
                               "The head won't follow the aim.", this);

            // Anyone who joins while a player is already seated starts with head look off.
            if (lookRig != null) lookRig.weight = _state.IsSeated ? 0f : 1f;
        }

        private void LateUpdate()
        {
            if (viewPosition == null || headAimTarget == null) return;

            // Seated: fade the head look out and leave the head on the animation.
            float targetWeight = _state.IsSeated ? 0f : 1f;
            if (lookRig != null)
                lookRig.weight = Mathf.MoveTowards(lookRig.weight, targetWeight, blendSpeed * Time.deltaTime);

            // The target is used by the rig in the next animation pass.
            headAimTarget.position = viewPosition.position + _sightline.AimRotation * Vector3.forward * aimDistance;
        }
    }
}
