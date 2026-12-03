using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace RealGuitarShared
{
    /// <summary>
    /// Unpacks a Clone Hero .sng package (the format Chorus Encore serves) into a song folder with a song.ini,
    /// so YARG can link a real guitar chart to it (links live in song folders).
    /// </summary>
    /// <remarks>
    /// Layout: "SNGPKG", uint32 version, 16-byte xor key; metadata block (int64 size, uint64 count, then
    /// int32-length-prefixed UTF-8 key/value pairs); file index (int64 size, uint64 count, then for each file a
    /// byte-length-prefixed name, int64 length and int64 absolute offset); file data. Each file's bytes are
    /// xor-ed with mask[i % 256], where mask[i] = key[i % 16] ^ i and i counts from the start of that file.
    /// </remarks>
    public static class SngUnpacker
    {
        private static readonly byte[] Tag = Encoding.ASCII.GetBytes("SNGPKG");

        public sealed class Result
        {
            public string Folder = string.Empty;
            public Dictionary<string, string> Metadata = new(StringComparer.OrdinalIgnoreCase);
            public List<string> Files = new();
        }

        /// <summary>A .sng file's song info and list of files, read without unpacking anything.</summary>
        public sealed class Index
        {
            public readonly Dictionary<string, string> Metadata = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<(string Name, long Length, long Offset)> Files = new();
            public byte[] Mask = Array.Empty<byte>();
        }

        public static Index ReadIndex(string sngPath)
        {
            using var stream = File.OpenRead(sngPath);
            using var reader = new BinaryReader(stream);

            var tag = reader.ReadBytes(Tag.Length);
            for (int i = 0; i < Tag.Length; i++)
            {
                if (tag.Length < Tag.Length || tag[i] != Tag[i])
                    throw new InvalidDataException($"{Path.GetFileName(sngPath)} is not a .sng package.");
            }

            reader.ReadUInt32(); // version
            var key = reader.ReadBytes(16);
            var index = new Index { Mask = new byte[256] };
            for (int i = 0; i < index.Mask.Length; i++)
                index.Mask[i] = (byte) (key[i % 16] ^ i);

            reader.ReadInt64(); // metadata block size
            ulong pairs = reader.ReadUInt64();
            for (ulong i = 0; i < pairs; i++)
            {
                string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
                string value = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
                index.Metadata[name] = value;
            }

            reader.ReadInt64(); // file index block size
            ulong count = reader.ReadUInt64();
            for (ulong i = 0; i < count; i++)
            {
                string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadByte()));
                long length = reader.ReadInt64();
                long offset = reader.ReadInt64();
                index.Files.Add((name, length, offset));
            }
            return index;
        }

        /// <summary>Reads one file out of a .sng package.</summary>
        public static byte[] ReadFile(string sngPath, Index index, (string Name, long Length, long Offset) file)
        {
            using var stream = File.OpenRead(sngPath);
            stream.Position = file.Offset;
            var bytes = new byte[file.Length];
            int done = 0;
            while (done < bytes.Length)
            {
                int read = stream.Read(bytes, done, bytes.Length - done);
                if (read <= 0)
                    throw new EndOfStreamException($"{file.Name} is cut short in {Path.GetFileName(sngPath)}.");
                done += read;
            }
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] ^= index.Mask[i & 0xFF];
            return bytes;
        }

        public static Result Unpack(string sngPath, string destinationFolder)
        {
            using var stream = File.OpenRead(sngPath);
            using var reader = new BinaryReader(stream);

            var tag = reader.ReadBytes(Tag.Length);
            for (int i = 0; i < Tag.Length; i++)
            {
                if (tag.Length < Tag.Length || tag[i] != Tag[i])
                    throw new InvalidDataException($"{Path.GetFileName(sngPath)} is not a .sng package.");
            }

            reader.ReadUInt32(); // version
            var key = reader.ReadBytes(16);
            var mask = new byte[256];
            for (int i = 0; i < mask.Length; i++)
                mask[i] = (byte) (key[i % 16] ^ i);

            var result = new Result { Folder = destinationFolder };

            // Metadata
            reader.ReadInt64(); // block size
            ulong pairs = reader.ReadUInt64();
            for (ulong i = 0; i < pairs; i++)
            {
                string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
                string value = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
                result.Metadata[name] = value;
            }

            // File index
            reader.ReadInt64(); // block size
            ulong count = reader.ReadUInt64();
            var entries = new List<(string Name, long Length, long Offset)>();
            for (ulong i = 0; i < count; i++)
            {
                string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadByte()));
                long length = reader.ReadInt64();
                long offset = reader.ReadInt64();
                entries.Add((name, length, offset));
            }

            Directory.CreateDirectory(destinationFolder);
            string root = Path.GetFullPath(destinationFolder);
            var buffer = new byte[1 << 16];
            foreach (var (name, length, offset) in entries)
            {
                string target = Path.GetFullPath(Path.Combine(destinationFolder, name));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    continue; // ignore names that would escape the folder
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                stream.Position = offset;
                using var output = File.Create(target);
                long done = 0;
                while (done < length)
                {
                    int read = stream.Read(buffer, 0, (int) Math.Min(buffer.Length, length - done));
                    if (read <= 0)
                        throw new EndOfStreamException($"{name} is cut short in {Path.GetFileName(sngPath)}.");
                    for (int i = 0; i < read; i++)
                        buffer[i] ^= mask[(done + i) & 0xFF];
                    output.Write(buffer, 0, read);
                    done += read;
                }
                result.Files.Add(name);
            }

            // song.ini from the metadata (an .sng carries it there instead of as a file)
            string ini = Path.Combine(destinationFolder, "song.ini");
            if (!File.Exists(ini))
            {
                var text = new StringBuilder("[song]\r\n");
                foreach (var pair in result.Metadata)
                    text.Append(pair.Key).Append(" = ").Append(pair.Value.Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
                File.WriteAllText(ini, text.ToString(), new UTF8Encoding(false));
            }

            return result;
        }
    }
}
