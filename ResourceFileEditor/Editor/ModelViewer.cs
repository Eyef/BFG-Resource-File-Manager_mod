using ResourceFileEditor.Manager;
using ResourceFileEditor.Manager.Model;
using ResourceFileEditor.Renderer;
using ResourceFileEditor.utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ResourceFileEditor.Editor
{
    sealed class ModelViewer : Editor
    {
        private readonly ManagerImpl manager;
        private static readonly CultureInfo culture = CultureInfo.InvariantCulture;
        private static readonly string[] leftToeNames = { "Ltoe_r", "Ltoe1_r", "Ltoe2_r" };
        private static readonly string[] rightToeNames = { "Rtoe_r", "Rtoe1_r", "Rtoe2_r" };

        /// <summary>
        /// Folders that hold reusable head models. The named characters live in
        /// md5/heads/, while the generic civilian heads and the zombie heads
        /// are stored in md5/characters/npcs/.
        /// </summary>
        private static readonly string[] headRoots =
        {
            "generated/rendermodels/models/md5/heads/",
            "generated/rendermodels/models/md5/characters/npcs/heads/",
            "generated/rendermodels/models/md5/characters/npcs/zheads/"
        };

        /// <summary>One selectable head model that can be attached to a body.</summary>
        private sealed class HeadChoice
        {
            public string Label = string.Empty;
            public string Path = string.Empty;

            /// <summary>
            /// Map archive that contains the head when it is not available in
            /// the open archive or its siblings. The player head lives in the
            /// map archives while the body is in _common.resources.
            /// </summary>
            public string? ArchivePath;

            /// <summary>Attach this head automatically when the model opens.</summary>
            public bool AutoSelect;
        }

        /// <summary>
        /// One entry of a .skin file that remaps model surface materials, for
        /// example skins/characters/player/d3xp_sp. Doom 3 entities apply a
        /// skin on top of the raw .bmd5mesh material list; models such as the
        /// D3XP player use placeholder names (belt2, helmet3) that only become
        /// textured after the skin is applied.
        /// </summary>
        private sealed class SkinChoice
        {
            public string Name = string.Empty;
            public Dictionary<string, string> Remaps =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Number of missing raw materials the skin makes textureable.</summary>
            public int FixScore;

            /// <summary>Number of model surfaces the skin hides (nodraw).</summary>
            public int HideScore;

            /// <summary>Number of model materials the skin remaps.</summary>
            public int Coverage;

            /// <summary>
            /// True when an entity definition declares this skin for the model.
            /// The game applies that skin, so the preview should too.
            /// </summary>
            public bool Declared;
        }

        public ModelViewer(ManagerImpl manager)
        {
            this.manager = manager;
        }

        public void start(Panel panel, TreeNode node)
        {
            string relativePath = PathParser.NodetoPath(node);
            Stream? file = manager.loadEntry(relativePath);
            if (file == null) return;

            ModelMaterialLibrary materials = manager.GetMaterialLibrary();

            try
            {
                ModelData model = ModelManager.LoadModel(file, relativePath);
                List<SkinChoice> skins = LoadSkinCandidates(model, materials);
                int defaultSkin = FindDefaultSkin(skins, relativePath);
                (int texturedMeshes, int totalMeshes) = materials.Apply(model,
                    defaultSkin > 0 ? skins[defaultSkin - 1].Remaps : null);
                List<AnimationClip> clips = LoadAnimations(model, relativePath);

                // A humanoid body has the Shoulders joint the engine uses as
                // the head attachment point; a head model does not. Models
                // that already contain their own head geometry (poppy, the
                // hazmat marine) must not offer a second head on top.
                bool supportsHead = FindJoint(model, "Shoulders") >= 0 &&
                                    FindJoint(model, "Neck") < 0 &&
                                    !HasOwnHeadGeometry(model);
                List<HeadChoice> heads = supportsHead
                    ? LoadHeadCandidates(relativePath)
                    : new List<HeadChoice>();

                TableLayoutPanel mainPanel = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    RowCount = 2,
                    ColumnCount = 1,
                    RowStyles =
                    {
                        new RowStyle(SizeType.Absolute,
                            206f + (skins.Count > 0 ? 32f : 0f) +
                            (heads.Count > 0 ? 32f : 0f)),
                        new RowStyle(SizeType.Percent, 100f)
                    }
                };

                (Vector3 boundsMin, Vector3 boundsMax) = model.GetRenderBounds();
                Vector3 size = boundsMax - boundsMin;
                int helperTriangles = model.HelperTriangleCount;

                string BuildInfoHeader()
                {
                    int collisionMeshes = model.CollisionMeshCount;
                    int visualMeshes = totalMeshes - collisionMeshes;
                    string texturedLine = visualMeshes > 0
                        ? $"Textured meshes: {texturedMeshes}/{visualMeshes}\r\n"
                        : string.Empty;
                    string collisionLine = collisionMeshes > 0
                        ? $"Collision/clip surfaces: {collisionMeshes} " +
                          "(invisible in game, shown as grey)\r\n"
                        : string.Empty;
                    return $"Format: {model.Format}\r\n" +
                        $"Name: {model.Name}\r\n" +
                        $"Meshes: {model.Meshes.Count}, joints: {model.JointCount}, " +
                        $"vertices: {model.VertexCount}, triangles: {model.TriangleCount}\r\n" +
                        texturedLine +
                        collisionLine +
                        $"Bounds: {Format(size.X)} x {Format(size.Y)} x {Format(size.Z)} units\r\n";
                }
                string infoFooter =
                    (helperTriangles > 0
                        ? $"Eyeball helper triangles: {helperTriangles} (see 'Show helper geometry')\r\n"
                        : string.Empty) +
                    (model.CollisionMeshCount > 0
                        ? "This is a collision/clip model: its surface is invisible in game.\r\n"
                        : string.Empty) +
                    "Drag to orbit, right-drag to pan, wheel to zoom, double-click or R to reset";

                TextBox infoBox = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    Dock = DockStyle.Fill,
                    Font = new Font("Consolas", 9),
                    BorderStyle = BorderStyle.None,
                    ScrollBars = ScrollBars.None,
                    TabStop = false,
                    Margin = Padding.Empty
                };

                string headLine = string.Empty;

                void UpdateInfo(int animationCount)
                {
                    string animations = animationCount > 0
                        ? $"Animations: {animationCount} (select a clip below)\r\n"
                        : model.JointCount > 0
                            ? "Animations: none found for this model\r\n"
                            : string.Empty;
                    infoBox.Text = BuildInfoHeader() + animations + headLine + infoFooter;
                }

                string animationFolder = GetAnimationFolder(relativePath);
                bool sharedFolder = IsSharedAnimationFolder(animationFolder);
                List<string> sources = new List<string>();
                foreach (AnimationClip clip in clips)
                {
                    if (!sources.Exists(source =>
                            string.Equals(source, clip.Source, StringComparison.OrdinalIgnoreCase)))
                    {
                        sources.Add(clip.Source);
                    }
                }
                sources.Sort(StringComparer.OrdinalIgnoreCase);

                bool hasSubfolderClips = false;
                foreach (string source in sources)
                {
                    if (source.Length > 0)
                    {
                        hasSubfolderClips = true;
                        break;
                    }
                }

                // A shared category folder (chars/) starts with its own clips
                // and offers each character subfolder as a separate set. A
                // model with its own subfolder starts with all of its clips,
                // which matches the engine's mirrored anim folder layout.
                List<(string Label, string? Source)> sets = new List<(string, string?)>();
                if (sharedFolder)
                {
                    if (sources.Contains(string.Empty))
                    {
                        sets.Add((GetFolderLabel(animationFolder) + " (own folder)", string.Empty));
                    }
                    foreach (string source in sources)
                    {
                        if (source.Length > 0)
                        {
                            sets.Add((source, source));
                        }
                    }
                    sets.Add(("All clips", null));
                }
                else
                {
                    sets.Add(("All clips", null));
                    foreach (string source in sources)
                    {
                        sets.Add((source.Length == 0 ? "Own folder" : source, source));
                    }
                }

                ComboBox animationCombo = new ComboBox
                {
                    Dock = DockStyle.Fill,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Margin = new Padding(4, 2, 4, 2)
                };
                ComboBox setCombo = new ComboBox
                {
                    Dock = DockStyle.Fill,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Margin = new Padding(4, 2, 4, 2)
                };
                foreach ((string label, _) in sets)
                {
                    setCombo.Items.Add(label);
                }

                ComboBox skinCombo = new ComboBox
                {
                    Dock = DockStyle.Fill,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Enabled = skins.Count > 0,
                    Margin = new Padding(4, 2, 4, 2)
                };
                skinCombo.Items.Add("None");
                foreach (SkinChoice skin in skins)
                {
                    skinCombo.Items.Add(GetSkinLabel(skin.Name));
                }
                skinCombo.SelectedIndex = defaultSkin;

                ComboBox headCombo = new ComboBox
                {
                    Dock = DockStyle.Fill,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Margin = new Padding(4, 2, 4, 2)
                };
                headCombo.Items.Add("None");
                foreach (HeadChoice head in heads)
                {
                    headCombo.Items.Add(head.Label);
                }

                ComboBox headAnimationCombo = new ComboBox
                {
                    Dock = DockStyle.Fill,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Enabled = false,
                    Margin = new Padding(4, 2, 4, 2)
                };
                headAnimationCombo.Items.Add("Bind pose");

                Label animationLabel = new Label
                {
                    Text = "Animation:",
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Margin = new Padding(0, 6, 4, 0)
                };
                Label setLabel = new Label
                {
                    Text = "Set:",
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Margin = new Padding(0, 6, 4, 0)
                };
                Label skinLabel = new Label
                {
                    Text = "Skin:",
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Margin = new Padding(0, 6, 4, 0)
                };
                Label headLabel = new Label
                {
                    Text = "Head:",
                    AutoSize = true,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Margin = new Padding(0, 6, 4, 0)
                };

                Button playButton = new Button
                {
                    Text = "Play",
                    AutoSize = true,
                    Enabled = false,
                    Margin = new Padding(4, 2, 0, 2)
                };

                int animationRowCount = 1 +
                    (hasSubfolderClips ? 1 : 0) +
                    (skins.Count > 0 ? 1 : 0) +
                    (heads.Count > 0 ? 1 : 0);
                int nextRow = 1 + (hasSubfolderClips ? 1 : 0);
                int skinRow = skins.Count > 0 ? nextRow++ : -1;
                int headRow = heads.Count > 0 ? nextRow : -1;

                TableLayoutPanel animationPanel = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    RowCount = animationRowCount,
                    ColumnCount = 3,
                    Margin = new Padding(0, 2, 0, 2),
                    RowStyles =
                    {
                        new RowStyle(SizeType.Absolute, 30f)
                    },
                    ColumnStyles =
                    {
                        new ColumnStyle(SizeType.AutoSize),
                        new ColumnStyle(SizeType.Percent, 100f),
                        new ColumnStyle(SizeType.AutoSize)
                    }
                };
                for (int row = 1; row < animationRowCount; row++)
                {
                    animationPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));
                }
                animationPanel.Controls.Add(animationLabel, 0, 0);
                animationPanel.Controls.Add(animationCombo, 1, 0);
                animationPanel.Controls.Add(playButton, 2, 0);
                if (hasSubfolderClips)
                {
                    animationPanel.Controls.Add(setLabel, 0, 1);
                    animationPanel.Controls.Add(setCombo, 1, 1);
                }
                if (skins.Count > 0)
                {
                    animationPanel.Controls.Add(skinLabel, 0, skinRow);
                    animationPanel.Controls.Add(skinCombo, 1, skinRow);
                }
                if (heads.Count > 0)
                {
                    animationPanel.Controls.Add(headLabel, 0, headRow);
                    animationPanel.Controls.Add(headCombo, 1, headRow);
                    animationPanel.Controls.Add(headAnimationCombo, 2, headRow);
                }

                List<AnimationClip> visibleClips = clips;
                void PopulateClips(List<AnimationClip> source)
                {
                    visibleClips = source;
                    UpdateInfo(source.Count);

                    animationCombo.BeginUpdate();
                    animationCombo.Items.Clear();
                    animationCombo.Items.Add("Bind pose");
                    foreach (AnimationClip clip in source)
                    {
                        animationCombo.Items.Add($"{clip.Name} ({clip.Data.FrameCount} frames)");
                    }
                    animationCombo.EndUpdate();

                    int defaultClip = FindDefaultClip(source);
                    animationCombo.SelectedIndex = defaultClip >= 0 ? defaultClip + 1 : 0;
                }

                void ApplySet(int index)
                {
                    if (index < 0 || index >= sets.Count)
                    {
                        PopulateClips(clips);
                        return;
                    }

                    string? source = sets[index].Source;
                    if (source == null)
                    {
                        PopulateClips(clips);
                        return;
                    }

                    List<AnimationClip> filtered = new List<AnimationClip>();
                    foreach (AnimationClip clip in clips)
                    {
                        if (string.Equals(clip.Source, source, StringComparison.OrdinalIgnoreCase))
                        {
                            filtered.Add(clip);
                        }
                    }
                    PopulateClips(filtered);
                }

                int defaultSet = 0;
                if (sharedFolder)
                {
                    int ownFolder = sets.FindIndex(set => set.Source == string.Empty);
                    defaultSet = ownFolder >= 0 ? ownFolder : sets.Count - 1;
                }
                if (hasSubfolderClips)
                {
                    setCombo.SelectedIndex = defaultSet;
                }

                CheckBox helperToggle = new CheckBox
                {
                    Text = "Show helper geometry",
                    AutoSize = true,
                    Checked = false,
                    Dock = DockStyle.None,
                    Margin = new Padding(0, 0, 16, 0),
                    Enabled = helperTriangles > 0
                };

                CheckBox textureToggle = new CheckBox
                {
                    Text = "Show textures",
                    AutoSize = true,
                    Checked = true,
                    Dock = DockStyle.None,
                    Margin = new Padding(0, 0, 0, 0)
                };

                CheckBox wireframeToggle = new CheckBox
                {
                    Text = "Wireframe",
                    AutoSize = true,
                    Dock = DockStyle.None,
                    Margin = new Padding(16, 0, 0, 0)
                };

                Button exportButton = new Button
                {
                    Text = "Export OBJ...",
                    AutoSize = true,
                    Margin = new Padding(16, 0, 0, 0)
                };

                Button screenshotButton = new Button
                {
                    Text = "Screenshot...",
                    AutoSize = true,
                    Margin = new Padding(16, 0, 0, 0)
                };

                FlowLayoutPanel togglesPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    FlowDirection = FlowDirection.LeftToRight,
                    WrapContents = true,
                    Margin = Padding.Empty
                };
                togglesPanel.Controls.Add(helperToggle);
                togglesPanel.Controls.Add(textureToggle);
                togglesPanel.Controls.Add(wireframeToggle);
                togglesPanel.Controls.Add(exportButton);
                togglesPanel.Controls.Add(screenshotButton);

                TableLayoutPanel headerPanel = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    RowCount = 3,
                    ColumnCount = 1,
                    Margin = Padding.Empty,
                    RowStyles =
                    {
                        new RowStyle(SizeType.Percent, 100f),
                        new RowStyle(SizeType.AutoSize),
                        new RowStyle(SizeType.AutoSize)
                    }
                };
                headerPanel.Controls.Add(infoBox, 0, 0);
                headerPanel.Controls.Add(animationPanel, 0, 1);
                headerPanel.Controls.Add(togglesPanel, 0, 2);

                ModelPreviewControl preview = new ModelPreviewControl(model)
                {
                    Dock = DockStyle.Fill
                };

                List<AnimationClip> headClips = new List<AnimationClip>();
                List<AnimationClip> visibleHeadClips = headClips;
                ModelData? headModel = null;
                bool applyingHead = false;

                int FindHeadClip(string name)
                {
                    for (int i = 0; i < visibleHeadClips.Count; i++)
                    {
                        if (string.Equals(visibleHeadClips[i].Name, name,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return i;
                        }
                    }
                    return -1;
                }

                void ApplyHeadAnimation()
                {
                    int index = headAnimationCombo.SelectedIndex - 1;
                    AnimationData? animation = index >= 0 && index < visibleHeadClips.Count
                        ? visibleHeadClips[index].Data
                        : null;
                    preview.SetHeadAnimation(animation);
                    playButton.Enabled = preview.CanPlay;
                }

                void PopulateHeadClips(List<AnimationClip> source)
                {
                    visibleHeadClips = source;
                    headAnimationCombo.BeginUpdate();
                    headAnimationCombo.Items.Clear();
                    headAnimationCombo.Items.Add("Bind pose");
                    foreach (AnimationClip clip in source)
                    {
                        headAnimationCombo.Items.Add(
                            $"{clip.Name} ({clip.Data.FrameCount} frames)");
                    }
                    headAnimationCombo.EndUpdate();
                    headAnimationCombo.Enabled = source.Count > 0;

                    int defaultClip = FindDefaultClip(source);
                    headAnimationCombo.SelectedIndex = defaultClip >= 0 ? defaultClip + 1 : 0;
                    ApplyHeadAnimation();
                }

                void SyncHeadClip(bool useDefaultWhenMissing)
                {
                    if (headModel == null || visibleHeadClips.Count == 0)
                    {
                        return;
                    }

                    int bodyIndex = animationCombo.SelectedIndex - 1;
                    if (bodyIndex < 0 || bodyIndex >= visibleClips.Count)
                    {
                        return;
                    }

                    string bodyName = visibleClips[bodyIndex].Name;
                    int match = FindHeadClip(bodyName);
                    if (match < 0)
                    {
                        if (!useDefaultWhenMissing)
                        {
                            return;
                        }
                        match = FindDefaultClip(visibleHeadClips);
                    }
                    if (match < 0)
                    {
                        return;
                    }

                    headAnimationCombo.SelectedIndex = match + 1;
                    ApplyHeadAnimation();
                }

                void ApplyHead(int comboIndex)
                {
                    if (applyingHead)
                    {
                        return;
                    }

                    applyingHead = true;
                    try
                    {
                        int choiceIndex = comboIndex - 1;
                        headModel = null;
                        headClips = new List<AnimationClip>();

                        if (choiceIndex >= 0 && choiceIndex < heads.Count)
                        {
                            HeadChoice choice = heads[choiceIndex];
                            string? headArchive = choice.ArchivePath;
                            try
                            {
                                using Stream? headStream = headArchive != null
                                    ? LoadHeadEntry(choice.Path, headArchive)
                                    : manager.loadRelatedEntry(choice.Path);
                                if (headStream != null)
                                {
                                    headModel = ModelManager.LoadModel(headStream, choice.Path);
                                    ModelMaterialLibrary headMaterials = manager.GetMaterialLibrary(
                                        headArchive ?? string.Empty);
                                    headMaterials.Apply(headModel);
                                    headClips = LoadAnimations(headModel, choice.Path, headArchive);
                                }
                            }
                            catch (Exception)
                            {
                                headModel = null;
                                headClips = new List<AnimationClip>();
                            }

                            if (headModel == null)
                            {
                                headLine = string.Empty;
                                MessageBox.Show(
                                    $"Could not load head model '{choice.Label}'.",
                                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                                headCombo.SelectedIndex = 0;
                            }
                            else
                            {
                                headLine =
                                    $"Head: {choice.Label} ({headModel.JointCount} joints, " +
                                    $"{headClips.Count} clips)\r\n";

                                // Follow the character of the selected head by
                                // switching the body animation set when one matches.
                                if (hasSubfolderClips)
                                {
                                    int setIndex = sets.FindIndex(set =>
                                        set.Source != null &&
                                        string.Equals(set.Label, choice.Label,
                                            StringComparison.OrdinalIgnoreCase));
                                    if (setIndex >= 0)
                                    {
                                        setCombo.SelectedIndex = setIndex;
                                    }
                                }
                            }
                        }
                        else
                        {
                            headLine = string.Empty;
                        }

                        preview.SetHead(headModel);
                        PopulateHeadClips(headClips);
                        SyncHeadClip(true);
                        UpdateInfo(visibleClips.Count);
                        playButton.Enabled = preview.CanPlay;
                    }
                    finally
                    {
                        applyingHead = false;
                    }
                }

                void ApplySkin(int comboIndex)
                {
                    int index = comboIndex - 1;
                    IReadOnlyDictionary<string, string>? remaps =
                        index >= 0 && index < skins.Count ? skins[index].Remaps : null;
                    (texturedMeshes, totalMeshes) = materials.Apply(model, remaps);
                    UpdateInfo(visibleClips.Count);
                    preview.Invalidate();
                }

                void ExportModel()
                {
                    string baseName = Path.GetFileNameWithoutExtension(
                        relativePath.Replace('\\', '/')) ?? "model";
                    if (baseName.Length == 0)
                    {
                        baseName = "model";
                    }

                    using (SaveFileDialog dialog = new SaveFileDialog
                    {
                        Title = "Export model as OBJ (with MTL and PNG textures)",
                        Filter = "Wavefront OBJ (*.obj)|*.obj",
                        FileName = baseName + ".obj",
                        AddExtension = true,
                        DefaultExt = "obj"
                    })
                    {
                        if (dialog.ShowDialog() != DialogResult.OK)
                        {
                            return;
                        }

                        try
                        {
                            ModelObjExporter.ExportResult result = preview.ExportToObj(
                                dialog.FileName, includeTextures: true,
                                includeHelperGeometry: helperToggle.Checked);
                            MessageBox.Show(
                                $"Export complete:\r\n{result.Surfaces} surfaces, " +
                                $"{result.Triangles} triangles, {result.Textures} textures.",
                                "Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show($"Export failed: {ex.Message}", "Export",
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    }
                }

                void Screenshot()
                {
                    using Bitmap? snapshot = preview.CaptureFrame();
                    if (snapshot == null)
                    {
                        MessageBox.Show("Nothing to capture yet.", "Screenshot",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    string baseName = Path.GetFileNameWithoutExtension(
                        relativePath.Replace('\\', '/')) ?? "model";
                    if (baseName.Length == 0)
                    {
                        baseName = "model";
                    }

                    using (SaveFileDialog dialog = new SaveFileDialog
                    {
                        Title = "Save screenshot",
                        Filter = "PNG image (*.png)|*.png",
                        FileName = baseName + ".png",
                        AddExtension = true,
                        DefaultExt = "png"
                    })
                    {
                        if (dialog.ShowDialog() != DialogResult.OK)
                        {
                            return;
                        }

                        try
                        {
                            snapshot.Save(dialog.FileName, ImageFormat.Png);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show($"Could not save screenshot: {ex.Message}",
                                "Screenshot", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    }
                }

                helperToggle.CheckedChanged += (_, _) => preview.ShowHelperGeometry = helperToggle.Checked;
                textureToggle.CheckedChanged += (_, _) => preview.ShowTextures = textureToggle.Checked;
                wireframeToggle.CheckedChanged += (_, _) => preview.Wireframe = wireframeToggle.Checked;
                exportButton.Click += (_, _) => ExportModel();
                screenshotButton.Click += (_, _) => Screenshot();
                animationCombo.SelectedIndexChanged += (_, _) =>
                {
                    int index = animationCombo.SelectedIndex - 1;
                    if (index < 0)
                    {
                        // The authored bind pose of a view model can have the
                        // held prop detached from the hand. Show the idle rest
                        // pose instead when the model provides one.
                        preview.SetBindPose(FindRestClip(visibleClips));
                    }
                    else
                    {
                        AnimationData? animation = index < visibleClips.Count
                            ? visibleClips[index].Data
                            : null;
                        preview.SetAnimation(animation);
                    }
                    playButton.Enabled = preview.CanPlay;
                    if (!applyingHead)
                    {
                        SyncHeadClip(false);
                    }
                };
                playButton.Click += (_, _) => preview.TogglePlayback();
                preview.PlaybackStateChanged += () =>
                {
                    playButton.Text = preview.IsPlaying ? "Pause" : "Play";
                    playButton.Enabled = preview.CanPlay;
                };
                if (hasSubfolderClips)
                {
                    setCombo.SelectedIndexChanged += (_, _) => ApplySet(setCombo.SelectedIndex);
                }
                if (heads.Count > 0)
                {
                    headCombo.SelectedIndexChanged += (_, _) => ApplyHead(headCombo.SelectedIndex);
                    headAnimationCombo.SelectedIndexChanged += (_, _) => ApplyHeadAnimation();
                }
                if (skins.Count > 0)
                {
                    skinCombo.SelectedIndexChanged += (_, _) => ApplySkin(skinCombo.SelectedIndex);
                }

                mainPanel.Controls.Add(headerPanel, 0, 0);
                mainPanel.Controls.Add(preview, 0, 1);
                panel.Controls.Add(mainPanel);

                ApplySet(defaultSet);

                if (heads.Count > 0)
                {
                    int defaultHead = 0;
                    for (int i = 0; i < heads.Count; i++)
                    {
                        if (heads[i].AutoSelect)
                        {
                            defaultHead = i + 1;
                            break;
                        }
                    }
                    headCombo.SelectedIndex = defaultHead;
                }

                preview.Focus();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading model: {ex.Message}", "Error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                file.Dispose();
            }
        }

        private sealed class AnimationClip
        {
            public string Name = string.Empty;
            public string Source = string.Empty;
            public AnimationData Data = null!;
        }

        /// <summary>
        /// Loads the animations stored next to the model (generated/anim/...
        /// mirrors generated/rendermodels/...) and drops clips whose skeleton
        /// does not match the model.
        /// </summary>
        private List<AnimationClip> LoadAnimations(ModelData model, string modelPath,
            string? archivePath = null)
        {
            List<AnimationClip> clips = new List<AnimationClip>();
            if (model.JointCount <= 0 || model.InverseBind.Length < model.JointCount)
            {
                return clips;
            }

            string folder = GetAnimationFolder(modelPath);
            List<string> entries;
            try
            {
                if (archivePath != null)
                {
                    entries = manager.FindArchiveEntries(archivePath, folder);
                    if (entries.Count == 0)
                    {
                        entries = manager.FindRelatedEntries(folder);
                    }
                }
                else
                {
                    entries = manager.FindRelatedEntries(folder);
                }
            }
            catch (Exception)
            {
                // Related archives are optional; the bind pose still works.
                return clips;
            }
            entries.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                if (!entry.EndsWith(".bmd5anim", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    using Stream? stream = archivePath != null
                        ? manager.loadArchiveEntry(archivePath, entry) ??
                          manager.loadRelatedEntry(entry)
                        : manager.loadRelatedEntry(entry);
                    if (stream == null)
                    {
                        continue;
                    }

                    AnimationData animation = AnimationManager.LoadAnimation(stream, entry);
                    if (animation.JointCount != model.JointCount ||
                        !JointsMatch(model, animation))
                    {
                        continue;
                    }

                    // Group clips by the first subfolder below the model's
                    // animation folder. For chars/marine.bmd5mesh that makes
                    // "sarge", "campbell" and so on selectable character sets
                    // instead of mixing every character's clips in one list.
                    string source = GetClipSource(folder, entry);
                    clips.Add(new AnimationClip
                    {
                        Name = Path.GetFileNameWithoutExtension(entry),
                        Source = source,
                        Data = animation
                    });
                }
                catch (Exception)
                {
                    // Skip unreadable clips; the model itself can still be previewed.
                }
            }

            return clips;
        }

        private static string GetAnimationFolder(string modelPath)
        {
            string path = modelPath.Replace('\\', '/');
            int slash = path.LastIndexOf('/');
            string folder = slash >= 0 ? path.Substring(0, slash + 1) : string.Empty;

            const string modelsPrefix = "generated/rendermodels/";
            if (folder.StartsWith(modelsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return string.Concat("generated/anim/", folder.AsSpan(modelsPrefix.Length));
            }
            return "generated/anim/" + folder;
        }

        private const string AnimationRoot = "generated/anim/models/md5/";

        /// <summary>
        /// True for a folder that sits directly under models/md5/ (chars/,
        /// props/, heads/, ...). Such a folder is shared by every model of that
        /// category, while its subdirectories belong to a single character.
        /// </summary>
        private static bool IsSharedAnimationFolder(string folder)
        {
            string normalized = folder.Replace('\\', '/');
            if (!normalized.StartsWith(AnimationRoot, StringComparison.OrdinalIgnoreCase) ||
                !normalized.EndsWith('/'))
            {
                return false;
            }

            string relative = normalized.Substring(AnimationRoot.Length);
            return relative.Length > 0 && relative.IndexOf('/') == relative.Length - 1;
        }

        private static string GetClipSource(string folder, string entry)
        {
            if (!entry.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            string tail = entry.Substring(folder.Length);
            int slash = tail.IndexOf('/');
            return slash < 0 ? string.Empty : tail.Substring(0, slash);
        }

        private static string GetFolderLabel(string folder)
        {
            string normalized = folder.Replace('\\', '/').TrimEnd('/');
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        /// <summary>
        /// Finds the reusable head models that can be attached to a body. The
        /// heads live in shared archives instead of the map archive that owns
        /// the body, so every related archive is scanned. When the body comes
        /// from _common.resources there are no heads in the related archives,
        /// so the player models fall back to the first map archive that has
        /// the matching player head.
        /// </summary>
        private List<HeadChoice> LoadHeadCandidates(string modelPath)
        {
            List<HeadChoice> heads = new List<HeadChoice>();
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int rootIndex = 0; rootIndex < headRoots.Length; rootIndex++)
            {
                List<string> entries;
                try
                {
                    entries = manager.FindAllRelatedEntries(headRoots[rootIndex]);
                }
                catch (Exception)
                {
                    continue;
                }

                entries.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string entry in entries)
                {
                    if (!entry.EndsWith(".bmd5mesh", StringComparison.OrdinalIgnoreCase) ||
                        !paths.Add(entry))
                    {
                        continue;
                    }

                    int slash = Math.Max(entry.LastIndexOf('/'), entry.LastIndexOf('\\'));
                    if (slash <= 0)
                    {
                        continue;
                    }

                    // Named characters have their own folder (heads/sarge/), but
                    // the generic and zombie heads are loose files in a shared
                    // "heads" or "zheads" folder, so use the file name there.
                    string folderLabel = GetFolderLabel(entry.Substring(0, slash + 1));
                    string label = string.Equals(folderLabel, "heads",
                            StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(folderLabel, "zheads", StringComparison.OrdinalIgnoreCase)
                            ? Path.GetFileNameWithoutExtension(entry)
                            : folderLabel;
                    if (label.Length == 0 || !labels.Add(label))
                    {
                        continue;
                    }

                    heads.Add(new HeadChoice
                    {
                        Label = label,
                        Path = entry
                    });
                }
            }

            string? playerHeadPath = GetPlayerHeadPath(modelPath);
            if (playerHeadPath != null)
            {
                HeadChoice? existing = heads.Find(head =>
                    string.Equals(head.Path, playerHeadPath, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.AutoSelect = true;
                }
                else
                {
                    HeadChoice? playerHead = FindPlayerHeadInMapArchives(modelPath);
                    if (playerHead != null && labels.Add(playerHead.Label))
                    {
                        heads.Add(playerHead);
                    }
                }
            }

            heads.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            return heads;
        }

        /// <summary>
        /// Finds .skin files that repair surfaces which use placeholder
        /// material names, or that hide helper surfaces. The D3XP player body
        /// is the important repair case: its mesh uses models/characters/
        /// player_character/body/belt2 and .../helmet/helmet3, which are not
        /// declared in any .mtr; only skins/characters/player/d3xp_sp maps
        /// them to the real belt and helmet materials. The poppy case is the
        /// hide case: skins/poppy remaps the leftover skeleton mesh to
        /// textures/common/nodraw. Skins that neither texture a missing
        /// surface nor hide one are not offered, so the selector stays
        /// focused on skins that make the preview match the game.
        /// </summary>
        private List<SkinChoice> LoadSkinCandidates(ModelData model,
            ModelMaterialLibrary materials)
        {
            List<SkinChoice> skins = new List<SkinChoice>();
            if (model.Meshes.Count == 0)
            {
                return skins;
            }

            string modelName = Path.GetFileNameWithoutExtension(
                model.Name.Replace('\\', '/')) ?? string.Empty;

            string? declaredSkin = FindDeclaredSkin(model);

            List<string> materialNames = new List<string>();
            HashSet<string> uniqueMaterials =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModelMesh mesh in model.Meshes)
            {
                if (mesh.Material.Length > 0 && uniqueMaterials.Add(mesh.Material))
                {
                    materialNames.Add(mesh.Material);
                }
            }
            if (materialNames.Count == 0)
            {
                return skins;
            }

            List<string> entries;
            try
            {
                entries = manager.FindAllRelatedEntries("skins/");
            }
            catch (Exception)
            {
                return skins;
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                if (!entry.EndsWith(".skin", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text;
                try
                {
                    using Stream? stream = manager.loadRelatedEntry(entry);
                    if (stream == null)
                    {
                        continue;
                    }
                    using StreamReader reader = new StreamReader(stream, Encoding.Latin1);
                    text = reader.ReadToEnd();
                }
                catch (Exception)
                {
                    continue;
                }

                foreach ((string name, Dictionary<string, string> remaps) in
                    ParseSkinText(text))
                {
                    if (!names.Add(name))
                    {
                        continue;
                    }

                    int coverage = 0;
                    int fixScore = 0;
                    int hideScore = 0;
                    int effectHideScore = 0;
                    foreach (string material in materialNames)
                    {
                        if (!remaps.TryGetValue(material, out string? replacement) ||
                            string.IsNullOrWhiteSpace(replacement) ||
                            string.Equals(material, replacement,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        coverage++;
                        if (materials.HidesSurface(replacement))
                        {
                            hideScore++;
                            if (IsEffectMaterial(material))
                            {
                                effectHideScore++;
                            }
                        }
                        else if (!materials.HasDiffuse(material) &&
                                 materials.HasDiffuse(replacement))
                        {
                            fixScore++;
                        }
                    }

                    if (fixScore <= 0 && hideScore <= 0)
                    {
                        continue;
                    }

                    string label = GetSkinLabel(name);

                    // Hide-only skins (no material repair) are only interesting
                    // when they belong to this model, such as skins/poppy and
                    // its poppyfx variants. Without this filter every monster
                    // skin would show up for poppy because those skins also
                    // hide the shared skeleton01 surface.
                    bool relatedName = modelName.Length > 0 &&
                        label.StartsWith(modelName, StringComparison.OrdinalIgnoreCase);
                    bool declared = declaredSkin != null && string.Equals(
                        NormalizeSkinPath(name), declaredSkin,
                        StringComparison.OrdinalIgnoreCase);
                    if (fixScore <= 0 && !relatedName && !declared)
                    {
                        continue;
                    }

                    if (hideScore > 0 && !LeavesVisibleSurface(model, remaps, materials))
                    {
                        // A skin that hides every surface (the CTF marine skins
                        // remap the standalone stump to nodraw) would make the
                        // whole model disappear. Such a skin is not a preview
                        // improvement, so leave it out.
                        continue;
                    }

                    skins.Add(new SkinChoice
                    {
                        Name = name,
                        Remaps = remaps,
                        Coverage = coverage,
                        FixScore = fixScore,
                        HideScore = hideScore,
                        // Only a declared skin that hides a real surface is a
                        // strong default. Hiding just the flare/beam cards is
                        // a level-specific variant (skins/dropshipnoflare) and
                        // must not disable muzzle flashes in the preview.
                        Declared = declared && hideScore > effectHideScore
                    });
                }
            }

            return skins;
        }

        /// <summary>
        /// Finds the skin an entity definition declares for this model. The
        /// game spawns the model through that definition, so its skin is the
        /// authoritative look; the single player body, for example, declares
        /// skins/characters/player/greenmarine, which hides the unused soldier
        /// body that would otherwise z-fight with the player and marine meshes.
        /// </summary>
        private string? FindDeclaredSkin(ModelData model)
        {
            string modelPath = NormalizeSkinPath(model.Name);
            if (modelPath.Length == 0)
            {
                return null;
            }

            // The definition files do not change while an archive is open, so
            // the answer is remembered by the manager. Without this every
            // model opened from a map archive re-read all definition files,
            // and resolving each one stats every related archive.
            if (manager.TryGetDeclaredSkin(modelPath, out string? known))
            {
                return known;
            }

            List<string> entries;
            try
            {
                entries = manager.FindAllRelatedEntries("def/");
            }
            catch (Exception)
            {
                return null;
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in entries)
            {
                if (!entry.EndsWith(".def", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text;
                try
                {
                    using Stream? stream = manager.loadRelatedEntry(entry);
                    if (stream == null)
                    {
                        continue;
                    }
                    using StreamReader reader = new StreamReader(stream, Encoding.Latin1);
                    text = reader.ReadToEnd();
                }
                catch (Exception)
                {
                    continue;
                }

                if (text.IndexOf(modelPath, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                string? skin = FindDeclaredSkinInText(text, modelPath);
                if (skin != null)
                {
                    manager.RememberDeclaredSkin(modelPath, skin);
                    return skin;
                }
            }

            manager.RememberDeclaredSkin(modelPath, null);
            return null;
        }

        /// <summary>
        /// Looks for "model &lt;name&gt; { skin &lt;path&gt; ... mesh &lt;modelPath&gt; }"
        /// blocks and returns the skin of the first one that lists this mesh.
        /// Nested animation blocks are skipped by tracking the brace depth.
        /// </summary>
        private static string? FindDeclaredSkinInText(string text, string modelPath)
        {
            List<string> tokens = TokenizeSkinText(text);
            for (int i = 0; i < tokens.Count; i++)
            {
                if (!tokens[i].Equals("model", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int brace = -1;
                for (int j = i + 1; j < tokens.Count && j < i + 8; j++)
                {
                    if (tokens[j] == "{")
                    {
                        brace = j;
                        break;
                    }
                    if (tokens[j] == "}" ||
                        tokens[j].Equals("model", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
                if (brace < 0)
                {
                    continue;
                }

                bool hasModel = false;
                string? skin = null;
                int depth = 0;
                for (int j = brace; j < tokens.Count; j++)
                {
                    string token = tokens[j];
                    if (token == "{")
                    {
                        depth++;
                        continue;
                    }
                    if (token == "}")
                    {
                        depth--;
                        if (depth <= 0)
                        {
                            break;
                        }
                        continue;
                    }
                    if (depth != 1)
                    {
                        continue;
                    }

                    if (token.Equals("skin", StringComparison.OrdinalIgnoreCase) &&
                        j + 1 < tokens.Count)
                    {
                        skin = NormalizeSkinPath(tokens[j + 1]);
                    }
                    else if (token.Equals("mesh", StringComparison.OrdinalIgnoreCase) &&
                        j + 1 < tokens.Count &&
                        NormalizeSkinPath(tokens[j + 1]).Equals(modelPath,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        hasModel = true;
                    }
                }

                if (hasModel && !string.IsNullOrEmpty(skin))
                {
                    return StripSkinExtension(skin!);
                }
            }

            return null;
        }

        private static string StripSkinExtension(string path)
        {
            return path.EndsWith(".skin", StringComparison.OrdinalIgnoreCase)
                ? path.Substring(0, path.Length - ".skin".Length)
                : path;
        }

        /// <summary>
        /// True for flare, beam, glow and similar effect cards. A skin that
        /// hides only these (skins/dropshipnoflare) is a level variant, not a
        /// body variant, and should not become the default look.
        /// </summary>
        private static bool IsEffectMaterial(string material)
        {
            string name = material.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0)
            {
                name = name.Substring(slash + 1);
            }

            return name.Contains("flare", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("flash", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("beam", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("glow", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("light", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("spark", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("smoke", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("muzzle", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("tracer", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("laser", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when at least one mesh still renders after the skin remaps are
        /// applied. Used to reject skins whose only effect would be to hide
        /// the complete model.
        /// </summary>
        private static bool LeavesVisibleSurface(ModelData model,
            Dictionary<string, string> remaps, ModelMaterialLibrary materials)
        {
            foreach (ModelMesh mesh in model.Meshes)
            {
                string material = mesh.Material;
                if (remaps.TryGetValue(material, out string? replacement) &&
                    !string.IsNullOrWhiteSpace(replacement))
                {
                    material = replacement;
                }
                if (!materials.HidesSurface(material))
                {
                    return true;
                }
            }
            return false;
        }

        private static string NormalizeSkinPath(string value)
        {
            return value.Trim().Trim('"').Replace('\\', '/').TrimStart('/');
        }

        /// <summary>
        /// Parses the "skin &lt;name&gt; { old new ... }" blocks of a .skin
        /// file. The format is a plain token stream; comments are stripped and
        /// braces are treated as their own tokens.
        /// </summary>
        private static List<(string Name, Dictionary<string, string> Remaps)>
            ParseSkinText(string text)
        {
            List<string> tokens = TokenizeSkinText(text);
            List<(string, Dictionary<string, string>)> result =
                new List<(string, Dictionary<string, string>)>();

            for (int i = 0; i < tokens.Count; i++)
            {
                if (!tokens[i].Equals("skin", StringComparison.OrdinalIgnoreCase) ||
                    i + 1 >= tokens.Count)
                {
                    continue;
                }

                string name = tokens[i + 1].Trim('"');
                int brace = -1;
                for (int j = i + 2; j < tokens.Count; j++)
                {
                    if (tokens[j] == "{")
                    {
                        brace = j;
                        break;
                    }
                    if (tokens[j].Equals("skin", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
                if (brace < 0)
                {
                    continue;
                }

                Dictionary<string, string> remaps =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int k = brace + 1;
                while (k < tokens.Count && tokens[k] != "}")
                {
                    if (k + 1 >= tokens.Count || tokens[k + 1] == "}")
                    {
                        break;
                    }

                    string from = NormalizeSkinPath(tokens[k]);
                    string to = NormalizeSkinPath(tokens[k + 1]);
                    if (from.Length > 0 && to.Length > 0)
                    {
                        remaps[from] = to;
                    }
                    k += 2;
                }

                if (name.Length > 0 && remaps.Count > 0)
                {
                    result.Add((name, remaps));
                }
                i = k;
            }

            return result;
        }

        private static List<string> TokenizeSkinText(string text)
        {
            List<string> tokens = new List<string>();
            StringBuilder token = new StringBuilder();

            void Flush()
            {
                if (token.Length > 0)
                {
                    tokens.Add(token.ToString());
                    token.Clear();
                }
            }

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n')
                    {
                        i++;
                    }
                    Flush();
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length &&
                           !(text[i] == '*' && text[i + 1] == '/'))
                    {
                        i++;
                    }
                    i++;
                    Flush();
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    Flush();
                    continue;
                }
                if (c == '{' || c == '}')
                {
                    Flush();
                    tokens.Add(c.ToString());
                    continue;
                }

                token.Append(c);
            }

            Flush();
            return tokens;
        }

        private static int FindDefaultSkin(List<SkinChoice> skins, string modelPath)
        {
            // Prefer the skin that fixes the most missing surfaces. When that
            // is a tie (the poppy skins only hide the skeleton), prefer the
            // skin whose own name matches the model, so skins/poppy wins over
            // poppyfx1/poppyfx2, which would replace the body with a hologram.
            string modelName = Path.GetFileNameWithoutExtension(
                modelPath.Replace('\\', '/')) ?? string.Empty;

            int best = 0;
            int bestFix = -1;
            int bestCoverage = -1;
            bool bestNameMatch = false;
            for (int i = 0; i < skins.Count; i++)
            {
                SkinChoice skin = skins[i];
                bool nameMatch = string.Equals(GetSkinLabel(skin.Name), modelName,
                    StringComparison.OrdinalIgnoreCase);
                bool bestDeclared = best > 0 && skins[best - 1].Declared;

                bool better;
                if (skin.Declared != bestDeclared)
                {
                    // The entity definition is what the game spawns, so its
                    // skin wins over every heuristic below.
                    better = skin.Declared;
                }
                else if (skin.FixScore != bestFix)
                {
                    better = skin.FixScore > bestFix;
                }
                else if (nameMatch != bestNameMatch)
                {
                    better = nameMatch;
                }
                else
                {
                    better = skin.Coverage > bestCoverage;
                }

                if (better)
                {
                    best = i + 1;
                    bestFix = skin.FixScore;
                    bestCoverage = skin.Coverage;
                    bestNameMatch = nameMatch;
                }
            }

            // A skin that only hides helper geometry is auto-selected only
            // when its name matches the model (skins/poppy) or when an entity
            // definition declares it (skins/characters/player/greenmarine).
            // Otherwise the model's raw state is the least surprising default;
            // the user can still pick the skin from the list.
            if (bestFix <= 0 && !bestNameMatch &&
                !(best > 0 && skins[best - 1].Declared))
            {
                return 0;
            }
            return best;
        }

        private static string GetSkinLabel(string name)
        {
            string normalized = name.Replace('\\', '/').TrimEnd('/');
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        /// <summary>
        /// Returns the head model that belongs to a player body. The campaign
        /// player body (spplayer) is in _common.resources, while its head is
        /// copied into every map archive. The Resurrection of Evil body uses
        /// the d3xp head model.
        /// </summary>
        private static string? GetPlayerHeadPath(string modelPath)
        {
            string file = Path.GetFileNameWithoutExtension(modelPath);
            if (file.Equals("spplayer", StringComparison.OrdinalIgnoreCase))
            {
                return "generated/rendermodels/models/md5/heads/player/player.bmd5mesh";
            }
            if (file.Equals("d3xp_spplayer", StringComparison.OrdinalIgnoreCase))
            {
                return "generated/rendermodels/models/md5/characters/player/head/d3xp_head.bmd5mesh";
            }
            return null;
        }

        /// <summary>
        /// Looks for the player head in the map archives. The game duplicates
        /// the head into every map archive so a level only loads the resources
        /// it needs; scanning the sorted map list and using the first match
        /// keeps _common.resources previews complete without loading a level.
        /// </summary>
        private HeadChoice? FindPlayerHeadInMapArchives(string modelPath)
        {
            string? headPath = GetPlayerHeadPath(modelPath);
            if (headPath == null)
            {
                return null;
            }

            string? resourcePath = manager.GetResourceFullPath();
            if (string.IsNullOrEmpty(resourcePath))
            {
                return null;
            }

            string? currentDirectory = Path.GetDirectoryName(resourcePath);
            if (string.IsNullOrEmpty(currentDirectory))
            {
                return null;
            }

            string mapsDirectory = Path.Combine(currentDirectory, "maps");
            if (!Directory.Exists(mapsDirectory))
            {
                // The open file may itself be a map archive.
                mapsDirectory = currentDirectory;
            }

            string[] archives;
            try
            {
                archives = Directory.GetFiles(mapsDirectory, "*.resources");
            }
            catch (Exception)
            {
                return null;
            }

            Array.Sort(archives, StringComparer.OrdinalIgnoreCase);
            foreach (string archivePath in archives)
            {
                List<string> matches;
                try
                {
                    matches = manager.FindArchiveEntries(archivePath, headPath);
                }
                catch (Exception)
                {
                    continue;
                }

                if (matches.Exists(name =>
                        string.Equals(name, headPath, StringComparison.OrdinalIgnoreCase)))
                {
                    bool resurrection = headPath.Contains("/d3xp_", StringComparison.OrdinalIgnoreCase);
                    return new HeadChoice
                    {
                        Label = resurrection ? "d3xp_player" : "player",
                        Path = headPath,
                        ArchivePath = archivePath,
                        AutoSelect = true
                    };
                }
            }

            return null;
        }

        /// <summary>
        /// Entries for a head that lives in a map archive. The map archive is
        /// searched first (it has the head mesh, textures and animations),
        /// then the ordinary related archives (_common.resources supplies the
        /// shared material declarations).
        /// </summary>
        private Stream? LoadHeadEntry(string path, string archivePath)
        {
            Stream? stream = manager.loadArchiveEntry(archivePath, path);
            return stream ?? manager.loadRelatedEntry(path);
        }

        /// <summary>
        /// The engine checks that the animation hierarchy matches the model
        /// before it assigns a clip (idMD5Anim::CheckModel). Do the same so a
        /// same-sized but unrelated skeleton is never applied.
        /// </summary>
        private static bool JointsMatch(ModelData model, AnimationData animation)
        {
            for (int i = 0; i < model.JointCount; i++)
            {
                if (!string.Equals(model.Joints[i].Name, animation.Joints[i].Name,
                        StringComparison.Ordinal) ||
                    model.Joints[i].Parent != animation.Joints[i].Parent)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Returns the idle clip used as a presentable rest pose for the
        /// "Bind pose" entry. Only a real idle clip qualifies; falling back to
        /// the first cinematic or combat clip would produce a misleading rest
        /// pose for models whose authored bind pose is fine.
        /// </summary>
        private static AnimationData? FindRestClip(List<AnimationClip> clips)
        {
            string[] preferred = { "idle", "idle1" };
            foreach (string name in preferred)
            {
                for (int i = 0; i < clips.Count; i++)
                {
                    if (string.Equals(clips[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return clips[i].Data;
                    }
                }
            }
            return null;
        }

        private static int FindDefaultClip(List<AnimationClip> clips)
        {
            string[] preferred = { "idle1", "idle", "initial", "walk1", "walk", "stand" };
            foreach (string name in preferred)
            {
                for (int i = 0; i < clips.Count; i++)
                {
                    if (string.Equals(clips[i].Name, name, StringComparison.OrdinalIgnoreCase) &&
                        !IsConstantReferencePose(clips[i]))
                    {
                        return i;
                    }
                }
            }

            // Skip pure reference poses (af_pose and friends) that animate
            // nothing, so the viewer opens on a clip that actually moves.
            for (int i = 0; i < clips.Count; i++)
            {
                if (clips[i].Data.AnimatedComponentCount > 0)
                {
                    return i;
                }
            }

            // Everything left is a constant pose. The engine renders the model's
            // default (bind) pose until a real animation starts, so do the same
            // instead of opening on a reference pose that may deform the mesh.
            for (int i = 0; i < clips.Count; i++)
            {
                if (!IsConstantReferencePose(clips[i]))
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// A constant clip whose name marks it as an engine reference pose
        /// (<c>initial</c>, <c>af_pose</c>, <c>ik_pose</c>, ...). The game uses
        /// these for the articulated figure and IK setup but never plays them as
        /// a visible animation. Such a clip can store joint transforms that
        /// differ from the bind pose (for example poppy's hair joints), so it is
        /// a poor default view even though the data itself is authentic.
        /// </summary>
        private static bool IsConstantReferencePose(AnimationClip clip)
        {
            if (clip.Data.AnimatedComponentCount > 0)
            {
                return false;
            }

            string name = clip.Name;
            return name.Equals("initial", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("af_pose", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("ik_pose", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("reginitial", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("bindpose", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("tpose", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("reference", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Picks a default camera yaw that shows the front of the model. Doom
        /// models are Z-up and usually face +X, but the toe joints give the
        /// real facing instead of hard-coding that convention.
        /// </summary>
        private static float ComputeDefaultYaw(ModelData model)
        {
            Vector2 forward = GetForwardDirection(model);

            // Look at the model from its front-right, like a portrait shot.
            const float sideAngle = -0.45f;
            float cos = MathF.Cos(sideAngle);
            float sin = MathF.Sin(sideAngle);
            float cameraX = forward.X * cos - forward.Y * sin;
            float cameraY = forward.X * sin + forward.Y * cos;

            // SoftwareRasterizer places the camera along (-sin(yaw), -cos(yaw)).
            return MathF.Atan2(-cameraX, -cameraY);
        }

        private static Vector2 GetForwardDirection(ModelData model)
        {
            Vector2 sum = FootDirection(model, "Lankle_r", leftToeNames) +
                          FootDirection(model, "Rankle_r", rightToeNames);
            if (sum.LengthSquared() < 1e-4f)
            {
                // Doom 3 models are authored facing +X, so keep the camera in
                // front even for models without humanoid foot joints.
                return Vector2.UnitX;
            }

            return Vector2.Normalize(sum);
        }

        private static Vector2 FootDirection(ModelData model, string ankleName, string[] toeNames)
        {
            int ankle = FindJoint(model, ankleName);
            if (ankle < 0 || !TryGetBindPosition(model, ankle, out Vector3 anklePosition))
            {
                return Vector2.Zero;
            }

            foreach (string toeName in toeNames)
            {
                int toe = FindJoint(model, toeName);
                if (toe >= 0 && TryGetBindPosition(model, toe, out Vector3 toePosition))
                {
                    return new Vector2(
                        toePosition.X - anklePosition.X,
                        toePosition.Y - anklePosition.Y);
                }
            }

            return Vector2.Zero;
        }

        private static int FindJoint(ModelData model, string name)
        {
            for (int i = 0; i < model.Joints.Count; i++)
            {
                if (string.Equals(model.Joints[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// True when the model's own meshes contain head geometry, i.e. at
        /// least one vertex is weighted to the head control/head joints.
        /// Such models (poppy, the hazmat marine) already include a head and
        /// must not get a second one attached. Player bodies keep the head as
        /// a separate model, so their body meshes carry no head weights even
        /// though the skeleton declares neck/head control joints.
        /// </summary>
        private static bool HasOwnHeadGeometry(ModelData model)
        {
            if (model.Joints.Count == 0)
            {
                return false;
            }

            bool[] headJoints = new bool[model.Joints.Count];
            bool anyHeadJoint = false;
            for (int i = 0; i < model.Joints.Count; i++)
            {
                string name = model.Joints[i].Name;
                if (name.Equals("Head", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("headcontrol", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("HEAD_", StringComparison.OrdinalIgnoreCase))
                {
                    headJoints[i] = true;
                    anyHeadJoint = true;
                }
            }
            if (!anyHeadJoint)
            {
                return false;
            }

            foreach (ModelMesh mesh in model.Meshes)
            {
                if (!mesh.HasSkinning)
                {
                    continue;
                }

                byte[] joints = mesh.JointIndices;
                byte[] weights = mesh.JointWeights;
                for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
                {
                    int baseIndex = vertex * 4;
                    for (int bone = 0; bone < 4; bone++)
                    {
                        if (weights[baseIndex + bone] == 0)
                        {
                            continue;
                        }
                        int joint = joints[baseIndex + bone];
                        if (joint < headJoints.Length && headJoints[joint])
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Mirrors idActor::CopyJointsFromBodyToHead for the joints that matter
        /// for rendering: the neck and head control joints are taken from the
        /// body so the head follows the body animation.
        /// </summary>
        private static JointCopy[] BuildJointCopies(ModelData body, ModelData? head)
        {
            if (head == null)
            {
                return Array.Empty<JointCopy>();
            }

            List<JointCopy> copies = new List<JointCopy>();
            void Add(string name)
            {
                int from = FindJoint(body, name);
                int to = FindJoint(head, name);
                if (from >= 0 && to >= 0)
                {
                    copies.Add(new JointCopy(from, to));
                }
            }

            Add("neckcontrol");
            Add("headcontrol");
            return copies.ToArray();
        }

        private static bool TryGetBindPosition(ModelData model, int joint, out Vector3 position)
        {
            position = Vector3.Zero;
            if ((uint)joint >= (uint)model.InverseBind.Length ||
                !Matrix4x4.Invert(model.InverseBind[joint], out Matrix4x4 bindWorld))
            {
                return false;
            }

            position = new Vector3(bindWorld.M14, bindWorld.M24, bindWorld.M34);
            return true;
        }

        private static string Format(float value)
        {
            return value.ToString("0.##", culture);
        }

        /// <summary>
        /// Interactive preview surface. The model is rasterized into a bitmap
        /// with a software renderer, so no graphics API is required.
        /// </summary>
        private sealed class ModelPreviewControl : Control
        {
            private const float OrbitSpeed = 0.01f;
            private const float ZoomStep = 1.1f;
            private const float MaxPitch = 1.45f;

            private readonly ModelData model;
            private readonly ModelCamera camera = new ModelCamera();
            private readonly Timer playbackTimer;
            private readonly float minDistance;
            private readonly float maxDistance;
            private readonly float defaultYaw;
            private readonly float defaultPitch;

            private Bitmap? frame;
            private int[] pixels = Array.Empty<int>();
            private float[] depth = Array.Empty<float>();
            private int frameWidth;
            private int frameHeight;

            /// <summary>
            /// Reused per-mesh buffers (screen coordinates, normals, triangle
            /// rows) that survive between frames, so a frame does not allocate
            /// these arrays again on every mouse move or animation tick.
            /// </summary>
            private readonly RasterizerScratch scratch = new RasterizerScratch();
            private bool distanceInitialized;
            private bool showHelperGeometry;
            private bool showTextures = true;
            private bool wireframe;

            private AnimationData? animation;
            private ModelPose? animationPose;
            private ModelPose? bindPose;
            private ModelPose? restPose;
            private float animationTime;
            private bool playing;
            private bool showMuzzleFlash;

            private ModelData? headModel;
            private AnimationData? headAnimation;
            private ModelPose? headPose;
            private Matrix4x4 headTransform = Matrix4x4.Identity;
            private int shoulderJoint = -1;
            private JointCopy[] jointCopies = Array.Empty<JointCopy>();

            private Point lastPoint;
            private bool dragging;

            private Point lastPanPoint;
            private bool panning;

            private readonly Font frameFont = new Font("Consolas", 9.5f, FontStyle.Regular);
            private readonly Brush frameBrush = new SolidBrush(Color.FromArgb(230, 235, 240));
            private readonly Brush frameBackBrush = new SolidBrush(Color.FromArgb(150, 0, 0, 0));

            public event Action? PlaybackStateChanged;

            public bool IsPlaying => playing;

            public bool CanPlay => animation != null || headAnimation != null;

            public bool ShowHelperGeometry
            {
                get => showHelperGeometry;
                set
                {
                    if (showHelperGeometry == value)
                    {
                        return;
                    }
                    showHelperGeometry = value;
                    Invalidate();
                }
            }

            public bool ShowTextures
            {
                get => showTextures;
                set
                {
                    if (showTextures == value)
                    {
                        return;
                    }
                    showTextures = value;
                    Invalidate();
                }
            }

            /// <summary>
            /// Overlays the triangle edges on the shaded frame (a
            /// "solid wireframe" view). The pure wireframe mode of the
            /// renderer is not exposed.
            /// </summary>
            public bool Wireframe
            {
                get => wireframe;
                set
                {
                    if (wireframe == value)
                    {
                        return;
                    }
                    wireframe = value;
                    Invalidate();
                }
            }

            /// <summary>
            /// Writes the model shown in the viewer to a Wavefront OBJ file
            /// (with an MTL file and PNG textures) at the current on screen
            /// pose. Returns what was written for the success message.
            /// </summary>
            public ModelObjExporter.ExportResult ExportToObj(string objPath,
                bool includeTextures, bool includeHelperGeometry)
            {
                ModelPose? displayPose = animationPose ?? restPose;
                ModelRenderItem[] items;
                if (headModel != null && headPose != null)
                {
                    items = new[]
                    {
                        new ModelRenderItem(model, displayPose, Matrix4x4.Identity),
                        new ModelRenderItem(headModel, headPose, headTransform)
                    };
                }
                else
                {
                    items = new[] { new ModelRenderItem(model, displayPose, Matrix4x4.Identity) };
                }

                return ModelObjExporter.Export(objPath, items, includeTextures,
                    includeHelperGeometry, showMuzzleFlash);
            }

            /// <summary>
            /// Copies the last rendered frame (including the frame-counter
            /// overlay) into a new bitmap for a screenshot. Returns null when
            /// nothing has been rendered yet.
            /// </summary>
            public Bitmap? CaptureFrame()
            {
                Bitmap? current = frame;
                if (current == null)
                {
                    return null;
                }

                Bitmap snapshot = new Bitmap(current.Width, current.Height,
                    PixelFormat.Format32bppArgb);
                using (Graphics graphics = Graphics.FromImage(snapshot))
                {
                    graphics.DrawImageUnscaled(current, 0, 0);
                    DrawFrameOverlay(graphics);
                }
                return snapshot;
            }

            /// <summary>
            /// Switches to the given clip (or back to the bind pose) and starts
            /// playing it. The pose is evaluated on the UI thread.
            /// </summary>
            public void SetAnimation(AnimationData? value)
            {
                animation = value;
                animationTime = 0f;
                animationPose = value != null
                    ? PoseEvaluator.Evaluate(model, value, 0f, reuse: animationPose)
                    : null;
                restPose = null;
                bindPose = null;
                showMuzzleFlash = IsAttackClip(value);

                playing = CanPlay;
                UpdateCompositePose();
                UpdateTimer();

                ResetTargetToBounds();
                if (frameWidth > 0 && frameHeight > 0)
                {
                    camera.Distance = ComputeFitDistance(frameWidth, frameHeight);
                }

                PlaybackStateChanged?.Invoke();
                Invalidate();
            }

            /// <summary>
            /// Shows a static rest pose. View-model bind poses are authored as
            /// a neutral T-pose where held props can float away from the hand
            /// (the soulcube cube sits beside the open palm), so the caller may
            /// pass the first frame of the idle clip as a presentable bind pose.
            /// The raw skeleton bind pose is still used to attach heads.
            /// </summary>
            public void SetBindPose(AnimationData? restAnimation)
            {
                animation = null;
                animationTime = 0f;
                animationPose = null;
                restPose = restAnimation != null
                    ? PoseEvaluator.Evaluate(model, restAnimation, 0f)
                    : null;
                bindPose = null;
                showMuzzleFlash = false;
                playing = false;

                UpdateCompositePose();
                UpdateTimer();

                ResetTargetToBounds();
                if (frameWidth > 0 && frameHeight > 0)
                {
                    camera.Distance = ComputeFitDistance(frameWidth, frameHeight);
                }

                PlaybackStateChanged?.Invoke();
                Invalidate();
            }

            /// <summary>
            /// Attaches a head model (or removes it when null). The head origin
            /// follows the body's Shoulders joint and its orientation follows
            /// that joint's rotation relative to the bind pose, matching
            /// idActor::SetupHead (BindToJoint with orientation). The body
            /// neck/head control joints are copied so the facial animation is
            /// layered on top of the body pose.
            /// </summary>
            public void SetHead(ModelData? value)
            {
                headModel = value;
                headAnimation = null;
                headPose = null;
                headTransform = Matrix4x4.Identity;
                shoulderJoint = value != null ? FindJoint(model, "Shoulders") : -1;
                jointCopies = BuildJointCopies(model, value);
                animationTime = 0f;
                bindPose = null;
                if (animation != null)
                {
                    animationPose = PoseEvaluator.Evaluate(model, animation, 0f,
                        reuse: animationPose);
                }

                playing = CanPlay;
                UpdateCompositePose();
                UpdateTimer();

                ResetTargetToBounds();
                if (frameWidth > 0 && frameHeight > 0)
                {
                    camera.Distance = ComputeFitDistance(frameWidth, frameHeight);
                }

                PlaybackStateChanged?.Invoke();
                Invalidate();
            }

            public void SetHeadAnimation(AnimationData? value)
            {
                headAnimation = value;
                if (value != null)
                {
                    playing = true;
                }

                UpdateCompositePose();
                UpdateTimer();
                PlaybackStateChanged?.Invoke();
                Invalidate();
            }

            public void TogglePlayback()
            {
                if (!CanPlay)
                {
                    return;
                }

                playing = !playing;
                UpdateTimer();
                PlaybackStateChanged?.Invoke();
                Invalidate();
            }

            private void UpdateTimer()
            {
                if (!CanPlay)
                {
                    playing = false;
                }

                if (playing)
                {
                    playbackTimer.Start();
                }
                else
                {
                    playbackTimer.Stop();
                }
            }

            private void UpdateCompositePose()
            {
                headPose = null;
                headTransform = Matrix4x4.Identity;
                if (headModel == null || shoulderJoint < 0)
                {
                    return;
                }

                ModelPose bodyPose = animationPose ?? restPose ?? GetBindPose();
                if ((uint)shoulderJoint >= (uint)bodyPose.WorldMatrices.Length)
                {
                    return;
                }

                Matrix4x4 shoulder = bodyPose.WorldMatrices[shoulderJoint];
                Matrix4x4 bindShoulder = GetBindPose().WorldMatrices[shoulderJoint];
                headTransform = CreateRelativeJointTransform(shoulder, bindShoulder);

                try
                {
                    headPose = PoseEvaluator.Evaluate(headModel, headAnimation,
                        animationTime, jointCopies, bodyPose, reuse: headPose);
                }
                catch (Exception)
                {
                    headPose = null;
                }
            }

            private ModelPose GetBindPose()
            {
                return bindPose ??= PoseEvaluator.CreateBindPose(model);
            }

            /// <summary>
            /// Builds the transform that carries the head from its bind pose to
            /// the current body pose. The head is bound to the body Shoulders
            /// joint with orientation (idActor::SetupHead calls
            /// BindToJoint(..., true)), so it follows that joint's rotation
            /// relative to the bind pose as well as its position. Using the
            /// relative rotation keeps the head aligned when a cinematic clip
            /// turns the whole body around.
            /// </summary>
            private static Matrix4x4 CreateRelativeJointTransform(Matrix4x4 current,
                Matrix4x4 bind)
            {
                Matrix4x4 currentRotation = current;
                currentRotation.M14 = 0f;
                currentRotation.M24 = 0f;
                currentRotation.M34 = 0f;
                currentRotation.M44 = 1f;

                Matrix4x4 bindRotation = bind;
                bindRotation.M14 = 0f;
                bindRotation.M24 = 0f;
                bindRotation.M34 = 0f;
                bindRotation.M44 = 1f;

                Matrix4x4 inverseBind;
                if (!Matrix4x4.Invert(bindRotation, out inverseBind))
                {
                    inverseBind = Matrix4x4.Identity;
                }

                Matrix4x4 transform = Matrix4x4.Multiply(currentRotation, inverseBind);
                // The joint matrices use the column-vector layout (like
                // PoseEvaluator), while Vector3.Transform expects the
                // row-vector layout, so transpose the rotation.
                transform = Matrix4x4.Transpose(transform);
                // Vector3.Transform stores the translation in the last row.
                transform.M41 = current.M14;
                transform.M42 = current.M24;
                transform.M43 = current.M34;
                transform.M44 = 1f;
                return transform;
            }

            private void AdvanceAnimation()
            {
                if (!CanPlay)
                {
                    playing = false;
                    playbackTimer.Stop();
                    PlaybackStateChanged?.Invoke();
                    return;
                }

                float step = playbackTimer.Interval / 1000f;
                if (animation != null)
                {
                    float duration = animation.DurationSeconds;
                    if (duration > 0f)
                    {
                        animationTime += step;
                        if (animationTime >= duration)
                        {
                            animationTime %= duration;
                        }
                    }
                    else
                    {
                        animationTime += step;
                    }
                }
                else
                {
                    animationTime += step;
                }

                try
                {
                    if (animation != null)
                    {
                        animationPose = PoseEvaluator.Evaluate(model, animation, animationTime,
                            reuse: animationPose);
                    }
                    UpdateCompositePose();
                }
                catch (Exception)
                {
                    playing = false;
                    playbackTimer.Stop();
                    PlaybackStateChanged?.Invoke();
                    return;
                }

                Invalidate();
            }

            public ModelPreviewControl(ModelData model)
            {
                this.model = model;

                playbackTimer = new Timer { Interval = 33 };
                playbackTimer.Tick += (_, _) => AdvanceAnimation();

                SetStyle(ControlStyles.AllPaintingInWmPaint |
                         ControlStyles.UserPaint |
                         ControlStyles.OptimizedDoubleBuffer |
                         ControlStyles.Selectable, true);
                UpdateStyles();

                TabStop = true;
                BackColor = Color.FromArgb(28, 30, 36);

                (Vector3 boundsMin, Vector3 boundsMax) = model.GetRenderBounds();
                float radius = MathF.Max((boundsMax - boundsMin).Length() * 0.5f, 0.001f);
                // Deep zoom is allowed because the renderer no longer ties the
                // minimum distance to the whole-scene radius. That makes it
                // possible to inspect one object inside a model whose bounds are
                // stretched by a distant part (for example a flying projectile).
                minDistance = MathF.Max(radius * 0.0001f, 0.01f);
                maxDistance = radius * 400f;

                camera.Target = (boundsMin + boundsMax) * 0.5f;
                camera.HasTarget = true;

                defaultYaw = ComputeDefaultYaw(model);
                defaultPitch = 0.2f;
                camera.Yaw = defaultYaw;
                camera.Pitch = defaultPitch;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);

                try
                {
                    EnsureFrame();
                }
                catch (Exception)
                {
                    frame?.Dispose();
                    frame = null;
                    frameWidth = 0;
                    frameHeight = 0;
                }

                if (frame != null)
                {
                    e.Graphics.DrawImageUnscaled(frame, 0, 0);
                }

                DrawFrameOverlay(e.Graphics);
            }

            /// <summary>
            /// Shows the current animation frame over the rendered image. The
            /// overlay is drawn after the bitmap so it stays readable at any
            /// camera angle and updates with every playback tick.
            /// </summary>
            private void DrawFrameOverlay(Graphics graphics)
            {
                string? text = GetFrameOverlayText();
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                SizeF size = graphics.MeasureString(text, frameFont);
                const float margin = 8f;
                float x = margin;
                float y = ClientSize.Height - size.Height - margin;
                if (y < margin)
                {
                    y = margin;
                }

                graphics.FillRectangle(frameBackBrush, x - 3f, y - 1f,
                    size.Width + 6f, size.Height + 2f);
                graphics.DrawString(text, frameFont, frameBrush, x, y);
            }

            private string? GetFrameOverlayText()
            {
                string? text = null;
                if (animation != null)
                {
                    text = $"Frame {GetCurrentFrame(animation, animationTime)} / {animation.FrameCount}";
                }
                if (headModel != null && headAnimation != null)
                {
                    string headText =
                        $"Head {GetCurrentFrame(headAnimation, animationTime)} / {headAnimation.FrameCount}";
                    text = text == null ? headText : text + "   " + headText;
                }
                return text;
            }

            /// <summary>
            /// Maps the playback time to a 1-based frame number. The evaluator
            /// interpolates between frames, so round to the nearest keyframe
            /// like the engine's frame counter does.
            /// </summary>
            private static int GetCurrentFrame(AnimationData clip, float time)
            {
                if (clip.FrameCount <= 1)
                {
                    return 1;
                }

                float frameRate = clip.FrameRate > 0 ? clip.FrameRate : 24f;
                int frame = (int)MathF.Floor(time * frameRate + 0.5f);
                if (frame < 0)
                {
                    frame = 0;
                }
                else if (frame >= clip.FrameCount)
                {
                    frame = clip.FrameCount - 1;
                }
                return frame + 1;
            }

            /// <summary>
            /// Muzzle flashes are only drawn by the engine for a moment after
            /// a weapon fires. The viewer does not have shader parms, so it
            /// approximates this by showing the effect cards only while an
            /// attack/fire clip is selected. Wind-up and recovery clips
            /// (attackstart/attackend) do not fire, so they stay flash-free.
            /// </summary>
            private static bool IsAttackClip(AnimationData? clip)
            {
                if (clip == null)
                {
                    return false;
                }

                string name = Path.GetFileNameWithoutExtension(clip.Name);
                if (name.Contains("start", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("end", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return name.Contains("attack", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("fire", StringComparison.OrdinalIgnoreCase) ||
                       name.Contains("shoot", StringComparison.OrdinalIgnoreCase);
            }

            private void EnsureFrame()
            {
                int width = ClientSize.Width;
                int height = ClientSize.Height;
                if (width <= 0 || height <= 0)
                {
                    return;
                }

                if (!distanceInitialized)
                {
                    camera.Distance = ComputeFitDistance(width, height);
                    distanceInitialized = true;
                }

                if (frame == null || frameWidth != width || frameHeight != height)
                {
                    frame?.Dispose();
                    frame = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    pixels = new int[width * height];
                    depth = new float[width * height];
                    frameWidth = width;
                    frameHeight = height;
                }

                ModelPose? displayPose = animationPose ?? restPose;
                RenderSettings render = new RenderSettings
                {
                    ShowHelperGeometry = showHelperGeometry,
                    ShowTextures = showTextures,
                    ShowMuzzleFlash = showMuzzleFlash,
                    Mode = wireframe ? RenderMode.SolidWireframe : RenderMode.Solid
                };
                if (headModel != null && headPose != null)
                {
                    SoftwareRasterizer.Render(new[]
                    {
                        new ModelRenderItem(model, displayPose, Matrix4x4.Identity),
                        new ModelRenderItem(headModel, headPose, headTransform)
                    }, width, height, camera, pixels, depth, render, scratch);
                }
                else
                {
                    SoftwareRasterizer.Render(new[]
                    {
                        new ModelRenderItem(model, displayPose, Matrix4x4.Identity)
                    }, width, height, camera, pixels, depth, render, scratch);
                }

                BitmapData bitmapData = frame.LockBits(
                    new Rectangle(0, 0, width, height),
                    ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppArgb);
                try
                {
                    Marshal.Copy(pixels, 0, bitmapData.Scan0, pixels.Length);
                }
                finally
                {
                    frame.UnlockBits(bitmapData);
                }
            }

            private (Vector3 Min, Vector3 Max) GetCurrentBounds()
            {
                Vector3 min;
                Vector3 max;
                ModelPose? displayPose = animationPose ?? restPose;

                // Use the geometry of the current frame. The evaluator's stored
                // bounds cover every frame of the clip, so a part that travels
                // far away (a projectile) would otherwise make the viewer frame
                // the whole trajectory instead of what is on screen right now.
                bool hasPoseBounds = false;
                if (displayPose != null)
                {
                    hasPoseBounds = TryGetPoseBounds(displayPose, out min, out max);
                }
                else
                {
                    min = default;
                    max = default;
                }
                if (!hasPoseBounds)
                {
                    if (displayPose != null && displayPose.HasBounds)
                    {
                        min = displayPose.BoundsMin;
                        max = displayPose.BoundsMax;
                    }
                    else
                    {
                        (min, max) = model.GetRenderBounds();
                    }
                }

                if (headModel != null && headPose != null && headPose.HasBounds)
                {
                    IncludeTransformedBounds(headPose.BoundsMin, headPose.BoundsMax,
                        headTransform, ref min, ref max);
                }

                return (min, max);
            }

            /// <summary>
            /// Computes exact bounds from the evaluated vertex arrays of a pose.
            /// Unlike <see cref="ModelPose.BoundsMin"/>/<see cref="ModelPose.BoundsMax"/>
            /// these are the positions drawn for the selected animation time, not
            /// the union of the whole clip.
            /// </summary>
            private static bool TryGetPoseBounds(ModelPose pose, out Vector3 min, out Vector3 max)
            {
                min = new Vector3(float.PositiveInfinity);
                max = new Vector3(float.NegativeInfinity);
                Vector3[][] positions = pose.Positions;
                for (int mesh = 0; mesh < positions.Length; mesh++)
                {
                    Vector3[] vertices = positions[mesh];
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        Vector3 point = vertices[i];
                        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
                            !float.IsFinite(point.Z))
                        {
                            continue;
                        }

                        min = Vector3.Min(min, point);
                        max = Vector3.Max(max, point);
                    }
                }

                bool valid = float.IsFinite(min.X) && float.IsFinite(max.X) &&
                    (max - min).LengthSquared() > 1e-6f;
                if (!valid)
                {
                    min = default;
                    max = default;
                }

                return valid;
            }

            private static void IncludeTransformedBounds(Vector3 localMin, Vector3 localMax,
                Matrix4x4 transform, ref Vector3 min, ref Vector3 max)
            {
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = new Vector3(
                        (corner & 1) == 0 ? localMin.X : localMax.X,
                        (corner & 2) == 0 ? localMin.Y : localMax.Y,
                        (corner & 4) == 0 ? localMin.Z : localMax.Z);
                    point = Vector3.Transform(point, transform);
                    if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
                        !float.IsFinite(point.Z))
                    {
                        continue;
                    }

                    min = Vector3.Min(min, point);
                    max = Vector3.Max(max, point);
                }
            }

            private float ComputeFitDistance(int width, int height)
            {
                (Vector3 boundsMin, Vector3 boundsMax) = GetCurrentBounds();
                float radius = MathF.Max((boundsMax - boundsMin).Length() * 0.5f, 0.001f);

                float halfVertical = camera.FieldOfView * 0.5f;
                float aspect = height > 0 ? (float)width / height : 1f;
                float halfHorizontal = MathF.Atan(MathF.Tan(halfVertical) * aspect);
                float halfAngle = MathF.Max(MathF.Min(halfVertical, halfHorizontal), 0.05f);

                float distance = radius / MathF.Sin(halfAngle) * 1.05f;
                return Math.Clamp(distance, minDistance, maxDistance);
            }

            private void ResetTargetToBounds()
            {
                (Vector3 boundsMin, Vector3 boundsMax) = GetCurrentBounds();
                camera.Target = (boundsMin + boundsMax) * 0.5f;
                camera.HasTarget = true;
            }

            private void ResetView()
            {
                camera.Yaw = defaultYaw;
                camera.Pitch = defaultPitch;
                camera.PanX = 0f;
                camera.PanY = 0f;
                ResetTargetToBounds();
                if (frameWidth > 0 && frameHeight > 0)
                {
                    camera.Distance = ComputeFitDistance(frameWidth, frameHeight);
                }
                Invalidate();
            }

            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                Invalidate();
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                Focus();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left)
                {
                    Focus();
                    dragging = true;
                    lastPoint = e.Location;
                    Capture = true;
                }
                else if (e.Button == MouseButtons.Right)
                {
                    Focus();
                    panning = true;
                    lastPanPoint = e.Location;
                    Capture = true;
                }
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button == MouseButtons.Left)
                {
                    dragging = false;
                    Capture = panning;
                }
                else if (e.Button == MouseButtons.Right)
                {
                    panning = false;
                    lastPoint = e.Location;
                    Capture = dragging;
                }
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);

                if (panning)
                {
                    int panDeltaX = e.X - lastPanPoint.X;
                    int panDeltaY = e.Y - lastPanPoint.Y;
                    lastPanPoint = e.Location;

                    if (!camera.HasTarget)
                    {
                        ResetTargetToBounds();
                    }

                    // Move the orbit pivot in the camera plane. Scaling by the
                    // current distance keeps the grabbed point under the mouse
                    // and, unlike a screen-space offset, still works after a
                    // deep zoom into one object.
                    float worldPerPixel = 2f * camera.Distance *
                        MathF.Tan(camera.FieldOfView * 0.5f) / MathF.Max(Height, 1);
                    Vector3 right = GetCameraRight();
                    Vector3 up = GetCameraUp();

                    camera.Target -= panDeltaX * worldPerPixel * right;
                    camera.Target += panDeltaY * worldPerPixel * up;
                    Invalidate();
                    return;
                }

                if (!dragging)
                {
                    return;
                }

                int deltaX = e.X - lastPoint.X;
                int deltaY = e.Y - lastPoint.Y;
                lastPoint = e.Location;

                camera.Yaw += deltaX * OrbitSpeed;
                camera.Pitch = Math.Clamp(camera.Pitch + deltaY * OrbitSpeed, -MaxPitch, MaxPitch);
                Invalidate();
            }

            private Vector3 GetCameraRight()
            {
                return new Vector3(MathF.Cos(camera.Yaw), -MathF.Sin(camera.Yaw), 0f);
            }

            private Vector3 GetCameraUp()
            {
                float sinPitch = MathF.Sin(camera.Pitch);
                float cosPitch = MathF.Cos(camera.Pitch);
                return new Vector3(
                    sinPitch * MathF.Sin(camera.Yaw),
                    sinPitch * MathF.Cos(camera.Yaw),
                    cosPitch);
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);

                float factor = MathF.Pow(ZoomStep, -e.Delta / 120f);
                float newDistance = Math.Clamp(
                    camera.Distance * factor, minDistance, maxDistance);
                if (MathF.Abs(newDistance - camera.Distance) <=
                    1e-5f * MathF.Max(camera.Distance, 1f))
                {
                    return;
                }

                if (!camera.HasTarget)
                {
                    ResetTargetToBounds();
                }

                int viewWidth = Math.Max(Width, 1);
                int viewHeight = Math.Max(Height, 1);
                float halfWidth = viewWidth * 0.5f;
                float halfHeight = viewHeight * 0.5f;
                float nx = (e.X - halfWidth) / halfWidth;
                float ny = (halfHeight - e.Y) / halfHeight;

                // Zoom towards the point under the cursor. Besides being the
                // expected behaviour, this is how a small object inside a model
                // with huge bounds is reached without panning across thousands
                // of world units first.
                if (nx * nx + ny * ny > 1e-8f)
                {
                    float tangent = MathF.Tan(camera.FieldOfView * 0.5f);
                    float aspect = (float)viewWidth / viewHeight;
                    Vector3 right = GetCameraRight();
                    Vector3 up = GetCameraUp();
                    float offset = (camera.Distance - newDistance) * tangent;

                    camera.Target += right * (nx * offset * aspect);
                    camera.Target += up * (ny * offset);
                }

                camera.Distance = newDistance;
                Invalidate();
            }

            protected override void OnDoubleClick(EventArgs e)
            {
                base.OnDoubleClick(e);
                ResetView();
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (e.KeyCode == Keys.R)
                {
                    ResetView();
                    e.Handled = true;
                }
                else if (e.KeyCode == Keys.Space)
                {
                    TogglePlayback();
                    e.Handled = true;
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    playbackTimer.Stop();
                    playbackTimer.Dispose();
                    frame?.Dispose();
                    frame = null;
                    frameFont.Dispose();
                    frameBrush.Dispose();
                    frameBackBrush.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
