using ResourceFileEditor.Manager;
using ResourceFileEditor.Manager.Font;
using ResourceFileEditor.FileManager;
using ResourceFileEditor.utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Diagnostics;

namespace ResourceFileEditor.Manager.Font
{
    sealed class FontManager
    {
        private static readonly UInt32 FONT_MAGIC = 0x6964662A; // "*fdi" in big-endian

        //Old Doom 3 (2004) format: 256 glyphs of oldGlyphInfo_t (80 bytes each), little-endian, no header.
        private const int OLD_GLYPH_COUNT = 256;
        private const int OLD_GLYPH_SIZE = 80;
        private const int OLD_GLYPHS_SIZE = OLD_GLYPH_COUNT * OLD_GLYPH_SIZE;
        //Some shipped files carry an extra trailer (scale + font name) after the glyph array.
        private const int OLD_TRAILER_SIZE = 68;

        public static FontData LoadFont(Stream file)
        {
            try
            {
                Debug.WriteLine("[FontManager] Starting font loading...");

                // Read the entire file into memory
                file.Seek(0, SeekOrigin.Begin);
                byte[] fileData = new byte[file.Length];
                int bytesRead = 0;
                while (bytesRead < fileData.Length)
                {
                    int read = file.Read(fileData, bytesRead, fileData.Length - bytesRead);
                    if (read == 0) throw new EndOfStreamException();
                    bytesRead += read;
                }

                // Checking the magic number (big-endian)
                UInt32 magic = (UInt32)(
                    (fileData[0] << 24) |
                    (fileData[1] << 16) |
                    (fileData[2] << 8) |
                    fileData[3]
                );
                Debug.WriteLine($"[FontManager] Magic number: 0x{magic:X8} (expected: 0x{FONT_MAGIC:X8})");

                if (magic == FONT_MAGIC)
                {
                    return ParseNewFont(fileData);
                }
                if (IsOldFontData(fileData))
                {
                    Debug.WriteLine("[FontManager] Detected old Doom 3 (2004) font format");
                    return ParseOldFont(fileData);
                }
                throw new InvalidDataException($"Invalid font DAT file magic number (got 0x{magic:X8}, expected 0x{FONT_MAGIC:X8})");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FontManager] Error loading font: {ex}");
                throw;
            }
        }

        //New BFG format: "*fdi" magic, header and glyphInfo_t entries (10 bytes) followed by char codes.
        private static FontData ParseNewFont(byte[] fileData)
        {
            FontData fontData = new FontData();

            // Reading the header
            // size - big-endian ushort (2 bytes)
            fontData.Size = (fileData[4] << 8) | fileData[5];

            // asc - big-endian short (2 bytes)
            fontData.Ascender = (short)((fileData[6] << 8) | fileData[7]);

            // desc - big-endian short (2 bytes) with secure conversion
            int descValue = (fileData[8] << 8) | fileData[9];
            if (descValue > short.MaxValue)
                descValue -= 65536; // Conversion to negative short
            fontData.Descender = (short)descValue;

            // glyphCount - big-endian short (2 bytes)
            fontData.GlyphCount = (short)((fileData[10] << 8) | fileData[11]);

            Debug.WriteLine($"[FontManager] Font info - Size: {fontData.Size}, Asc: {fontData.Ascender}, Desc: {fontData.Descender}, Glyphs: {fontData.GlyphCount}");

            // Checking for reasonable values
            if (fontData.GlyphCount < 0 || fontData.GlyphCount > 20000)
                throw new InvalidDataException($"Invalid glyph count: {fontData.GlyphCount}");

            // Reading glyphs (little-endian)
            int offset = 12;
            for (int i = 0; i < fontData.GlyphCount; i++)
            {
                if (offset + 10 > fileData.Length)
                    throw new InvalidDataException("Unexpected end of file while reading glyphs");

                GlyphInfo glyph = new GlyphInfo
                {
                    Width = fileData[offset],
                    Height = fileData[offset + 1],
                    Top = unchecked((sbyte)fileData[offset + 2]),
                    Left = unchecked((sbyte)fileData[offset + 3]),
                    XSkip = fileData[offset + 4],
                    //Byte 5 is padding (the engine's glyphInfo_t aligns uint16 s to offset 6)
                    S = (ushort)(fileData[offset + 6] | (fileData[offset + 7] << 8)),
                    T = (ushort)(fileData[offset + 8] | (fileData[offset + 9] << 8))
                };
                fontData.Glyphs.Add(glyph);
                offset += 10;
            }

            // Read character table (little-endian uint)
            for (int i = 0; i < fontData.GlyphCount; i++)
            {
                if (offset + 4 > fileData.Length)
                    throw new InvalidDataException("Unexpected end of file while reading char codes");

                uint code = (uint)(
                    fileData[offset + 3] << 24 |
                    fileData[offset + 2] << 16 |
                    fileData[offset + 1] << 8 |
                    fileData[offset]
                );
                fontData.CharCodes.Add(code);
                offset += 4;
            }

            Debug.WriteLine("[FontManager] Font loaded successfully");
            return fontData;
        }

        //Old Doom 3 (2004) format check. The file has no header and no magic, it is just
        //256 oldGlyphInfo_t structures (80 bytes each, little-endian), so validate the
        //invariants the engine asserts in LoadOldGlyphData (Font.cpp):
        //imageWidth == pitch, imageHeight == height and junk == 0.
        //The engine only reads the first 20480 bytes, so a trailing block is allowed.
        private static bool IsOldFontData(byte[] fileData)
        {
            if (fileData.Length < OLD_GLYPHS_SIZE)
                return false;

            for (int g = 0; g < OLD_GLYPH_COUNT; g++)
            {
                int o = g * OLD_GLYPH_SIZE;
                int height = BitConverter.ToInt32(fileData, o);
                int pitch = BitConverter.ToInt32(fileData, o + 12);
                int xSkip = BitConverter.ToInt32(fileData, o + 16);
                int imageWidth = BitConverter.ToInt32(fileData, o + 20);
                int imageHeight = BitConverter.ToInt32(fileData, o + 24);
                int junk = BitConverter.ToInt32(fileData, o + 44);

                if (height < 0 || height > 1024 || pitch < 0 || pitch > 1024 ||
                    imageWidth < 0 || imageWidth > 1024 || imageHeight < 0 || imageHeight > 1024 ||
                    xSkip < -1024 || xSkip > 1024 || junk != 0 ||
                    imageWidth != pitch || imageHeight != height)
                {
                    return false;
                }
            }
            return true;
        }

        //Old format parser: char code is simply the glyph index (0..255).
        private static FontData ParseOldFont(byte[] fileData)
        {
            FontData fontData = new FontData
            {
                IsOldFormat = true,
                GlyphCount = OLD_GLYPH_COUNT
            };

            for (int g = 0; g < OLD_GLYPH_COUNT; g++)
            {
                int o = g * OLD_GLYPH_SIZE;
                OldGlyphInfo glyph = new OldGlyphInfo
                {
                    Height = BitConverter.ToInt32(fileData, o),
                    Top = BitConverter.ToInt32(fileData, o + 4),
                    Bottom = BitConverter.ToInt32(fileData, o + 8),
                    Pitch = BitConverter.ToInt32(fileData, o + 12),
                    XSkip = BitConverter.ToInt32(fileData, o + 16),
                    ImageWidth = BitConverter.ToInt32(fileData, o + 20),
                    ImageHeight = BitConverter.ToInt32(fileData, o + 24),
                    S = BitConverter.ToSingle(fileData, o + 28),
                    T = BitConverter.ToSingle(fileData, o + 32),
                    S2 = BitConverter.ToSingle(fileData, o + 36),
                    T2 = BitConverter.ToSingle(fileData, o + 40),
                    Junk = BitConverter.ToInt32(fileData, o + 44),
                    MaterialName = System.Text.Encoding.ASCII.GetString(fileData, o + 48, 32).TrimEnd('\0')
                };
                fontData.OldGlyphs.Add(glyph);
                fontData.CharCodes.Add((uint)g);

                if (glyph.Height > fontData.MaxHeight) fontData.MaxHeight = glyph.Height;
                if (glyph.XSkip > fontData.MaxWidth) fontData.MaxWidth = glyph.XSkip;
            }

            //Optional trailer: float scale followed by the font name (64 bytes).
            if (fileData.Length >= OLD_GLYPHS_SIZE + OLD_TRAILER_SIZE)
            {
                float scale = BitConverter.ToSingle(fileData, OLD_GLYPHS_SIZE);
                string raw = System.Text.Encoding.ASCII
                    .GetString(fileData, OLD_GLYPHS_SIZE + 4, 64);
                int zero = raw.IndexOf('\0');
                string name = (zero >= 0 ? raw.Substring(0, zero) : raw).Trim();

                if (scale > 0f && scale < 100f && name.Length > 0 && name.All(c => c >= 32 && c < 127))
                {
                    fontData.OldScale = scale;
                    fontData.OldFontName = name;
                }
            }

            Debug.WriteLine("[FontManager] Old font loaded successfully");
            return fontData;
        }
    }
}
