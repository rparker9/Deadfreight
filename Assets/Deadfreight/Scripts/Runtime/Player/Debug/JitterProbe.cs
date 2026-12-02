using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace Deadfreight.Player
{
    /// <summary>
    /// DEBUG TOOL for the local player: an on-screen jitter readout (F4), and a recorder (F5) that writes a few
    /// seconds of per-frame transform data to a CSV in the project's JitterLogs folder, for offline analysis.
    ///
    /// Readout: RMS of each point's second difference (p[n] - 2·p[n-1] + p[n-2]) in mm, split into frames with
    /// and without a physics step. Smooth motion reads ~0; jitter spikes.
    ///
    /// Recorder: every frame, at the end of LateUpdate AND again just before the camera renders (to catch
    /// anything that moves things after all scripts have run), it logs the root, the body model root
    /// (ThirdPersonView), hips, head, right hand and camera: positions in the player root's space, rotations
    /// as world yaw/pitch/roll.
    /// </summary>
    [DefaultExecutionOrder(10000)]   // after everything else in LateUpdate
    [DisallowMultipleComponent]
    public sealed class JitterProbe : MonoBehaviour
    {
        [SerializeField] private PlayerCameraController cameraController;
        [SerializeField] private PlayerAnimator body;
        [Tooltip("Frames averaged in the readout")]
        [SerializeField, Min(10)] private int window = 120;
        [Tooltip("Seconds recorded per F5")]
        [SerializeField, Min(0.5f)] private float recordSeconds = 4f;
        [SerializeField] private Key toggleKey = Key.F4;
        [SerializeField] private Key recordKey = Key.F5;

        // ---- readout ----
        private sealed class Track
        {
            public readonly string Name;
            private Vector3 _p1, _p2;
            private int _count, _i;
            private readonly float[] _sq;
            private readonly bool[] _phys;

            public Track(string name, int window) { Name = name; _sq = new float[window]; _phys = new bool[window]; }

            public void Add(Vector3 p, bool physicsFrame)
            {
                if (_count >= 2)
                {
                    float mm = (p - 2f * _p1 + _p2).magnitude * 1000f;
                    _sq[_i] = mm * mm;
                    _phys[_i] = physicsFrame;
                    _i = (_i + 1) % _sq.Length;
                }
                _p2 = _p1; _p1 = p; _count++;
            }

            public void Rms(out float with, out float without)
            {
                float a = 0f, b = 0f; int na = 0, nb = 0;
                int filled = Mathf.Min(Mathf.Max(0, _count - 2), _sq.Length);
                for (int k = 0; k < filled; k++)
                    if (_phys[k]) { a += _sq[k]; na++; } else { b += _sq[k]; nb++; }
                with = na > 0 ? Mathf.Sqrt(a / na) : 0f;
                without = nb > 0 ? Mathf.Sqrt(b / nb) : 0f;
            }
        }

        private Track _root, _headInRoot, _camInRoot, _headInCam, _handInCam;
        private Transform _model, _hips, _head, _hand;
        private int _physicsSteps;
        private bool _show = true;

        // ---- recorder ----
        private StringBuilder _csv;
        private float _recordEnd;
        private int _frame;
        private int _stepsThisFrame;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private void Awake()
        {
            if (cameraController == null) cameraController = GetComponent<PlayerCameraController>();
            if (body == null) body = GetComponent<PlayerAnimator>();
            Animator animator = GetComponentInChildren<Animator>();
            if (animator != null && animator.isHuman)
            {
                _hips = animator.GetBoneTransform(HumanBodyBones.Hips);
                _head = animator.GetBoneTransform(HumanBodyBones.Head);
                _hand = animator.GetBoneTransform(HumanBodyBones.RightHand);
            }
            _model = body != null ? body.ModelRoot : null;
            if (_head == null || _hips == null || _hand == null || _model == null)
                Debug.LogWarning($"[JitterProbe] {name}: missing humanoid bones or PlayerAnimator.ModelRoot; some columns stay empty.", this);

            _root = new Track("Root (world)", window);
            _headInRoot = new Track("Head (in root)", window);
            _camInRoot = new Track("Camera (in root)", window);
            _headInCam = new Track("Head (in camera)", window);
            _handInCam = new Track("R hand (in camera)", window);
        }

        private void OnEnable() => RenderPipelineManager.beginCameraRendering += OnBeginCamera;
        private void OnDisable() => RenderPipelineManager.beginCameraRendering -= OnBeginCamera;

        private void FixedUpdate() => _physicsSteps++;

        private Camera ActiveCamera()
        {
            Camera cam = cameraController != null ? cameraController.Camera : null;
            return cam != null && cam.isActiveAndEnabled ? cam : null;
        }

        private void LateUpdate()
        {
            Keyboard kb = Keyboard.current;
            if (kb != null && kb[toggleKey].wasPressedThisFrame) _show = !_show;

            Camera cam = ActiveCamera();
            if (cam == null) return;

            _stepsThisFrame = _physicsSteps;
            _physicsSteps = 0;
            bool phys = _stepsThisFrame > 0;

            Transform root = transform, c = cam.transform;
            _root.Add(root.position, phys);
            _camInRoot.Add(root.InverseTransformPoint(c.position), phys);
            if (_head != null)
            {
                _headInRoot.Add(root.InverseTransformPoint(_head.position), phys);
                _headInCam.Add(c.InverseTransformPoint(_head.position), phys);
            }
            if (_hand != null) _handInCam.Add(c.InverseTransformPoint(_hand.position), phys);

            if (kb != null && kb[recordKey].wasPressedThisFrame && _csv == null) StartRecording();
            if (_csv != null) Sample("late", cam);
        }

        /// <summary>Just before this camera renders: catches anything that moved after LateUpdate.</summary>
        private void OnBeginCamera(ScriptableRenderContext context, Camera cam)
        {
            if (_csv == null || cam != ActiveCamera()) return;
            Sample("render", cam);
            if (Time.unscaledTime >= _recordEnd) StopRecording();
        }

        private void StartRecording()
        {
            _csv = new StringBuilder(1 << 20);
            _csv.AppendLine("frame,when,time,dt,physSteps," +
                            Cols("root_world_") + "," + Cols("model_") + "," + Cols("hips_") + "," +
                            Cols("head_") + "," + Cols("rhand_") + "," + Cols("cam_"));
            _recordEnd = Time.unscaledTime + recordSeconds;
            _frame = 0;
            Debug.Log($"[JitterProbe] Recording {recordSeconds} s...", this);
        }

        private static string Cols(string p) => $"{p}x,{p}y,{p}z,{p}yaw,{p}pitch,{p}roll";

        private void StopRecording()
        {
            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "JitterLogs"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"jitter_{System.DateTime.Now:yyyyMMdd_HHmmss}.csv");
            File.WriteAllText(path, _csv.ToString());
            _csv = null;
            Debug.Log($"[JitterProbe] Wrote {path}", this);
        }

        private void Sample(string when, Camera cam)
        {
            Transform root = transform;
            var sb = _csv;
            sb.Append(_frame).Append(',').Append(when).Append(',')
              .Append(F(Time.time)).Append(',').Append(F(Time.deltaTime)).Append(',').Append(_stepsThisFrame);
            WritePose(sb, root, null);          // root in world
            WritePose(sb, _model, root);
            WritePose(sb, _hips, root);
            WritePose(sb, _head, root);
            WritePose(sb, _hand, root);
            WritePose(sb, cam.transform, root);
            sb.AppendLine();
            if (when == "render") _frame++;
        }

        /// <summary>Position (in root space, or world if root is null) in metres, rotation as world yaw/pitch/roll.</summary>
        private static void WritePose(StringBuilder sb, Transform t, Transform root)
        {
            if (t == null) { sb.Append(",,,,,,"); return; }
            Vector3 p = root != null ? root.InverseTransformPoint(t.position) : t.position;
            Vector3 e = t.rotation.eulerAngles;
            sb.Append(',').Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(p.z))
              .Append(',').Append(F(e.y)).Append(',').Append(F(e.x)).Append(',').Append(F(e.z));
        }

        private static string F(float v) => v.ToString("0.######", Inv);

        private void OnGUI()
        {
            if (!_show || ActiveCamera() == null) return;
            GUILayout.BeginArea(new Rect(10, 10, 480, 170), GUI.skin.box);
            GUILayout.Label($"Jitter RMS (mm), last {window} frames: physics step / no step   ({toggleKey} hide, {recordKey} record)");
            Row(_root); Row(_headInRoot); Row(_camInRoot); Row(_headInCam); Row(_handInCam);
            if (_csv != null) GUILayout.Label("RECORDING...");
            GUILayout.EndArea();
        }

        private static void Row(Track t)
        {
            t.Rms(out float a, out float b);
            GUILayout.Label($"{t.Name,-20}  {a,7:0.00}    {b,7:0.00}");
        }
    }
}
