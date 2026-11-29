using TMPro;
using UnityEngine;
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
    /// </summary>
    public sealed class HUDController : MonoBehaviour
    {
        [Header("UI References")]
        [SerializeField] private GameObject root;
        [SerializeField] private TMP_Text promptText;
        [Tooltip("Optional. Shown separately from the prompt.")]
        [SerializeField] private TMP_Text ammoText;

        private PlayerInteractor _interactor;
        private PlayerWeapon _weapon;

        private void Awake()
        {
            if (root == null) root = gameObject;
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
        }

        private void OnLocalPlayerDespawned()
        {
            _interactor = null;
            _weapon = null;
        }

        private void Update()
        {
            UpdateAmmo();

            if (_interactor == null)
            {
                SetVisible(false);
                return;
            }

            // Build prompt text from current state
            string prompt = BuildPromptText();

            if (string.IsNullOrEmpty(prompt))
            {
                SetVisible(false);
                return;
            }

            promptText.text = prompt;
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

        private string BuildPromptText()
        {
            // Primary action (E key)
            string primary = null;
            if (!string.IsNullOrEmpty(_interactor.ActionPrompt))
                primary = $"E: {_interactor.ActionPrompt}";

            // Secondary action (Q key) - only when holding
            string secondary = null;
            if (_interactor.CanThrow)
                secondary = "Q: Throw";

            // Combine prompts
            if (!string.IsNullOrEmpty(primary) && !string.IsNullOrEmpty(secondary))
                return $"{primary}\n{secondary}";

            if (!string.IsNullOrEmpty(primary))
                return primary;

            if (!string.IsNullOrEmpty(secondary))
                return secondary;

            return null;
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
