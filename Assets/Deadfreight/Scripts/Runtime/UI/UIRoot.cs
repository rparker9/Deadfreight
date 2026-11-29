using UnityEngine;
using Deadfreight.Core;

namespace Deadfreight.UI
{
    public sealed class UIRoot : MonoBehaviour
    {
        [Header("Scene UI (assign in inspector)")]
        [SerializeField] private GameObject _mainMenuCanvas;
        [SerializeField] private GameObject _hudCanvas;
        [SerializeField] private GameObject _pauseCanvas;
        [SerializeField] private GameObject _connectingOverlay;

        public bool IsInGame => _hudCanvas != null && _hudCanvas.activeSelf;

        private void Awake()
        {
            // Fail fast (editor-time wiring is now required).
            if (_pauseCanvas == null)
                Debug.LogWarning("UIRoot: PauseCanvas is not assigned.");
            if (_hudCanvas == null)
                Debug.LogWarning("UIRoot: HudCanvas is not assigned.");
            if (_mainMenuCanvas == null)
                Debug.LogWarning("UIRoot: MainMenuCanvas is not assigned.");
            if (_connectingOverlay == null)
                Debug.LogWarning("UIRoot: ConnectingOverlay is not assigned.");

            GamePause.Changed += OnPauseChanged;
        }

        private void OnDestroy() => GamePause.Changed -= OnPauseChanged;

        private void OnPauseChanged(bool paused) => Set(_pauseCanvas, paused);

        public void ShowMainMenu()
        {
            Set(_mainMenuCanvas, true);
            Set(_hudCanvas, false);
            Set(_pauseCanvas, false);
            // Connecting overlay controlled separately.
        }

        public void ShowInGame()
        {
            Set(_mainMenuCanvas, false);
            Set(_hudCanvas, true);
            Set(_pauseCanvas, false);
        }

        public void ShowConnecting(bool show)
        {
            Set(_connectingOverlay, show);
        }

        private static void Set(GameObject go, bool active)
        {
            if (go != null) go.SetActive(active);
        }
    }
}
