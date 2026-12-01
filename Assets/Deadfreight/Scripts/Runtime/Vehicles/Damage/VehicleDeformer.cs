using UnityEngine;
using Deadfreight.Core;

namespace Deadfreight.Vehicles
{
    /// <summary>
    /// EVERY MACHINE: bends the body meshes to match VehicleDamage.Dents. Visual only; colliders don't change.
    ///
    /// Each rebuild starts from the original mesh and applies every dent, so the result depends only on the dent
    /// list: every machine, and a player who joins late, sees the same shape. For each vertex and each dent:
    ///   push = dent.Direction × dent.Depth × falloff × crumple
    ///   falloff = smoothstep from 1 at the dent's centre to 0 at its radius
    ///   crumple = noise from the vertex's position, so dents look creased rather than perfectly round
    /// Vertices at the same position (split for flat shading or UVs) always move together, so the mesh never tears.
    ///
    /// It also writes how far each vertex was pushed (0..1 of Max Push) into the mesh's UV3 channel (x). The body
    /// damage shader reads it to chip the paint around dents.
    ///
    /// Requires: the body meshes' import setting Read/Write enabled. The body must not move relative to the
    /// vehicle root at runtime (no opening doors yet): each mesh's place on the root is measured once.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class VehicleDeformer : MonoBehaviour
    {
        [Tooltip("The body meshes that dent. Not the wheels or tyres (they spin).")]
        [SerializeField] private MeshFilter[] bodyMeshes = new MeshFilter[0];

        [Tooltip("Furthest any vertex can be pushed (m), however many dents overlap")]
        [Unit("m")][SerializeField, Min(0f)] private float maxPush = 0.3f;

        [Tooltip("How uneven dents are: 0 = smooth round dents, 1 = very creased")]
        [SerializeField, Range(0f, 1f)] private float crumple = 0.4f;

        [Tooltip("Size of the creases (m): smaller = finer wrinkles")]
        [Unit("m")][SerializeField, Min(0.01f)] private float creaseSize = 0.15f;

        private sealed class Part
        {
            public MeshFilter Filter;
            public Mesh Mesh;                // our own copy, so the asset is never changed
            public Vector3[] Original;       // mesh-local
            public Vector3[] OriginalNormals;
            public Vector3[] RootPositions;  // the same vertices, root-local
            public Vector3[] Deformed;       // mesh-local, written each rebuild
            public Vector2[] Damage;         // UV3: x = push 0..1, written each rebuild
            public Matrix4x4 RootToMesh;
        }

        private VehicleDamage _damage;
        private Part[] _parts = new Part[0];
        private bool _dirty;

        // ============================================================
        // LIFECYCLE
        // ============================================================

        private void Awake()
        {
            _damage = GetComponentInParent<VehicleDamage>();
            if (_damage == null)
            {
                Debug.LogError($"[VehicleDeformer] {name}: no VehicleDamage on this vehicle, so nothing will dent.", this);
                enabled = false;
                return;
            }

            if (bodyMeshes.Length == 0)
                Debug.LogError($"[VehicleDeformer] {name}: no Body Meshes assigned, so nothing will dent.", this);

            Transform root = _damage.transform;
            var parts = new System.Collections.Generic.List<Part>();
            foreach (MeshFilter filter in bodyMeshes)
            {
                Part part = MakePart(filter, root);
                if (part != null) parts.Add(part);
            }
            _parts = parts.ToArray();

            _damage.DentsChanged += MarkDirty;
        }

        private void OnDestroy()
        {
            if (_damage != null) _damage.DentsChanged -= MarkDirty;

            foreach (Part part in _parts)
                if (part.Mesh != null) Destroy(part.Mesh);
        }

        private void MarkDirty() => _dirty = true;

        /// <summary>Rebuild at most once a frame, however many dents changed.</summary>
        private void LateUpdate()
        {
            if (!_dirty) return;
            _dirty = false;
            Rebuild();
        }

        private Part MakePart(MeshFilter filter, Transform root)
        {
            if (filter == null)
            {
                Debug.LogError($"[VehicleDeformer] {name}: a Body Meshes element is empty.", this);
                return null;
            }

            Mesh source = filter.sharedMesh;
            if (source == null)
            {
                Debug.LogError($"[VehicleDeformer] {filter.name}: no mesh.", filter);
                return null;
            }
            if (!source.isReadable)
            {
                Debug.LogError($"[VehicleDeformer] {filter.name}: mesh '{source.name}' isn't readable. " +
                               "Turn on Read/Write in its model's import settings.", filter);
                return null;
            }

            Mesh copy = Instantiate(source);
            copy.name = source.name + " (dented)";
            copy.MarkDynamic();
            filter.sharedMesh = copy;

            Matrix4x4 meshToRoot = root.worldToLocalMatrix * filter.transform.localToWorldMatrix;
            Vector3[] original = copy.vertices;
            var rootPositions = new Vector3[original.Length];
            for (int i = 0; i < original.Length; i++)
                rootPositions[i] = meshToRoot.MultiplyPoint3x4(original[i]);

            return new Part
            {
                Filter = filter,
                Mesh = copy,
                Original = original,
                OriginalNormals = copy.normals,
                RootPositions = rootPositions,
                Deformed = new Vector3[original.Length],
                Damage = new Vector2[original.Length],
                RootToMesh = meshToRoot.inverse,
            };
        }

        // ============================================================
        // DEFORMING
        // ============================================================

        private void Rebuild()
        {
            var dents = _damage.Dents;
            int count = dents.Count;

            // Copy once: reading a NetworkList element by element inside the vertex loop is slower.
            var list = new VehicleDent[count];
            for (int d = 0; d < count; d++) list[d] = dents[d];

            float maxPushSqr = maxPush * maxPush;
            float toDamage = maxPush > 0f ? 1f / maxPush : 0f;

            foreach (Part part in _parts)
            {
                for (int v = 0; v < part.Original.Length; v++)
                {
                    Vector3 p = part.RootPositions[v];
                    Vector3 push = Vector3.zero;

                    for (int d = 0; d < count; d++)
                    {
                        VehicleDent dent = list[d];
                        float distance = Vector3.Distance(p, dent.Point);
                        if (distance >= dent.Radius) continue;

                        float t = 1f - distance / dent.Radius;
                        float falloff = t * t * (3f - 2f * t);
                        push += dent.Direction * (dent.Depth * falloff);
                    }

                    if (push != Vector3.zero)
                    {
                        push *= 1f + crumple * Crease(p);
                        if (push.sqrMagnitude > maxPushSqr) push = push.normalized * maxPush;
                        part.Deformed[v] = part.Original[v] + part.RootToMesh.MultiplyVector(push);
                        part.Damage[v] = new Vector2(Mathf.Clamp01(push.magnitude * toDamage), 0f);
                    }
                    else
                    {
                        part.Deformed[v] = part.Original[v];
                        part.Damage[v] = Vector2.zero;
                    }
                }

                part.Mesh.vertices = part.Deformed;
                part.Mesh.SetUVs(3, part.Damage);
                // No dents: the model's own normals, exactly as imported. Dented: shading follows the new shape.
                if (count == 0) part.Mesh.normals = part.OriginalNormals;
                else part.Mesh.RecalculateNormals();
                part.Mesh.RecalculateBounds();
            }
        }

        /// <summary>-1..1 noise from a root-local position: the same on every machine.</summary>
        private float Crease(Vector3 p)
        {
            float s = 1f / creaseSize;
            float a = Mathf.PerlinNoise(p.x * s + 13.1f, p.z * s + 7.3f);
            float b = Mathf.PerlinNoise(p.y * s + 3.7f, p.x * s + 29.9f);
            return (a + b) - 1f;
        }
    }
}
