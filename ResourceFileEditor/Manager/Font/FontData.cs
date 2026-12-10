using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading.Tasks;

namespace ResourceFileEditor.Manager.Font
{
    sealed class FontData
    {
        //True for the old Doom 3 (2004) font format: 256 entries of oldGlyphInfo_t, no header.
        public bool IsOldFormat { get; set; }
        //Optional trailer found in the shipped old_*.dat files: the scale used by the
        //engine (4/2/1 for 12/24/48) and the font name. Not read by the engine.
        public float? OldScale { get; set; }
        public string? OldFontName { get; set; }
        public int Size { get; set; }
        public int Ascender { get; set; }
        public int Descender { get; set; }
        public int GlyphCount { get; set; }
        public int MaxHeight { get; set; }
        public int MaxWidth { get; set; }
        public List<GlyphInfo> Glyphs { get; set; } = new List<GlyphInfo>();
        public List<uint> CharCodes { get; set; } = new List<uint>();
        public List<OldGlyphInfo> OldGlyphs { get; set; } = new List<OldGlyphInfo>();
    }

    sealed class GlyphInfo
    {
        public byte Width { get; set; }
        public byte Height { get; set; }
        public sbyte Top { get; set; }
        public sbyte Left { get; set; }
        public byte XSkip { get; set; }
        public ushort S { get; set; }
        public ushort T { get; set; }
    }

    //Old Doom 3 (2004) glyphInfo_t, see oldGlyphInfo_t in the game's Font.cpp
    sealed class OldGlyphInfo
    {
        public int Height { get; set; }
        public int Top { get; set; }
        public int Bottom { get; set; }
        public int Pitch { get; set; }
        public int XSkip { get; set; }
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public float S { get; set; }
        public float T { get; set; }
        public float S2 { get; set; }
        public float T2 { get; set; }
        public int Junk { get; set; }
        public string MaterialName { get; set; } = "";
    }
}
