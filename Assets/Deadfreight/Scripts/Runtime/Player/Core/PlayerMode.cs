namespace Deadfreight.Player
{
    /// <summary>
    /// What the player is doing, which decides what their input does. Comes from the seat they're in
    /// (PlayerSeating.Mode), so it's known on every machine.
    /// Pause is not a mode: it sits on top of any mode and just stops input (see GamePause).
    /// </summary>
    public enum PlayerMode
    {
        OnFoot,     // walk, use and carry things, shoot
        Driver,     // drive, get out. No shooting: hands on the controls.
        Passenger,  // look, shoot, get out
    }

    /// <summary>Rules that more than one system needs, so they're written once.</summary>
    public static class PlayerModeRules
    {
        /// <summary>
        /// Can this mode use a gun at all? Situational blocks (carrying, sprinting, reloading)
        /// are checked on top of this.
        /// </summary>
        public static bool CanShoot(this PlayerMode mode) => mode != PlayerMode.Driver;
    }
}
