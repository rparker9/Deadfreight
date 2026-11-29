using System;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Deadfreight.Combat;
using Deadfreight.Interaction;
using Deadfreight.Player;
using Unity.Netcode;

namespace Deadfreight.UI
{
    /// <summary>
    /// Displays interaction prompts and ammo for the local player.
    /// Reads state directly from the local PlayerInteractor / PlayerWeapon each frame. Finds them through
    /// LocalPlayer when the local player spawns.
    ///
    /// Each prompt is a row: the icon of the key the action is bound to (from KeyIconSet, looked up through
    /// the live input action, so it follows rebinding) and a label. Primary = Interact (use, pick up, board),
    /// secondary = Throw (only while holding something).
    /// </summary>
    public sealed class HUDController : MonoBehaviour
    {
        /// <summary>One prompt line: key icon + label, under a root that's hidden when unused.</summary>
        [Serializable]
        private struct PromptRow
        {
            public GameObject root;
            public Image icon;
            public TMP_Text label;
        }

        /// <summary>What to show for one action's key: its icon, or its name if there's no icon.</summary>
        private struct KeyHint
        {
            public Sprite Icon;
            public string Name;
        }

        [Header("UI References")]
        [Tooltip("The prompt panel, hidden when there's nothing to prompt")]
        [SerializeField] private GameObject root;
        [SerializeField] private PromptRow primaryRow;
        [SerializeField] private PromptRow secondaryRow;
        [Tooltip("Optional. Shown separately from the prompt.")]
        [SerializeField] private TMP_Text ammoText;

        [Header("Key Icons")]
        [SerializeField] private KeyIconSet keyIcons;

        private PlayerInteractor _interactor;
        private PlayerWeapon _weapon;
        private PlayerInputController _input;

        // Looked up once the player's input exists (bindings don't change while playing yet).
        private bool _keysResolved;
        private KeyHint _interactKey;
        private KeyHint _throwKey;

        private void Awake()
        {
            if (root == null) root = gameObject;
            if (keyIcons == null)
                Debug.LogError("[HUD] No KeyIconSet assigned; prompts will show key names instead of icons.", this);
            SetVisible(false);

            LocalPlayer.Spawned += OnLocalPlayerSpawned;
            LocalPlayer.Despawned += OnLocalPlayerDespawned;
            if (LocalPlayer.Object != null) OnLocalPlayerSpawned(LocalPlayer.Object); // spawned before we woke
        }

        private void OnDestroy()
        {
            LocalPlayer.Spawned -= OnLocalPlayerSpawned;
            LocalPlayer.Despawned -= OnLocalPlayerDespawned;
        }

        private void OnLocalPlayerSpawned(NetworkObject player)
        {
            _interactor = player.GetComponent<PlayerInteractor>();
            _weapon = player.GetComponent<PlayerWeapon>();
            _input = player.GetComponent<PlayerInputController>();
            _keysResolved = false;
        }

        private void OnLocalPlayerDespawned()
        {
            _interactor = null;
            _weapon = null;
            _input = null;
            _keysResolved = false;
        }

        private void Update()
        {
            UpdateAmmo();

            if (_interactor == null)
            {
                SetVisible(false);
                return;
            }

            ResolveKeys();

            string primary = _interactor.ActionPrompt;
            string secondary = _interactor.CanThrow ? "Throw" : null;

            if (string.IsNullOrEmpty(primary) && secondary == null)
            {
                SetVisible(false);
                return;
            }

            ShowRow(primaryRow, _interactKey, primary);
            ShowRow(secondaryRow, _throwKey, secondary);
            SetVisible(true);
        }

        private void UpdateAmmo()
        {
            if (ammoText == null) return;

            bool show = _weapon != null && _weapon.Weapon != null;
            ammoText.gameObject.SetActive(show);
            if (!show) return;

            ammoText.text = _weapon.IsReloading ? "Reloading..." : $"{_weapon.Ammo} / {_weapon.Weapon.magazineSize}";
        }

        // ============================================================
        // PROMPT ROWS
        // ============================================================

        private static void ShowRow(PromptRow row, KeyHint key, string text)
        {
            bool show = !string.IsNullOrEmpty(text);
            if (row.root != null) row.root.SetActive(show);
            if (!show) return;

            bool hasIcon = key.Icon != null;
            if (row.icon != null)
            {
                row.icon.sprite = key.Icon;
                row.icon.enabled = hasIcon;
            }
            if (row.label != null)
                row.label.text = hasIcon ? text : $"[{key.Name}] {text}";
        }

        // ============================================================
        // KEY LOOKUP
        // ============================================================

        /// <summary>
        /// Once the player's input exists (it's created in PlayerInputController.OnNetworkSpawn, which can run
        /// after LocalPlayer fires), look up which key each action is bound to.
        /// </summary>
        private void ResolveKeys()
        {
            if (_keysResolved || _input == null || _input.InteractAction == null) return;

            _interactKey = Resolve(_input.InteractAction);
            _throwKey = Resolve(_input.ThrowAction);
            _keysResolved = true;
        }

        /// <summary>The first keyboard or mouse binding of an action, and its icon.</summary>
        private KeyHint Resolve(InputAction action)
        {
            for (int i = 0; i < action.bindings.Count; i++)
            {
                InputBinding binding = action.bindings[i];
                if (binding.isComposite || binding.isPartOfComposite) continue;

                // Reads the effective path, so overrides (rebinding) are picked up.
                string display = action.GetBindingDisplayString(i, out string device, out string control);
                if (device != "Keyboard" && device != "Mouse") continue;

                Sprite icon = keyIcons != null ? keyIcons.Find(control) : null;
                if (icon == null && keyIcons != null)
                    Debug.LogWarning($"[HUD] No key icon for '{control}' ({action.name}). " +
                                     "Add the sprite to the KeyIconSet, or an alias if it's named differently.", this);

                return new KeyHint { Icon = icon, Name = display };
            }

            Debug.LogWarning($"[HUD] '{action.name}' has no keyboard or mouse binding.", this);
            return new KeyHint { Icon = null, Name = "?" };
        }

        private void SetVisible(bool visible)
        {
            if (root != null)
                root.SetActive(visible);
            else
                gameObject.SetActive(visible);
        }
    }
}
