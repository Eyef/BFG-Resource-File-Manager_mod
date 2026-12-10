using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// Per-mesh vertex arrays for one evaluated pose. The arrays are either the
    /// bind pose arrays of the model or freshly skinned copies.
    /// </summary>
    internal sealed class ModelPose
    {
        public readonly Vector3[][] Positions;
        public readonly Vector3[][] Normals;

        /// <summary>Evaluated local joint transforms in file order.</summary>
        public JointTransform[] LocalTransforms = Array.Empty<JointTransform>();

        /// <summary>
        /// Evaluated joint world matrices in file order, using the same
        /// column-vector layout as <see cref="ModelData.InverseBind"/>.
        /// </summary>
        public Matrix4x4[] WorldMatrices = Array.Empty<Matrix4x4>();

        /// <summary>Optional bounds of the evaluated pose in model space.</summary>
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public bool HasBounds;

        /// <summary>
        /// True when the vertex arrays were allocated by the evaluator (rather
        /// than being the bind pose arrays of the model), so the next
        /// evaluation of the same model may skin into them again.
        /// </summary>
        internal bool OwnsBuffers;

        public ModelPose(Vector3[][] positions, Vector3[][] normals)
        {
            Positions = positions;
            Normals = normals;
        }
    }

    /// <summary>
    /// Copies the local transform of one body joint to the matching joint of an
    /// attached model. The engine does this for the head so it follows the
    /// body animation (see idActor::CopyJointsFromBodyToHead).
    /// </summary>
    internal readonly struct JointCopy
    {
        public readonly int From;
        public readonly int To;

        public JointCopy(int from, int to)
        {
            From = from;
            To = to;
        }
    }

    /// <summary>
    /// Builds render poses from an MD5 skeleton and an optional animation.
    /// The math follows the engine: local joint matrices are combined down the
    /// parent chain (parent * local in column-vector layout), and each joint is
    /// multiplied by its inverse bind matrix before the vertex weights are
    /// applied. See idMD5Anim::GetFrame / TransformJoints and
    /// idRenderModelMD5::InstantiateDynamicModel.
    /// </summary>
    internal static class PoseEvaluator
    {
        private const float DefaultFrameRate = 24f;

        public static ModelPose CreateBindPose(ModelData model)
        {
            ArgumentNullException.ThrowIfNull(model);

            Vector3[][] positions = new Vector3[model.Meshes.Count][];
            Vector3[][] normals = new Vector3[model.Meshes.Count][];
            for (int i = 0; i < model.Meshes.Count; i++)
            {
                positions[i] = model.Meshes[i].Positions;
                normals[i] = model.Meshes[i].Normals;
            }

            ModelPose pose = new ModelPose(positions, normals);
            if (model.JointCount > 0 && model.DefaultPose.Length >= model.JointCount)
            {
                pose.LocalTransforms = new JointTransform[model.JointCount];
                Array.Copy(model.DefaultPose, pose.LocalTransforms, model.JointCount);
                pose.WorldMatrices = ComputeWorldMatrices(model, pose.LocalTransforms);
            }
            return pose;
        }

        /// <summary>
        /// Evaluates a pose for the given clip. When <paramref name="animation"/>
        /// is null the model default pose is used, which makes it possible to
        /// attach a head to a body that is currently showing its bind pose.
        /// </summary>
        public static ModelPose Evaluate(ModelData model, AnimationData? animation, float timeSeconds,
            IReadOnlyList<JointCopy>? jointCopies = null, ModelPose? copySource = null,
            ModelPose? reuse = null)
        {
            ArgumentNullException.ThrowIfNull(model);

            if (animation != null && animation.JointCount != model.JointCount)
            {
                throw new ArgumentException(
                    "The animation skeleton does not match the model skeleton.", nameof(animation));
            }
            if (model.InverseBind.Length < model.JointCount)
            {
                throw new ArgumentException("The model has no inverse bind pose.", nameof(model));
            }

            int jointCount = model.JointCount;
            if (jointCount == 0)
            {
                return CreateBindPose(model);
            }

            int frameCount = animation != null ? animation.FrameCount : 0;
            if (animation != null && frameCount <= 0)
            {
                throw new ArgumentException("The animation has no frames.", nameof(animation));
            }

            int frame1 = 0;
            int frame2 = 0;
            float fraction = 0f;
            if (animation != null)
            {
                SelectFrames(animation, timeSeconds, out frame1, out frame2, out fraction);
            }

            JointTransform[] localTransforms = new JointTransform[jointCount];
            for (int i = 0; i < jointCount; i++)
            {
                if (animation != null)
                {
                    localTransforms[i] =
                        animation.GetInterpolatedTransform(frame1, frame2, fraction, i);
                }
                else if (i < model.DefaultPose.Length)
                {
                    localTransforms[i] = model.DefaultPose[i];
                }
                else
                {
                    localTransforms[i] = new JointTransform(Quaternion.Identity, Vector3.Zero);
                }
            }

            ApplyJointCopies(localTransforms, jointCopies, copySource);

            Matrix4x4[] worldMatrices = ComputeWorldMatrices(model, localTransforms);

            Matrix4x4[] skinMatrices = new Matrix4x4[jointCount];
            for (int i = 0; i < jointCount; i++)
            {
                skinMatrices[i] = Matrix4x4.Multiply(worldMatrices[i], model.InverseBind[i]);
            }

            // Skinning into the arrays of the previous pose avoids allocating
            // (and later collecting) a few megabytes per animation frame.
            bool canReuse = reuse != null && reuse.OwnsBuffers &&
                reuse.Positions.Length == model.Meshes.Count &&
                reuse.Normals.Length == model.Meshes.Count;
            if (canReuse)
            {
                for (int m = 0; m < model.Meshes.Count; m++)
                {
                    int count = model.Meshes[m].VertexCount;
                    if (reuse!.Positions[m].Length != count || reuse.Normals[m].Length != count)
                    {
                        canReuse = false;
                        break;
                    }
                }
            }

            Vector3[][] positions;
            Vector3[][] normals;
            if (canReuse)
            {
                positions = reuse!.Positions;
                normals = reuse.Normals;
            }
            else
            {
                positions = new Vector3[model.Meshes.Count][];
                normals = new Vector3[model.Meshes.Count][];
                for (int m = 0; m < model.Meshes.Count; m++)
                {
                    int vertexCount = model.Meshes[m].VertexCount;
                    positions[m] = new Vector3[vertexCount];
                    normals[m] = new Vector3[vertexCount];
                }
            }

            for (int m = 0; m < model.Meshes.Count; m++)
            {
                ModelMesh mesh = model.Meshes[m];
                int vertexCount = mesh.VertexCount;
                Vector3[] meshPositions = positions[m];
                Vector3[] meshNormals = normals[m];

                if (!mesh.HasSkinning)
                {
                    Array.Copy(mesh.Positions, meshPositions, vertexCount);
                    Array.Copy(mesh.Normals, meshNormals, vertexCount);
                    continue;
                }

                if (vertexCount >= ParallelSkinningThreshold)
                {
                    const int chunk = 2048;
                    int chunks = (vertexCount + chunk - 1) / chunk;
                    Parallel.For(0, chunks, c =>
                    {
                        int start = c * chunk;
                        SkinRange(mesh, skinMatrices, jointCount, meshPositions, meshNormals,
                            start, Math.Min(vertexCount, start + chunk));
                    });
                }
                else
                {
                    SkinRange(mesh, skinMatrices, jointCount, meshPositions, meshNormals,
                        0, vertexCount);
                }
            }

            ModelPose pose = new ModelPose(positions, normals)
            {
                LocalTransforms = localTransforms,
                WorldMatrices = worldMatrices,
                OwnsBuffers = true
            };

            if (animation != null && animation.Bounds.Count > 0)
            {
                Vector3 min = new Vector3(float.PositiveInfinity);
                Vector3 max = new Vector3(float.NegativeInfinity);
                for (int i = 0; i < animation.Bounds.Count; i++)
                {
                    AnimationBounds bounds = animation.Bounds[i];
                    min = Vector3.Min(min, bounds.Min);
                    max = Vector3.Max(max, bounds.Max);
                }

                if (IsFinite(min) && IsFinite(max) && (max - min).LengthSquared() > 1e-6f)
                {
                    pose.BoundsMin = min;
                    pose.BoundsMax = max;
                    pose.HasBounds = true;
                }
            }

            if (!pose.HasBounds &&
                TryComputeBounds(positions, out Vector3 computedMin, out Vector3 computedMax))
            {
                pose.BoundsMin = computedMin;
                pose.BoundsMax = computedMax;
                pose.HasBounds = true;
            }

            return pose;
        }

        private const int ParallelSkinningThreshold = 6000;

        /// <summary>
        /// Skins the vertices [start, end) of a mesh. Blending the transformed
        /// positions (sum of weight * (matrix * point)) is the same linear
        /// combination as blending the matrices first, but needs far less
        /// arithmetic per vertex.
        /// </summary>
        private static void SkinRange(ModelMesh mesh, Matrix4x4[] skinMatrices, int jointCount,
            Vector3[] meshPositions, Vector3[] meshNormals, int start, int end)
        {
            byte[] jointIndices = mesh.JointIndices;
            byte[] jointWeights = mesh.JointWeights;
            Vector3[] sourcePositions = mesh.Positions;
            Vector3[] sourceNormals = mesh.Normals;

            for (int v = start; v < end; v++)
            {
                Vector3 point = sourcePositions[v];
                Vector3 sourceNormal = sourceNormals[v];
                Vector3 blendedPoint = Vector3.Zero;
                Vector3 blendedNormal = Vector3.Zero;
                bool hasWeight = false;

                int offset = v * 4;
                for (int k = 0; k < 4; k++)
                {
                    float weight = jointWeights[offset + k] * (1f / 255f);
                    if (weight <= 0f)
                    {
                        continue;
                    }

                    int joint = jointIndices[offset + k];
                    if ((uint)joint >= (uint)jointCount)
                    {
                        continue;
                    }

                    ref readonly Matrix4x4 matrix = ref skinMatrices[joint];
                    blendedPoint += TransformPoint(matrix, point) * weight;
                    blendedNormal += TransformDirection(matrix, sourceNormal) * weight;
                    hasWeight = true;
                }

                if (!hasWeight)
                {
                    meshPositions[v] = point;
                    meshNormals[v] = sourceNormal;
                    continue;
                }

                meshPositions[v] = blendedPoint;
                meshNormals[v] = blendedNormal.LengthSquared() > 1e-12f
                    ? Vector3.Normalize(blendedNormal)
                    : sourceNormal;
            }
        }

        private static void ApplyJointCopies(JointTransform[] localTransforms,
            IReadOnlyList<JointCopy>? jointCopies, ModelPose? copySource)
        {
            if (jointCopies == null || copySource == null ||
                copySource.LocalTransforms.Length == 0)
            {
                return;
            }

            JointTransform[] source = copySource.LocalTransforms;
            for (int i = 0; i < jointCopies.Count; i++)
            {
                JointCopy copy = jointCopies[i];
                if ((uint)copy.From >= (uint)source.Length ||
                    (uint)copy.To >= (uint)localTransforms.Length)
                {
                    continue;
                }
                localTransforms[copy.To] = source[copy.From];
            }
        }

        private static Matrix4x4[] ComputeWorldMatrices(ModelData model,
            JointTransform[] localTransforms)
        {
            int jointCount = localTransforms.Length;
            Matrix4x4[] worldMatrices = new Matrix4x4[jointCount];
            for (int i = 0; i < jointCount; i++)
            {
                Matrix4x4 localMatrix = CreateJointMatrix(
                    localTransforms[i].Rotation, localTransforms[i].Translation);

                int parent = i < model.Joints.Count ? model.Joints[i].Parent : -1;
                worldMatrices[i] = parent >= 0 && parent < i
                    ? Matrix4x4.Multiply(worldMatrices[parent], localMatrix)
                    : localMatrix;
            }
            return worldMatrices;
        }

        private static bool IsFinite(Vector3 value)
        {
            return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
        }

        private static bool TryComputeBounds(Vector3[][] positions,
            out Vector3 min, out Vector3 max)
        {
            min = new Vector3(float.PositiveInfinity);
            max = new Vector3(float.NegativeInfinity);
            bool any = false;
            for (int m = 0; m < positions.Length; m++)
            {
                Vector3[] vertices = positions[m];
                for (int i = 0; i < vertices.Length; i++)
                {
                    Vector3 vertex = vertices[i];
                    if (!IsFinite(vertex))
                    {
                        continue;
                    }

                    min = Vector3.Min(min, vertex);
                    max = Vector3.Max(max, vertex);
                    any = true;
                }
            }

            return any && (max - min).LengthSquared() > 1e-6f;
        }

        private static void SelectFrames(AnimationData animation, float timeSeconds,
            out int frame1, out int frame2, out float fraction)
        {
            int frameCount = animation.FrameCount;
            if (frameCount <= 1)
            {
                frame1 = 0;
                frame2 = 0;
                fraction = 0f;
                return;
            }

            float frameRate = animation.FrameRate > 0 ? animation.FrameRate : DefaultFrameRate;
            float duration = (frameCount - 1) / frameRate;
            float time = timeSeconds % duration;
            if (time < 0f)
            {
                time += duration;
            }

            float framePosition = time * frameRate;
            frame1 = (int)MathF.Floor(framePosition);
            if (frame1 < 0)
            {
                frame1 = 0;
            }
            if (frame1 > frameCount - 2)
            {
                frame1 = frameCount - 2;
            }

            frame2 = frame1 + 1;
            if (frame2 >= frameCount)
            {
                frame2 = 0;
            }

            fraction = Math.Clamp(framePosition - frame1, 0f, 1f);
        }

        /// <summary>
        /// Converts a local joint quaternion and translation into the column
        /// vector layout used by the binary inverse bind matrices.
        /// </summary>
        private static Matrix4x4 CreateJointMatrix(Quaternion rotation, Vector3 translation)
        {
            Quaternion normalized = Quaternion.Normalize(rotation);
            // System.Numerics stores the transposed (row-vector) rotation,
            // which is exactly the layout of the binary joint matrices.
            Matrix4x4 matrix = Matrix4x4.CreateFromQuaternion(normalized);
            matrix.M14 = translation.X;
            matrix.M24 = translation.Y;
            matrix.M34 = translation.Z;
            matrix.M44 = 1f;
            return matrix;
        }

        private static Vector3 TransformPoint(in Matrix4x4 matrix, Vector3 point)
        {
            return new Vector3(
                matrix.M11 * point.X + matrix.M12 * point.Y + matrix.M13 * point.Z + matrix.M14,
                matrix.M21 * point.X + matrix.M22 * point.Y + matrix.M23 * point.Z + matrix.M24,
                matrix.M31 * point.X + matrix.M32 * point.Y + matrix.M33 * point.Z + matrix.M34);
        }

        private static Vector3 TransformDirection(in Matrix4x4 matrix, Vector3 direction)
        {
            return new Vector3(
                matrix.M11 * direction.X + matrix.M12 * direction.Y + matrix.M13 * direction.Z,
                matrix.M21 * direction.X + matrix.M22 * direction.Y + matrix.M23 * direction.Z,
                matrix.M31 * direction.X + matrix.M32 * direction.Y + matrix.M33 * direction.Z);
        }
    }
}
