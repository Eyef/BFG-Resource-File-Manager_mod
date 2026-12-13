using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using ResourceFileEditor.Manager.Model;

namespace ResourceFileEditor.Renderer
{
    /// <summary>
    /// Simple orbit camera state used by the software preview.
    /// </summary>
    internal sealed class ModelCamera
    {
        public float Yaw;
        public float Pitch;
        public float Distance;

        /// <summary>
        /// World-space point the camera orbits around and zooms towards. When
        /// unset the centre of the whole scene is used. Moving it lets the user
        /// inspect one object inside a model whose bounds are dominated by a
        /// distant part (a projectile flying away, for example).
        /// </summary>
        public Vector3 Target;
        public bool HasTarget;

        /// <summary>
        /// Screen-space pan in pixels. Positive X moves the model right,
        /// positive Y moves it down. The pan is applied after projection so it
        /// stays constant while orbiting and zooming. The interactive viewer
        /// moves <see cref="Target"/> instead; this remains for callers that
        /// want a pure screen-space offset.
        /// </summary>
        public float PanX;
        public float PanY;

        public float FieldOfView = 45f * MathF.PI / 180f;
    }

    /// <summary>
    /// One model drawn by the rasterizer. The transform is applied to both
    /// positions and normals, which lets a head be positioned at the body's
    /// Shoulders joint while keeping its own skinned pose.
    /// </summary>
    internal readonly struct ModelRenderItem
    {
        public readonly ModelData Model;
        public readonly ModelPose? Pose;
        public readonly Matrix4x4 Transform;

        public ModelRenderItem(ModelData model, ModelPose? pose, Matrix4x4 transform)
        {
            Model = model;
            Pose = pose;
            Transform = transform;
        }
    }

    /// <summary>How the surfaces are drawn.</summary>
    internal enum RenderMode
    {
        /// <summary>Shaded, textured surfaces.</summary>
        Solid,

        /// <summary>Shaded surfaces with the triangle edges drawn over them.</summary>
        SolidWireframe,

        /// <summary>Only the triangle edges (all of them, nothing is hidden).</summary>
        Wireframe
    }

    /// <summary>How textures are sampled.</summary>
    internal enum TextureFilter
    {
        /// <summary>Nearest texel of the full size image (cheapest).</summary>
        Nearest,

        /// <summary>Bilinear sample of the nearest mip level.</summary>
        Bilinear,

        /// <summary>Bilinear samples of two mip levels, blended.</summary>
        Trilinear
    }

    /// <summary>Everything about a frame that is not geometry or camera.</summary>
    internal sealed class RenderSettings
    {
        public bool ShowHelperGeometry = true;
        public bool ShowTextures = true;
        public bool ShowMuzzleFlash;
        public RenderMode Mode = RenderMode.Solid;
        public TextureFilter Filter = TextureFilter.Trilinear;
    }

    /// <summary>
    /// Screen-space data for one mesh. The mesh is projected once per frame and
    /// then rasterized by several threads, each owning a band of rows. Opaque
    /// meshes are drawn first and the transparent ones are drawn afterwards,
    /// so every band sees all opaque surfaces in its depth buffer first.
    /// </summary>
    internal sealed class PreparedMesh
    {
        public ModelMesh Mesh = null!;
        public int VertexCount;
        public int TriangleCount;

        public float[] ScreenX = Array.Empty<float>();
        public float[] ScreenY = Array.Empty<float>();
        public float[] InverseDepth = Array.Empty<float>();
        public Vector3[] ViewNormals = Array.Empty<Vector3>();

        /// <summary>
        /// First and last pixel row each triangle touches. A triangle that is
        /// culled (degenerate, off screen, helper) has TriMinY &gt; TriMaxY.
        /// </summary>
        public int[] TriMinY = Array.Empty<int>();
        public int[] TriMaxY = Array.Empty<int>();

        public ModelTexture? Texture;
        public ModelTextureLevel[]? Mips;
        public ModelBlendMode BlendMode;
        public float AlphaTest;
        public bool Unlit;
        public float DepthKey;
        public int Order;

        public void EnsureCapacity(int vertexCount, int triangleCount)
        {
            if (ScreenX.Length < vertexCount)
            {
                int size = Math.Max(vertexCount, ScreenX.Length + ScreenX.Length / 2);
                ScreenX = new float[size];
                ScreenY = new float[size];
                InverseDepth = new float[size];
                ViewNormals = new Vector3[size];
            }

            if (TriMinY.Length < triangleCount)
            {
                int size = Math.Max(triangleCount, TriMinY.Length + TriMinY.Length / 2);
                TriMinY = new int[size];
                TriMaxY = new int[size];
            }
        }
    }

    /// <summary>
    /// Buffers that survive between frames, so a frame does not allocate
    /// per-mesh arrays. Not thread-safe: use one per preview control.
    /// </summary>
    internal sealed class RasterizerScratch
    {
        private readonly List<PreparedMesh> pool = new List<PreparedMesh>();
        private int used;

        internal readonly List<PreparedMesh> Opaque = new List<PreparedMesh>();
        internal readonly List<PreparedMesh> Transparent = new List<PreparedMesh>();

        internal void Begin()
        {
            used = 0;
            Opaque.Clear();
            Transparent.Clear();
        }

        internal PreparedMesh Next()
        {
            if (used == pool.Count)
            {
                pool.Add(new PreparedMesh());
            }
            return pool[used++];
        }
    }

    /// <summary>
    /// Dependency free z-buffered triangle rasterizer used to preview models.
    /// Opaque surfaces are drawn first, then transparent surfaces are sorted
    /// back to front and blended. The material stage decides between opaque,
    /// alpha, additive and modulate blending, and alphaTest can cut out
    /// perforated surfaces such as teeth and hair cards.
    ///
    /// The frame is split into horizontal bands that are rasterized in
    /// parallel. Triangles are processed in the same order in every band, so
    /// the result does not depend on the number of threads.
    /// </summary>
    internal static class SoftwareRasterizer
    {
        private static readonly Vector3 LightDirection =
            Vector3.Normalize(new Vector3(-0.35f, 0.5f, 0.8f));

        private static readonly Vector3 BaseColor = new Vector3(0.74f, 0.77f, 0.82f);

        private const float Ambient = 0.18f;

        /// <summary>
        /// Exposure applied to lit additive translucent stages (decals) in the
        /// software preview. The engine adds the lit diffuse term in an HDR
        /// buffer and then tone-maps it (tonemap.ps.hlsl, ACES); without level
        /// lighting a full-strength sum would clip the grey dropship_sticker
        /// logo to white. Scaling the contribution keeps UAC/TRANSPORT/4409
        /// readable while the black background still adds nothing.
        /// </summary>
        private const float LitAdditiveExposure = 0.7f;

        /// <summary>Meshes with more vertices or triangles are prepared in parallel.</summary>
        private const int ParallelPrepareThreshold = 8192;

        private const int PrepareChunk = 4096;

        private const int WireColor = (255 << 24) | (130 << 16) | (255 << 8) | 170;

        public static void Render(ModelData model, int width, int height, ModelCamera camera,
            int[] pixels, float[] depth, bool showHelperGeometry = true, ModelPose? pose = null,
            bool showTextures = true, bool showMuzzleFlash = false)
        {
            Render(new[]
            {
                new ModelRenderItem(model, pose, Matrix4x4.Identity)
            }, width, height, camera, pixels, depth, showHelperGeometry, showTextures,
                showMuzzleFlash);
        }

        public static void Render(IReadOnlyList<ModelRenderItem> items, int width, int height,
            ModelCamera camera, int[] pixels, float[] depth, bool showHelperGeometry = true,
            bool showTextures = true, bool showMuzzleFlash = false)
        {
            Render(items, width, height, camera, pixels, depth, new RenderSettings
            {
                ShowHelperGeometry = showHelperGeometry,
                ShowTextures = showTextures,
                ShowMuzzleFlash = showMuzzleFlash
            });
        }

        public static void Render(IReadOnlyList<ModelRenderItem> items, int width, int height,
            ModelCamera camera, int[] pixels, float[] depth, RenderSettings settings,
            RasterizerScratch? scratch = null)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(camera);
            ArgumentNullException.ThrowIfNull(settings);
            if (width <= 0 || height <= 0)
            {
                return;
            }

            int pixelCount = width * height;
            if (pixels.Length < pixelCount || depth.Length < pixelCount)
            {
                throw new ArgumentException("The pixel and depth buffers are too small.");
            }

            scratch ??= new RasterizerScratch();
            scratch.Begin();

            ComputeSceneBounds(items, out Vector3 boundsMin, out Vector3 boundsMax);

            float radius = MathF.Max((boundsMax - boundsMin).Length() * 0.5f, 0.001f);
            Vector3 center = camera.HasTarget
                ? camera.Target
                : (boundsMin + boundsMax) * 0.5f;

            // Allow the camera to move much closer than the scene radius so a
            // small object (a character beside a projectile that flew far away)
            // can fill the view. The near plane follows the distance, otherwise
            // it would clip the subject when zoomed in.
            float distance = Math.Clamp(camera.Distance,
                MathF.Max(radius * 0.0001f, 0.01f),
                MathF.Max(radius * 200f, 10f));
            float near = MathF.Max(distance * 0.01f, 0.0005f);

            float fov = camera.FieldOfView;
            if (!(fov > 0.01f && fov < 3f))
            {
                fov = 45f * MathF.PI / 180f;
            }

            float focal = 1f / MathF.Tan(fov * 0.5f);
            float aspect = (float)width / height;

            ViewParameters view = new ViewParameters
            {
                CosYaw = MathF.Cos(camera.Yaw),
                SinYaw = MathF.Sin(camera.Yaw),
                CosPitch = MathF.Cos(camera.Pitch),
                SinPitch = MathF.Sin(camera.Pitch),
                Distance = distance,
                Near = near,
                FocalX = focal / aspect,
                FocalY = focal,
                Width = width,
                Height = height,
                PanX = camera.PanX,
                PanY = camera.PanY
            };

            int order = 0;
            for (int itemIndex = 0; itemIndex < items.Count; itemIndex++)
            {
                ModelRenderItem item = items[itemIndex];
                ModelData model = item.Model;
                ModelPose? pose = item.Pose;

                Vector3 row0 = RotateToView(in view, new Vector3(
                    item.Transform.M11, item.Transform.M12, item.Transform.M13));
                Vector3 row1 = RotateToView(in view, new Vector3(
                    item.Transform.M21, item.Transform.M22, item.Transform.M23));
                Vector3 row2 = RotateToView(in view, new Vector3(
                    item.Transform.M31, item.Transform.M32, item.Transform.M33));
                Vector3 offset = RotateToView(in view, new Vector3(
                    item.Transform.M41, item.Transform.M42, item.Transform.M43) - center);

                for (int meshIndex = 0; meshIndex < model.Meshes.Count; meshIndex++)
                {
                    ModelMesh mesh = model.Meshes[meshIndex];
                    int vertexCount = mesh.VertexCount;
                    if (vertexCount == 0 || mesh.Indices.Length < 3)
                    {
                        continue;
                    }

                    if (mesh.BlendMode == ModelBlendMode.None)
                    {
                        continue;
                    }

                    if (mesh.MuzzleFlash && !settings.ShowMuzzleFlash)
                    {
                        // The engine drives these effects from shader parms and
                        // only flashes them after a shot. Keep them hidden on
                        // idle, walk and every other non-attack clip.
                        continue;
                    }

                    ModelBlendMode blendMode = settings.ShowTextures
                        ? mesh.BlendMode
                        : ModelBlendMode.Opaque;

                    Vector3[] positions = pose != null &&
                        meshIndex < pose.Positions.Length &&
                        pose.Positions[meshIndex].Length == vertexCount
                            ? pose.Positions[meshIndex]
                            : mesh.Positions;
                    Vector3[] normals = pose != null &&
                        meshIndex < pose.Normals.Length &&
                        pose.Normals[meshIndex].Length == vertexCount
                            ? pose.Normals[meshIndex]
                            : mesh.Normals;
                    if (normals.Length < vertexCount)
                    {
                        continue;
                    }

                    ModelTexture? texture = settings.ShowTextures && mesh.HasTexCoords
                        ? mesh.Texture
                        : null;

                    PreparedMesh prepared = scratch.Next();
                    prepared.Mesh = mesh;
                    prepared.VertexCount = vertexCount;
                    prepared.TriangleCount = mesh.Indices.Length / 3;
                    prepared.EnsureCapacity(vertexCount, prepared.TriangleCount);
                    prepared.Texture = texture;
                    prepared.Mips = texture != null && settings.Filter != TextureFilter.Nearest
                        ? texture.Mips
                        : null;
                    prepared.BlendMode = blendMode;
                    prepared.AlphaTest = texture != null ? mesh.AlphaTest : 0f;
                    prepared.Unlit = texture != null && mesh.Unlit;
                    prepared.Order = order++;

                    ProjectVertices(prepared, positions, normals, in view, row0, row1, row2, offset);
                    PrepareTriangles(prepared, settings.ShowHelperGeometry, in view);

                    if (blendMode != ModelBlendMode.Opaque)
                    {
                        float depthSum = 0f;
                        float[] inverseDepth = prepared.InverseDepth;
                        for (int i = 0; i < vertexCount; i++)
                        {
                            depthSum += inverseDepth[i];
                        }
                        prepared.DepthKey = depthSum / vertexCount;
                    }

                    if (blendMode == ModelBlendMode.Opaque)
                    {
                        scratch.Opaque.Add(prepared);
                    }
                    else
                    {
                        scratch.Transparent.Add(prepared);
                    }
                }
            }

            // Far to near. Additive blending is order independent, but alpha
            // blending needs the farther surface drawn first. The submission
            // order breaks ties so the sort is stable from frame to frame.
            scratch.Transparent.Sort((a, b) =>
            {
                int compare = a.DepthKey.CompareTo(b.DepthKey);
                return compare != 0 ? compare : a.Order.CompareTo(b.Order);
            });

            int processors = Math.Max(1, Environment.ProcessorCount);
            int bandCount = pixelCount < 40000
                ? 1
                : Math.Clamp(processors * 3, 1, Math.Max(1, height / 24));

            FrameContext frame = new FrameContext
            {
                Width = width,
                Height = height,
                Pixels = pixels,
                Depth = depth,
                Settings = settings,
                Opaque = scratch.Opaque,
                Transparent = scratch.Transparent
            };

            if (bandCount == 1)
            {
                RenderBand(frame, 0, height - 1);
            }
            else
            {
                Parallel.For(0, bandCount,
                    new ParallelOptions { MaxDegreeOfParallelism = processors },
                    band =>
                    {
                        int top = (int)((long)height * band / bandCount);
                        int bottom = (int)((long)height * (band + 1) / bandCount) - 1;
                        RenderBand(frame, top, bottom);
                    });
            }
        }

        private struct ViewParameters
        {
            public float CosYaw;
            public float SinYaw;
            public float CosPitch;
            public float SinPitch;
            public float Distance;
            public float Near;
            public float FocalX;
            public float FocalY;
            public int Width;
            public int Height;
            public float PanX;
            public float PanY;
        }

        private sealed class FrameContext
        {
            public int Width;
            public int Height;
            public int[] Pixels = null!;
            public float[] Depth = null!;
            public RenderSettings Settings = null!;
            public List<PreparedMesh> Opaque = null!;
            public List<PreparedMesh> Transparent = null!;
        }

        /// <summary>
        /// Applies the camera rotation to a vector. Doom models are Z-up, so Z
        /// is mapped to screen up before orbiting. The mapping is linear, which
        /// lets the item transform be folded into three rotated rows.
        /// </summary>
        private static Vector3 RotateToView(in ViewParameters view, Vector3 direction)
        {
            Vector3 rotated = new Vector3(direction.X, direction.Z, -direction.Y);

            float x = view.CosYaw * rotated.X + view.SinYaw * rotated.Z;
            float z = -view.SinYaw * rotated.X + view.CosYaw * rotated.Z;
            float y = rotated.Y;

            float pitchedY = view.CosPitch * y - view.SinPitch * z;
            float pitchedZ = view.SinPitch * y + view.CosPitch * z;
            return new Vector3(x, pitchedY, pitchedZ);
        }

        private static void ProjectVertices(PreparedMesh prepared, Vector3[] positions,
            Vector3[] normals, in ViewParameters view, Vector3 row0, Vector3 row1, Vector3 row2,
            Vector3 offset)
        {
            int vertexCount = prepared.VertexCount;
            if (vertexCount >= ParallelPrepareThreshold)
            {
                // The view struct is copied because lambdas cannot capture an
                // "in" parameter.
                ViewParameters copy = view;
                int chunks = (vertexCount + PrepareChunk - 1) / PrepareChunk;
                Parallel.For(0, chunks, chunk =>
                {
                    int start = chunk * PrepareChunk;
                    ProjectRange(prepared, positions, normals, in copy, row0, row1, row2, offset,
                        start, Math.Min(vertexCount, start + PrepareChunk));
                });
            }
            else
            {
                ProjectRange(prepared, positions, normals, in view, row0, row1, row2, offset,
                    0, vertexCount);
            }
        }

        private static void ProjectRange(PreparedMesh prepared, Vector3[] positions,
            Vector3[] normals, in ViewParameters view, Vector3 row0, Vector3 row1, Vector3 row2,
            Vector3 offset, int start, int end)
        {
            float[] screenX = prepared.ScreenX;
            float[] screenY = prepared.ScreenY;
            float[] inverseDepth = prepared.InverseDepth;
            Vector3[] viewNormals = prepared.ViewNormals;

            float distance = view.Distance;
            float near = view.Near;
            float halfWidth = view.Width * 0.5f;
            float halfHeight = view.Height * 0.5f;
            float scaleX = view.FocalX * halfWidth;
            float scaleY = view.FocalY * halfHeight;

            for (int i = start; i < end; i++)
            {
                Vector3 position = positions[i];
                Vector3 viewPosition = position.X * row0 + position.Y * row1 +
                    position.Z * row2 + offset;

                float viewDepth = distance - viewPosition.Z;
                if (viewDepth < near)
                {
                    viewDepth = near;
                }

                float inverse = 1f / viewDepth;
                inverseDepth[i] = inverse;
                screenX[i] = scaleX * viewPosition.X * inverse + halfWidth + view.PanX;
                screenY[i] = halfHeight - scaleY * viewPosition.Y * inverse + view.PanY;

                Vector3 normal = normals[i];
                viewNormals[i] = normal.X * row0 + normal.Y * row1 + normal.Z * row2;
            }
        }

        /// <summary>
        /// Culls triangles once per frame and records the rows each one covers,
        /// so the bands can skip the triangles outside them without touching
        /// their vertices.
        /// </summary>
        private static void PrepareTriangles(PreparedMesh prepared, bool showHelperGeometry,
            in ViewParameters view)
        {
            ModelMesh mesh = prepared.Mesh;
            int triangleCount = prepared.TriangleCount;

            // The helper analysis is lazy and not thread-safe, so run it here.
            bool checkHelpers = !showHelperGeometry && mesh.HelperTriangleCount > 0;

            if (triangleCount >= ParallelPrepareThreshold)
            {
                ViewParameters copy = view;
                int chunks = (triangleCount + PrepareChunk - 1) / PrepareChunk;
                Parallel.For(0, chunks, chunk =>
                {
                    int start = chunk * PrepareChunk;
                    PrepareTriangleRange(prepared, checkHelpers, in copy, start,
                        Math.Min(triangleCount, start + PrepareChunk));
                });
            }
            else
            {
                PrepareTriangleRange(prepared, checkHelpers, in view, 0, triangleCount);
            }
        }

        private static void PrepareTriangleRange(PreparedMesh prepared, bool checkHelpers,
            in ViewParameters view, int start, int end)
        {
            ModelMesh mesh = prepared.Mesh;
            int[] indices = mesh.Indices;
            float[] screenX = prepared.ScreenX;
            float[] screenY = prepared.ScreenY;
            int[] minRows = prepared.TriMinY;
            int[] maxRows = prepared.TriMaxY;
            int vertexCount = prepared.VertexCount;
            int width = view.Width;
            int height = view.Height;

            for (int triangle = start; triangle < end; triangle++)
            {
                minRows[triangle] = 1;
                maxRows[triangle] = 0;

                if (checkHelpers && mesh.IsHelperTriangle(triangle))
                {
                    continue;
                }

                int index0 = indices[triangle * 3];
                int index1 = indices[triangle * 3 + 1];
                int index2 = indices[triangle * 3 + 2];
                if ((uint)index0 >= (uint)vertexCount ||
                    (uint)index1 >= (uint)vertexCount ||
                    (uint)index2 >= (uint)vertexCount)
                {
                    continue;
                }

                float x0 = screenX[index0];
                float y0 = screenY[index0];
                float x1 = screenX[index1];
                float y1 = screenY[index1];
                float x2 = screenX[index2];
                float y2 = screenY[index2];

                float area = Edge(x0, y0, x1, y1, x2, y2);
                // Written so that NaN coordinates are rejected as well.
                if (!(MathF.Abs(area) >= 1e-6f))
                {
                    continue;
                }

                float minXf = MathF.Min(x0, MathF.Min(x1, x2));
                float maxXf = MathF.Max(x0, MathF.Max(x1, x2));
                float minYf = MathF.Min(y0, MathF.Min(y1, y2));
                float maxYf = MathF.Max(y0, MathF.Max(y1, y2));

                // Compare in float first so huge coordinates cannot overflow
                // the int conversion.
                if (maxXf < 0f || minXf > width - 1 || maxYf < 0f || minYf > height - 1)
                {
                    continue;
                }

                minRows[triangle] = (int)MathF.Max(0f, MathF.Floor(minYf));
                maxRows[triangle] = (int)MathF.Min(height - 1, MathF.Ceiling(maxYf));
            }
        }

        /// <summary>
        /// Combined bounds of all render items, with each item's local bounds
        /// transformed into scene space.
        /// </summary>
        private static void ComputeSceneBounds(IReadOnlyList<ModelRenderItem> items,
            out Vector3 min, out Vector3 max)
        {
            min = new Vector3(float.PositiveInfinity);
            max = new Vector3(float.NegativeInfinity);
            bool any = false;

            for (int i = 0; i < items.Count; i++)
            {
                ModelRenderItem item = items[i];
                Vector3 itemMin;
                Vector3 itemMax;
                if (item.Pose != null && item.Pose.HasBounds)
                {
                    itemMin = item.Pose.BoundsMin;
                    itemMax = item.Pose.BoundsMax;
                }
                else
                {
                    (itemMin, itemMax) = item.Model.GetRenderBounds();
                }

                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = new Vector3(
                        (corner & 1) == 0 ? itemMin.X : itemMax.X,
                        (corner & 2) == 0 ? itemMin.Y : itemMax.Y,
                        (corner & 4) == 0 ? itemMin.Z : itemMax.Z);
                    point = Vector3.Transform(point, item.Transform);
                    if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
                        !float.IsFinite(point.Z))
                    {
                        continue;
                    }

                    min = Vector3.Min(min, point);
                    max = Vector3.Max(max, point);
                    any = true;
                }
            }

            if (!any || (max - min).LengthSquared() < 1e-6f)
            {
                min = new Vector3(-32f);
                max = new Vector3(32f);
            }
        }

        /// <summary>
        /// Draws the rows [top, bottom] of the frame completely: background,
        /// opaque meshes, transparent meshes and the wireframe. Bands never
        /// touch each other's rows, so they can run on different threads.
        /// </summary>
        private static void RenderBand(FrameContext frame, int top, int bottom)
        {
            int width = frame.Width;
            int height = frame.Height;
            RenderSettings settings = frame.Settings;

            FillBackground(frame.Pixels, width, height, top, bottom);
            Array.Fill(frame.Depth, float.NegativeInfinity, top * width, (bottom - top + 1) * width);

            bool solid = settings.Mode != RenderMode.Wireframe;
            bool wire = settings.Mode != RenderMode.Solid;

            if (solid)
            {
                for (int i = 0; i < frame.Opaque.Count; i++)
                {
                    RasterizeMesh(frame.Opaque[i], width, top, bottom, frame.Pixels, frame.Depth,
                        settings.Filter, writeDepth: true);
                }

                for (int i = 0; i < frame.Transparent.Count; i++)
                {
                    RasterizeMesh(frame.Transparent[i], width, top, bottom, frame.Pixels,
                        frame.Depth, settings.Filter, writeDepth: false);
                }
            }

            if (wire)
            {
                // Over a solid image the edges are hidden by nearer surfaces;
                // alone they show the whole mesh.
                bool depthTest = solid;
                for (int i = 0; i < frame.Opaque.Count; i++)
                {
                    DrawWireframe(frame.Opaque[i], width, top, bottom, frame.Pixels, frame.Depth,
                        depthTest);
                }
                for (int i = 0; i < frame.Transparent.Count; i++)
                {
                    DrawWireframe(frame.Transparent[i], width, top, bottom, frame.Pixels,
                        frame.Depth, depthTest);
                }
            }
        }

        private static void RasterizeMesh(PreparedMesh prepared, int width, int bandTop,
            int bandBottom, int[] pixels, float[] depth, TextureFilter filter, bool writeDepth)
        {
            ModelMesh mesh = prepared.Mesh;
            int[] indices = mesh.Indices;
            Vector2[] texCoords = mesh.TexCoords;
            float[] screenX = prepared.ScreenX;
            float[] screenY = prepared.ScreenY;
            float[] inverseDepth = prepared.InverseDepth;
            Vector3[] viewNormals = prepared.ViewNormals;
            int[] minRows = prepared.TriMinY;
            int[] maxRows = prepared.TriMaxY;
            ModelTexture? texture = prepared.Texture;
            ModelTextureLevel[]? mips = prepared.Mips;
            bool textured = texture != null && mesh.HasTexCoords;
            ModelBlendMode blendMode = prepared.BlendMode;
            bool opaque = blendMode == ModelBlendMode.Opaque;
            bool unlit = prepared.Unlit;
            float alphaTestValue = prepared.AlphaTest;
            bool filtered = textured && mips != null && filter != TextureFilter.Nearest;
            float textureWidth = texture != null ? texture.Width : 1f;
            float textureHeight = texture != null ? texture.Height : 1f;

            float lightX = LightDirection.X;
            float lightY = LightDirection.Y;
            float lightZ = LightDirection.Z;

            int triangleCount = prepared.TriangleCount;
            for (int triangle = 0; triangle < triangleCount; triangle++)
            {
                int rowMin = minRows[triangle];
                int rowMax = maxRows[triangle];
                if (rowMin > rowMax || rowMax < bandTop || rowMin > bandBottom)
                {
                    continue;
                }

                int index0 = indices[triangle * 3];
                int index1 = indices[triangle * 3 + 1];
                int index2 = indices[triangle * 3 + 2];

                float x0 = screenX[index0];
                float y0 = screenY[index0];
                float x1 = screenX[index1];
                float y1 = screenY[index1];
                float x2 = screenX[index2];
                float y2 = screenY[index2];

                float area = Edge(x0, y0, x1, y1, x2, y2);
                float inverseArea = 1f / area;

                int minX = (int)MathF.Max(0f, MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2))));
                int maxX = (int)MathF.Min(width - 1, MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
                if (minX > maxX)
                {
                    continue;
                }

                int minY = Math.Max(rowMin, bandTop);
                int maxY = Math.Min(rowMax, bandBottom);

                float depth0 = inverseDepth[index0];
                float depth1 = inverseDepth[index1];
                float depth2 = inverseDepth[index2];

                float u0 = 0f, v0 = 0f, u1 = 0f, v1 = 0f, u2 = 0f, v2 = 0f;
                if (textured)
                {
                    u0 = texCoords[index0].X;
                    v0 = texCoords[index0].Y;
                    u1 = texCoords[index1].X;
                    v1 = texCoords[index1].Y;
                    u2 = texCoords[index2].X;
                    v2 = texCoords[index2].Y;
                }

                // Perspective correct interpolation needs the UVs divided by
                // the view depth; the reciprocal is reconstructed per pixel.
                float u0OverZ = u0 * depth0;
                float v0OverZ = v0 * depth0;
                float u1OverZ = u1 * depth1;
                float v1OverZ = v1 * depth1;
                float u2OverZ = u2 * depth2;
                float v2OverZ = v2 * depth2;

                Vector3 normal0 = viewNormals[index0];
                Vector3 normal1 = viewNormals[index1];
                Vector3 normal2 = viewNormals[index2];

                Vector3 faceNormal = normal0 + normal1 + normal2;
                float faceLength = faceNormal.Length();
                faceNormal = faceLength > 1e-6f ? faceNormal / faceLength : new Vector3(0f, 0f, 1f);
                float faceShade = Ambient +
                    (1f - Ambient) * MathF.Abs(Vector3.Dot(faceNormal, LightDirection));

                // The barycentric weights are linear in screen space, so they
                // are stepped along a row instead of being recomputed.
                float weight0StepX = -(y2 - y1) * inverseArea;
                float weight1StepX = -(y0 - y2) * inverseArea;

                // Screen-space derivatives of the perspective correct u and v,
                // used to pick the mip level. N/W with N = u/z and W = 1/z.
                float dWdx = 0f, dWdy = 0f, dUdx = 0f, dUdy = 0f, dVdx = 0f, dVdy = 0f;
                if (filtered)
                {
                    float weight0StepY = (x2 - x1) * inverseArea;
                    float weight1StepY = (x0 - x2) * inverseArea;
                    float weight2StepX = -weight0StepX - weight1StepX;
                    float weight2StepY = -weight0StepY - weight1StepY;

                    dWdx = weight0StepX * depth0 + weight1StepX * depth1 + weight2StepX * depth2;
                    dWdy = weight0StepY * depth0 + weight1StepY * depth1 + weight2StepY * depth2;
                    dUdx = weight0StepX * u0OverZ + weight1StepX * u1OverZ + weight2StepX * u2OverZ;
                    dUdy = weight0StepY * u0OverZ + weight1StepY * u1OverZ + weight2StepY * u2OverZ;
                    dVdx = weight0StepX * v0OverZ + weight1StepX * v1OverZ + weight2StepX * v2OverZ;
                    dVdy = weight0StepY * v0OverZ + weight1StepY * v1OverZ + weight2StepY * v2OverZ;
                }

                for (int pixelY = minY; pixelY <= maxY; pixelY++)
                {
                    float sampleY = pixelY + 0.5f;
                    float firstX = minX + 0.5f;
                    int rowOffset = pixelY * width;

                    float weight0 = Edge(x1, y1, x2, y2, firstX, sampleY) * inverseArea;
                    float weight1 = Edge(x2, y2, x0, y0, firstX, sampleY) * inverseArea;

                    for (int pixelX = minX; pixelX <= maxX;
                         pixelX++, weight0 += weight0StepX, weight1 += weight1StepX)
                    {
                        if (weight0 < 0f || weight1 < 0f)
                        {
                            continue;
                        }

                        float weight2 = 1f - weight0 - weight1;
                        if (weight2 < 0f)
                        {
                            continue;
                        }

                        float inverseZ = weight0 * depth0 + weight1 * depth1 + weight2 * depth2;
                        int pixelIndex = rowOffset + pixelX;
                        if (inverseZ <= depth[pixelIndex])
                        {
                            continue;
                        }

                        float redValue;
                        float greenValue;
                        float blueValue;
                        float alphaValue = 1f;
                        if (textured)
                        {
                            float reciprocal = 1f / inverseZ;
                            float numeratorU = weight0 * u0OverZ + weight1 * u1OverZ + weight2 * u2OverZ;
                            float numeratorV = weight0 * v0OverZ + weight1 * v1OverZ + weight2 * v2OverZ;
                            float u = numeratorU * reciprocal;
                            float v = numeratorV * reciprocal;

                            if (filtered)
                            {
                                float dudx = (dUdx - u * dWdx) * reciprocal * textureWidth;
                                float dudy = (dUdy - u * dWdy) * reciprocal * textureWidth;
                                float dvdx = (dVdx - v * dWdx) * reciprocal * textureHeight;
                                float dvdy = (dVdy - v * dWdy) * reciprocal * textureHeight;
                                float footprint = MathF.Max(dudx * dudx + dvdx * dvdx,
                                    dudy * dudy + dvdy * dvdy);
                                SampleFiltered(mips!, u, v, Log2Half(footprint), filter,
                                    out redValue, out greenValue, out blueValue, out alphaValue);
                            }
                            else
                            {
                                SampleNearest(texture!, u, v, out redValue, out greenValue,
                                    out blueValue, out alphaValue);
                            }
                        }
                        else
                        {
                            redValue = BaseColor.X;
                            greenValue = BaseColor.Y;
                            blueValue = BaseColor.Z;
                        }

                        if (alphaTestValue > 0f && alphaValue < alphaTestValue)
                        {
                            continue;
                        }

                        float shade = 1f;
                        if (!unlit)
                        {
                            float normalX = normal0.X * weight0 + normal1.X * weight1 + normal2.X * weight2;
                            float normalY = normal0.Y * weight0 + normal1.Y * weight1 + normal2.Y * weight2;
                            float normalZ = normal0.Z * weight0 + normal1.Z * weight1 + normal2.Z * weight2;
                            float normalLength = MathF.Sqrt(
                                normalX * normalX + normalY * normalY + normalZ * normalZ);
                            if (normalLength > 1e-6f)
                            {
                                float diffuse = MathF.Abs(
                                    (normalX * lightX + normalY * lightY + normalZ * lightZ) /
                                    normalLength);
                                shade = Ambient + (1f - Ambient) * diffuse;
                            }
                            else
                            {
                                shade = faceShade;
                            }
                        }

                        float sourceRed = redValue * shade;
                        float sourceGreen = greenValue * shade;
                        float sourceBlue = blueValue * shade;

                        int color;
                        if (opaque)
                        {
                            color = (255 << 24) | (ToByte(sourceRed) << 16) |
                                (ToByte(sourceGreen) << 8) | ToByte(sourceBlue);
                        }
                        else
                        {
                            color = Blend(pixels[pixelIndex], blendMode, unlit, sourceRed,
                                sourceGreen, sourceBlue, alphaValue);
                        }

                        if (writeDepth)
                        {
                            depth[pixelIndex] = inverseZ;
                        }
                        pixels[pixelIndex] = color;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Blend(int destination, ModelBlendMode blendMode, bool unlit,
            float sourceRed, float sourceGreen, float sourceBlue, float alphaValue)
        {
            float destinationRed = ((destination >> 16) & 0xFF) * (1f / 255f);
            float destinationGreen = ((destination >> 8) & 0xFF) * (1f / 255f);
            float destinationBlue = (destination & 0xFF) * (1f / 255f);

            float outRed;
            float outGreen;
            float outBlue;
            switch (blendMode)
            {
                case ModelBlendMode.Add:
                    if (unlit)
                    {
                        // Explicit additive stages (muzzle flashes, glow cards)
                        // are plain one/one and normally sit over dark
                        // geometry.
                        outRed = destinationRed + sourceRed;
                        outGreen = destinationGreen + sourceGreen;
                        outBlue = destinationBlue + sourceBlue;
                    }
                    else
                    {
                        // A lit translucent stage is an additive light
                        // interaction (RenderBackend.cpp uses
                        // GLS_SRCBLEND_ONE | GLS_DSTBLEND_ONE for
                        // translucentInteractions). The engine accumulates it
                        // in HDR and tone-maps the result (tonemap.ps.hlsl,
                        // ACES), so bright decals such as dropship_sticker do
                        // not clip. An 8-bit preview has no HDR buffer, so the
                        // contribution is exposed down and combined with a
                        // screen curve: the grey UAC/TRANSPORT/4409 logo stays
                        // crisp instead of burning to white, while a black
                        // decal background still adds nothing.
                        float addRed = sourceRed * LitAdditiveExposure;
                        float addGreen = sourceGreen * LitAdditiveExposure;
                        float addBlue = sourceBlue * LitAdditiveExposure;
                        outRed = destinationRed + addRed - destinationRed * addRed;
                        outGreen = destinationGreen + addGreen - destinationGreen * addGreen;
                        outBlue = destinationBlue + addBlue - destinationBlue * addBlue;
                    }
                    break;
                case ModelBlendMode.Modulate:
                    outRed = destinationRed * sourceRed;
                    outGreen = destinationGreen * sourceGreen;
                    outBlue = destinationBlue * sourceBlue;
                    break;
                case ModelBlendMode.Darken:
                    // gl_zero, gl_one_minus_src_color: dst * (1 - src). The
                    // texture alpha scales the effect so soft mask edges stay
                    // smooth.
                    outRed = destinationRed * (1f - sourceRed * alphaValue);
                    outGreen = destinationGreen * (1f - sourceGreen * alphaValue);
                    outBlue = destinationBlue * (1f - sourceBlue * alphaValue);
                    break;
                default:
                    outRed = sourceRed * alphaValue + destinationRed * (1f - alphaValue);
                    outGreen = sourceGreen * alphaValue + destinationGreen * (1f - alphaValue);
                    outBlue = sourceBlue * alphaValue + destinationBlue * (1f - alphaValue);
                    break;
            }

            return (255 << 24) | (ToByte(outRed) << 16) | (ToByte(outGreen) << 8) | ToByte(outBlue);
        }

        private static float Edge(float ax, float ay, float bx, float by, float px, float py)
        {
            return (bx - ax) * (py - ay) - (by - ay) * (px - ax);
        }

        /// <summary>
        /// 0.5 * log2(value) from the float bit pattern. The exponent gives the
        /// integer part and the mantissa a linear approximation of the
        /// fraction, which is plenty accurate for choosing a mip level.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Log2Half(float value)
        {
            if (!(value > 1e-12f))
            {
                return -20f;
            }

            int bits = BitConverter.SingleToInt32Bits(value);
            float log2 = bits * (1f / (1 << 23)) - 127f;
            return log2 * 0.5f;
        }

        /// <summary>Point sampling of the full size image with repeat addressing.</summary>
        private static void SampleNearest(ModelTexture texture, float u, float v,
            out float red, out float green, out float blue, out float alpha)
        {
            u -= MathF.Floor(u);
            v -= MathF.Floor(v);

            int x = (int)(u * texture.Width);
            int y = (int)(v * texture.Height);
            if (x < 0)
            {
                x = 0;
            }
            else if (x >= texture.Width)
            {
                x = texture.Width - 1;
            }
            if (y < 0)
            {
                y = 0;
            }
            else if (y >= texture.Height)
            {
                y = texture.Height - 1;
            }

            int index = (y * texture.Width + x) * 4;
            byte[] rgba = texture.Rgba;
            red = rgba[index] * (1f / 255f);
            green = rgba[index + 1] * (1f / 255f);
            blue = rgba[index + 2] * (1f / 255f);
            alpha = rgba[index + 3] * (1f / 255f);
        }

        /// <summary>
        /// Bilinear or trilinear sampling. <paramref name="lod"/> is the mip
        /// level in log2 texels per pixel; values at or below zero are
        /// magnification and use the full size image.
        /// </summary>
        private static void SampleFiltered(ModelTextureLevel[] mips, float u, float v, float lod,
            TextureFilter filter, out float red, out float green, out float blue, out float alpha)
        {
            int last = mips.Length - 1;
            if (lod <= 0f || last == 0)
            {
                SampleBilinear(mips[0], u, v, out red, out green, out blue, out alpha);
                return;
            }

            if (lod >= last)
            {
                SampleBilinear(mips[last], u, v, out red, out green, out blue, out alpha);
                return;
            }

            if (filter == TextureFilter.Bilinear)
            {
                SampleBilinear(mips[(int)(lod + 0.5f)], u, v, out red, out green, out blue,
                    out alpha);
                return;
            }

            int level = (int)lod;
            float fraction = lod - level;
            SampleBilinear(mips[level], u, v, out red, out green, out blue, out alpha);
            if (fraction < 0.03f)
            {
                return;
            }

            SampleBilinear(mips[level + 1], u, v, out float red2, out float green2,
                out float blue2, out float alpha2);
            red += (red2 - red) * fraction;
            green += (green2 - green) * fraction;
            blue += (blue2 - blue) * fraction;
            alpha += (alpha2 - alpha) * fraction;
        }

        private static void SampleBilinear(ModelTextureLevel level, float u, float v,
            out float red, out float green, out float blue, out float alpha)
        {
            int width = level.Width;
            int height = level.Height;

            // Texel centres sit at half-integers.
            float fx = u * width - 0.5f;
            float fy = v * height - 0.5f;
            float floorX = MathF.Floor(fx);
            float floorY = MathF.Floor(fy);
            float tx = fx - floorX;
            float ty = fy - floorY;

            int x0 = Wrap((int)floorX, width, level.MaskX);
            int x1 = Wrap((int)floorX + 1, width, level.MaskX);
            int y0 = Wrap((int)floorY, height, level.MaskY);
            int y1 = Wrap((int)floorY + 1, height, level.MaskY);

            byte[] rgba = level.Rgba;
            int row0 = y0 * width;
            int row1 = y1 * width;
            int a = (row0 + x0) * 4;
            int b = (row0 + x1) * 4;
            int c = (row1 + x0) * 4;
            int d = (row1 + x1) * 4;

            float w11 = tx * ty;
            float w10 = tx - w11;
            float w01 = ty - w11;
            float w00 = 1f - tx - ty + w11;
            const float scale = 1f / 255f;

            red = (rgba[a] * w00 + rgba[b] * w10 + rgba[c] * w01 + rgba[d] * w11) * scale;
            green = (rgba[a + 1] * w00 + rgba[b + 1] * w10 + rgba[c + 1] * w01 + rgba[d + 1] * w11) * scale;
            blue = (rgba[a + 2] * w00 + rgba[b + 2] * w10 + rgba[c + 2] * w01 + rgba[d + 2] * w11) * scale;
            alpha = (rgba[a + 3] * w00 + rgba[b + 3] * w10 + rgba[c + 3] * w01 + rgba[d + 3] * w11) * scale;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Wrap(int value, int size, int mask)
        {
            if (mask >= 0)
            {
                return value & mask;
            }

            int wrapped = value % size;
            return wrapped < 0 ? wrapped + size : wrapped;
        }

        private static int ToByte(float value)
        {
            float scaled = value * 255f + 0.5f;
            if (scaled <= 0f)
            {
                return 0;
            }
            if (scaled >= 255f)
            {
                return 255;
            }
            return (int)scaled;
        }

        /// <summary>
        /// Draws the edges of every triangle of the mesh that crosses the
        /// band. Edges are clipped to the band rows. With
        /// <paramref name="depthTest"/> an edge pixel is only drawn where it is
        /// not hidden by a nearer surface already in the depth buffer.
        /// </summary>
        private static void DrawWireframe(PreparedMesh prepared, int width, int bandTop,
            int bandBottom, int[] pixels, float[] depth, bool depthTest)
        {
            int[] indices = prepared.Mesh.Indices;
            float[] screenX = prepared.ScreenX;
            float[] screenY = prepared.ScreenY;
            float[] inverseDepth = prepared.InverseDepth;
            int[] minRows = prepared.TriMinY;
            int[] maxRows = prepared.TriMaxY;

            for (int triangle = 0; triangle < prepared.TriangleCount; triangle++)
            {
                int rowMin = minRows[triangle];
                int rowMax = maxRows[triangle];
                if (rowMin > rowMax || rowMax < bandTop || rowMin > bandBottom)
                {
                    continue;
                }

                for (int edge = 0; edge < 3; edge++)
                {
                    int from = indices[triangle * 3 + edge];
                    int to = indices[triangle * 3 + (edge + 1) % 3];
                    DrawLine(screenX[from], screenY[from], inverseDepth[from],
                        screenX[to], screenY[to], inverseDepth[to],
                        width, bandTop, bandBottom, pixels, depth, depthTest);
                }
            }
        }

        private static void DrawLine(float x0, float y0, float z0, float x1, float y1, float z1,
            int width, int bandTop, int bandBottom, int[] pixels, float[] depth, bool depthTest)
        {
            // Liang-Barsky clipping against the pixel rectangle of the band, so
            // a line that starts far off screen stays cheap.
            float minX = 0f;
            float maxX = width - 1f;
            float minY = bandTop;
            float maxY = bandBottom;

            float deltaX = x1 - x0;
            float deltaY = y1 - y0;
            float t0 = 0f;
            float t1 = 1f;
            if (!ClipTest(-deltaX, x0 - minX, ref t0, ref t1) ||
                !ClipTest(deltaX, maxX - x0, ref t0, ref t1) ||
                !ClipTest(-deltaY, y0 - minY, ref t0, ref t1) ||
                !ClipTest(deltaY, maxY - y0, ref t0, ref t1))
            {
                return;
            }

            float startX = x0 + deltaX * t0;
            float startY = y0 + deltaY * t0;
            float startZ = z0 + (z1 - z0) * t0;
            float endX = x0 + deltaX * t1;
            float endY = y0 + deltaY * t1;
            float endZ = z0 + (z1 - z0) * t1;

            float spanX = endX - startX;
            float spanY = endY - startY;
            float length = MathF.Max(MathF.Abs(spanX), MathF.Abs(spanY));
            if (!(length < 100000f))
            {
                return;
            }

            int steps = (int)length;
            float stepX = steps > 0 ? spanX / steps : 0f;
            float stepY = steps > 0 ? spanY / steps : 0f;
            float stepZ = steps > 0 ? (endZ - startZ) / steps : 0f;

            float x = startX;
            float y = startY;
            float z = startZ;
            for (int i = 0; i <= steps; i++, x += stepX, y += stepY, z += stepZ)
            {
                int pixelX = (int)(x + 0.5f);
                int pixelY = (int)(y + 0.5f);
                if ((uint)pixelX >= (uint)width || pixelY < bandTop || pixelY > bandBottom)
                {
                    continue;
                }

                int index = pixelY * width + pixelX;
                if (depthTest && z < depth[index] * 0.995f)
                {
                    continue;
                }

                pixels[index] = WireColor;
            }
        }

        private static bool ClipTest(float p, float q, ref float t0, ref float t1)
        {
            if (p == 0f)
            {
                return q >= 0f;
            }

            float ratio = q / p;
            if (p < 0f)
            {
                if (ratio > t1)
                {
                    return false;
                }
                if (ratio > t0)
                {
                    t0 = ratio;
                }
            }
            else
            {
                if (ratio < t0)
                {
                    return false;
                }
                if (ratio < t1)
                {
                    t1 = ratio;
                }
            }
            return true;
        }

        private static void FillBackground(int[] pixels, int width, int height, int top, int bottom)
        {
            for (int y = top; y <= bottom; y++)
            {
                float t = height > 1 ? (float)y / (height - 1) : 0f;
                int red = (int)(44f + (14f - 44f) * t);
                int green = (int)(48f + (16f - 48f) * t);
                int blue = (int)(56f + (20f - 56f) * t);
                int color = (255 << 24) | (red << 16) | (green << 8) | blue;
                Array.Fill(pixels, color, y * width, width);
            }
        }
    }
}
