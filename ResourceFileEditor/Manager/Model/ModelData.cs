using System;
using System.Collections.Generic;
using System.Numerics;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// One joint of a model skeleton.
    /// </summary>
    internal sealed class ModelJoint
    {
        public string Name = string.Empty;
        public int Parent = -1;
    }

    /// <summary>
    /// How a material stage combines its texture with the framebuffer.
    /// Mirrors the idMaterial blend modes used by Doom 3 BFG.
    /// </summary>
    internal enum ModelBlendMode
    {
        Opaque,
        AlphaBlend,
        Add,
        Modulate,

        /// <summary>
        /// "blend gl_zero, gl_one_minus_src_color": the framebuffer is
        /// multiplied by (1 - source colour). Dark pixels leave the scene
        /// untouched, so black texture backgrounds do not produce fringes.
        /// Used by tinted glass such as the swann sunglasses.
        /// </summary>
        Darken,

        None
    }

    /// <summary>
    /// A single renderable surface of a model. Positions and normals are stored
    /// in model space (bind pose). MD5 surfaces also keep the four bone indexes
    /// and weights per vertex so the surface can be skinned to an animation.
    /// </summary>
    internal sealed class ModelMesh
    {
        public string Material = string.Empty;
        public Vector3[] Positions = Array.Empty<Vector3>();
        public Vector3[] Normals = Array.Empty<Vector3>();

        /// <summary>Texture coordinates per vertex, read from the packed half floats.</summary>
        public Vector2[] TexCoords = Array.Empty<Vector2>();

        public int[] Indices = Array.Empty<int>();

        /// <summary>
        /// Diffuse texture resolved from the material, or null when the
        /// material or its generated image could not be found.
        /// </summary>
        public ModelTexture? Texture;

        /// <summary>Blend mode of the material stage that provides the texture.</summary>
        public ModelBlendMode BlendMode = ModelBlendMode.Opaque;

        /// <summary>
        /// Alpha cutout threshold (0 disables alpha testing). Used by materials
        /// such as teeth that declare <c>alphaTest</c>.
        /// </summary>
        public float AlphaTest;

        /// <summary>
        /// True for stages that are not lit (no <c>blend diffusemap</c>), such
        /// as muzzle flashes, hair overlays and eye decals.
        /// </summary>
        public bool Unlit;

        /// <summary>
        /// True for muzzle-flash effect surfaces. The engine shows them only
        /// for a fraction of a second after a weapon fires (the material has
        /// an <c>if (time + parm4) ...</c> guard driven by SHADERPARM_TIMEOFFSET),
        /// so the viewer hides them unless an attack/fire clip is playing.
        /// </summary>
        public bool MuzzleFlash;

        /// <summary>
        /// True for a collision/clip surface, i.e. geometry whose material is
        /// the engine's invisible <c>textures/common/collision</c>. Such
        /// surfaces are dropped when the model also has visible geometry, but
        /// are kept for collision-only models so they can still be inspected.
        /// </summary>
        public bool IsCollision;

        /// <summary>Four joint indexes per vertex (MD5 surfaces only).</summary>
        public byte[] JointIndices = Array.Empty<byte>();

        /// <summary>Four joint weights per vertex, 0-255 (MD5 surfaces only).</summary>
        public byte[] JointWeights = Array.Empty<byte>();

        public int VertexCount => Positions.Length;

        public bool HasSkinning =>
            JointIndices.Length == Positions.Length * 4 &&
            JointWeights.Length == Positions.Length * 4;

        public bool HasTexCoords => TexCoords.Length == Positions.Length;

        public int TriangleCount => Indices.Length / 3;

        private bool helperAnalyzed;
        private bool[] helperTriangleMask = Array.Empty<bool>();
        private int helperTriangleCount;

        /// <summary>
        /// Number of triangles that only exist to drive a material deform, such
        /// as the two marker triangles of an <c>eyeBall</c> surface. They are
        /// invisible in the game but show up when rendering the raw bind pose.
        /// </summary>
        public int HelperTriangleCount
        {
            get
            {
                EnsureHelperAnalysis();
                return helperTriangleCount;
            }
        }

        public bool IsHelperTriangle(int triangleIndex)
        {
            EnsureHelperAnalysis();
            return (uint)triangleIndex < (uint)helperTriangleMask.Length && helperTriangleMask[triangleIndex];
        }

        /// <summary>
        /// Detects the marker triangles used by the <c>eyeBall</c> material
        /// deform. Such a surface consists of exactly three disconnected
        /// islands: the eye itself plus two single-triangle islands (origin and
        /// focus points). See R_EyeballDeform in tr_frontend_deform.cpp.
        /// </summary>
        private void EnsureHelperAnalysis()
        {
            if (helperAnalyzed)
            {
                return;
            }
            helperAnalyzed = true;

            int triangleCount = TriangleCount;
            if (triangleCount < 3 || triangleCount > 30)
            {
                return;
            }

            int vertexCount = VertexCount;
            int[] parent = new int[vertexCount];
            for (int i = 0; i < parent.Length; i++)
            {
                parent[i] = i;
            }

            int Find(int vertex)
            {
                while (parent[vertex] != vertex)
                {
                    parent[vertex] = parent[parent[vertex]];
                    vertex = parent[vertex];
                }
                return vertex;
            }

            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int index0 = Indices[triangle * 3];
                int index1 = Indices[triangle * 3 + 1];
                int index2 = Indices[triangle * 3 + 2];
                if ((uint)index0 >= (uint)vertexCount ||
                    (uint)index1 >= (uint)vertexCount ||
                    (uint)index2 >= (uint)vertexCount)
                {
                    return;
                }

                int root0 = Find(index0);
                int root1 = Find(index1);
                int root2 = Find(index2);
                if (root0 != root1)
                {
                    parent[root0] = root1;
                }
                if (root1 != root2)
                {
                    parent[root1] = root2;
                }
            }

            Dictionary<int, List<int>> islands = new Dictionary<int, List<int>>();
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int root = Find(Indices[triangle * 3]);
                if (!islands.TryGetValue(root, out List<int>? list))
                {
                    list = new List<int>();
                    islands.Add(root, list);
                }
                list.Add(triangle);
            }

            if (islands.Count != 3)
            {
                return;
            }

            int singleTriangleIslands = 0;
            foreach (List<int> list in islands.Values)
            {
                if (list.Count == 1)
                {
                    singleTriangleIslands++;
                }
            }

            if (singleTriangleIslands != 2)
            {
                return;
            }

            helperTriangleMask = new bool[triangleCount];
            foreach (List<int> list in islands.Values)
            {
                if (list.Count != 1)
                {
                    continue;
                }
                helperTriangleMask[list[0]] = true;
                helperTriangleCount++;
            }
        }
    }

    /// <summary>
    /// Parsed model ready for rendering. Currently supports the binary MD5
    /// container (.bmd5mesh) and static BRM containers (.blwo, .base).
    /// </summary>
    internal sealed class ModelData
    {
        public string Name = string.Empty;

        /// <summary>Human readable format name, e.g. "MD5" or "Static".</summary>
        public string Format = string.Empty;

        /// <summary>Number of skeleton joints (MD5 only).</summary>
        public int JointCount;

        /// <summary>Skeleton joints in file order (MD5 only).</summary>
        public readonly List<ModelJoint> Joints = new List<ModelJoint>();

        /// <summary>
        /// Inverse bind matrices in file order, stored in column-vector layout
        /// (translation in M14/M24/M34). Used as world * inverseBind when skinning.
        /// </summary>
        public Matrix4x4[] InverseBind = Array.Empty<Matrix4x4>();

        /// <summary>
        /// Local joint transforms of the bind pose in file order (MD5 only).
        /// They are needed to attach a second model, such as a head, to a joint
        /// of the body even when no animation is selected.
        /// </summary>
        public JointTransform[] DefaultPose = Array.Empty<JointTransform>();

        public readonly List<ModelMesh> Meshes = new List<ModelMesh>();

        public Vector3 BoundsMin;
        public Vector3 BoundsMax;

        public int VertexCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Meshes.Count; i++)
                {
                    count += Meshes[i].VertexCount;
                }
                return count;
            }
        }

        public int TriangleCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Meshes.Count; i++)
                {
                    count += Meshes[i].TriangleCount;
                }
                return count;
            }
        }

        public bool HasGeometry => TriangleCount > 0;

        /// <summary>
        /// Number of meshes kept only for collision/clip inspection. They have
        /// no drawable material and are rendered as plain grey geometry.
        /// </summary>
        public int CollisionMeshCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Meshes.Count; i++)
                {
                    if (Meshes[i].IsCollision)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// Total number of material-deform helper triangles across all meshes.
        /// </summary>
        public int HelperTriangleCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < Meshes.Count; i++)
                {
                    count += Meshes[i].HelperTriangleCount;
                }
                return count;
            }
        }

        private bool renderBoundsComputed;
        private Vector3 renderBoundsMin;
        private Vector3 renderBoundsMax;

        /// <summary>
        /// Returns bounds suitable for framing the model. The bounds stored in
        /// the file may include animation extents and are often much larger
        /// than the bind pose, so they are only used when the model has no
        /// geometry of its own.
        /// </summary>
        public (Vector3 Min, Vector3 Max) GetRenderBounds()
        {
            if (renderBoundsComputed)
            {
                return (renderBoundsMin, renderBoundsMax);
            }

            Vector3 min = new Vector3(float.PositiveInfinity);
            Vector3 max = new Vector3(float.NegativeInfinity);
            bool any = false;

            void Include(Vector3 position)
            {
                if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                {
                    return;
                }
                min = Vector3.Min(min, position);
                max = Vector3.Max(max, position);
                any = true;
            }

            for (int m = 0; m < Meshes.Count; m++)
            {
                ModelMesh mesh = Meshes[m];
                Vector3[] positions = mesh.Positions;
                if (mesh.HelperTriangleCount > 0)
                {
                    // Deform marker triangles are not part of the visible
                    // surface, so they should not influence framing.
                    int[] indices = mesh.Indices;
                    for (int triangle = 0; triangle + 2 < indices.Length; triangle += 3)
                    {
                        if (mesh.IsHelperTriangle(triangle / 3))
                        {
                            continue;
                        }
                        for (int corner = 0; corner < 3; corner++)
                        {
                            int index = indices[triangle + corner];
                            if ((uint)index < (uint)positions.Length)
                            {
                                Include(positions[index]);
                            }
                        }
                    }
                    continue;
                }

                for (int i = 0; i < positions.Length; i++)
                {
                    Include(positions[i]);
                }
            }

            if (!any)
            {
                Vector3 storedSize = BoundsMax - BoundsMin;
                if (float.IsFinite(storedSize.X) && float.IsFinite(storedSize.Y) && float.IsFinite(storedSize.Z) &&
                    storedSize.LengthSquared() > 1e-6f)
                {
                    min = BoundsMin;
                    max = BoundsMax;
                }
                else
                {
                    min = new Vector3(-32f);
                    max = new Vector3(32f);
                }
            }
            else if ((max - min).LengthSquared() < 1e-6f)
            {
                min -= Vector3.One;
                max += Vector3.One;
            }

            renderBoundsMin = min;
            renderBoundsMax = max;
            renderBoundsComputed = true;
            return (min, max);
        }
    }
}
