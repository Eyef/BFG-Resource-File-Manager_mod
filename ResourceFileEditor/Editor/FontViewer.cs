using ResourceFileEditor.Manager;
using ResourceFileEditor.Manager.Font;
using ResourceFileEditor.utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Globalization;
using System.Windows.Forms;
using System.Reflection;

namespace ResourceFileEditor.Editor
{
    sealed class FontViewer : Editor
    {
        private readonly ManagerImpl manager;
        private static readonly CultureInfo culture = CultureInfo.InvariantCulture;

        public FontViewer(ManagerImpl manager)
        {
            this.manager = manager;
        }

        public void start(Panel panel, TreeNode node)
        {
            string relativePath = PathParser.NodetoPath(node);
            Stream? file = manager.loadEntry(relativePath);
            if (file == null) return;

            try
            {
                FontData fontData = FontManager.LoadFont(file);

                // Main container
                TableLayoutPanel mainPanel = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    RowCount = 2,
                    ColumnCount = 1,
                    RowStyles =
                    {
                        new RowStyle(SizeType.Absolute, 90f),
                        new RowStyle(SizeType.Percent, 100f)
                    }
                };

                // Information panel
                string infoText;
                if (fontData.IsOldFormat)
                {
                    infoText = $"Format: Doom 3 (2004) old glyph data\r\n" +
                               $"Glyphs: {fontData.GlyphCount}\r\n" +
                               $"Max height: {fontData.MaxHeight}\r\n" +
                               $"Max width: {fontData.MaxWidth}";
                    if (fontData.OldFontName != null)
                        infoText += $"\r\nFont name: {fontData.OldFontName}";
                    if (fontData.OldScale.HasValue)
                        infoText += $"\r\nLegacy scale: {fontData.OldScale.Value.ToString(culture)}";
                }
                else
                {
                    infoText = $"Size: {fontData.Size}\r\nAscender: {fontData.Ascender}\r\nDescender: {fontData.Descender}\r\nGlyphs: {fontData.GlyphCount}";
                }
                TextBox infoBox = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    Dock = DockStyle.Fill,
                    Font = new Font("Consolas", 9),
                    BorderStyle = BorderStyle.None,
                    Text = infoText,
                    ScrollBars = ScrollBars.None
                };

                // Glyph table
                DataGridView grid = new DataGridView
                {
                    Dock = DockStyle.Fill,
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    ReadOnly = true,
                    AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells,
                    Font = new Font("Consolas", 9),
                    RowHeadersVisible = false,
                    BackgroundColor = SystemColors.Window,
                    AutoGenerateColumns = false
                };

                // Secure DoubleBuffered configuration
                PropertyInfo? doubleBufferedProperty = typeof(Control).GetProperty("DoubleBuffered", 
                    BindingFlags.NonPublic | BindingFlags.Instance);
                doubleBufferedProperty?.SetValue(grid, true, null);

                // Setting up the columns
                if (fontData.IsOldFormat)
                {
                    grid.Columns.AddRange(new DataGridViewColumn[]
                    {
                        new DataGridViewTextBoxColumn { Name = "Idx", HeaderText = "Idx", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "Ch", HeaderText = "Ch", ValueType = typeof(string) },
                        new DataGridViewTextBoxColumn { Name = "Height", HeaderText = "H", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "Top", HeaderText = "Top", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "Bottom", HeaderText = "Bottom", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "Pitch", HeaderText = "Pitch", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "XSkip", HeaderText = "XS", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "ImageWidth", HeaderText = "IW", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "ImageHeight", HeaderText = "IH", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "S", HeaderText = "S", ValueType = typeof(float) },
                        new DataGridViewTextBoxColumn { Name = "T", HeaderText = "T", ValueType = typeof(float) },
                        new DataGridViewTextBoxColumn { Name = "S2", HeaderText = "S2", ValueType = typeof(float) },
                        new DataGridViewTextBoxColumn { Name = "T2", HeaderText = "T2", ValueType = typeof(float) },
                        new DataGridViewTextBoxColumn { Name = "Material", HeaderText = "Material", ValueType = typeof(string) }
                    });
                }
                else
                {
                    grid.Columns.AddRange(new DataGridViewColumn[]
                    {
                        new DataGridViewTextBoxColumn { Name = "Idx", HeaderText = "Idx", ValueType = typeof(int) },
                        new DataGridViewTextBoxColumn { Name = "Ch", HeaderText = "Ch", ValueType = typeof(string) },
                        new DataGridViewTextBoxColumn { Name = "Code", HeaderText = "Code", ValueType = typeof(uint) },
                        new DataGridViewTextBoxColumn { Name = "Width", HeaderText = "W", ValueType = typeof(byte) },
                        new DataGridViewTextBoxColumn { Name = "Height", HeaderText = "H", ValueType = typeof(byte) },
                        new DataGridViewTextBoxColumn { Name = "Top", HeaderText = "Top", ValueType = typeof(sbyte) },
                        new DataGridViewTextBoxColumn { Name = "Left", HeaderText = "L", ValueType = typeof(sbyte) },
                        new DataGridViewTextBoxColumn { Name = "XSkip", HeaderText = "XS", ValueType = typeof(byte) },
                        new DataGridViewTextBoxColumn { Name = "S", HeaderText = "S", ValueType = typeof(ushort) },
                        new DataGridViewTextBoxColumn { Name = "T", HeaderText = "T", ValueType = typeof(ushort) }
                    });
                }

                // Sorting handler
                grid.SortCompare += (sender, e) =>
                {
                    if (e.CellValue1 == null || e.CellValue2 == null)
                    {
                        e.SortResult = 0;
                        e.Handled = true;
                        return;
                    }

                    if (e.Column.ValueType == typeof(string))
                    {
                        e.SortResult = string.CompareOrdinal(
                            e.CellValue1.ToString(),
                            e.CellValue2.ToString());
                    }
                    else
                    {
                        double val1 = Convert.ToDouble(e.CellValue1, culture);
                        double val2 = Convert.ToDouble(e.CellValue2, culture);
                        e.SortResult = val1.CompareTo(val2);
                    }
                    e.Handled = true;
                };

                // Data filling
                if (fontData.IsOldFormat)
                {
                    for (int i = 0; i < fontData.OldGlyphs.Count; i++)
                    {
                        OldGlyphInfo glyph = fontData.OldGlyphs[i];
                        uint code = (uint)i;
                        char ch = (code >= 32 && code <= 0x7E) ? (char)code : '.';

                        grid.Rows.Add(
                            i,
                            ch.ToString(),
                            glyph.Height,
                            glyph.Top,
                            glyph.Bottom,
                            glyph.Pitch,
                            glyph.XSkip,
                            glyph.ImageWidth,
                            glyph.ImageHeight,
                            glyph.S,
                            glyph.T,
                            glyph.S2,
                            glyph.T2,
                            glyph.MaterialName
                        );
                    }
                }
                else if (fontData.Glyphs != null && fontData.CharCodes != null)
                {
                    for (int i = 0; i < fontData.GlyphCount; i++)
                    {
                        var glyph = fontData.Glyphs[i];
                        uint code = fontData.CharCodes[i];
                        char ch = (code >= 32 && code <= 0xFFFF && 
                                 !char.IsSurrogate((char)code) && 
                                 !char.IsControl((char)code)) 
                                ? (char)code : '.';

                        grid.Rows.Add(
                            i,
                            ch.ToString(),
                            code,
                            glyph.Width,
                            glyph.Height,
                            glyph.Top,
                            glyph.Left,
                            glyph.XSkip,
                            glyph.S,
                            glyph.T
                        );
                    }
                }

                // Adding items
                mainPanel.Controls.Add(infoBox, 0, 0);
                mainPanel.Controls.Add(grid, 0, 1);
                panel.Controls.Add(mainPanel);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading font: {ex.Message}", "Error", 
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                file.Dispose();
            }
        }
    }
}