using System;
using System.IO;
using System.Numerics;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// Loads Doom 3 BFG binary animations (.bmd5anim, magic "BMD" version 101).
    /// </summary>
    internal static class AnimationManager
    {
        private const uint AnimMagic = ('B' << 24) | ('M' << 16) | ('D' << 8) | 101;

        private const int MaxFrames = 1_000_000;
        private const int MaxJoints = 100_000;
        private const int MaxComponents = 100_000;
        private const long MaxComponentValues = 50_000_000;
        private const int MaxBounds = 1_000_000;

        public static AnimationData LoadAnimation(Stream stream, string relativePath)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] data = ReadAllBytes(stream);
            if (data.Length < 32)
            {
                throw new ModelFormatException("File is too small to be a binary animation.");
            }

            ModelReader reader = new ModelReader(data);
            AnimationData animation = Parse(reader, relativePath);
            if (animation.FrameCount <= 0 || animation.JointCount <= 0)
            {
                throw new ModelFormatException("The animation does not contain any frames or joints.");
            }
            return animation;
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

        private static AnimationData Parse(ModelReader reader, string relativePath)
        {
            uint magic = reader.ReadUInt32BE();
            if (magic != AnimMagic)
            {
                throw new ModelFormatException("Not a Doom 3 BFG binary animation (missing BMD header).");
            }

            reader.ReadInt64BE(); // timestamp

            int frameCount = ReadCount(reader, "frame", MaxFrames);
            int frameRate = reader.ReadInt32BE();
            int animLength = reader.ReadInt32BE();
            int jointCount = ReadCount(reader, "joint", MaxJoints);
            int animatedComponents = ReadCount(reader, "animated component", MaxComponents);
            if (animatedComponents > jointCount * 6)
            {
                throw new ModelFormatException("Invalid animated component count in animation.");
            }

            AnimationData animation = new AnimationData
            {
                Name = relativePath,
                FrameCount = frameCount,
                FrameRate = frameRate,
                LengthMilliseconds = animLength,
                JointCount = jointCount,
                AnimatedComponentCount = animatedComponents
            };

            int boundsCount = ReadCount(reader, "bounds", MaxBounds);
            EnsureAvailable(reader, boundsCount, 24, "bounds");
            for (int i = 0; i < boundsCount; i++)
            {
                Vector3 min = reader.ReadVector3BE();
                Vector3 max = reader.ReadVector3BE();
                animation.Bounds.Add(new AnimationBounds(min, max));
            }

            int jointInfoCount = ReadCount(reader, "joint info", MaxJoints);
            if (jointInfoCount != jointCount)
            {
                throw new ModelFormatException("Joint info count does not match the joint count.");
            }
            for (int i = 0; i < jointInfoCount; i++)
            {
                AnimationJoint joint = new AnimationJoint
                {
                    Name = reader.ReadStringLE(),
                    Parent = reader.ReadInt32BE(),
                    AnimBits = reader.ReadInt32BE(),
                    FirstComponent = reader.ReadInt32BE()
                };

                if (joint.Parent >= i || (i != 0 && joint.Parent < 0))
                {
                    throw new ModelFormatException($"Invalid parent index for animation joint '{joint.Name}'.");
                }
                if ((joint.AnimBits & ~63) != 0)
                {
                    throw new ModelFormatException($"Invalid animated component mask for joint '{joint.Name}'.");
                }
                if (animatedComponents > 0 && joint.AnimBits != 0)
                {
                    if (joint.FirstComponent < 0 || joint.FirstComponent >= animatedComponents)
                    {
                        throw new ModelFormatException($"Invalid first component for animation joint '{joint.Name}'.");
                    }
                    int componentBits = BitOperations.PopCount((uint)joint.AnimBits);
                    if (joint.FirstComponent + componentBits > animatedComponents)
                    {
                        throw new ModelFormatException($"Animation joint '{joint.Name}' overruns its component frame.");
                    }
                }

                animation.Joints.Add(joint);
            }

            int baseFrameCount = ReadCount(reader, "base frame", MaxJoints);
            if (baseFrameCount != jointCount)
            {
                throw new ModelFormatException("Base frame count does not match the joint count.");
            }
            EnsureAvailable(reader, baseFrameCount, 28, "base frame");
            animation.BaseFrame = new JointTransform[baseFrameCount];
            for (int i = 0; i < baseFrameCount; i++)
            {
                Quaternion rotation = new Quaternion(
                    reader.ReadSingleBE(),
                    reader.ReadSingleBE(),
                    reader.ReadSingleBE(),
                    reader.ReadSingleBE());
                Vector3 translation = reader.ReadVector3LE();
                animation.BaseFrame[i] = new JointTransform(rotation, translation);
            }

            int componentCount = ReadCount(reader, "component frame", int.MaxValue);
            long expectedComponents = (long)animatedComponents * frameCount;
            if (componentCount != expectedComponents)
            {
                throw new ModelFormatException("Component frame count does not match the animation header.");
            }
            if (componentCount > MaxComponentValues)
            {
                throw new ModelFormatException("Animation contains too many component values.");
            }

            // The engine always writes one extra padding float after the
            // component frames (JOINT_FRAME_PAD) and reads it back.
            EnsureAvailable(reader, componentCount + 1, 4, "component frames");
            animation.ComponentFrames = new float[componentCount];
            for (int i = 0; i < componentCount; i++)
            {
                animation.ComponentFrames[i] = reader.ReadSingleLE();
            }
            reader.Skip(4); // padding

            animation.TotalDelta = reader.ReadVector3LE();
            return animation;
        }

        private static int ReadCount(ModelReader reader, string what, int maximum)
        {
            int value = reader.ReadInt32BE();
            if (value < 0 || value > maximum)
            {
                throw new ModelFormatException($"Invalid {what} count ({value}) in animation file.");
            }
            return value;
        }

        private static void EnsureAvailable(ModelReader reader, long count, int elementSize, string what)
        {
            long required = count * elementSize;
            if (required < 0 || required > reader.Remaining)
            {
                throw new ModelFormatException($"Truncated {what} data in animation file.");
            }
        }
    }
}
