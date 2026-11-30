using UnityEngine;

namespace Deadfreight.Player
{
    /// <summary>
    /// One frame of the local player's input, read once by PlayerInputController.
    /// Plain data: default(PlayerInputFrame) means "no input" (used while paused).
    /// </summary>
    public struct PlayerInputFrame
    {
        public Vector2 Move;      // WASD: walking, or throttle (y) and steer (x) when driving
        public Vector2 Look;      // mouse delta
        public bool Jump;         // held. Brake when driving
        public bool Run;          // held (Shift). Handbrake / free look when driving
        public bool Crouch;       // held
        public bool Interact;     // pressed this frame (E)
        public bool Throw;        // pressed this frame (Q)
        public bool Fire;         // held
        public bool Aim;          // held
        public bool Reload;       // pressed this frame
        public bool Headlights;   // pressed this frame (H). Headlights on/off when driving

        public static PlayerInputFrame Read(PlayerControls.GameplayActions g) => new()
        {
            Move = g.Move.ReadValue<Vector2>(),
            Look = g.Look.ReadValue<Vector2>(),
            Jump = g.Jump.IsPressed(),
            Run = g.Sprint.IsPressed(),
            Crouch = g.Crouch.IsPressed(),
            Interact = g.Interact.triggered,
            Throw = g.Throw.triggered,
            Fire = g.Fire.IsPressed(),
            Aim = g.Aim.IsPressed(),
            Reload = g.Reload.triggered,
            Headlights = g.Headlights.triggered,
        };
    }
}
