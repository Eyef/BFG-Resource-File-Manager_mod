using System;
using System.Collections.Generic;
using System.Numerics;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// One joint entry of an MD5 animation hierarchy.
    /// </summary>
    internal sealed class AnimationJoint
    {
        public string Name = string.Empty;
        public int Parent = -1;

        /// <summary>Bit mask of animated components (ANIM_TX..ANIM_QZ).</summary>
        public int AnimBits;

        /// <summary>Index of the first animated component in each frame.</summary>
        public int FirstComponent;
    }

    /// <summary>
    /// Local joint transform: rotation quaternion and translation.
    /// </summary>
    internal readonly struct JointTransform
    {
        public readonly Quaternion Rotation;
        public readonly Vector3 Translation;

        public JointTransform(Quaternion rotation, Vector3 translation)
        {
            Rotation = rotation;
            Translation = translation;
        }
    }

    /// <summary>
    /// Bounds of one animation frame.
    /// </summary>
    internal readonly struct AnimationBounds
    {
        public readonly Vector3 Min;
        public readonly Vector3 Max;

        public AnimationBounds(Vector3 min, Vector3 max)
        {
            Min = min;
            Max = max;
        }
    }

    /// <summary>
    /// Parsed MD5 animation (.bmd5anim). Component values are kept in the same
    /// layout as the file so frames can be evaluated on demand.
    /// </summary>
    internal sealed class AnimationData
    {
        public string Name = string.Empty;

        public int FrameCount;
        public int FrameRate;
        public int LengthMilliseconds;
        public int JointCount;
        public int AnimatedComponentCount;

        public readonly List<AnimationJoint> Joints = new List<AnimationJoint>();
        public JointTransform[] BaseFrame = Array.Empty<JointTransform>();
        public float[] ComponentFrames = Array.Empty<float>();
        public readonly List<AnimationBounds> Bounds = new List<AnimationBounds>();
        public Vector3 TotalDelta;

        public float DurationSeconds =>
            FrameCount > 1
                ? (FrameCount - 1) / (float)(FrameRate > 0 ? FrameRate : 24)
                : 0f;

        /// <summary>
        /// Evaluates the local transform of one joint for one frame. The
        /// quaternion w component is reconstructed like idQuat::CalcW does.
        /// </summary>
        public JointTransform GetFrameTransform(int frameIndex, int jointIndex)
        {
            if ((uint)frameIndex >= (uint)FrameCount)
            {
                throw new ArgumentOutOfRangeException(nameof(frameIndex));
            }
            if ((uint)jointIndex >= (uint)JointCount)
            {
                throw new ArgumentOutOfRangeException(nameof(jointIndex));
            }

            JointTransform transform = BaseFrame[jointIndex];
            AnimationJoint joint = Joints[jointIndex];
            int animBits = joint.AnimBits;
            if (animBits == 0 || AnimatedComponentCount == 0)
            {
                return transform;
            }

            int cursor = frameIndex * AnimatedComponentCount + joint.FirstComponent;
            Vector3 translation = transform.Translation;
            Quaternion rotation = transform.Rotation;

            if ((animBits & 1) != 0)
            {
                translation.X = ComponentFrames[cursor++];
            }
            if ((animBits & 2) != 0)
            {
                translation.Y = ComponentFrames[cursor++];
            }
            if ((animBits & 4) != 0)
            {
                translation.Z = ComponentFrames[cursor++];
            }
            if ((animBits & 8) != 0)
            {
                rotation.X = ComponentFrames[cursor++];
            }
            if ((animBits & 16) != 0)
            {
                rotation.Y = ComponentFrames[cursor++];
            }
            if ((animBits & 32) != 0)
            {
                rotation.Z = ComponentFrames[cursor++];
            }
            if ((animBits & 0x38) != 0)
            {
                float w = 1f - (rotation.X * rotation.X + rotation.Y * rotation.Y + rotation.Z * rotation.Z);
                rotation.W = MathF.Sqrt(MathF.Abs(w));
            }

            return new JointTransform(rotation, translation);
        }

        /// <summary>
        /// Evaluates the local transforms of all joints for one frame.
        /// </summary>
        public JointTransform[] GetFramePose(int frameIndex)
        {
            JointTransform[] pose = new JointTransform[JointCount];
            for (int i = 0; i < pose.Length; i++)
            {
                pose[i] = GetFrameTransform(frameIndex, i);
            }
            return pose;
        }

        /// <summary>
        /// Interpolates between two frames using a linear blend for
        /// translations and a shortest-path quaternion blend for rotations.
        /// </summary>
        public JointTransform GetInterpolatedTransform(int frame1, int frame2, float fraction, int jointIndex)
        {
            JointTransform a = GetFrameTransform(frame1, jointIndex);
            if (frame1 == frame2)
            {
                return a;
            }

            JointTransform b = GetFrameTransform(frame2, jointIndex);
            Vector3 translation = Vector3.Lerp(a.Translation, b.Translation, fraction);
            Quaternion rotation = Quaternion.Slerp(a.Rotation, b.Rotation, fraction);
            return new JointTransform(rotation, translation);
        }
    }
}
