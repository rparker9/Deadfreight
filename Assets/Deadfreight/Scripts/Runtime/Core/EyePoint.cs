using UnityEngine;

namespace Deadfreight.Core
{
    /// <summary>
    /// Where something's eyes are, on every machine. Shots, reach and line-of-sight checks start here.
    /// On the Player, put it on the camera rig's Pitch Pivot: PlayerCameraController.SetEyeHeight moves
    /// the rig on every machine, so seats are followed automatically.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class EyePoint : MonoBehaviour
    {
        public Vector3 Position => transform.position;
    }
}
