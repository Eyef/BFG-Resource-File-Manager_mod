using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// Loads Doom 3 BFG binary models (.bmd5mesh and static .blwo / .base files).
    /// MD5 models keep their skeleton, inverse bind pose and per-vertex bone
    /// weights so they can be skinned to a .bmd5anim clip.
    /// </summary>
    internal static class ModelManager
    {
        private const uint BrmMagic = ('B' << 16) | ('R' << 8) | 'M';
        private const uint Md5Magic = ('5' << 16) | ('D' << 8) | 'M';

        private const int VertexSize = 32;
        private const int MaxVertices = 4_000_000;
        private const int MaxIndices = 12_000_000;
        private const int MaxSurfaces = 65_536;
        private const int MaxJoints = 1_000_000;

        public static ModelData LoadModel(Stream stream, string relativePath)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] data = ReadAllBytes(stream);
            if (data.Length < 16)
            {
                throw new ModelFormatException("File is too small to be a binary model.");
            }

            ModelReader reader = new ModelReader(data);
            ModelData model = Parse(reader, relativePath);
            if (!model.HasGeometry)
            {
                throw new ModelFormatException("The model does not contain any renderable geometry.");
            }
            return model;
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            if (stream is MemoryStream memoryStream)
            {
                return memoryStream.ToArray();
            }

            using (MemoryStream copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }

        private static ModelData Parse(ModelReader reader, string relativePath)
        {
            uint magic = reader.ReadUInt32BE();
            if ((magic >> 8) != BrmMagic)
            {
                throw new ModelFormatException("Not a Doom 3 BFG binary model (missing BRM header).");
            }

            // Timestamp (ID_TIME_T is a signed 64 bit value, big endian).
            reader.ReadInt64BE();

            int surfaceCount = ReadCount(reader, "surface", MaxSurfaces);
            List<ModelMesh> staticMeshes = new List<ModelMesh>();
            List<ModelMesh> collisionMeshes = new List<ModelMesh>();
            for (int i = 0; i < surfaceCount; i++)
            {
                ModelMesh? mesh = ReadStaticSurface(reader);
                if (mesh == null)
                {
                    continue;
                }

                if (mesh.IsCollision)
                {
                    collisionMeshes.Add(mesh);
                }
                else
                {
                    staticMeshes.Add(mesh);
                }
            }

            Vector3 boundsMin = reader.ReadVector3LE();
            Vector3 boundsMax = reader.ReadVector3LE();

            reader.ReadInt32BE(); // overlaysAdded
            reader.ReadInt32BE(); // lastModifiedFrame
            reader.ReadInt32BE(); // lastArchivedFrame

            string name = reader.ReadStringLE();

            // isStaticWorldModel, defaulted, purged, fastLoad, reloadable,
            // levelLoadReferenced, hasDrawingSurfaces, hasInteractingSurfaces,
            // hasShadowCastingSurfaces: one byte booleans.
            for (int i = 0; i < 9; i++)
            {
                reader.ReadByte();
            }

            bool hasMd5Block = reader.TryPeekUInt32BE(out uint md5Magic) && (md5Magic >> 8) == Md5Magic;

            ModelData model = new ModelData
            {
                Name = string.IsNullOrEmpty(name) ? relativePath : name,
                Format = hasMd5Block ? "MD5" : "Static",
                BoundsMin = boundsMin,
                BoundsMax = boundsMax
            };

            if (hasMd5Block)
            {
                ReadMd5Block(reader, model);
            }
            else
            {
                // Collision surfaces are normally invisible helpers that would
                // clutter a textured model, so they are only kept when there is
                // nothing else to show. The RoE hell clip models consist of a
                // single textures/common/collision surface; keeping that
                // geometry lets the viewer inspect them instead of reporting
                // an empty model.
                model.Meshes.AddRange(staticMeshes.Count > 0 ? staticMeshes : collisionMeshes);
            }

            return model;
        }

        private static ModelMesh? ReadStaticSurface(ModelReader reader)
        {
            reader.ReadInt32BE(); // surface id
            string material = reader.ReadStringLE();
            bool isGeometry = reader.ReadByte() != 0;
            if (!isGeometry)
            {
                return null;
            }

            reader.ReadVector3LE(); // surface bounds min
            reader.ReadVector3LE(); // surface bounds max
            reader.ReadInt32BE(); // ambientViewCount

            reader.ReadByte(); // generateNormals
            reader.ReadByte(); // tangentsCalculated
            reader.ReadByte(); // perfectHull
            reader.ReadByte(); // referencedIndexes

            int numVerts = ReadCount(reader, "vertex", MaxVertices);
            int numVertsInFile = ReadCount(reader, "vertex", MaxVertices);

            Vector3[] positions = Array.Empty<Vector3>();
            Vector3[] normals = Array.Empty<Vector3>();
            Vector2[] texCoords = Array.Empty<Vector2>();
            if (numVertsInFile > 0)
            {
                EnsureAvailable(reader, numVerts, VertexSize, "vertices");
                positions = new Vector3[numVerts];
                normals = new Vector3[numVerts];
                texCoords = new Vector2[numVerts];
                for (int i = 0; i < numVerts; i++)
                {
                    // Static BRM surfaces store positions as little endian floats.
                    positions[i] = reader.ReadVector3LE();
                    texCoords[i] = new Vector2(
                        HalfToFloat(reader.ReadUInt16BE()),
                        HalfToFloat(reader.ReadUInt16BE()));
                    normals[i] = ReadPackedNormal(reader);
                    reader.Skip(4); // tangent
                    reader.Skip(4); // color
                    reader.Skip(4); // color2
                }
            }

            // The engine writes two prelight shadow vertices per vertex, each
            // one an idVec4 of little endian floats.
            int preLightCount = ReadCount(reader, "prelight vertex", MaxVertices * 2);
            reader.Skip((long)preLightCount * 16);

            int numIndexes = ReadCount(reader, "index", MaxIndices);
            EnsureAvailable(reader, numIndexes, 2, "indexes");
            int[] indices = new int[numIndexes];
            for (int i = 0; i < numIndexes; i++)
            {
                indices[i] = reader.ReadUInt16BE();
            }

            int silIndexCount = ReadCount(reader, "silhouette index", MaxIndices);
            if (silIndexCount > 0)
            {
                reader.Skip((long)numIndexes * 2);
            }

            int mirroredCount = ReadCount(reader, "mirrored vertex", MaxVertices);
            reader.Skip((long)mirroredCount * 4);

            int dupCount = ReadCount(reader, "duplicate vertex", MaxVertices);
            reader.Skip((long)dupCount * 8);

            int silEdgeCount = ReadCount(reader, "silhouette edge", MaxIndices);
            reader.Skip((long)silEdgeCount * 8);

            bool hasDominantTris = reader.ReadByte() != 0;
            if (hasDominantTris)
            {
                // dominantTri_t: two 16 bit indexes followed by three little
                // endian floats (16 bytes) per vertex.
                reader.Skip((long)numVerts * 16);
            }

            reader.ReadInt32BE(); // numShadowIndexesNoFrontCaps
            reader.ReadInt32BE(); // numShadowIndexesNoCaps
            reader.ReadInt32BE(); // shadowCapPlaneBits

            ModelMesh? mesh = CreateMesh(material, positions, normals, indices, texCoords: texCoords);
            if (mesh == null)
            {
                return null;
            }
            mesh.IsCollision = IsCollisionMaterial(material);
            return mesh;
        }

        private static void ReadMd5Block(ModelReader reader, ModelData model)
        {
            uint magic = reader.ReadUInt32BE();
            if ((magic >> 8) != Md5Magic)
            {
                throw new ModelFormatException("Invalid MD5 block in model file.");
            }

            int jointCount = ReadCount(reader, "joint", MaxJoints);
            model.JointCount = jointCount;
            for (int i = 0; i < jointCount; i++)
            {
                ModelJoint joint = new ModelJoint
                {
                    Name = reader.ReadStringLE(),
                    Parent = reader.ReadInt32BE() // -1 for the root
                };
                model.Joints.Add(joint);
            }

            int defaultPoseCount = ReadCount(reader, "default pose", MaxJoints);
            EnsureAvailable(reader, defaultPoseCount, 28, "default pose");
            JointTransform[] defaultPose = new JointTransform[defaultPoseCount];
            for (int i = 0; i < defaultPoseCount; i++)
            {
                Quaternion rotation = new Quaternion(
                    reader.ReadSingleBE(), // q.x
                    reader.ReadSingleBE(), // q.y
                    reader.ReadSingleBE(), // q.z
                    reader.ReadSingleBE()); // q.w
                Vector3 translation = reader.ReadVector3LE(); // t
                defaultPose[i] = new JointTransform(rotation, translation);
            }
            model.DefaultPose = defaultPose;

            int invertedPoseCount = ReadCount(reader, "inverted pose", MaxJoints);
            EnsureAvailable(reader, invertedPoseCount, 48, "inverted pose");
            int inverseBindCount = Math.Min(invertedPoseCount, jointCount);
            model.InverseBind = new Matrix4x4[inverseBindCount];
            for (int i = 0; i < invertedPoseCount; i++)
            {
                Matrix4x4 inverseBind = new Matrix4x4(
                    reader.ReadSingleBE(), reader.ReadSingleBE(), reader.ReadSingleBE(), reader.ReadSingleBE(),
                    reader.ReadSingleBE(), reader.ReadSingleBE(), reader.ReadSingleBE(), reader.ReadSingleBE(),
                    reader.ReadSingleBE(), reader.ReadSingleBE(), reader.ReadSingleBE(), reader.ReadSingleBE(),
                    0f, 0f, 0f, 1f);
                if (i < inverseBindCount)
                {
                    model.InverseBind[i] = inverseBind;
                }
            }

            int meshCount = ReadCount(reader, "mesh", MaxSurfaces);
            for (int m = 0; m < meshCount; m++)
            {
                string material = reader.ReadStringLE();
                reader.ReadInt32BE(); // numVerts (original, before shadow/duplicate processing)
                reader.ReadInt32BE(); // numTris

                int meshJointCount = ReadCount(reader, "mesh joint", MaxJoints);
                reader.Skip(meshJointCount);

                reader.ReadSingleBE(); // maxJointVertDist

                reader.ReadInt32BE(); // numSourceVerts
                int numOutputVerts = ReadCount(reader, "vertex", MaxVertices);
                int numIndexes = ReadCount(reader, "index", MaxIndices);
                int mirroredCount = ReadCount(reader, "mirrored vertex", MaxVertices);
                int dupCount = ReadCount(reader, "duplicate vertex", MaxVertices);
                int silEdgeCount = ReadCount(reader, "silhouette edge", MaxIndices);

                Vector3[] positions = Array.Empty<Vector3>();
                Vector3[] normals = Array.Empty<Vector3>();
                Vector2[] texCoords = Array.Empty<Vector2>();
                byte[] jointIndices = Array.Empty<byte>();
                byte[] jointWeights = Array.Empty<byte>();
                if (numOutputVerts > 0)
                {
                    EnsureAvailable(reader, numOutputVerts, VertexSize, "MD5 vertices");
                    positions = new Vector3[numOutputVerts];
                    normals = new Vector3[numOutputVerts];
                    texCoords = new Vector2[numOutputVerts];
                    jointIndices = new byte[numOutputVerts * 4];
                    jointWeights = new byte[numOutputVerts * 4];
                    for (int i = 0; i < numOutputVerts; i++)
                    {
                        // MD5 deform vertices store positions as big endian floats.
                        positions[i] = reader.ReadVector3BE();
                        texCoords[i] = new Vector2(
                            HalfToFloat(reader.ReadUInt16BE()),
                            HalfToFloat(reader.ReadUInt16BE()));
                        normals[i] = ReadPackedNormal(reader);
                        reader.Skip(4); // tangent

                        // color = bone indexes, color2 = bone weights (0-255).
                        for (int component = 0; component < 4; component++)
                        {
                            jointIndices[i * 4 + component] = reader.ReadByte();
                        }
                        for (int component = 0; component < 4; component++)
                        {
                            jointWeights[i * 4 + component] = reader.ReadByte();
                        }
                    }
                }

                int[] indices = new int[numIndexes];
                if (numIndexes > 0)
                {
                    EnsureAvailable(reader, numIndexes, 2, "MD5 indexes");
                    for (int i = 0; i < numIndexes; i++)
                    {
                        indices[i] = reader.ReadUInt16BE();
                    }
                    reader.Skip((long)numIndexes * 2); // silhouette indexes
                }

                reader.Skip((long)mirroredCount * 4);
                reader.Skip((long)dupCount * 8);
                reader.Skip((long)silEdgeCount * 8);

                reader.ReadInt32BE(); // surfaceNum

                ModelMesh? mesh = CreateMesh(material, positions,
                    ComputeSmoothNormals(positions, indices), indices,
                    jointIndices, jointWeights, texCoords);
                if (mesh != null)
                {
                    model.Meshes.Add(mesh);
                }
            }
        }

        /// <summary>
        /// Rebuilds the vertex normals the way the engine does for model
        /// surfaces: face normals are summed over every triangle that uses a
        /// vertex, vertices that only differ in texcoord or authored normal are
        /// merged by position, and the sums are normalized. MD5 data stores the
        /// exporter's split normals, which leave hard lighting seams along
        /// texture islands; R_DeriveNormalsAndTangents (tr_trisurf.cpp)
        /// discards them and so does this preview.
        /// </summary>
        private static Vector3[] ComputeSmoothNormals(Vector3[] positions, int[] indices)
        {
            Vector3[] normals = new Vector3[positions.Length];
            int vertexCount = positions.Length;
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i];
                int b = indices[i + 1];
                int c = indices[i + 2];
                if ((uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount ||
                    (uint)c >= (uint)vertexCount)
                {
                    continue;
                }

                // The engine uses cross( c - a, b - a ) in R_DeriveNormalsAndTangents.
                Vector3 normal = Vector3.Cross(positions[c] - positions[a], positions[b] - positions[a]);
                if (!IsFinite(normal))
                {
                    continue;
                }

                normals[a] += normal;
                normals[b] += normal;
                normals[c] += normal;
            }

            // R_CreateSilRemap merges vertices by position only, so normals stay
            // continuous across texture seams. Mirror the same merge here.
            int[] representatives = new int[vertexCount];
            Dictionary<Vector3, int> firstAtPosition = new Dictionary<Vector3, int>(vertexCount);
            for (int i = 0; i < vertexCount; i++)
            {
                if (firstAtPosition.TryGetValue(positions[i], out int first))
                {
                    representatives[i] = first;
                }
                else
                {
                    firstAtPosition.Add(positions[i], i);
                    representatives[i] = i;
                }
            }

            for (int i = 0; i < vertexCount; i++)
            {
                int first = representatives[i];
                if (first != i)
                {
                    normals[first] += normals[i];
                }
            }

            for (int i = 0; i < vertexCount; i++)
            {
                Vector3 normal = normals[representatives[i]];
                float length = normal.Length();
                normals[i] = length > 1e-9f ? normal / length : new Vector3(0f, 0f, 1f);
            }

            return normals;
        }

        private static bool IsFinite(Vector3 value)
        {
            return float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
        }

        private static Vector3 ReadPackedNormal(ModelReader reader)
        {
            byte x = reader.ReadByte();
            byte y = reader.ReadByte();
            byte z = reader.ReadByte();
            reader.ReadByte(); // unused

            Vector3 normal = new Vector3(
                x * (2f / 255f) - 1f,
                y * (2f / 255f) - 1f,
                z * (2f / 255f) - 1f);
            float length = normal.Length();
            return length > 1e-6f ? normal / length : new Vector3(0f, 0f, 1f);
        }

        /// <summary>
        /// Converts an IEEE 754 half float (the packed st texture coordinate in
        /// idDrawVert) to a regular float. See F16toF32 in DrawVert.h.
        /// </summary>
        private static float HalfToFloat(ushort value)
        {
            int sign = (value & 0x8000) != 0 ? -1 : 1;
            int exponent = (value >> 10) & 0x1F;
            int mantissa = value & 0x3FF;

            if (exponent == 0)
            {
                return sign * mantissa * (1f / 16_777_216f); // 2^-24
            }
            if (exponent == 31)
            {
                return mantissa == 0 ? sign * float.PositiveInfinity : float.NaN;
            }
            return sign * MathF.Pow(2f, exponent - 15) * (1f + mantissa / 1024f);
        }

        private static ModelMesh? CreateMesh(string material, Vector3[] positions, Vector3[] normals,
            int[] indices, byte[]? jointIndices = null, byte[]? jointWeights = null,
            Vector2[]? texCoords = null)
        {
            if (positions.Length == 0 || normals.Length != positions.Length || indices.Length < 3)
            {
                return null;
            }

            bool hasSkinning = jointIndices != null && jointWeights != null &&
                jointIndices.Length == positions.Length * 4 &&
                jointWeights.Length == positions.Length * 4;
            bool hasTexCoords = texCoords != null && texCoords.Length == positions.Length;

            List<int> validIndices = new List<int>(indices.Length);
            int vertexCount = positions.Length;
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i];
                int b = indices[i + 1];
                int c = indices[i + 2];
                if ((uint)a < (uint)vertexCount && (uint)b < (uint)vertexCount && (uint)c < (uint)vertexCount)
                {
                    validIndices.Add(a);
                    validIndices.Add(b);
                    validIndices.Add(c);
                }
            }

            if (validIndices.Count < 3)
            {
                return null;
            }

            return new ModelMesh
            {
                Material = material,
                Positions = positions,
                Normals = normals,
                TexCoords = hasTexCoords ? texCoords! : Array.Empty<Vector2>(),
                Indices = validIndices.ToArray(),
                JointIndices = hasSkinning ? jointIndices! : Array.Empty<byte>(),
                JointWeights = hasSkinning ? jointWeights! : Array.Empty<byte>()
            };
        }

        private static bool IsCollisionMaterial(string material)
        {
            return material.Equals("textures/common/collision", StringComparison.OrdinalIgnoreCase);
        }

        private static int ReadCount(ModelReader reader, string what, int maximum)
        {
            int value = reader.ReadInt32BE();
            if (value < 0 || value > maximum)
            {
                throw new ModelFormatException($"Invalid {what} count ({value}) in model file.");
            }
            return value;
        }

        private static void EnsureAvailable(ModelReader reader, int count, int elementSize, string what)
        {
            long required = (long)count * elementSize;
            if (required > reader.Remaining)
            {
                throw new ModelFormatException($"Truncated {what} data in model file.");
            }
        }
    }
}
