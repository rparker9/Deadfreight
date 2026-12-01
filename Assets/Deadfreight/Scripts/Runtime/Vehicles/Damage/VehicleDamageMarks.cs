using UnityEngine;

namespace Deadfreight.Vehicles
{
    /// <summary>
    /// EVERY MACHINE: hands VehicleDamage.Holes to the body and glass shaders. Visual only.
    ///
    /// Each renderer gets the hole list through a MaterialPropertyBlock, on its own object axes but in metres
    /// (the car's meshes are imported at scale 100, so raw object units would make every size in the shader wrong):
    ///   _DamageHoles[i]      = (hit point xyz, mark size), metres
    ///   _DamageHoleDirs[i]   = (shot direction xyz, 0)
    ///   _DamageHoleCount     = how many are in use
    ///   _DamageMetresPerUnit = what the shader multiplies its object-space position by to get metres
    /// The shader decides the look: the body draws a hole, the glass draws a crack. Both are in VehicleDamage.hlsl.
    /// A renderer with both materials (paint + glass) gets one block that both read.
    ///
    /// Assumes each renderer doesn't move relative to the vehicle root and has uniform scale (sizes are scaled
    /// by one factor). A property block also takes the renderer out of SRP Batcher batching; fine for a few
    /// renderers.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class VehicleDamageMarks : MonoBehaviour
    {
        [Tooltip("Every renderer whose material uses the VehicleBody or VehicleGlass shader")]
        [SerializeField] private Renderer[] renderers = new Renderer[0];

        private static readonly int HolesId = Shader.PropertyToID("_DamageHoles");
        private static readonly int DirsId = Shader.PropertyToID("_DamageHoleDirs");
        private static readonly int CountId = Shader.PropertyToID("_DamageHoleCount");
        private static readonly int MetresId = Shader.PropertyToID("_DamageMetresPerUnit");

        private sealed class Target
        {
            public Renderer Renderer;
            public Matrix4x4 RootToObject;
            public float MetresPerUnit;   // object-space units -> metres
        }

        private VehicleDamage _damage;
        private Target[] _targets = new Target[0];
        private MaterialPropertyBlock _block;

        // Always the full shader size: a property block array can't change length once set.
        private readonly Vector4[] _holes = new Vector4[VehicleDamage.HoleSlots];
        private readonly Vector4[] _dirs = new Vector4[VehicleDamage.HoleSlots];
        private bool _dirty;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _damage = GetComponentInParent<VehicleDamage>();
            if (_damage == null)
            {
                Debug.LogError($"[VehicleDamageMarks] {name}: no VehicleDamage on this vehicle, so no holes show.", this);
                enabled = false;
                return;
            }

            if (renderers.Length == 0)
                Debug.LogError($"[VehicleDamageMarks] {name}: no Renderers assigned, so no holes or cracks show.", this);

            _block = new MaterialPropertyBlock();
            Transform root = _damage.transform;

            var targets = new System.Collections.Generic.List<Target>();
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null)
                {
                    Debug.LogError($"[VehicleDamageMarks] {name}: a Renderers element is empty.", this);
                    continue;
                }

                Matrix4x4 rootToObject = renderer.transform.worldToLocalMatrix * root.localToWorldMatrix;
                targets.Add(new Target
                {
                    Renderer = renderer,
                    RootToObject = rootToObject,
                    MetresPerUnit = 1f / Mathf.Max(1e-6f, rootToObject.MultiplyVector(Vector3.forward).magnitude),
                });
            }
            _targets = targets.ToArray();

            _damage.HolesChanged += MarkDirty;
        }

        private void OnDestroy()
        {
            if (_damage != null) _damage.HolesChanged -= MarkDirty;
        }

        private void MarkDirty() => _dirty = true;

        private void LateUpdate()
        {
            if (!_dirty) return;
            _dirty = false;
            Apply();
        }

        // ============================================================
        // APPLYING
        // ============================================================

        private void Apply()
        {
            var holes = _damage.Holes;
            int count = Mathf.Min(holes.Count, VehicleDamage.HoleSlots);

            foreach (Target target in _targets)
            {
                for (int i = 0; i < VehicleDamage.HoleSlots; i++)
                {
                    if (i < count)
                    {
                        VehicleHole hole = holes[i];
                        Vector3 p = target.RootToObject.MultiplyPoint3x4(hole.Point) * target.MetresPerUnit;
                        Vector3 d = target.RootToObject.MultiplyVector(hole.Direction).normalized;
                        _holes[i] = new Vector4(p.x, p.y, p.z, hole.Size);
                        _dirs[i] = new Vector4(d.x, d.y, d.z, 0f);
                    }
                    else
                    {
                        _holes[i] = Vector4.zero;
                        _dirs[i] = Vector4.zero;
                    }
                }

                target.Renderer.GetPropertyBlock(_block);
                _block.SetVectorArray(HolesId, _holes);
                _block.SetVectorArray(DirsId, _dirs);
                _block.SetFloat(CountId, count);
                _block.SetFloat(MetresId, target.MetresPerUnit);
                target.Renderer.SetPropertyBlock(_block);
            }
        }
    }
}
