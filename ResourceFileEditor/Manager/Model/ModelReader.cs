using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace ResourceFileEditor.Manager.Model
{
    /// <summary>
    /// Raised when a model file cannot be parsed.
    /// </summary>
    internal sealed class ModelFormatException : Exception
    {
        public ModelFormatException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Sequential reader for Doom 3 BFG binary model files.
    ///
    /// The engine mixes byte orders: most scalar fields are written with
    /// idFile::WriteBig (big endian), while strings, ReadVec3/WriteVec3 and
    /// ReadFloat/WriteFloat are stored little endian. bool fields are one byte
    /// and ID_TIME_T is a big endian 64 bit integer.
    /// </summary>
    internal sealed class ModelReader
    {
        private readonly byte[] data;
        private int position;

        public ModelReader(byte[] data)
        {
            this.data = data;
        }

        public int Remaining => data.Length - position;

        private void Require(int count)
        {
            if (count < 0 || position > data.Length - count)
            {
                throw new ModelFormatException("Unexpected end of model data.");
            }
        }

        public byte ReadByte()
        {
            Require(1);
            return data[position++];
        }

        public void Skip(long count)
        {
            if (count < 0 || count > Remaining)
            {
                throw new ModelFormatException("Invalid data size in model file.");
            }
            position += (int)count;
        }

        public ushort ReadUInt16BE()
        {
            Require(2);
            ushort value = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position, 2));
            position += 2;
            return value;
        }

        public uint ReadUInt32BE()
        {
            Require(4);
            uint value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
            position += 4;
            return value;
        }

        public int ReadInt32BE()
        {
            return unchecked((int)ReadUInt32BE());
        }

        public long ReadInt64BE()
        {
            Require(8);
            long value = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(position, 8));
            position += 8;
            return value;
        }

        public float ReadSingleBE()
        {
            Require(4);
            float value = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(position, 4));
            position += 4;
            return value;
        }

        public float ReadSingleLE()
        {
            Require(4);
            float value = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(position, 4));
            position += 4;
            return value;
        }

        public int ReadInt32LE()
        {
            Require(4);
            int value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position, 4));
            position += 4;
            return value;
        }

        public Vector3 ReadVector3LE()
        {
            return new Vector3(ReadSingleLE(), ReadSingleLE(), ReadSingleLE());
        }

        public Vector3 ReadVector3BE()
        {
            return new Vector3(ReadSingleBE(), ReadSingleBE(), ReadSingleBE());
        }

        /// <summary>
        /// idFile::ReadString: a little endian length followed by raw bytes.
        /// </summary>
        public string ReadStringLE()
        {
            int length = ReadInt32LE();
            if (length < 0 || length > Remaining)
            {
                throw new ModelFormatException("Invalid string length in model file.");
            }

            string value = Encoding.Latin1.GetString(data, position, length);
            position += length;
            return value.TrimEnd('\0');
        }

        public bool TryPeekUInt32BE(out uint value)
        {
            if (Remaining < 4)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
            return true;
        }
    }
}
