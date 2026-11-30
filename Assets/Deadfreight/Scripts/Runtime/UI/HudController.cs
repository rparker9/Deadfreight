using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;
using UnityEngine.UI;
using Deadfreight.Combat;
using Deadfreight.Interaction;
using Deadfreight.Player;
using Unity.Netcode;

namespace Deadfreight.UI
{
    /// <summary>
    /// Displays prompts and ammo for the local player. Reads state directly from the local PlayerInteractor /
    /// PlayerWeapon each frame. Finds them through LocalPlayer when the local player spawns.
    ///
    /// Two kinds of prompt, shown separately:
    ///   Target prompt - what you're looking at ("Pick up", "Board"). Shown while you look at it.
    ///   Action hints  - what you can do because of what you're doing ("Get out", "Drop", "Throw").
    ///                   Shown when that changes (you board, you pick something up), then faded out.
    ///
    /// Each prompt row is the icon of the key the action is bound to (KeyIconSet, looked up through the live
    /// input action, so it follows rebinding) and a label.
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

        [Header("Target Prompt (what you're looking at)")]
        [Tooltip("Panel shown while you look at something you can use")]
        [FormerlySerializedAs("root")]
        [SerializeField] private GameObject targetPanel;
        [FormerlySerializedAs("primaryRow")]
        [SerializeField] private PromptRow targetRow;

        [Header("Action Hints (get out, drop, throw)")]
        [Tooltip("Panel for the hints, ideally small and out of the way")]
        [SerializeField] private GameObject hintPanel;
        [Tooltip("On the hint panel, for the fade")]
        [SerializeField] private CanvasGroup hintFade;
        [Tooltip("One row per hint; two is enough for now (Drop + Throw)")]
        [SerializeField] private PromptRow[] hintRows = Array.Empty<PromptRow>();
        [Tooltip("How long hints stay after what you're doing changes")]
        [SerializeField, Min(0f)] private float hintShowTime = 3f;
        [Tooltip("How long they take to fade out")]
        [SerializeField, Min(0.01f)] private float hintFadeTime = 0.5f;

        [Header("Other")]
        [Tooltip("Optional. Shown separately from the prompts.")]
        [SerializeField] private TMP_Text ammoText;
        [SerializeField] private KeyIconSet keyIcons;

        private PlayerInteractor _interactor;
        private PlayerWeapon _weapon;
        private PlayerInputController _input;

        // Looked up once the player's input exists (bindings don't change while playing yet).
        private bool _keysResolved;
        private KeyHint _interactKey;
        private KeyHint _throwKey;

        private ModeContext _hintContext;
        private float _hintAge;
        private bool _warnedTooManyHints;

        private void Awake()
        {
            if (targetPanel == null) Debug.LogError("[HUD] No Target Panel assigned; no prompt for what you look at.", this);
            if (hintPanel == null) Debug.LogError("[HUD] No Hint Panel assigned; no Get out / Drop / Throw hints.", this);
            if (keyIcons == null) Debug.LogError("[HUD] No KeyIconSet assigned; prompts will show key names instead of icons.", this);

            SetActive(targetPanel, false);
            SetActive(hintPanel, false);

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
            _hintContext = ModeContext.None;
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
                SetActive(targetPanel, false);
                SetActive(hintPanel, false);
                return;
            }

            ResolveKeys();
            UpdateTargetPrompt();
            UpdateHints(Time.deltaTime);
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
        // TARGET PROMPT
        // ============================================================

        /// <summary>What you're looking at. (Later: a line from this panel to target.PromptPoint.)</summary>
        private void UpdateTargetPrompt()
        {
            Interactable target = _interactor.LookTarget;
            bool show = target != null;
            SetActive(targetPanel, show);
            if (show) ShowRow(targetRow, _interactKey, target.Verb);
        }

        // ============================================================
        // ACTION HINTS
        // ============================================================

        /// <summary>Shown when what you're doing changes, then faded out.</summary>
        private void UpdateHints(float dt)
        {
            if (_interactor.Context != _hintContext)
            {
                _hintContext = _interactor.Context;
                _hintAge = 0f;
            }
            _hintAge += dt;

            IReadOnlyList<ModeAction> actions = _interactor.ModeActions;
            float alpha = actions.Count == 0 ? 0f : 1f - Mathf.Clamp01((_hintAge - hintShowTime) / hintFadeTime);

            SetActive(hintPanel, alpha > 0f);
            if (alpha <= 0f) return;
            if (hintFade != null) hintFade.alpha = alpha;

            if (actions.Count > hintRows.Length && !_warnedTooManyHints)
            {
                _warnedTooManyHints = true;
                Debug.LogWarning($"[HUD] {actions.Count} action hints but only {hintRows.Length} hint rows; add rows.", this);
            }

            for (int i = 0; i < hintRows.Length; i++)
            {
                if (i < actions.Count) ShowRow(hintRows[i], KeyFor(actions[i].Key), actions[i].Label);
                else ShowRow(hintRows[i], default, null);
            }
        }

        private KeyHint KeyFor(PromptKey key) => key == PromptKey.Throw ? _throwKey : _interactKey;

        // ============================================================
        // ROWS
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

        private static void SetActive(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active) go.SetActive(active);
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
    }
}
