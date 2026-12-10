/*
===========================================================================

BFG Resource File Manager GPL Source Code
Copyright (C) 2021 George Kalampokis

This file is part of the BFG Resource File Manager GPL Source Code ("BFG Resource File Manager Source Code").

BFG Resource File Manager Source Code is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

BFG Resource File Manager Source Code is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with BFG Resource File Manager Source Code.  If not, see <http://www.gnu.org/licenses/>.

===========================================================================
*/
using ResourceFileEditor.utils;
using System;
using System.IO;
using System.Text;

namespace ResourceFileEditor.TableOfContent
{
    sealed class TableOfContentEntry
    {
        //Filenames inside .resources are not strictly UTF-8: the game engine stores raw bytes
        //and modders often pack files with names in the system codepage (e.g. GBK for Chinese mods).
        //Try strict UTF-8 first; if the bytes are not valid UTF-8, fall back to GBK.
        private static readonly Encoding GbkEncoding = CreateGbkEncoding();
        private static readonly Encoding Utf8Encoding = new UTF8Encoding(false, true);

        private static Encoding CreateGbkEncoding()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding("GBK", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }

        public string? Filename { get; set; }

        //Whether the filename bytes are GBK-encoded; used to write the name back unchanged on save.
        public bool FilenameIsGbk { get; private set; }

        public UInt32 filePos { get; set; }
        public UInt32 fileSize { get; set; }

        public Stream? file { get; set; }

        private Encoding FilenameEncoding
        {
            get { return FilenameIsGbk ? GbkEncoding : Utf8Encoding; }
        }

        private byte[] GetFilenameBytes()
        {
            return Filename != null ? FilenameEncoding.GetBytes(Filename) : [];
        }

        private static string DecodeFilename(byte[] buffer, int pos, int length, out bool isGbk)
        {
            try
            {
                isGbk = false;
                return Utf8Encoding.GetString(buffer, pos, length);
            }
            catch (DecoderFallbackException)
            {
                isGbk = true;
                return GbkEncoding.GetString(buffer, pos, length);
            }
        }

        public static TableOfContentEntry[] parseBytes(byte[] buffer, int size)
        {
            TableOfContentEntry[] tocs = new TableOfContentEntry[size];
            int pos = 0;
            byte[] tempBuffer = new byte[4];
            for (int i = 0; i < size; i++)
            {
                tocs[i] = new TableOfContentEntry();
                int filenameLength = BitConverter.ToInt32(buffer, pos);
                pos += 4;
                //GK/Y-Dr.Now: resource files written by the game engine (idFile::WriteString / idStr)
                //store the filename length INCLUDING the trailing null terminator ('\0').
                //Files written by this tool have no terminator. Strip trailing nulls so both variants parse identically,
                //but always advance by the full stored length to stay in sync with the next entry.
                int nameLength = filenameLength;
                while (nameLength > 0 && buffer[pos + nameLength - 1] == 0)
                {
                    nameLength--;
                }
                tocs[i].Filename = DecodeFilename(buffer, pos, nameLength, out bool isGbk);
                tocs[i].FilenameIsGbk = isGbk;
                pos += filenameLength;
                Array.Copy(buffer, pos, tempBuffer, 0, 4);
                ByteSwap.swapBytes(tempBuffer);
                tocs[i].filePos = BitConverter.ToUInt32(tempBuffer, 0);
                pos += 4;
                Array.Copy(buffer, pos, tempBuffer, 0, 4);
                ByteSwap.swapBytes(tempBuffer);
                tocs[i].fileSize = BitConverter.ToUInt32(tempBuffer, 0);
                pos += 4;
            }
            return tocs;
        }

        public long GetByteSize()
        {
            return 12 + GetFilenameBytes().Length;
        }

        public byte[] parseToBytes()
        {
            if (Filename != null)
            {
                MemoryStream ms = new MemoryStream();
                byte[] nameBuffer = GetFilenameBytes();
                ms.Write(BitConverter.GetBytes(nameBuffer.Length), 0, 4);
                ms.Write(nameBuffer, 0, nameBuffer.Length);
                byte[] buffer = BitConverter.GetBytes(filePos);
                ByteSwap.swapBytes(buffer);
                ms.Write(buffer, 0, 4);
                buffer = BitConverter.GetBytes(fileSize);
                ByteSwap.swapBytes(buffer);
                ms.Write(buffer, 0, 4);
                byte[] result = ms.ToArray();
                ms.Close();
                return result;
            }
            return [];
        }
    }
}
