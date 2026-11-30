using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Deadfreight.Combat;
using Deadfreight.Core;

namespace Deadfreight.Player
{
    /// <summary>
    /// OWNER-ONLY: The single source of input for the local player.
    /// Each frame it reads one PlayerInputFrame, turns the camera, then hands the input to the current
    /// PlayerMode (on foot, driver, passenger), which decides what each key does.
    /// </summary>
    [RequireComponent(typeof(PlayerMotor))]
    public sealed class PlayerInputController : NetworkBehaviour
    {
        private PlayerControls _controls;
        private PlayerMotor _motor;
        private PlayerCameraController _camera;
        private PlayerInteractor _interactor;
        private PlayerSeating _seat;
        private PlayerWeapon _weapon;
        private PlayerLoadout _loadout;

        /// <summary>One scroll swaps once: a trackpad sends many small scrolls in a row.</summary>
        private const float ScrollSwitchCooldown = 0.25f;
        private float _nextScrollSwitch;

        /// <summary>OWNER: the live actions, so the HUD can show what they're bound to. Null until spawned.</summary>
        public InputAction InteractAction => _controls?.Gameplay.Interact;
        public InputAction ThrowAction => _controls?.Gameplay.Throw;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        public override void OnNetworkSpawn()
        {
            if (!IsOwner)
            {
                enabled = false;
                return;
            }

            _motor = GetComponent<PlayerMotor>();
            _camera = GetComponent<PlayerCameraController>();
            _interactor = GetComponent<PlayerInteractor>();
            _seat = GetComponent<PlayerSeating>();
            _weapon = GetComponent<PlayerWeapon>();
            _loadout = GetComponent<PlayerLoadout>();

            _controls = new PlayerControls();
            _controls.Gameplay.Enable();
            _controls.UI.Enable();
            _controls.UI.Pause.performed += OnPausePressed;
            GamePause.Changed += OnPauseChanged;
            MenuFocus.Changed += OnPauseChanged;

            UpdateCursor();
        }

        public override void OnNetworkDespawn() => CleanupInput();
        private void OnDisable() => CleanupInput();

        private void CleanupInput()
        {
            if (_controls == null) return;

            _controls.UI.Pause.performed -= OnPausePressed;
            GamePause.Changed -= OnPauseChanged;
            MenuFocus.Changed -= OnPauseChanged;
            MenuFocus.Set(false);   // a menu can't outlive the player using it
            _controls.Dispose(); // also disables all action maps
            _controls = null;

            SetCursorLocked(false); // back to menus: free the cursor
        }

        // ============================================================
        // PER-FRAME
        // ============================================================

        private void Update()
        {
            if (_controls == null) return;

            // Read input once. Paused, or a menu open = no input at all, but every mode still runs, so the motor
            // keeps applying gravity and deceleration, the trigger lets go, and the vehicle gets "no throttle".
            bool blocked = GamePause.IsPaused || MenuFocus.IsOpen;
            PlayerInputFrame input = blocked ? default : PlayerInputFrame.Read(_controls.Gameplay);

            // Camera first so the interaction raycast uses this frame's view.
            if (!blocked && _camera != null)
                _camera.ApplyLook(input.Look, Time.deltaTime);

            switch (_seat != null ? _seat.Mode : PlayerMode.OnFoot)
            {
                case PlayerMode.OnFoot: UpdateOnFoot(input); break;
                case PlayerMode.Driver: UpdateDriver(input); break;
                case PlayerMode.Passenger: UpdatePassenger(input); break;
            }
        }

        // ============================================================
        // MODES
        // ============================================================

        /// <summary>Walk, use and carry things, shoot (not while carrying or sprinting).</summary>
        private void UpdateOnFoot(in PlayerInputFrame input)
        {
            if (_interactor != null)
            {
                if (input.Interact) _interactor.RequestPrimaryAction();
                if (input.Throw) _interactor.RequestThrow();
            }

            bool carrying = _interactor != null && _interactor.CanThrow;
            UpdateWeaponChoice(input);
            UpdateWeapon(input, allowed: !carrying && !_motor.IsSprinting);

            // Shift: run; held while moving forward, becomes sprint
            _motor.Move(input.Move, Yaw, Pitch, input.Jump, input.Run, input.Crouch, Time.deltaTime);
        }

        /// <summary>WASD drives, Space brakes, Shift is the handbrake (and free look), H toggles the headlights. E gets out. No shooting.</summary>
        private void UpdateDriver(in PlayerInputFrame input)
        {
            if (input.Interact) _seat.RequestExit();
            if (input.Headlights) _seat.RequestToggleHeadlights();
            _seat.SetDriverInput(input.Move.y, input.Move.x, input.Jump, input.Run);
            UpdateWeapon(input, allowed: false);
            StandStill();
        }

        /// <summary>Look and shoot from the seat (any carried gun). E gets out.</summary>
        private void UpdatePassenger(in PlayerInputFrame input)
        {
            if (input.Interact) _seat.RequestExit();
            UpdateWeaponChoice(input);
            UpdateWeapon(input, allowed: true);
            StandStill();
        }

        // ============================================================
        // HELPERS
        // ============================================================

        /// <summary>
        /// Called in every mode, so the trigger and aim always let go when shooting stops being allowed.
        /// </summary>
        private void UpdateWeapon(in PlayerInputFrame input, bool allowed)
        {
            if (_weapon == null) return;
            _weapon.SetTrigger(allowed && input.Fire);
            if (allowed && input.Reload) _weapon.Reload();
            _weapon.SetAiming(allowed && input.Aim);
        }

        /// <summary>
        /// 1: sidearm, 2: long gun (the same key again holsters it), scroll: swap. On foot and as a passenger.
        /// Ignored while the gun can't be changed (mid-reload).
        /// </summary>
        private void UpdateWeaponChoice(in PlayerInputFrame input)
        {
            if (_loadout == null || (_weapon != null && !_weapon.CanSwitch)) return;

            if (input.Sidearm) _loadout.Select(WeaponDefinition.Slot.Sidearm);
            else if (input.LongGun) _loadout.Select(WeaponDefinition.Slot.LongGun);
            else if (input.SwitchWeapon && Time.unscaledTime >= _nextScrollSwitch)
            {
                _nextScrollSwitch = Time.unscaledTime + ScrollSwitchCooldown;
                _loadout.Cycle();
            }
        }

        /// <summary>Seated: no movement, but the motor still runs so it keeps publishing aim.</summary>
        private void StandStill() =>
            _motor.Move(Vector2.zero, Yaw, Pitch, false, false, false, Time.deltaTime);

        private float Yaw => _camera != null ? _camera.WorldYaw : transform.eulerAngles.y;
        private float Pitch => _camera != null ? _camera.PitchDegrees : 0f;

        // ============================================================
        // PAUSE
        // ============================================================

        /// <summary>Esc: closes an open menu (e.g. the gun locker) first, otherwise pauses or unpauses.</summary>
        private void OnPausePressed(InputAction.CallbackContext _)
        {
            if (MenuFocus.IsOpen) MenuFocus.Set(false);
            else GamePause.Toggle();
        }

        // The cursor has one owner: locked while playing, free while paused or out of the game.
        private void OnPauseChanged(bool _) => UpdateCursor();

        /// <summary>Locked while playing; free while paused or while a menu is open.</summary>
        private static void UpdateCursor() => SetCursorLocked(!GamePause.IsPaused && !MenuFocus.IsOpen);

        private static void SetCursorLocked(bool locked)
        {
            Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !locked;
        }
    }
}
