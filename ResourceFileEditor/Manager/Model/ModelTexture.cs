using System;
using System.Threading;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// One level of a texture mip chain. Level 0 is the texture itself, every
    /// following level is a 2x2 box-filtered half size copy.
    /// </summary>
    internal sealed class ModelTextureLevel
    {
        public ModelTextureLevel(int width, int height, byte[] rgba)
        {
            Width = width;
            Height = height;
            Rgba = rgba;
            // Repeat addressing is a bit mask for power of two sizes, which is
            // what the engine images are; -1 selects the slower modulo path.
            MaskX = IsPowerOfTwo(width) ? width - 1 : -1;
            MaskY = IsPowerOfTwo(height) ? height - 1 : -1;
        }

        public int Width { get; }

        public int Height { get; }

        public byte[] Rgba { get; }

        public int MaskX { get; }

        public int MaskY { get; }

        private static bool IsPowerOfTwo(int value) => (value & (value - 1)) == 0;
    }

    /// <summary>
    /// A decoded RGBA texture that the software preview renderer can sample.
    /// The pixels are stored top-down, row by row, four bytes per pixel.
    /// </summary>
    internal sealed class ModelTexture
    {
        private readonly object mipLock = new object();
        private ModelTextureLevel[]? mips;

        public ModelTexture(int width, int height, byte[] rgba)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            ArgumentNullException.ThrowIfNull(rgba);
            if (rgba.LongLength < (long)width * height * 4)
            {
                throw new ArgumentException("The texture buffer is smaller than its dimensions.",
                    nameof(rgba));
            }

            Width = width;
            Height = height;
            Rgba = rgba;
        }

        public int Width { get; }

        public int Height { get; }

        public byte[] Rgba { get; }

        /// <summary>
        /// Approximate memory use including the mip chain (which adds a third).
        /// </summary>
        public long ApproximateBytes => (long)Width * Height * 4 * 4 / 3;

        /// <summary>
        /// The mip chain, from full size down to 1x1. It is built on first use
        /// and shared by all meshes that use this texture, so it is safe to
        /// request from any thread.
        /// </summary>
        public ModelTextureLevel[] Mips
        {
            get
            {
                ModelTextureLevel[]? chain = Volatile.Read(ref mips);
                if (chain != null)
                {
                    return chain;
                }

                lock (mipLock)
                {
                    mips ??= BuildMips();
                    return mips;
                }
            }
        }

        private ModelTextureLevel[] BuildMips()
        {
            System.Collections.Generic.List<ModelTextureLevel> levels =
                new System.Collections.Generic.List<ModelTextureLevel>
                {
                    new ModelTextureLevel(Width, Height, Rgba)
                };

            ModelTextureLevel source = levels[0];
            while (source.Width > 1 || source.Height > 1)
            {
                int width = Math.Max(1, source.Width / 2);
                int height = Math.Max(1, source.Height / 2);
                byte[] destination = new byte[width * height * 4];
                byte[] pixels = source.Rgba;

                for (int y = 0; y < height; y++)
                {
                    int sourceY0 = Math.Min(y * 2, source.Height - 1);
                    int sourceY1 = Math.Min(sourceY0 + 1, source.Height - 1);
                    for (int x = 0; x < width; x++)
                    {
                        int sourceX0 = Math.Min(x * 2, source.Width - 1);
                        int sourceX1 = Math.Min(sourceX0 + 1, source.Width - 1);

                        int a = (sourceY0 * source.Width + sourceX0) * 4;
                        int b = (sourceY0 * source.Width + sourceX1) * 4;
                        int c = (sourceY1 * source.Width + sourceX0) * 4;
                        int d = (sourceY1 * source.Width + sourceX1) * 4;
                        int target = (y * width + x) * 4;
                        for (int channel = 0; channel < 4; channel++)
                        {
                            destination[target + channel] = (byte)(
                                (pixels[a + channel] + pixels[b + channel] +
                                 pixels[c + channel] + pixels[d + channel] + 2) >> 2);
                        }
                    }
                }

                source = new ModelTextureLevel(width, height, destination);
                levels.Add(source);
            }

            return levels.ToArray();
        }
    }
}
