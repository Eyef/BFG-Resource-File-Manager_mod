using ResourceFileEditor.Manager.Image;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// Resolves model materials (.mtr) to diffuse textures and decodes the
    /// matching generated/images/*.bimage entries for the software renderer.
    ///
    /// Doom 3 BFG keeps materials in shared archives (materials/*.mtr), while
    /// the generated images live next to the map that uses them. Both are
    /// searched through the same related-archive mechanism that is used for
    /// animations, so a map archive can show the textures of the models it
    /// references even when the material file is in _common.resources.
    ///
    /// The parser follows the parts of idMaterial that affect the preview:
    /// the color stage and its blend mode (opaque, alpha, add, modulate), the
    /// alphaTest threshold, the unlit (SL_NONE) flag and the alpha mask stage
    /// used by the eye materials.
    /// </summary>
    internal sealed class ModelMaterialLibrary
    {
        /// <summary>
        /// TD_COVERAGE images are generated next to the diffuse image with the
        /// "#__1000" suffix. They store the alpha-test mask in the green
        /// channel, which the engine samples through CFM_GREEN_ALPHA.
        /// </summary>
        private const string CoverageUsage = "#__1000";

        private sealed class MaterialStage
        {
            public string? Program;
            public string? MapPath;
            public ModelBlendMode Blend = ModelBlendMode.Opaque;
            public bool LightingBump;
            public bool LightingSpecular;
            public bool LightingDiffuse;
            public bool MaskColor;
            public bool MaskAlpha;
            public float AlphaTest;

            /// <summary>
            /// Value of an "if ( ... )" guard inside the stage, evaluated with
            /// the default shader parameters (all zero). null means the stage
            /// is unconditional or the condition could not be evaluated. A
            /// false stage is only used as a fallback, because in game the
            /// engine skips it for the default parm values (the z7 stump uses
            /// parm6 to choose between a half-dead and a fully visible skin).
            /// </summary>
            public bool? Condition;
        }

        private sealed class MaterialInfo
        {
            public MaterialStage? Color;
            public MaterialStage? Mask;
            public bool DeformSprite;
            public bool Translucent;

            /// <summary>
            /// The material declares no diffuse/colour stage. The engine draws
            /// such a surface only through its lighting interaction, so a flat
            /// untextured quad would show up as a grey/white blade. The pinky
            /// drool ("film") is the typical case: it has a bump and a
            /// specular map but intentionally no diffusemap.
            /// </summary>
            public bool NoColorStage;

            /// <summary>
            /// Muzzle-flash effect material. Its stages are gated by the
            /// engine shader parm SHADERPARM_TIMEOFFSET and only draw for a
            /// fraction of a second after a shot, so a static preview must
            /// not show the effect card on idle animations.
            /// </summary>
            public bool MuzzleFlash;
        }

        private readonly Func<string, List<string>> findEntries;
        private readonly Func<string, Stream?> loadEntry;
        private readonly Dictionary<string, MaterialInfo?> materials =
            new Dictionary<string, MaterialInfo?>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ModelTexture?> textures =
            new Dictionary<string, ModelTexture?>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ModelTexture?> combinedTextures =
            new Dictionary<string, ModelTexture?>(StringComparer.OrdinalIgnoreCase);

        private bool materialsLoaded;

        // One library is shared by every model opened from the same archive
        // set, and models load on a worker thread, so all public members take
        // this lock.
        private readonly object sync = new object();

        // Decoded textures are kept between models so that browsing a folder
        // does not decode the same image again. When the cache grows past this
        // budget it is dropped; meshes that are on screen keep their textures.
        private const long TextureCacheBudgetBytes = 256L * 1024 * 1024;
        private long cachedTextureBytes;

        public ModelMaterialLibrary(Func<string, List<string>> findEntries,
            Func<string, Stream?> loadEntry)
        {
            this.findEntries = findEntries ?? throw new ArgumentNullException(nameof(findEntries));
            this.loadEntry = loadEntry ?? throw new ArgumentNullException(nameof(loadEntry));
        }

        /// <summary>
        /// Assigns a diffuse texture and its blend state to every mesh that has
        /// a resolvable material. Returns how many surfaces were textured out
        /// of the total.
        ///
        /// <paramref name="remaps"/> optionally applies a .skin file: the raw
        /// surface material (for example models/characters/player_character/
        /// body/belt2) is replaced by the skin's target material (models/
        /// characters/body/belt). Doom 3 entities apply a skin on top of the
        /// mesh, so the raw placeholder names used by the D3XP player body
        /// only become textured once the matching skin is selected.
        /// </summary>
        public (int Textured, int Total) Apply(ModelData model,
            IReadOnlyDictionary<string, string>? remaps = null)
        {
            ArgumentNullException.ThrowIfNull(model);
            lock (sync)
            {
                return ApplyLocked(model, remaps);
            }
        }

        private (int Textured, int Total) ApplyLocked(ModelData model,
            IReadOnlyDictionary<string, string>? remaps)
        {
            EnsureMaterials();

            int textured = 0;
            for (int i = 0; i < model.Meshes.Count; i++)
            {
                ModelMesh mesh = model.Meshes[i];
                mesh.Texture = null;
                mesh.BlendMode = ModelBlendMode.Opaque;
                mesh.AlphaTest = 0f;
                mesh.Unlit = false;
                mesh.MuzzleFlash = false;

                if (mesh.IsCollision)
                {
                    // Collision/clip surfaces have no drawable material. Keep
                    // them opaque so collision-only models show their shape in
                    // the preview instead of looking empty.
                    continue;
                }

                string materialName = mesh.Material;
                if (remaps != null &&
                    remaps.TryGetValue(materialName, out string? remapped) &&
                    !string.IsNullOrWhiteSpace(remapped))
                {
                    materialName = remapped;
                }

                MaterialInfo? info = FindMaterial(materialName);
                if (info != null && info.DeformSprite &&
                    (info.Color == null || info.Color.MapPath == null))
                {
                    // "deform sprite" materials without a color map are
                    // screen-space effect cards (heat haze, distortion). They
                    // have no meaningful static geometry, so hide them instead
                    // of drawing grey quads. Sprite cards with a real map, such
                    // as muzzle flashes, still render normally.
                    mesh.BlendMode = ModelBlendMode.None;
                    continue;
                }
                if (info == null &&
                    (mesh.Material.EndsWith("/flare", StringComparison.OrdinalIgnoreCase) ||
                     mesh.Material.StartsWith("models/items/flashlight/",
                         StringComparison.OrdinalIgnoreCase)))
                {
                    // Flare cards and flashlight helper meshes usually rely on a
                    // skin that maps them to textures/common/nodraw or to an
                    // emissive texture. Without skin support, hide them instead
                    // of showing an untextured grey quad.
                    mesh.BlendMode = ModelBlendMode.None;
                    continue;
                }
                if (info != null && info.NoColorStage)
                {
                    // The material has no diffuse stage (for example a bump +
                    // specular only drool film). Drawing it with the default
                    // white surface made it look like an untextured piece of
                    // geometry, while in game only the lighting interaction is
                    // visible. Hide it from the static preview.
                    mesh.BlendMode = ModelBlendMode.None;
                    continue;
                }
                if (info?.Color == null || info.Color.MapPath == null)
                {
                    continue;
                }

                bool hasMask = info.Mask != null && info.Mask.MapPath != null;
                bool luminanceAlpha = info.Translucent && info.Color.AlphaTest <= 0f && !hasMask;
                if (info.Color.AlphaTest > 0f && !info.Color.LightingDiffuse)
                {
                    // Unlit alpha-tested stages sample the diffuse texture
                    // directly (texture_color.ps.hlsl), so a YCoCg image uses
                    // its Y channel as the alpha test value.
                    luminanceAlpha = true;
                }

                ModelTexture? color = LoadTexture(info.Color.Program, info.Color.MapPath,
                    luminanceAlpha);
                if (color == null)
                {
                    continue;
                }

                ModelTexture? mask = info.Mask != null && info.Mask.MapPath != null
                    ? LoadTexture(info.Mask.Program, info.Mask.MapPath)
                    : null;
                ModelTexture texture = color;
                if (mask != null)
                {
                    ModelTexture? masked = CombineTextures(texture, info.Color, mask, info.Mask!);
                    if (masked == null)
                    {
                        continue;
                    }
                    texture = masked;
                }

                if (info.Color.AlphaTest > 0f && info.Color.LightingDiffuse)
                {
                    // Lit alpha-tested materials get a separate coverage image
                    // from the engine (TD_COVERAGE, generated as #__1000). The
                    // coverage mask is stored in the green channel, which the
                    // decoder swizzles into alpha. Without it a YCoCg diffuse
                    // would be fully opaque and the whole quad would show up
                    // (for example the soulcube ring and knife cards).
                    ModelTexture? coverage = LoadTexture(info.Color.Program,
                        info.Color.MapPath, luminanceAlpha: false, usage: CoverageUsage);
                    if (coverage != null)
                    {
                        ModelTexture? covered = CombineTextures(texture, info.Color,
                            coverage, info.Color);
                        if (covered == null)
                        {
                            continue;
                        }
                        texture = covered;
                    }
                }

                mesh.Texture = texture;
                mesh.AlphaTest = info.Color.AlphaTest;
                mesh.Unlit = !info.Color.LightingDiffuse;
                mesh.MuzzleFlash = info.MuzzleFlash;

                ModelBlendMode blend = info.Color.Blend;
                float alphaTest = info.Color.AlphaTest;
                if (info.Translucent && blend == ModelBlendMode.Opaque)
                {
                    if (mask != null && !info.Color.MaskAlpha)
                    {
                        // The mask stage supplies the coverage, so treat the
                        // material as a cutout and keep the covered texels
                        // opaque instead of darkening the whole quad.
                        alphaTest = Math.Max(alphaTest, 0.5f);
                    }
                    else
                    {
                        // A lit translucent stage without an explicit blend is
                        // drawn by the engine as an additive lighting
                        // interaction (gl_one, gl_one): the light contribution
                        // is added to the framebuffer, so black decal
                        // backgrounds add nothing while the coloured logo
                        // stays crisp. The texture alpha is not used here;
                        // YCoCg already carries the luminance in the RGB
                        // channels after decoding.
                        blend = ModelBlendMode.Add;
                    }
                }
                if (mask != null && info.Color.MaskAlpha &&
                    blend == ModelBlendMode.Opaque)
                {
                    // The mask stage supplies the eye shape and the colour
                    // stage has no explicit blend, so draw it as an
                    // alpha-blended overlay. A "blend filter" stage is left
                    // multiplicative on purpose: the engine multiplies the
                    // scene by the eye texture, which makes the white sclera
                    // take on the face colour behind it instead of glowing
                    // white (this is how swann's blue/green eyes are drawn).
                    blend = ModelBlendMode.AlphaBlend;
                }
                mesh.AlphaTest = alphaTest;
                mesh.BlendMode = blend;

                textured++;
            }

            return (textured, model.Meshes.Count);
        }

        /// <summary>
        /// True when the material declares a usable diffuse/colour stage. A
        /// model skin can use it to decide whether a replacement material
        /// actually fixes a surface that would otherwise render untextured.
        /// </summary>
        public bool HasDiffuse(string materialName)
        {
            lock (sync)
            {
                MaterialInfo? info = FindMaterial(materialName);
                return info != null && info.Color != null && info.Color.MapPath != null;
            }
        }

        /// <summary>
        /// True when a material intentionally hides its surface, such as the
        /// engine's textures/common/nodraw. A skin can remap an unwanted mesh
        /// (the skeleton inside poppy) to such a material; the viewer then
        /// hides the surface instead of drawing it as an untextured quad.
        /// </summary>
        public bool HidesSurface(string materialName)
        {
            lock (sync)
            {
                MaterialInfo? info = FindMaterial(materialName);
                if (info != null)
                {
                    return info.NoColorStage;
                }
                // textures/common/nodraw is declared in the shared material
                // files, but keep the fallback so a partial archive set still
                // recognises the most common hiding material.
                return NormalizeTextureName(materialName).Equals(
                    "textures/common/nodraw", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Loads the generated bimage for a texture path such as
        /// models/characters/male_npc/marine/marine_new.tga. The engine stores
        /// it as generated/images/&lt;path&gt;#__&lt;usage&gt;&lt;cube&gt;.bimage;
        /// the diffuse usage is #__0100, so that variant is preferred.
        /// Image programs such as makealpha() add a folder below
        /// generated/images/.
        /// </summary>
        public ModelTexture? LoadTexture(string? program, string textureName,
            bool luminanceAlpha = false, string? usage = null)
        {
            lock (sync)
            {
                return LoadTextureLocked(program, textureName, luminanceAlpha, usage);
            }
        }

        /// <summary>Stores a decoded texture and enforces the cache budget.</summary>
        private void StoreTexture(Dictionary<string, ModelTexture?> cache, string key,
            ModelTexture? texture)
        {
            if (texture != null)
            {
                long size = texture.ApproximateBytes;
                if (cachedTextureBytes + size > TextureCacheBudgetBytes)
                {
                    textures.Clear();
                    combinedTextures.Clear();
                    cachedTextureBytes = 0;
                }
                cachedTextureBytes += size;
            }
            cache[key] = texture;
        }

        private ModelTexture? LoadTextureLocked(string? program, string textureName,
            bool luminanceAlpha, string? usage)
        {
            string key = TextureKey(program, textureName);
            if (key.Length == 0)
            {
                return null;
            }
            if (luminanceAlpha)
            {
                key += "|lum";
            }
            if (!string.IsNullOrEmpty(usage))
            {
                key += "|" + usage;
            }

            if (textures.TryGetValue(key, out ModelTexture? cached))
            {
                return cached;
            }

            if (NormalizeTextureName(textureName).Equals("_black", StringComparison.OrdinalIgnoreCase))
            {
                // The engine's built-in _black image is a 1x1 opaque black
                // texture. Without it, glass materials that use it as their
                // diffuse fall back to flat grey panels.
                ModelTexture black = new ModelTexture(1, 1, new byte[] { 0, 0, 0, 255 });
                StoreTexture(textures, key, black);
                return black;
            }

            ModelTexture? texture = null;
            try
            {
                string prefix = "generated/images/";
                if (!string.IsNullOrEmpty(program))
                {
                    prefix += program + "/";
                }
                prefix += NormalizeTextureName(textureName);

                List<string> entries = findEntries(prefix);
                string? best = null;
                int bestScore = int.MaxValue;
                for (int i = 0; i < entries.Count; i++)
                {
                    string entry = entries[i];
                    if (!entry.EndsWith(".bimage", StringComparison.OrdinalIgnoreCase) ||
                        !entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string tail = entry.Substring(prefix.Length);
                    if (!tail.StartsWith("#__", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(usage))
                    {
                        if (!tail.StartsWith(usage, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    int score = ScoreGeneratedName(tail);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = entry;
                    }
                }

                if (best != null)
                {
                    using Stream? stream = loadEntry(best);
                    if (stream != null)
                    {
                        DecodedImage? decoded = ImageManager.LoadImageRgba(stream,
                            engineColors: true, preserveLuminanceAlpha: luminanceAlpha);
                        if (decoded != null && decoded.Width > 0 && decoded.Height > 0 &&
                            decoded.Rgba.LongLength >= (long)decoded.Width * decoded.Height * 4)
                        {
                            texture = new ModelTexture(decoded.Width, decoded.Height, decoded.Rgba);
                        }
                    }
                }
            }
            catch (Exception)
            {
                texture = null;
            }

            StoreTexture(textures, key, texture);
            return texture;
        }

        private ModelTexture? CombineTextures(ModelTexture color, MaterialStage colorStage,
            ModelTexture mask, MaterialStage maskStage)
        {
            string key = TextureKey(colorStage.Program, colorStage.MapPath!) + "|" +
                TextureKey(maskStage.Program, maskStage.MapPath!);
            if (combinedTextures.TryGetValue(key, out ModelTexture? cached))
            {
                return cached;
            }

            int width = color.Width;
            int height = color.Height;
            byte[] rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                int maskY = (int)((long)y * mask.Height / height);
                if (maskY >= mask.Height)
                {
                    maskY = mask.Height - 1;
                }
                for (int x = 0; x < width; x++)
                {
                    int colorIndex = (y * width + x) * 4;
                    int maskX = (int)((long)x * mask.Width / width);
                    if (maskX >= mask.Width)
                    {
                        maskX = mask.Width - 1;
                    }
                    int maskIndex = (maskY * mask.Width + maskX) * 4;

                    rgba[colorIndex] = color.Rgba[colorIndex];
                    rgba[colorIndex + 1] = color.Rgba[colorIndex + 1];
                    rgba[colorIndex + 2] = color.Rgba[colorIndex + 2];
                    rgba[colorIndex + 3] = (byte)((color.Rgba[colorIndex + 3] *
                        mask.Rgba[maskIndex + 3]) / 255);
                }
            }

            ModelTexture combined = new ModelTexture(width, height, rgba);
            StoreTexture(combinedTextures, key, combined);
            return combined;
        }

        private static int ScoreGeneratedName(string tail)
        {
            // TD_DIFFUSE (1) with a 2D texture (0) is the normal diffuse image.
            if (tail.Contains("#__0100", StringComparison.Ordinal))
            {
                return 0;
            }
            if (tail.Contains("#__0000", StringComparison.Ordinal))
            {
                return 1;
            }
            if (tail.Contains("#__0200", StringComparison.Ordinal))
            {
                return 2;
            }
            return 3;
        }

        /// <summary>
        /// Normalizes a texture path from a material: forward slashes, no
        /// leading slash, no extension and no generated-image hash suffix.
        /// </summary>
        public static string NormalizeTextureName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            string value = path.Trim().Trim('"').Replace('\\', '/').TrimStart('/');
            int hash = value.IndexOf('#');
            if (hash >= 0)
            {
                value = value.Substring(0, hash);
            }

            string extension = Path.GetExtension(value);
            if (extension.Length > 0)
            {
                switch (extension.ToLowerInvariant())
                {
                    case ".tga":
                    case ".dds":
                    case ".jpg":
                    case ".jpeg":
                    case ".png":
                    case ".tif":
                    case ".tiff":
                    case ".bmp":
                        value = value.Substring(0, value.Length - extension.Length);
                        break;
                }
            }

            return value;
        }

        private static string TextureKey(string? program, string textureName)
        {
            string normalized = NormalizeTextureName(textureName);
            if (normalized.Length == 0 || !IsUsableTexturePath(normalized))
            {
                return string.Empty;
            }
            return (program ?? string.Empty) + "|" + normalized;
        }

        private static bool IsUsableTexturePath(string path)
        {
            if (path.Equals("_black", StringComparison.OrdinalIgnoreCase))
            {
                // Built-in engine image used by glass materials.
                return true;
            }
            return path.Length > 0 &&
                path.Contains('/') &&
                !path.Contains('(') &&
                !path.Contains(')') &&
                !path.Contains(',') &&
                !path.StartsWith('_') &&
                !path.StartsWith('$');
        }

        private MaterialInfo? FindMaterial(string materialName)
        {
            EnsureMaterials();
            if (string.IsNullOrWhiteSpace(materialName))
            {
                return null;
            }

            string canonical = CanonicalMaterialName(materialName);
            if (canonical.Length == 0)
            {
                return null;
            }

            if (materials.TryGetValue(canonical, out MaterialInfo? info))
            {
                return info;
            }

            return null;
        }

        /// <summary>
        /// Matches the engine's idDeclManager::MakeNameCanonical: forward
        /// slashes and no file extension. Some shipped materials are declared
        /// as "textures/base_trim/a_reactorpipe_01_fin.tga" while models
        /// reference the same surface without the extension.
        /// </summary>
        private static string CanonicalMaterialName(string name)
        {
            string value = name.Trim().Trim('"').Replace('\\', '/').TrimStart('/');
            int lastDot = value.LastIndexOf('.');
            int lastSlash = value.LastIndexOf('/');
            if (lastDot > lastSlash)
            {
                value = value.Substring(0, lastDot);
            }
            return value;
        }

        private void EnsureMaterials()
        {
            if (materialsLoaded)
            {
                return;
            }
            materialsLoaded = true;

            List<string> entries;
            try
            {
                entries = findEntries("materials/");
            }
            catch (Exception)
            {
                return;
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);
            List<string> files = new List<string>();
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].EndsWith(".mtr", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(entries[i]);
                }
            }

            // Reading and tokenizing the .mtr files is the slow part and the
            // files are independent, so parse them on all cores. Each file
            // only collects its materials; they are merged below in file
            // order, so the result is the same as a sequential parse.
            List<KeyValuePair<string, MaterialInfo>>?[] parsed =
                new List<KeyValuePair<string, MaterialInfo>>?[files.Count];
            ParallelOptions options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
            };
            Parallel.For(0, files.Count, options, i =>
            {
                try
                {
                    using Stream? stream = loadEntry(files[i]);
                    if (stream == null)
                    {
                        return;
                    }

                    using StreamReader reader = new StreamReader(stream, Encoding.Latin1);
                    List<KeyValuePair<string, MaterialInfo>> found =
                        new List<KeyValuePair<string, MaterialInfo>>();
                    ParseMaterialText(reader.ReadToEnd(), found);
                    parsed[i] = found;
                }
                catch (Exception)
                {
                    // A broken material file must not hide the rest of the model.
                }
            });

            for (int i = 0; i < parsed.Length; i++)
            {
                List<KeyValuePair<string, MaterialInfo>>? found = parsed[i];
                if (found == null)
                {
                    continue;
                }

                for (int j = 0; j < found.Count; j++)
                {
                    StoreMaterial(found[j].Key, found[j].Value);
                }
            }
        }

        /// <summary>
        /// A later declaration of the same material only replaces an earlier
        /// one that has no colour stage.
        /// </summary>
        private void StoreMaterial(string materialName, MaterialInfo info)
        {
            string canonical = CanonicalMaterialName(materialName);
            if (canonical.Length == 0)
            {
                return;
            }
            if (!materials.TryGetValue(canonical, out MaterialInfo? existing) ||
                existing == null || (existing.Color == null && info.Color != null))
            {
                materials[canonical] = info;
            }
        }

        private static void ParseMaterialText(string text,
            List<KeyValuePair<string, MaterialInfo>> output)
        {
            List<string> tokens = Tokenize(StripComments(text));
            int index = 0;
            while (index < tokens.Count)
            {
                string token = tokens[index];

                if (token == "{")
                {
                    index++;
                    SkipBlock(tokens, ref index);
                    continue;
                }

                if (token.Equals("table", StringComparison.OrdinalIgnoreCase))
                {
                    // Top level "table <name> { ... }" is used by deform
                    // programs and is not a material.
                    index++;
                    if (index < tokens.Count)
                    {
                        index++; // table name
                    }
                    if (index < tokens.Count && tokens[index] == "{")
                    {
                        index++;
                        SkipBlock(tokens, ref index);
                    }
                    continue;
                }

                if (token.Equals("material", StringComparison.OrdinalIgnoreCase))
                {
                    index++;
                    if (index >= tokens.Count)
                    {
                        break;
                    }
                    string name = tokens[index++];
                    if (index < tokens.Count && tokens[index] == "{")
                    {
                        index++;
                        ParseMaterialBody(tokens, ref index, name, output);
                    }
                    continue;
                }

                string materialName = token;
                index++;
                if (index < tokens.Count && tokens[index] == "{")
                {
                    index++;
                    ParseMaterialBody(tokens, ref index, materialName, output);
                }
            }
        }

        private static void ParseMaterialBody(List<string> tokens, ref int index,
            string materialName, List<KeyValuePair<string, MaterialInfo>> output)
        {
            int depth = 1;
            MaterialStage? current = null;
            List<MaterialStage> stages = new List<MaterialStage>();
            bool deformSprite = false;
            bool translucent = false;
            bool hasBump = false;
            bool hasSpecular = false;

            while (index < tokens.Count)
            {
                string token = tokens[index++];

                if (token == "{")
                {
                    depth++;
                    if (depth == 2)
                    {
                        current = new MaterialStage();
                    }
                    continue;
                }

                if (token == "}")
                {
                    depth--;
                    if (depth == 1)
                    {
                        if (current != null)
                        {
                            stages.Add(current);
                            current = null;
                        }
                    }
                    else if (depth == 0)
                    {
                        break;
                    }
                    continue;
                }

                if (depth == 1)
                {
                    if (token.Equals("deform", StringComparison.OrdinalIgnoreCase))
                    {
                        if (index < tokens.Count &&
                            tokens[index].Equals("sprite", StringComparison.OrdinalIgnoreCase))
                        {
                            deformSprite = true;
                            index++;
                        }
                    }
                    else if (token.Equals("diffusemap", StringComparison.OrdinalIgnoreCase))
                    {
                        (string? program, string? path) = ParseMapExpression(tokens, ref index);
                        if (path != null)
                        {
                            stages.Add(new MaterialStage
                            {
                                Program = program,
                                MapPath = path,
                                LightingDiffuse = true
                            });
                        }
                    }
                    else if (token.Equals("translucent", StringComparison.OrdinalIgnoreCase))
                    {
                        translucent = true;
                    }
                    else if (token.Equals("bumpmap", StringComparison.OrdinalIgnoreCase))
                    {
                        // Stage shortcut for a normal map: consume the image
                        // expression but do not use it as the diffuse.
                        hasBump = true;
                        ParseMapExpression(tokens, ref index);
                    }
                    else if (token.Equals("specularmap", StringComparison.OrdinalIgnoreCase))
                    {
                        // Stage shortcut for a specular map.
                        hasSpecular = true;
                        ParseMapExpression(tokens, ref index);
                    }
                    continue;
                }

                if (depth == 2 && current != null)
                {
                    if (token.Equals("if", StringComparison.OrdinalIgnoreCase))
                    {
                        current.Condition = ParseCondition(tokens, ref index);
                    }
                    else if (token.Equals("blend", StringComparison.OrdinalIgnoreCase))
                    {
                        ParseBlend(tokens, ref index, current);
                        hasBump |= current.LightingBump;
                        hasSpecular |= current.LightingSpecular;
                    }
                    else if (token.Equals("map", StringComparison.OrdinalIgnoreCase))
                    {
                        (string? program, string? path) = ParseMapExpression(tokens, ref index);
                        current.Program = program;
                        current.MapPath = path;
                    }
                    else if (token.Equals("alphaTest", StringComparison.OrdinalIgnoreCase))
                    {
                        current.AlphaTest = ParseAlphaTest(tokens, ref index);
                    }
                    else if (token.Equals("maskcolor", StringComparison.OrdinalIgnoreCase))
                    {
                        current.MaskColor = true;
                    }
                    else if (token.Equals("maskalpha", StringComparison.OrdinalIgnoreCase))
                    {
                        current.MaskAlpha = true;
                    }
                }
            }

            MaterialStage? mask = null;
            MaterialStage? color = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < stages.Count; i++)
            {
                MaterialStage stage = stages[i];
                if (stage.MaskColor && stage.MapPath != null)
                {
                    if (mask == null)
                    {
                        mask = stage;
                    }
                    continue;
                }

                int score = ScoreStage(stage);
                if (score != int.MinValue && stage.Condition == false)
                {
                    // The engine skips stages whose condition is false for the
                    // current shader parms. With the default parms (all zero)
                    // such a stage must never win over a stage that is active,
                    // but it is still better than an untextured surface, so
                    // keep it as a low-priority fallback.
                    score = -1000 + score;
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    color = stage;
                }
            }

            // Match idMaterial::AddImplicitStages: a material with a bump map
            // but neither a diffuse nor a specular map gets an implicit white
            // diffuse stage, so it is still drawn. A material with a specular
            // map (with or without bump) gets no implicit diffuse and is only
            // visible through the lighting interaction, which a flat preview
            // cannot show. Everything else has no colour stage at all.
            bool noColorStage = color == null && !(hasBump && !hasSpecular);

            output.Add(new KeyValuePair<string, MaterialInfo>(materialName, new MaterialInfo
            {
                Color = color,
                Mask = mask,
                DeformSprite = deformSprite,
                Translucent = translucent,
                NoColorStage = noColorStage,
                MuzzleFlash = IsMuzzleFlashMaterial(materialName, stages)
            }));
        }

        /// <summary>
        /// Muzzle flashes are ordinary effect cards in the mesh, but the
        /// engine only draws their conditional stages for a moment after a
        /// shot (SHADERPARM_TIMEOFFSET). Their names and textures always carry
        /// an "mflash"/"muzzleflash" token, which is what the viewer uses to
        /// hide them during non-attack clips.
        /// </summary>
        private static bool IsMuzzleFlashMaterial(string materialName, List<MaterialStage> stages)
        {
            if (ContainsMuzzleFlashToken(materialName))
            {
                return true;
            }

            for (int i = 0; i < stages.Count; i++)
            {
                string? map = stages[i].MapPath;
                if (map != null && ContainsMuzzleFlashToken(map))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsMuzzleFlashToken(string value)
        {
            return value.Contains("mflash", StringComparison.OrdinalIgnoreCase) ||
                   value.Contains("muzzleflash", StringComparison.OrdinalIgnoreCase) ||
                   value.Contains("muzzle_flash", StringComparison.OrdinalIgnoreCase);
        }

        private static int ScoreStage(MaterialStage stage)
        {
            if (stage.MapPath == null || stage.MapPath.Length == 0)
            {
                return int.MinValue;
            }
            if (stage.LightingBump || stage.LightingSpecular || stage.MaskColor)
            {
                return int.MinValue;
            }
            if (stage.Blend == ModelBlendMode.None)
            {
                return int.MinValue;
            }

            string normalized = NormalizeTextureName(stage.MapPath);
            if (!IsUsableTexturePath(normalized))
            {
                return int.MinValue;
            }

            int score = 0;
            if (stage.LightingDiffuse)
            {
                score += 100;
            }
            if (string.IsNullOrEmpty(stage.Program))
            {
                score += 50;
            }
            else if (stage.Program.Equals("makealpha", StringComparison.OrdinalIgnoreCase))
            {
                score += 10;
            }
            else
            {
                // addnormals/heightmap and similar programs are not diffuse maps.
                return int.MinValue;
            }

            switch (stage.Blend)
            {
                case ModelBlendMode.AlphaBlend:
                    score += 5;
                    break;
                case ModelBlendMode.Add:
                    score += 4;
                    break;
                case ModelBlendMode.Modulate:
                    score += 3;
                    break;
                default:
                    score += 1;
                    break;
            }
            return score;
        }

        private static void ParseBlend(List<string> tokens, ref int index, MaterialStage stage)
        {
            if (index >= tokens.Count)
            {
                return;
            }

            string mode = tokens[index++];
            if (mode.Equals("add", StringComparison.OrdinalIgnoreCase))
            {
                stage.Blend = ModelBlendMode.Add;
            }
            else if (mode.Equals("filter", StringComparison.OrdinalIgnoreCase) ||
                     mode.Equals("modulate", StringComparison.OrdinalIgnoreCase))
            {
                stage.Blend = ModelBlendMode.Modulate;
            }
            else if (mode.Equals("blend", StringComparison.OrdinalIgnoreCase))
            {
                stage.Blend = ModelBlendMode.AlphaBlend;
            }
            else if (mode.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                stage.Blend = ModelBlendMode.None;
            }
            else if (mode.Equals("bumpmap", StringComparison.OrdinalIgnoreCase))
            {
                stage.LightingBump = true;
            }
            else if (mode.Equals("specularmap", StringComparison.OrdinalIgnoreCase))
            {
                stage.LightingSpecular = true;
            }
            else if (mode.Equals("diffusemap", StringComparison.OrdinalIgnoreCase))
            {
                stage.LightingDiffuse = true;
            }
            else
            {
                // Explicit "blend <src>, <dst>" form.
                string? destination = null;
                if (index < tokens.Count && tokens[index] == ",")
                {
                    index++;
                    if (index < tokens.Count)
                    {
                        destination = tokens[index++];
                    }
                }
                stage.Blend = MapExplicitBlend(mode, destination);
            }
        }

        private static ModelBlendMode MapExplicitBlend(string source, string? destination)
        {
            string src = source.ToLowerInvariant();
            string dst = (destination ?? string.Empty).ToLowerInvariant();

            if (src == "gl_one" && dst == "gl_one")
            {
                return ModelBlendMode.Add;
            }
            if (src == "gl_src_alpha" && dst == "gl_one")
            {
                // Additive with alpha; the preview uses the same additive pass.
                return ModelBlendMode.Add;
            }
            if (src == "gl_src_alpha" && dst == "gl_one_minus_src_alpha")
            {
                return ModelBlendMode.AlphaBlend;
            }
            if (src == "gl_one" && dst == "gl_one_minus_src_alpha")
            {
                // Premultiplied alpha.
                return ModelBlendMode.AlphaBlend;
            }
            if (src == "gl_dst_color" && dst == "gl_zero")
            {
                return ModelBlendMode.Modulate;
            }
            if (src == "gl_zero" && dst == "gl_one_minus_src_color")
            {
                // Darken: result = framebuffer * (1 - source colour). Black
                // texels are a no-op, which is how tinted glass avoids the
                // black fringes of a plain alpha cutout.
                return ModelBlendMode.Darken;
            }
            if (src == "gl_zero" && dst == "gl_one")
            {
                return ModelBlendMode.None;
            }
            if (src == "gl_one" && dst == "gl_zero")
            {
                return ModelBlendMode.Opaque;
            }
            return ModelBlendMode.Opaque;
        }

        private static float ParseAlphaTest(List<string> tokens, ref int index)
        {
            if (index >= tokens.Count)
            {
                return 0.5f;
            }

            // alphaTest may be a constant or an expression such as
            // "0.05 + 0.3 * (time - parm7)". An animated threshold is reduced
            // to its lower bound in the static preview: the z7 stump uses
            // "0.5 + 0.5 * sintable [ time * .2 ]", which reaches zero, so a
            // fixed 0.5 would cut almost the whole model away.
            int limit = Math.Min(tokens.Count, index + 24);
            float? firstNumeric = null;
            int end = index;
            for (int i = index; i < limit; i++)
            {
                string token = tokens[i];
                if (token == "map" || token == "blend" || token == "maskcolor" ||
                    token == "maskalpha" || token == "}" || token == "{" ||
                    token.Equals("if", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (token.Equals("sintable", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("time", StringComparison.OrdinalIgnoreCase))
                {
                    index = i + 1;
                    return 0f;
                }
                if (firstNumeric == null &&
                    float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture,
                        out float value))
                {
                    firstNumeric = value;
                }
                end = i + 1;
            }

            index = end;
            return firstNumeric.HasValue ? Math.Clamp(firstNumeric.Value, 0f, 1f) : 0.5f;
        }

        /// <summary>
        /// Reads an "if ( ... )" guard that appears inside a material stage and
        /// evaluates it with the default shader parameters (all zero). The
        /// engine uses these guards to swap between material variants, for
        /// example the z7 stump switches its alpha test on parm6. Unknown
        /// identifiers make the condition unknown (null), which keeps the
        /// stage a normal candidate.
        /// </summary>
        private static bool? ParseCondition(List<string> tokens, ref int index)
        {
            if (index >= tokens.Count || tokens[index] != "(")
            {
                return null;
            }

            index++;
            int depth = 1;
            List<string> expression = new List<string>();
            while (index < tokens.Count && depth > 0)
            {
                string token = tokens[index++];
                if (token == "(")
                {
                    depth++;
                }
                else if (token == ")")
                {
                    depth--;
                    if (depth == 0)
                    {
                        break;
                    }
                }
                expression.Add(token);
            }

            return EvaluateCondition(expression);
        }

        private static bool? EvaluateCondition(List<string> expression)
        {
            if (expression.Count == 0)
            {
                return null;
            }

            int split = expression.IndexOf("||");
            if (split >= 0)
            {
                bool? left = EvaluateCondition(expression.GetRange(0, split));
                bool? right = EvaluateCondition(
                    expression.GetRange(split + 1, expression.Count - split - 1));
                if (left == true || right == true)
                {
                    return true;
                }
                if (left == false && right == false)
                {
                    return false;
                }
                return null;
            }

            split = expression.IndexOf("&&");
            if (split >= 0)
            {
                bool? left = EvaluateCondition(expression.GetRange(0, split));
                bool? right = EvaluateCondition(
                    expression.GetRange(split + 1, expression.Count - split - 1));
                if (left == false || right == false)
                {
                    return false;
                }
                if (left == true && right == true)
                {
                    return true;
                }
                return null;
            }

            string[] comparisons = { "==", "!=", "<=", ">=", "<", ">" };
            for (int c = 0; c < comparisons.Length; c++)
            {
                split = expression.IndexOf(comparisons[c]);
                if (split <= 0 || split >= expression.Count - 1)
                {
                    continue;
                }

                double? left = EvaluateArithmetic(expression.GetRange(0, split));
                double? right = EvaluateArithmetic(
                    expression.GetRange(split + 1, expression.Count - split - 1));
                if (left == null || right == null)
                {
                    return null;
                }

                const double epsilon = 1e-6;
                switch (comparisons[c])
                {
                    case "==":
                        return Math.Abs(left.Value - right.Value) <= epsilon;
                    case "!=":
                        return Math.Abs(left.Value - right.Value) > epsilon;
                    case "<=":
                        return left.Value <= right.Value + epsilon;
                    case ">=":
                        return left.Value >= right.Value - epsilon;
                    case "<":
                        return left.Value < right.Value - epsilon;
                    default:
                        return left.Value > right.Value + epsilon;
                }
            }

            double? value = EvaluateArithmetic(expression);
            return value == null ? null : Math.Abs(value.Value) > 1e-6;
        }

        private static double? EvaluateArithmetic(List<string> tokens)
        {
            int position = 0;
            double? result = ParseArithmeticSum(tokens, ref position);
            if (result == null || position != tokens.Count)
            {
                return null;
            }
            return result;
        }

        private static double? ParseArithmeticSum(List<string> tokens, ref int position)
        {
            double? left = ParseArithmeticProduct(tokens, ref position);
            while (left != null && position < tokens.Count)
            {
                string operation = tokens[position];
                if (operation != "+" && operation != "-")
                {
                    break;
                }
                position++;
                double? right = ParseArithmeticProduct(tokens, ref position);
                if (right == null)
                {
                    return null;
                }
                left = operation == "+"
                    ? left.Value + right.Value
                    : left.Value - right.Value;
            }
            return left;
        }

        private static double? ParseArithmeticProduct(List<string> tokens, ref int position)
        {
            double? left = ParseArithmeticFactor(tokens, ref position);
            while (left != null && position < tokens.Count)
            {
                string operation = tokens[position];
                if (operation != "*" && operation != "/")
                {
                    break;
                }
                position++;
                double? right = ParseArithmeticFactor(tokens, ref position);
                if (right == null)
                {
                    return null;
                }
                if (operation == "/")
                {
                    if (Math.Abs(right.Value) < 1e-12)
                    {
                        return null;
                    }
                    left = left.Value / right.Value;
                }
                else
                {
                    left = left.Value * right.Value;
                }
            }
            return left;
        }

        private static double? ParseArithmeticFactor(List<string> tokens, ref int position)
        {
            if (position >= tokens.Count)
            {
                return null;
            }

            string token = tokens[position++];
            if (token == "+" || token == "-")
            {
                double? value = ParseArithmeticFactor(tokens, ref position);
                if (value == null)
                {
                    return null;
                }
                return token == "-" ? -value.Value : value.Value;
            }
            if (token == "(")
            {
                double? value = ParseArithmeticSum(tokens, ref position);
                if (value == null || position >= tokens.Count || tokens[position] != ")")
                {
                    return null;
                }
                position++;
                return value;
            }

            // Shader parameters (parm0..parm15) default to zero in a static
            // preview. Other identifiers such as time or sintable are unknown.
            if (token.StartsWith("parm", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(token.AsSpan(4), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out _))
            {
                return 0d;
            }
            if (float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out float number))
            {
                return number;
            }
            return null;
        }

        private static (string? Program, string? Path) ParseMapExpression(List<string> tokens,
            ref int index)
        {
            if (index >= tokens.Count)
            {
                return (null, null);
            }

            string first = tokens[index++];
            if (index >= tokens.Count || tokens[index] != "(")
            {
                return (null, first);
            }

            index++;
            int depth = 1;
            string? path = null;
            while (index < tokens.Count && depth > 0)
            {
                string token = tokens[index++];
                if (token == "(")
                {
                    depth++;
                }
                else if (token == ")")
                {
                    depth--;
                    if (depth == 0)
                    {
                        break;
                    }
                }
                else if (path == null && token.Contains('/'))
                {
                    path = token;
                }
            }

            return (first, path);
        }

        private static void SkipBlock(List<string> tokens, ref int index)
        {
            int depth = 1;
            while (index < tokens.Count)
            {
                string token = tokens[index++];
                if (token == "{")
                {
                    depth++;
                }
                else if (token == "}")
                {
                    depth--;
                    if (depth == 0)
                    {
                        return;
                    }
                }
            }
        }

        private static string StripComments(string text)
        {
            StringBuilder builder = new StringBuilder(text.Length);
            bool lineComment = false;
            bool blockComment = false;
            bool inString = false;

            for (int i = 0; i < text.Length; i++)
            {
                char current = text[i];
                char next = i + 1 < text.Length ? text[i + 1] : '\0';

                if (lineComment)
                {
                    if (current == '\n')
                    {
                        lineComment = false;
                        builder.Append(current);
                    }
                    continue;
                }

                if (blockComment)
                {
                    if (current == '*' && next == '/')
                    {
                        blockComment = false;
                        i++;
                    }
                    continue;
                }

                if (inString)
                {
                    builder.Append(current);
                    if (current == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (current == '/' && next == '/')
                {
                    lineComment = true;
                    i++;
                    continue;
                }

                if (current == '/' && next == '*')
                {
                    blockComment = true;
                    i++;
                    continue;
                }

                if (current == '"')
                {
                    inString = true;
                }
                builder.Append(current);
            }

            return builder.ToString();
        }

        private static List<string> Tokenize(string text)
        {
            List<string> tokens = new List<string>();
            int index = 0;
            while (index < text.Length)
            {
                char current = text[index];
                if (char.IsWhiteSpace(current))
                {
                    index++;
                    continue;
                }

                if (current == '{' || current == '}' || current == '(' ||
                    current == ')' || current == ',')
                {
                    tokens.Add(current.ToString());
                    index++;
                    continue;
                }

                if (current == '"')
                {
                    int end = text.IndexOf('"', index + 1);
                    if (end < 0)
                    {
                        end = text.Length;
                    }
                    tokens.Add(text.Substring(index + 1, end - index - 1));
                    index = end + 1;
                    continue;
                }

                int start = index;
                while (index < text.Length &&
                       !char.IsWhiteSpace(text[index]) &&
                       text[index] != '{' && text[index] != '}' &&
                       text[index] != '(' && text[index] != ')' &&
                       text[index] != ',' && text[index] != '"')
                {
                    index++;
                }
                tokens.Add(text.Substring(start, index - start));
            }
            return tokens;
        }
    }
}
