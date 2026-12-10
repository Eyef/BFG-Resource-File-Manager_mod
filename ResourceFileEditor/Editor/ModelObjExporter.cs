using ResourceFileEditor.Manager.Model;
using ResourceFileEditor.Renderer;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace ResourceFileEditor.Editor
{
    /// <summary>
    /// Writes the surfaces shown in the viewer as a Wavefront OBJ file with an
    /// MTL file and PNG textures next to it. The current pose is exported, so
    /// an animated model is saved at the frame that is on screen.
    /// </summary>
    internal static class ModelObjExporter
    {
        internal readonly struct ExportResult
        {
            public readonly int Surfaces;
            public readonly int Triangles;
            public readonly int Textures;

            public ExportResult(int surfaces, int triangles, int textures)
            {
                Surfaces = surfaces;
                Triangles = triangles;
                Textures = textures;
            }
        }

        private static readonly CultureInfo culture = CultureInfo.InvariantCulture;

        public static ExportResult Export(string objPath, IReadOnlyList<ModelRenderItem> items,
            bool includeTextures, bool includeHelperGeometry, bool includeMuzzleFlash)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(objPath)) ?? ".";
            string baseName = Path.GetFileNameWithoutExtension(objPath);
            string mtlName = baseName + ".mtl";

            StringBuilder obj = new StringBuilder();
            obj.Append("# Exported by BFG Resource File Manager\n");
            obj.Append("# Doom units, Y-up (Doom Z-up rotated to Y-up), V flipped for OBJ\n");
            obj.Append("mtllib ").Append(mtlName).Append('\n');

            // One MTL entry per material name; the first surface that uses a
            // name decides its texture.
            Dictionary<string, string> materialNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, ModelTexture?> materialTextures = new Dictionary<string, ModelTexture?>(StringComparer.OrdinalIgnoreCase);
            List<string> materialOrder = new List<string>();
            Dictionary<ModelTexture, string> textureFiles = new Dictionary<ModelTexture, string>();

            int vertexBase = 1;
            int surfaces = 0;
            int triangles = 0;

            for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)
            {
                ModelRenderItem item = items[itemIndex];
                ModelData model = item.Model;
                string objectName = itemIndex == 0 ? "body" : "attachment" + itemIndex;

                for (int meshIndex = 0; meshIndex < model.Meshes.Count; meshIndex++)
                {
                    ModelMesh mesh = model.Meshes[meshIndex];
                    int vertexCount = mesh.VertexCount;
                    if (vertexCount == 0 || mesh.Indices.Length < 3 ||
                        mesh.BlendMode == ModelBlendMode.None ||
                        (mesh.MuzzleFlash && !includeMuzzleFlash))
                    {
                        continue;
                    }

                    Vector3[] positions = item.Pose != null &&
                        meshIndex < item.Pose.Positions.Length &&
                        item.Pose.Positions[meshIndex].Length == vertexCount
                            ? item.Pose.Positions[meshIndex]
                            : mesh.Positions;
                    Vector3[] normals = item.Pose != null &&
                        meshIndex < item.Pose.Normals.Length &&
                        item.Pose.Normals[meshIndex].Length == vertexCount
                            ? item.Pose.Normals[meshIndex]
                            : mesh.Normals;
                    if (normals.Length < vertexCount)
                    {
                        continue;
                    }

                    List<int> faces = new List<int>();
                    for (int triangle = 0; triangle + 2 < mesh.Indices.Length; triangle += 3)
                    {
                        if (!includeHelperGeometry && mesh.IsHelperTriangle(triangle / 3))
                        {
                            continue;
                        }

                        int a = mesh.Indices[triangle];
                        int b = mesh.Indices[triangle + 1];
                        int c = mesh.Indices[triangle + 2];
                        if ((uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount ||
                            (uint)c >= (uint)vertexCount)
                        {
                            continue;
                        }
                        faces.Add(a);
                        faces.Add(b);
                        faces.Add(c);
                    }
                    if (faces.Count == 0)
                    {
                        continue;
                    }

                    string materialKey = mesh.Material.Length > 0 ? mesh.Material : "material" + meshIndex;
                    if (!materialNames.TryGetValue(materialKey, out string? materialName))
                    {
                        materialName = Sanitize(materialKey, "material" + materialNames.Count);
                        materialNames.Add(materialKey, materialName);
                        materialTextures.Add(materialKey, includeTextures ? mesh.Texture : null);
                        materialOrder.Add(materialKey);
                    }

                    bool hasUv = mesh.HasTexCoords;
                    obj.Append("o ").Append(objectName).Append('_').Append(meshIndex)
                       .Append('_').Append(materialName).Append('\n');

                    for (int v = 0; v < vertexCount; v++)
                    {
                        Vector3 p = Vector3.Transform(positions[v], item.Transform);
                        // Doom is Z-up; OBJ viewers expect Y-up.
                        obj.Append("v ").Append(F(p.X)).Append(' ').Append(F(p.Z)).Append(' ')
                           .Append(F(-p.Y)).Append('\n');
                    }

                    if (hasUv)
                    {
                        for (int v = 0; v < vertexCount; v++)
                        {
                            Vector2 uv = mesh.TexCoords[v];
                            obj.Append("vt ").Append(F(uv.X)).Append(' ').Append(F(1f - uv.Y)).Append('\n');
                        }
                    }

                    for (int v = 0; v < vertexCount; v++)
                    {
                        Vector3 n = Vector3.TransformNormal(normals[v], item.Transform);
                        float length = n.Length();
                        if (length > 1e-6f)
                        {
                            n /= length;
                        }
                        obj.Append("vn ").Append(F(n.X)).Append(' ').Append(F(n.Z)).Append(' ')
                           .Append(F(-n.Y)).Append('\n');
                    }

                    obj.Append("usemtl ").Append(materialName).Append('\n');
                    obj.Append("s 1\n");
                    for (int i = 0; i < faces.Count; i += 3)
                    {
                        obj.Append('f');
                        for (int corner = 0; corner < 3; corner++)
                        {
                            int index = vertexBase + faces[i + corner];
                            obj.Append(' ').Append(index.ToString(culture));
                            if (hasUv)
                            {
                                obj.Append('/').Append(index.ToString(culture));
                            }
                            else
                            {
                                obj.Append('/');
                            }
                            obj.Append('/').Append(index.ToString(culture));
                        }
                        obj.Append('\n');
                    }

                    vertexBase += vertexCount;
                    surfaces++;
                    triangles += faces.Count / 3;
                }
            }

            // Textures are written once per decoded image and shared between
            // materials that use the same one.
            StringBuilder mtl = new StringBuilder();
            mtl.Append("# Exported by BFG Resource File Manager\n");
            foreach (string key in materialOrder)
            {
                string name = materialNames[key];
                mtl.Append("newmtl ").Append(name).Append('\n');
                mtl.Append("Ka 1 1 1\nKd 1 1 1\nKs 0 0 0\nd 1\nillum 1\n");

                ModelTexture? texture = materialTextures[key];
                if (texture == null)
                {
                    continue;
                }

                if (!textureFiles.TryGetValue(texture, out string? fileName))
                {
                    fileName = baseName + "_" + name + ".png";
                    string path = Path.Combine(directory, fileName);
                    SaveTexture(texture, path);
                    textureFiles.Add(texture, fileName);
                }
                mtl.Append("map_Kd ").Append(fileName).Append('\n');
            }

            File.WriteAllText(Path.Combine(directory, baseName + ".obj"), obj.ToString(),
                new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(directory, mtlName), mtl.ToString(),
                new UTF8Encoding(false));
            return new ExportResult(surfaces, triangles, textureFiles.Count);
        }

        private static string F(float value)
        {
            return value.ToString("0.#####", culture);
        }

        private static string Sanitize(string name, string fallback)
        {
            StringBuilder builder = new StringBuilder();
            foreach (char c in name)
            {
                builder.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            }
            string result = builder.ToString().Trim('_', '.');
            return result.Length > 0 ? result : fallback;
        }

        private static void SaveTexture(ModelTexture texture, string path)
        {
            using Bitmap bitmap = new Bitmap(texture.Width, texture.Height, PixelFormat.Format32bppArgb);
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, texture.Width, texture.Height),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int pixelCount = texture.Width * texture.Height;
                int[] argb = new int[pixelCount];
                byte[] rgba = texture.Rgba;
                for (int i = 0; i < pixelCount; i++)
                {
                    int o = i * 4;
                    argb[i] = (rgba[o + 3] << 24) | (rgba[o] << 16) | (rgba[o + 1] << 8) | rgba[o + 2];
                }
                Marshal.Copy(argb, 0, data.Scan0, pixelCount);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            bitmap.Save(path, ImageFormat.Png);
        }
    }
}
