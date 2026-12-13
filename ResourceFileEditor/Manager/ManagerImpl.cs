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
using ResourceFileEditor.Manager.Audio;
using ResourceFileEditor.Manager.Model;
using ResourceFileEditor.TableOfContent;
using ResourceFileEditor.utils;
using StbImageSharp;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ResourceFileEditor.Manager
{
    sealed class ManagerImpl : Manager
    {
        private static readonly UInt32 RESOURCE_FILE_MAGIC = 0xD000000D;
        private static readonly Int32 RESOURCE_FILE_HEAD_OFFSET = 12;
        private ManagerUi managerUI;

        private List<TableOfContentEntry>? contents;

        /// <summary>
        /// Filename to entry lookup for the open archive. Rebuilt whenever
        /// <see cref="contents"/> is assigned or mutated so path lookups are
        /// O(1) instead of a linear scan (the model viewer issues hundreds of
        /// these while resolving materials and animations).
        /// </summary>
        private Dictionary<string, TableOfContentEntry>? contentsLookup;

        private sealed class RelatedArchiveIndex
        {
            public DateTime LastWriteTimeUtc;
            public long Length;
            public List<TableOfContentEntry> Entries = new List<TableOfContentEntry>();

            /// <summary>
            /// Case-insensitive filename to entry lookup, built once when the
            /// index is read so per-entry lookups are O(1).
            /// </summary>
            public readonly Dictionary<string, TableOfContentEntry> ByName =
                new Dictionary<string, TableOfContentEntry>(StringComparer.OrdinalIgnoreCase);
        }

        private readonly Dictionary<string, RelatedArchiveIndex> relatedArchiveCache =
            new Dictionary<string, RelatedArchiveIndex>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The list returned by <see cref="GetRelatedArchivePaths"/> for the
        /// current archive. Enumerating the directories and sorting every
        /// archive again for each of the hundreds of entry lookups a model
        /// open performs is pure overhead; the list only changes when another
        /// archive is opened.
        /// </summary>
        private List<string>? relatedArchivePaths;
        private string? relatedArchivePathsFor;

        /// <summary>
        /// The skin declared by an entity/model definition for a mesh, keyed
        /// by the mesh path stored in the model. Built lazily by the model
        /// viewer and cleared with the other model caches, so the definition
        /// files are scanned once per archive instead of once per model.
        /// </summary>
        private readonly Dictionary<string, string?> declaredSkinCache =
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// One material/texture library per archive context, kept between model
        /// opens so the .mtr files are parsed and textures decoded only once
        /// for the lifetime of the open archive. Cleared on load/close/create.
        /// </summary>
        private ModelMaterialLibrary? sharedLibrary;

        private readonly Dictionary<string, ModelMaterialLibrary> archiveLibraries =
            new Dictionary<string, ModelMaterialLibrary>(StringComparer.OrdinalIgnoreCase);

        private bool isDirty;
        private bool closeAfterSave;

        string? resourceFile;

        public ManagerImpl(ManagerUi managerUI)
        {
            this.managerUI = managerUI;
        }
        public void loadFile(Stream file)
        {
            using (file)
            {
                try
                {
                    UInt32 magic = FileManager.FileManager.readUint32Swapped(file, 0x0);
                    if (magic == RESOURCE_FILE_MAGIC)
                    {
                        UInt32 tableOffset = FileManager.FileManager.readUint32Swapped(file, 4);
                        UInt32 tableLength = FileManager.FileManager.readUint32Swapped(file, 8);
                        UInt32 numberOfFiles = FileManager.FileManager.readUint32Swapped(file, Convert.ToInt32(tableOffset));
                        Console.WriteLine("Number of Files: " + numberOfFiles);
                        byte[] toc = FileManager.FileManager.readByteArray(file, Convert.ToInt32(tableOffset + 4), Convert.ToInt32(tableLength));
                        // A new archive replaces the previous one, so drop the
                        // shared material/texture libraries and file lookup.
                        ClearModelCaches();
                        contents = new List<TableOfContentEntry>(TableOfContentEntry.parseBytes(toc, Convert.ToInt32(numberOfFiles)));
                        RebuildContentsLookup();
                        for (int i = 0; i < contents.Count; i++)
                        {
                            if (contents[i].Filename != null)
                            {
                                NodeUtils.addNode(managerUI.GetTreeView().Nodes[0].Nodes, PathParser.parsePath(contents[i].Filename!));
                                // form1.GetTreeView().Nodes.Add(PathParser.parsePath(tocs[i].Filename));
                                Console.WriteLine(contents[i].Filename);
                            }
                        }
                        resourceFile = ((FileStream)file).Name;
                        managerUI.UpdateTitle(GetResourceFileName(), isDirty);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "Error", MessageBoxButtons.OK);
                    Console.WriteLine(ex.StackTrace);
                }
            }

        }

        public void writeFile(Stream file)
        {
            if (resourceFile != null && contents != null)
            {
                using (file)
                {
                    try
                    {
                        string tempres;
                        if (((FileStream)file).Name == resourceFile)
                        {
                            tempres = resourceFile + ".bak";
                        }
                        else
                        {
                            tempres = resourceFile;
                        }
                        FileManager.FileManager.writeUint32Swapped(file, 0x0, RESOURCE_FILE_MAGIC);
                        UInt32 dataOffset = 0;
                        for (int i = 0; i < contents.Count; i++)
                        {

                            byte[] buffer;
                            if (contents[i].file == null)
                            {
                                Stream resourceStream = File.OpenRead(tempres);
                                buffer = FileManager.FileManager.readByteArray(resourceStream, (int)contents[i].filePos, (int)contents[i].fileSize);
                                resourceStream.Close();
                            }
                            else
                            {
                                MemoryStream ms = new MemoryStream();
                                contents[i].file!.Seek(0, SeekOrigin.Begin);
                                contents[i].file!.CopyTo(ms);
                                buffer = ms.ToArray();
                                if (buffer.Length == 0)
                                {
                                    throw new EntryPointNotFoundException("Empty stream");
                                }
                                ms.Close();
                                contents[i].file!.Close();
                                contents[i].file = null;
                            }
                            FileManager.FileManager.writeByteArray(file, (int)(RESOURCE_FILE_HEAD_OFFSET + dataOffset), buffer);
                            contents[i].filePos = (uint)(RESOURCE_FILE_HEAD_OFFSET + dataOffset);
                            dataOffset += contents[i].fileSize;
                        }
                        FileManager.FileManager.writeUint32Swapped(file, 4, (uint)(RESOURCE_FILE_HEAD_OFFSET + dataOffset));
                        FileManager.FileManager.writeUint32Swapped(file, (int)(RESOURCE_FILE_HEAD_OFFSET + dataOffset), (uint)contents.Count);

                        Int32 tableOffset = (int)(RESOURCE_FILE_HEAD_OFFSET + dataOffset + 4);
                        UInt32 tableEntryOffset = 0;
                        for (int i = 0; i < contents.Count; i++)
                        {
                            byte[] buffer = contents[i].parseToBytes();
                            FileManager.FileManager.writeByteArray(file, (int)(tableOffset + tableEntryOffset), buffer);
                            tableEntryOffset += Convert.ToUInt32(buffer.Length);
                        }
                        byte[] dummyBuffer = [0, 0, 0, 0];
                        FileManager.FileManager.writeByteArray(file, (int)(tableOffset + tableEntryOffset), dummyBuffer);
                        tableEntryOffset += Convert.ToUInt32(dummyBuffer.Length);
                        FileManager.FileManager.writeUint32Swapped(file, 8, tableEntryOffset);
                        if (((FileStream)file).Name == resourceFile)
                        {

                            File.Delete(tempres);
                        }
                        resourceFile = ((FileStream)file).Name;
                        file.Close();
                        isDirty = false;
                        managerUI.UpdateTitle(this.GetResourceFileName(), isDirty);
                        if (closeAfterSave)
                        {
                            CloseFile();
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(ex.Message, "Error", MessageBoxButtons.OK);
                        Console.WriteLine(ex.StackTrace);
                    }
                }
            }
        }

        public void AddFile(Stream file, string relativePath)
        {
            TableOfContentEntry? oldToc = FindContentByPath(relativePath);
            if (oldToc != null)
            {
                this.DeleteEntry(relativePath);
            }
            TableOfContentEntry toc = new TableOfContentEntry();
            toc.Filename = relativePath;
            toc.fileSize = (uint)((FileStream)file).Length;
            toc.file = file;
            if (contents != null)
            {
                contents.Add(toc);
                if (contentsLookup != null && !contentsLookup.ContainsKey(relativePath))
                {
                    contentsLookup[relativePath] = toc;
                }
            }
            isDirty = true;
            declaredSkinCache.Clear();
            managerUI.UpdateTitle(this.GetResourceFileName(), isDirty);
            NodeUtils.addNode(managerUI.GetTreeView().Nodes[0].Nodes, PathParser.parsePath(relativePath));
        }

        public void CreateFile()
        {
            contents = new List<TableOfContentEntry>();
            RebuildContentsLookup();
            ClearModelCaches();
            isDirty = true;
            resourceFile = "New File";
            managerUI.UpdateTitle(this.GetResourceFileName(), isDirty);
        }

        public void DeleteEntry(string relativePath)
        {
            string filename = relativePath.Remove(relativePath.Length - 1);

            TableOfContentEntry? content = FindContentByPath(relativePath);
            if (content != null)
            {
                if (contents != null)
                {
                    contents.Remove(content);
                    contentsLookup?.Remove(relativePath);
                }
                isDirty = true;
                declaredSkinCache.Clear();
                managerUI.UpdateTitle(this.GetResourceFileName(), isDirty);
            }
        }

        public async Task ExtractFolder(string relativePath, string outputFolder)
        {
            while (managerUI.extractProgressBar == null || !managerUI.extractProgressBar.IsHandleCreated)
            {
                Thread.Sleep(5);
            }
            List<string> children = GetFilesFromPath(relativePath);
            if (children.Count > 0)
            {
                while (managerUI.extractProgressBar == null || !managerUI.extractProgressBar.IsHandleCreated)
                {
                    Thread.Sleep(5);
                }
                managerUI.extractProgressBar.Invoke(new Action(() => managerUI.extractProgressBar.Maximum = children.Count));
                foreach (string child in children)
                {
                    if (child.Contains('/'))
                    {
                        string outputPath = Path.Combine(outputFolder, child.Substring(0, child.LastIndexOf('/')));
                        Directory.CreateDirectory(outputPath);
                        managerUI.extractProgressLabel!.Invoke(new Action(() => managerUI.extractProgressLabel.Text = child));
                        await Task.Run(() => ExtractEntry(child, outputPath));
                    }
                    else
                    {
                        managerUI.extractProgressLabel!.Invoke(new Action(() => managerUI.extractProgressLabel.Text = child));
                        await Task.Run(() => ExtractEntry(child, outputFolder));
                    }
                    if (managerUI.extractProgressBar == null)
                        break;
                    managerUI.extractProgressBar.Invoke(new Action(() => managerUI.extractProgressBar.Increment(1)));
                }

                managerUI.extractProgressLabel?.Invoke(new Action(() => managerUI.extractProgressLabel.Text = "Completed"));
            }
            managerUI.SetExtractProgressComplete();
        }

        public void ExtractEntry(string relativePath, string outputFolder)
        {
            TableOfContentEntry? content = FindContentByPath(relativePath);
            if (content != null)
            {
                string TempFile = relativePath.Substring(relativePath.LastIndexOf('/') + 1);
                string outputPath = outputFolder + "/" + TempFile;
                FileStream file = new FileStream(outputPath, FileMode.OpenOrCreate);
                if (content.file != null)
                {
                    content.file.CopyTo(file);
                }
                else
                {
                    if (resourceFile != null)
                    {
                        Stream resourceStream = File.OpenRead(resourceFile);
                        byte[] buffer = FileManager.FileManager.readByteArray(resourceStream, (int)content.filePos, (int)content.fileSize);
                        file.Write(buffer, 0, buffer.Length);
                        resourceStream.Close();
                    }
                }
                file.Close();
            }
        }

        public async Task ExtractAndExportFolder(string relativePath, string outputFolder)
        {
            while (managerUI.extractProgressBar == null || !managerUI.extractProgressBar.IsHandleCreated)
            {
                Thread.Sleep(5);
            }
            List<string> children = GetFilesFromPath(relativePath);
            if (children.Count > 0)
            {
                managerUI.extractProgressBar.Invoke(new Action(() => managerUI.extractProgressBar.Maximum = children.Count));
                foreach (string child in children)
                {
                    if (child.Contains('/'))
                    {
                        string outputPath = Path.Combine(outputFolder, child.Substring(0, child.LastIndexOf('/')));
                        Directory.CreateDirectory(outputPath);
                        managerUI.extractProgressLabel!.Invoke(new Action(() =>managerUI.extractProgressLabel.Text = child));
                        await Task.Run(() => ExportEntry(child, outputPath));
                    }
                    else
                    {
                        managerUI.extractProgressLabel!.Invoke(new Action(() => managerUI.extractProgressLabel.Text = child));
                        await Task.Run(() => ExportEntry(child, outputFolder));
                    }
                    if (managerUI.extractProgressBar == null)
                        break;
                    managerUI.extractProgressBar.Invoke(new Action(() => managerUI.extractProgressBar.Increment(1)));
                }

                managerUI.extractProgressLabel?.Invoke(new Action(() => managerUI.extractProgressLabel.Text = "Completed"));
            }
            managerUI.SetExtractProgressComplete();
        }

        public void ExportEntry(string relativePath, string outputFolder)
        {
            TableOfContentEntry? content = FindContentByPath(relativePath);
            if (content != null)
            {
                string TempFile = relativePath.Substring(relativePath.LastIndexOf('/') + 1);
                string outputPath = outputFolder + "/" + TempFile;
                string fileExtension = outputPath.Substring(outputPath.LastIndexOf('.') + 1);
                switch (fileExtension)
                {
                    case "idwav":
                        outputPath = outputPath.Replace("idwav", "wav");
                        break;
                    case "bimage":
                        outputPath = outputPath.Replace("bimage", "tga");
                        break;
                }
                FileStream file = new FileStream(outputPath, FileMode.OpenOrCreate);
                if (content.file != null)
                {
                    content.file.CopyTo(file);
                }
                else
                {
                    if (resourceFile != null)
                    {
                        Stream resourceStream = File.OpenRead(resourceFile);
                        byte[] buffer = FileManager.FileManager.readByteArray(resourceStream, (int)content.filePos, (int)content.fileSize);

                        file.Write(buffer, 0, buffer.Length);
                        resourceStream.Close();
                    }
                }
                Stream exportedFile = new MemoryStream();
                switch (fileExtension)
                {
                    case "idwav":
                        exportedFile = AudioManager.LoadFile(file, out _);
                        file.Position = 0;
                        exportedFile.CopyTo(file);
                        file.SetLength(exportedFile.Length);

                        break;
                    case "bimage":
                        exportedFile = Image.ImageManager.LoadImage(file)!;
                        //Second Pass in order to make a valid tga
                        ImageResult imageResult = ImageResult.FromStream(exportedFile, ColorComponents.RedGreenBlueAlpha);
                        byte[] data = imageResult.Data;
                        file.Position = 0;
                        StbImageWriteSharp.ImageWriter writer = new StbImageWriteSharp.ImageWriter();
                        writer.WriteTga(data, imageResult.Width, imageResult.Height, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, file);
                        break;
                    default:
                        if (resourceFile != null)
                        {
                            Stream resourceStream = File.OpenRead(resourceFile);
                            byte[] buffer = FileManager.FileManager.readByteArray(resourceStream, (int)content.filePos, (int)content.fileSize);
                            file.Write(buffer, 0, buffer.Length);
                        }
                        break;
                }
                exportedFile.Close();
                file.Close();

            }
        }

        public long GetFileSize(string relativePath)
        {
            TableOfContentEntry? content = FindContentByPath(relativePath);
            return content != null ? content.fileSize : -1L;
        }

        public bool HasEntry(string relativePath)
        {
            return FindContentByPath(relativePath) != null;
        }

        private TableOfContentEntry? FindContentByPath(string relativePath)
        {
            if (contentsLookup != null &&
                contentsLookup.TryGetValue(relativePath, out TableOfContentEntry? content))
            {
                return content;
            }
            return null;
        }

        /// <summary>
        /// Rebuilds the filename to entry lookup for the open archive. The
        /// first occurrence of a name wins, matching the linear scan behaviour
        /// it replaces.
        /// </summary>
        private void RebuildContentsLookup()
        {
            contentsLookup = null;
            if (contents == null)
            {
                return;
            }

            Dictionary<string, TableOfContentEntry> lookup =
                new Dictionary<string, TableOfContentEntry>(contents.Count, StringComparer.Ordinal);
            for (int i = 0; i < contents.Count; i++)
            {
                TableOfContentEntry entry = contents[i];
                if (entry.Filename == null || lookup.ContainsKey(entry.Filename))
                {
                    continue;
                }
                lookup[entry.Filename] = entry;
            }
            contentsLookup = lookup;
        }

        private List<string> GetFilesFromPath(string relativePath)
        {
            List<string> innerEntries = new List<string>();
            if (contents != null)
            {
                for (int i = 0; i < contents.Count; i++)
                {
                    if (contents[i].Filename != null && contents[i].Filename!.StartsWith(relativePath, StringComparison.InvariantCulture))
                    {
                        innerEntries.Add(contents[i].Filename!);
                    }
                }
            }
            return innerEntries;
        }

        public long GetResourceFileSize()
        {
            long tocSize = 0;
            long fileSize = 0;
            if (contents != null)
            {
                foreach (TableOfContentEntry entry in contents)
                {
                    tocSize += entry.GetByteSize();
                    fileSize += entry.fileSize;
                }
            }

            return 16 + tocSize + fileSize;
        }

        public void CloseFile()
        {
            if (isDirty)
            {
                DialogResult result = MessageBox.Show("File has not been saved, do you want to save it?", "Warning", MessageBoxButtons.YesNo);
                switch (result)
                {
                    case DialogResult.Yes:
                        closeAfterSave = true;
                        managerUI.executeSave();
                        break;
                    case DialogResult.No:
                        doClose();
                        return;
                }
            }
            else
            {
                doClose();
            }
        }

        private void doClose()
        {
            isDirty = false;
            managerUI.clearEditor();
            managerUI.UpdateTitle(null, isDirty);
            resourceFile = null;
            contents = null;
            contentsLookup = null;
            ClearModelCaches();
            closeAfterSave = false;
        }

        /// <summary>
        /// Drops the decodably cached materials and textures plus the generated
        /// image lookups when the archive changes or is closed, so a later
        /// archive never reuses stale state.
        /// </summary>
        private void ClearModelCaches()
        {
            sharedLibrary = null;
            archiveLibraries.Clear();
            relatedArchiveCache.Clear();
            relatedArchivePaths = null;
            relatedArchivePathsFor = null;
            declaredSkinCache.Clear();
        }

        /// <summary>
        /// Returns the declared skin remembered for a mesh path, if the viewer
        /// has already scanned the definition files. A cached null means "no
        /// definition declares a skin for this mesh".
        /// </summary>
        public bool TryGetDeclaredSkin(string modelPath, out string? skin)
        {
            return declaredSkinCache.TryGetValue(modelPath, out skin);
        }

        public void RememberDeclaredSkin(string modelPath, string? skin)
        {
            declaredSkinCache[modelPath] = skin;
        }

        public Stream? loadEntry(string relativePath)
        {
            TableOfContentEntry? content = FindContentByPath(relativePath);
            if (content != null)
            {
                if (content.file != null)
                {
                    return new MemoryStream(FileManager.FileManager.readByteArray(content.file, (int)0, (int)content.fileSize));
                }
                else
                {
                    if (resourceFile != null)
                    {
                        Stream resourceStream = File.OpenRead(resourceFile);
                        byte[] buffer = FileManager.FileManager.readByteArray(resourceStream, (int)content.filePos, (int)content.fileSize);
                        resourceStream.Close();
                        return new MemoryStream(buffer);
                    }
                }
            }
            return null;
        }

        public List<string> FindRelatedEntries(string directoryPrefix)
        {
            string prefix = NormalizeEntryPath(directoryPrefix);
            List<string> matches = new List<string>();

            if (contents != null)
            {
                for (int i = 0; i < contents.Count; i++)
                {
                    string? name = contents[i].Filename;
                    if (name != null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(name);
                    }
                }
            }

            if (matches.Count > 0)
            {
                return matches;
            }

            foreach (string archivePath in GetRelatedArchivePaths())
            {
                RelatedArchiveIndex? index = ReadRelatedArchiveIndex(archivePath);
                if (index == null)
                {
                    continue;
                }

                for (int i = 0; i < index.Entries.Count; i++)
                {
                    string? name = index.Entries[i].Filename;
                    if (name != null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(name);
                    }
                }

                if (matches.Count > 0)
                {
                    return matches;
                }
            }

            return matches;
        }

        /// <summary>
        /// Like <see cref="FindRelatedEntries"/> but merges matches from the
        /// open archive and every related archive. Used for folders that are
        /// split between map archives, such as the reusable character heads.
        /// </summary>
        public List<string> FindAllRelatedEntries(string directoryPrefix)
        {
            string prefix = NormalizeEntryPath(directoryPrefix);
            List<string> matches = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Collect(List<TableOfContentEntry>? entries)
            {
                if (entries == null)
                {
                    return;
                }

                for (int i = 0; i < entries.Count; i++)
                {
                    string? name = entries[i].Filename;
                    if (name != null &&
                        name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        seen.Add(name))
                    {
                        matches.Add(name);
                    }
                }
            }

            Collect(contents);
            foreach (string archivePath in GetRelatedArchivePaths())
            {
                Collect(ReadRelatedArchiveIndex(archivePath)?.Entries);
            }

            return matches;
        }

        public Stream? loadRelatedEntry(string relativePath)
        {
            Stream? local = loadEntry(relativePath);
            if (local != null)
            {
                return local;
            }

            string normalized = NormalizeEntryPath(relativePath);
            foreach (string archivePath in GetRelatedArchivePaths())
            {
                RelatedArchiveIndex? index = ReadRelatedArchiveIndex(archivePath);
                if (index == null)
                {
                    continue;
                }

                if (index.ByName.TryGetValue(normalized, out TableOfContentEntry? entry))
                {
                    try
                    {
                        using (FileStream stream = File.OpenRead(archivePath))
                        {
                            byte[] buffer = FileManager.FileManager.readByteArray(
                                stream, (int)entry.filePos, (int)entry.fileSize);
                            return new MemoryStream(buffer);
                        }
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Returns entries under a folder prefix from one specific archive.
        /// The model viewer uses it to pull the player head out of a map
        /// archive when the open archive (_common.resources) does not contain
        /// any head models.
        /// </summary>
        public List<string> FindArchiveEntries(string archivePath, string directoryPrefix)
        {
            string prefix = NormalizeEntryPath(directoryPrefix);
            List<string> matches = new List<string>();
            RelatedArchiveIndex? index = ReadRelatedArchiveIndex(archivePath);
            if (index == null)
            {
                return matches;
            }

            for (int i = 0; i < index.Entries.Count; i++)
            {
                string? name = index.Entries[i].Filename;
                if (name != null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(name);
                }
            }
            return matches;
        }

        /// <summary>
        /// Loads one entry from a specific archive, without consulting the open
        /// archive or its neighbours.
        /// </summary>
        public Stream? loadArchiveEntry(string archivePath, string relativePath)
        {
            string normalized = NormalizeEntryPath(relativePath);
            RelatedArchiveIndex? index = ReadRelatedArchiveIndex(archivePath);
            if (index == null)
            {
                return null;
            }

            if (index.ByName.TryGetValue(normalized, out TableOfContentEntry? entry))
            {
                try
                {
                    using (FileStream stream = File.OpenRead(archivePath))
                    {
                        byte[] buffer = FileManager.FileManager.readByteArray(
                            stream, (int)entry.filePos, (int)entry.fileSize);
                        return new MemoryStream(buffer);
                    }
                }
                catch (Exception)
                {
                    return null;
                }
            }

            return null;
        }

        /// <summary>
        /// Archives next to the open file and one folder above it. For
        /// base/maps/*.resources this covers the map archives and base/*.resources.
        /// </summary>
        private List<string> GetRelatedArchivePaths()
        {
            if (relatedArchivePaths != null &&
                string.Equals(relatedArchivePathsFor, resourceFile, StringComparison.OrdinalIgnoreCase))
            {
                return relatedArchivePaths;
            }

            List<string> result = new List<string>();
            if (string.IsNullOrEmpty(resourceFile))
            {
                relatedArchivePaths = result;
                relatedArchivePathsFor = resourceFile;
                return result;
            }

            string? currentDirectory = Path.GetDirectoryName(resourceFile);
            if (string.IsNullOrEmpty(currentDirectory))
            {
                return result;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                seen.Add(Path.GetFullPath(resourceFile));
            }
            catch (Exception)
            {
                // Ignore invalid paths; the caller will simply find no related files.
            }

            List<string> directories = new List<string> { currentDirectory };
            string? parent = Path.GetDirectoryName(currentDirectory);
            if (!string.IsNullOrEmpty(parent) &&
                !string.Equals(parent, currentDirectory, StringComparison.OrdinalIgnoreCase))
            {
                directories.Add(parent);
            }

            foreach (string directory in directories)
            {
                string[] files;
                try
                {
                    files = Directory.GetFiles(directory, "*.resources");
                }
                catch (Exception)
                {
                    continue;
                }

                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (string file in files)
                {
                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(file);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (seen.Add(fullPath))
                    {
                        result.Add(fullPath);
                    }
                }
            }

            relatedArchivePaths = result;
            relatedArchivePathsFor = resourceFile;
            return result;
        }

        private RelatedArchiveIndex? ReadRelatedArchiveIndex(string archivePath)
        {
            try
            {
                // The index is immutable while an archive is open and is
                // cleared with the other model caches, so answering from the
                // cache must not stat the file first. A model open resolves
                // hundreds of entries across the related archives; the old
                // FileInfo probe made every lookup a metadata syscall and was
                // the reason map-archive models opened several times slower.
                if (relatedArchiveCache.TryGetValue(archivePath, out RelatedArchiveIndex? cached))
                {
                    return cached;
                }

                FileInfo info = new FileInfo(archivePath);
                if (!info.Exists || info.Length < 16)
                {
                    return null;
                }

                using (FileStream stream = File.OpenRead(archivePath))
                {
                    uint magic = FileManager.FileManager.readUint32Swapped(stream, 0);
                    if (magic != RESOURCE_FILE_MAGIC)
                    {
                        return null;
                    }

                    uint tableOffset = FileManager.FileManager.readUint32Swapped(stream, 4);
                    uint tableLength = FileManager.FileManager.readUint32Swapped(stream, 8);
                    if (tableOffset > stream.Length - 4)
                    {
                        return null;
                    }

                    uint count = FileManager.FileManager.readUint32Swapped(stream, (int)tableOffset);
                    if (count > 5_000_000)
                    {
                        return null;
                    }

                    byte[] toc = FileManager.FileManager.readByteArray(
                        stream, (int)tableOffset + 4, (int)tableLength);
                    List<TableOfContentEntry> entries =
                        new List<TableOfContentEntry>(TableOfContentEntry.parseBytes(toc, (int)count));

                    RelatedArchiveIndex index = new RelatedArchiveIndex
                    {
                        LastWriteTimeUtc = info.LastWriteTimeUtc,
                        Length = info.Length,
                        Entries = entries
                    };
                    for (int i = 0; i < entries.Count; i++)
                    {
                        string? name = entries[i].Filename;
                        if (name != null && !index.ByName.ContainsKey(name))
                        {
                            index.ByName[name] = entries[i];
                        }
                    }

                    relatedArchiveCache[archivePath] = index;
                    return index;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Returns the material/texture library shared by every model opened
        /// from the current archive. It is created once and kept for the
        /// lifetime of the archive so .mtr files are parsed only on the first
        /// model open.
        /// </summary>
        public ModelMaterialLibrary GetMaterialLibrary()
        {
            return sharedLibrary ??= new ModelMaterialLibrary(FindAllRelatedEntries, loadRelatedEntry);
        }

        /// <summary>
        /// Returns the material/texture library bound to one specific archive
        /// (used for head models that live in a map archive next to the open
        /// one). Like <see cref="GetMaterialLibrary()"/> it is cached so the
        /// head materials are not re-parsed on every selection.
        /// </summary>
        public ModelMaterialLibrary GetMaterialLibrary(string archivePath)
        {
            if (string.IsNullOrEmpty(archivePath))
            {
                return GetMaterialLibrary();
            }

            if (!archiveLibraries.TryGetValue(archivePath, out ModelMaterialLibrary? library))
            {
                library = new ModelMaterialLibrary(
                    prefix => FindHeadEntries(prefix, archivePath),
                    path => LoadHeadEntry(path, archivePath));
                archiveLibraries[archivePath] = library;
            }
            return library;
        }

        private List<string> FindHeadEntries(string directoryPrefix, string archivePath)
        {
            List<string> matches = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Collect(IEnumerable<string> entries)
            {
                foreach (string entry in entries)
                {
                    if (seen.Add(entry))
                    {
                        matches.Add(entry);
                    }
                }
            }

            try
            {
                Collect(FindArchiveEntries(archivePath, directoryPrefix));
            }
            catch (Exception)
            {
                // Fall through to the shared archives.
            }
            Collect(FindAllRelatedEntries(directoryPrefix));
            return matches;
        }

        private Stream? LoadHeadEntry(string path, string archivePath)
        {
            Stream? stream = loadArchiveEntry(archivePath, path);
            return stream ?? loadRelatedEntry(path);
        }

        private static string NormalizeEntryPath(string path)
        {
            return path.Replace('\\', '/').TrimStart('/');
        }

        public void updateEntry(string relativePath, Stream data)
        {
            TableOfContentEntry? content = FindContentByPath(relativePath);
            if (content != null)
            {
                content.filePos = 0;
                content.fileSize = (uint)data.Length;
                content.file = data;
                isDirty = true;
                managerUI.UpdateTitle(this.GetResourceFileName(), isDirty);
            }
        }

        public string? GetResourceFileName()
        {
            if (resourceFile != null)
            {
                int lastIndex = resourceFile.LastIndexOf(FileCheck.getPathSeparator(), StringComparison.InvariantCulture);
                return resourceFile.Substring(lastIndex + 1);
            }
            return null;
        }

        public string? GetResourceFullPath()
        {
            return resourceFile;
        }
    }
}
