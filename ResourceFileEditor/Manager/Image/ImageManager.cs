using BCnEncoder.Shared;
using ResourceFileEditor.utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;

namespace ResourceFileEditor.Manager.Image
{
    /// <summary>
    /// Decoded bimage pixels in RGBA order, ready to be sampled by the model
    /// preview renderer.
    /// </summary>
    sealed class DecodedImage
    {
        public int Width;
        public int Height;
        public byte[] Rgba = Array.Empty<byte>();
    }

    sealed class ImageManager
    {

        private static readonly UInt32 IMAGE_FILE_MAGIC = (('B' << 0) | ('I' << 8) | ('M' << 16) | (10 << 24));

        /// <summary>
        /// Decodes a .bimage into raw RGBA pixels. This is the shared path used
        /// both by the image preview and by the model texture sampler.
        /// </summary>
        public static DecodedImage? LoadImageRgba(Stream file)
        {
            return LoadImageRgba(file, engineColors: false);
        }

        /// <summary>
        /// Decodes a .bimage into raw RGBA pixels.
        /// <paramref name="engineColors"/> applies the same channel swizzles the
        /// engine uses when sampling the texture (for example green alpha
        /// becomes the alpha channel), which is required by the model renderer.
        /// The image preview keeps the friendly grayscale representation.
        /// </summary>
        public static DecodedImage? LoadImageRgba(Stream file, bool engineColors)
        {
            return LoadImageRgba(file, engineColors, preserveLuminanceAlpha: false);
        }

        /// <summary>
        /// Decodes a .bimage into raw RGBA pixels.
        /// <paramref name="preserveLuminanceAlpha"/> keeps the Y (luminance)
        /// channel of a YCoCg texture in the alpha channel. The engine stores
        /// luminance there; opaque materials ignore it, while stages that blend
        /// or cut out by texture alpha use it as a coverage mask.
        /// </summary>
        public static DecodedImage? LoadImageRgba(Stream file, bool engineColors,
            bool preserveLuminanceAlpha)
        {
            if (file == null)
            {
                return null;
            }

            int index = 0;
            index += 8; // timestamp
            UInt32 magic = FileManager.FileManager.readUint32Swapped(file, index);
            index += 4;
            if (magic != IMAGE_FILE_MAGIC)
            {
                return null;
            }

            UInt32 texType = FileManager.FileManager.readUint32Swapped(file, index);
            index += 4;
            UInt32 format = FileManager.FileManager.readUint32Swapped(file, index);
            index += 4;
            UInt32 colorFormat = FileManager.FileManager.readUint32Swapped(file, index);
            index += 4;
            index += 4; // width (repeated in the first level)
            index += 4; // height (repeated in the first level)
            UInt32 numLevels = FileManager.FileManager.readUint32Swapped(file, index);
            index += 4;
            if (texType == (UInt32)TextureType.TT_CUBIC)
            {
                numLevels *= 6;
            }

            if (numLevels == 0)
            {
                return null;
            }

            List<ImageData> images = new List<ImageData>();
            for (int i = 0; i < numLevels; i++)
            {
                ImageData image = new ImageData();
                image.level = FileManager.FileManager.readUint32Swapped(file, index);
                index += 4;
                image.destZ = FileManager.FileManager.readUint32Swapped(file, index);
                index += 4;
                image.width = FileManager.FileManager.readUint32Swapped(file, index);
                index += 4;
                image.height = FileManager.FileManager.readUint32Swapped(file, index);
                index += 4;
                image.dataSize = FileManager.FileManager.readUint32Swapped(file, index);
                index += 4;
                image.data = FileManager.FileManager.readByteArray(file, index, (int)image.dataSize);
                index += (int)image.dataSize;
                images.Add(image);
            }

            //TODO Multilevel Textures
            ImageData first = images[0];
            byte[]? rgba = DecodeRgba(first, format, colorFormat, engineColors,
                preserveLuminanceAlpha);
            if (rgba == null)
            {
                return null;
            }

            return new DecodedImage
            {
                Width = (int)first.width,
                Height = (int)first.height,
                Rgba = rgba
            };
        }

        public static Stream? LoadImage(Stream file)
        {
            DecodedImage? image = LoadImageRgba(file);
            if (image == null)
            {
                return null;
            }

            Stream imageStream = new MemoryStream();
            StbImageWriteSharp.ImageWriter imageWriter = new StbImageWriteSharp.ImageWriter();
            imageWriter.WriteTga(image.Rgba, image.Width, image.Height,
                StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, imageStream);
            return imageStream;
        }

        private static byte[]? DecodeRgba(ImageData image, UInt32 format, UInt32 colorFormat,
            bool engineColors, bool preserveLuminanceAlpha)
        {
            if (image.data == null)
            {
                return null;
            }

            byte[] data = image.data;
            if (format == (UInt32)TextureFormat.FMT_DXT5 || format == (UInt32)TextureFormat.FMT_DXT1)
            {
                BCnEncoder.Decoder.BcDecoder decoder = new BCnEncoder.Decoder.BcDecoder();
                CompressionFormat compressionFormat = (format == (UInt32)TextureFormat.FMT_DXT5) ?
                    CompressionFormat.Bc3 : CompressionFormat.Bc1;
                data = decoder.DecodeRaw(image.data, (int)image.width, (int)image.height, compressionFormat).SelectMany(color => color.ToByteArray()).ToArray();
                //GK/Y-Dr.Now: the game stores textures in optimized color formats (normal maps, YCoCg, green alpha);
                //convert them back to normal RGBA so they look like they do in game
                data = ApplyColorFormat(data, colorFormat, engineColors, preserveLuminanceAlpha);
            }
            else if (format == (UInt32)TextureFormat.FMT_RGBA8)
            {
                // already plain RGBA
            }
            else if (format == (UInt32)TextureFormat.FMT_XRGB8)
            {
                byte[] converted = new byte[data.Length];
                for (int i = 0; i < data.Length; i += 4)
                {
                    converted[i + 0] = data[i + 0];
                    converted[i + 1] = data[i + 1];
                    converted[i + 2] = data[i + 2];
                    converted[i + 3] = 255;
                }
                data = converted;
            }
            else if (format == (UInt32)TextureFormat.FMT_L8A8)
            {
                byte[] converted = new byte[data.Length * 2];
                for (int i = 0; i < data.Length; i += 2)
                {
                    converted[(i / 2) * 4 + 0] = data[i + 0];
                    converted[(i / 2) * 4 + 1] = data[i + 0];
                    converted[(i / 2) * 4 + 2] = data[i + 0];
                    converted[(i / 2) * 4 + 3] = data[i + 1];
                }
                data = converted;
            }
            else if (format == (UInt32)TextureFormat.FMT_ALPHA)
            {
                byte[] converted = new byte[data.Length * 4];
                for (int i = 0; i < data.Length; i++)
                {
                    if (engineColors)
                    {
                        // FMT_ALPHA samples as white with the value in alpha.
                        converted[i * 4 + 0] = 255;
                        converted[i * 4 + 1] = 255;
                        converted[i * 4 + 2] = 255;
                        converted[i * 4 + 3] = data[i];
                    }
                    else
                    {
                        converted[i * 4 + 0] = data[i];
                        converted[i * 4 + 1] = data[i];
                        converted[i * 4 + 2] = data[i];
                        converted[i * 4 + 3] = 255;
                    }
                }
                data = converted;
            }
            else if (format == (UInt32)TextureFormat.FMT_LUM8 ||
                     format == (UInt32)TextureFormat.FMT_INT8)
            {
                byte[] converted = new byte[data.Length * 4];
                for (int i = 0; i < data.Length; i++)
                {
                    converted[i * 4 + 0] = data[i];
                    converted[i * 4 + 1] = data[i];
                    converted[i * 4 + 2] = data[i];
                    // FMT_INT8 is intensity (alpha = value), FMT_LUM8 is opaque.
                    converted[i * 4 + 3] = engineColors &&
                        format == (UInt32)TextureFormat.FMT_INT8 ? data[i] : (byte)255;
                }
                data = converted;
            }
            else if (format == (UInt32)TextureFormat.FMT_RGB565)
            {
                Stream parsedImageBuffer = new MemoryStream();
               /* UInt16 red_mask = 0xF800;
                UInt16 green_mask = 0x7E0;
                UInt16 blue_mask = 0x1F;*/
                Stream imageBuffer = new MemoryStream(image.data);
                int index = 0;
                while (index < imageBuffer.Length)
                {
                    UInt16 pixel = FileManager.FileManager.readUint16Swapped(imageBuffer, index);
                    index += 2;
                    byte red = (byte)(((pixel >> 11) & 31) << 3);
                    byte green = (byte)(((pixel >> 5) & 63) << 2);
                    byte blue = (byte)((pixel & 31) << 3);
                    byte[] parsedPixel = [red, green, blue, 255];
                    parsedImageBuffer.Write(parsedPixel, 0, 4);
                }
                parsedImageBuffer.Position = 0;
                data = new byte[parsedImageBuffer.Length];
                parsedImageBuffer.ReadExactly(data, 0, (int)parsedImageBuffer.Length);
            }
            else
            {
                // unknown formats: fall back to BC1 decoding like the original program did
                BCnEncoder.Decoder.BcDecoder decoder = new BCnEncoder.Decoder.BcDecoder();
                data = decoder.DecodeRaw(image.data, (int)image.width, (int)image.height, CompressionFormat.Bc1WithAlpha).SelectMany(color => color.ToByteArray()).ToArray();
            }

            return data;
        }

        //GK/Y-Dr.Now: textureColor_t conversions so textures are displayed like in game.
        //Based on the game engine sources (BinaryImage.cpp, DXTDecoder.cpp) and the
        //reference bimage viewer: the engine stores normal maps as DXT5nm (X in alpha,
        //Y in green), colors as YCoCg (Co in R, Cg in G, scale factor in B, Y in alpha)
        //and alpha-only UI textures as green alpha (alpha in G).
        private static byte[] ApplyColorFormat(byte[] rgba, UInt32 colorFormat, bool engineColors,
            bool preserveLuminanceAlpha)
        {
            switch ((tTextureColor)colorFormat)
            {
                case tTextureColor.CFM_NORMAL_DXT5:
                    return NormalDxt5ToRgba(rgba);
                case tTextureColor.CFM_YCOCG_DXT5:
                    return YCoCgToRgba(rgba, preserveLuminanceAlpha);
                case tTextureColor.CFM_GREEN_ALPHA:
                    return GreenAlphaToRgba(rgba, engineColors);
                default:
                    return rgba;
            }
        }

        //CFM_NORMAL_DXT5: after DXT5 decompression X is stored in alpha, Y in green, R and B are zero.
        //Rebuild the normal map: R = X (alpha), G = Y (green), B = Z = sqrt(1 - X^2 - Y^2).
        private static byte[] NormalDxt5ToRgba(byte[] rgba)
        {
            byte[] outData = new byte[rgba.Length];
            int count = rgba.Length / 4;
            for (int i = 0; i < count; i++)
            {
                float x = rgba[i * 4 + 3] / 255.0f * 2.0f - 1.0f;
                float y = rgba[i * 4 + 1] / 255.0f * 2.0f - 1.0f;
                float z = MathF.Sqrt(Math.Clamp(1.0f - x * x - y * y, 0.0f, 1.0f));
                outData[i * 4 + 0] = rgba[i * 4 + 3];
                outData[i * 4 + 1] = rgba[i * 4 + 1];
                outData[i * 4 + 2] = (byte)Math.Clamp((int)(z * 255.0f), 0, 255);
                outData[i * 4 + 3] = 255;
            }
            return outData;
        }

        //CFM_YCOCG_DXT5: after DXT5 decompression Co is in R, Cg in G, the scale factor in B and Y in alpha.
        //Descale Co/Cg with the scale factor from B (0, 8 or 24 -> 1, 1/2, 1/4; the engine uses scale = (B >> 3) + 1),
        //then convert YCoCg to RGB: R = Y + Co - Cg, G = Y + Cg, B = Y - Co - Cg.
        private static byte[] YCoCgToRgba(byte[] rgba, bool preserveLuminanceAlpha)
        {
            byte[] outData = new byte[rgba.Length];
            int count = rgba.Length / 4;
            for (int i = 0; i < count; i++)
            {
                float co = rgba[i * 4 + 0] - 128.0f;
                float cg = rgba[i * 4 + 1] - 128.0f;
                float bEnc = rgba[i * 4 + 2];
                float y = rgba[i * 4 + 3];
                float scale = 1.0f / (1.0f + bEnc * (31.875f / 255.0f));
                co *= scale;
                cg *= scale;
                outData[i * 4 + 0] = (byte)Math.Clamp((int)(y + co - cg), 0, 255);
                outData[i * 4 + 1] = (byte)Math.Clamp((int)(y + cg), 0, 255);
                outData[i * 4 + 2] = (byte)Math.Clamp((int)(y - co - cg), 0, 255);
                // Y is the luminance of the pixel. Opaque materials treat the
                // texture as fully opaque. Stages that blend or cut out by the
                // texture alpha (an explicit "blend blend" or an alpha test)
                // use Y as coverage, because YCoCg stores luminance in alpha.
                // Additive translucent stages ignore alpha and sample the
                // decoded RGB, which already contains the luminance.
                outData[i * 4 + 3] = preserveLuminanceAlpha ? (byte)y : (byte)255;
            }
            return outData;
        }

        //CFM_GREEN_ALPHA: the original alpha is stored in the green channel (R, B and A are zero).
        //The engine samples it as white with alpha = green. The image preview keeps a
        //grayscale view so the mask stays readable.
        private static byte[] GreenAlphaToRgba(byte[] rgba, bool engineColors)
        {
            byte[] outData = new byte[rgba.Length];
            int count = rgba.Length / 4;
            for (int i = 0; i < count; i++)
            {
                byte alpha = rgba[i * 4 + 1];
                if (engineColors)
                {
                    outData[i * 4 + 0] = 255;
                    outData[i * 4 + 1] = 255;
                    outData[i * 4 + 2] = 255;
                    outData[i * 4 + 3] = alpha;
                }
                else
                {
                    outData[i * 4 + 0] = alpha;
                    outData[i * 4 + 1] = alpha;
                    outData[i * 4 + 2] = alpha;
                    outData[i * 4 + 3] = 255;
                }
            }
            return outData;
        }
    }
}
